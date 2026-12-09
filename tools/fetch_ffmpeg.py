"""Fetch the pinned x86 FFmpeg dependency without publishing a host release."""
import hashlib
import json
from pathlib import Path, PurePosixPath
import shutil
import tempfile
import time
from urllib.error import URLError
from urllib.request import Request, urlopen
import zipfile


# Month-end releases are retained longer than daily builds. Pin both URL and hash
# so an upstream replacement never silently changes the binary used for signing.
URL = ('https://github.com/defisym/FFmpeg-Builds-Win32/releases/download/'
       'autobuild-2026-08-31-18-58/ffmpeg-n8.1.2-50-g1a748fe2cd-win32-gpl-8.1.zip')
SHA256 = '570f9c4f94e064a37428eb419c3d7b3da34df34de20b084a28fcc1aa90076da6'


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def valid_cache(directory):
    try:
        record = json.loads((directory / 'download.json').read_text(encoding='utf-8'))
        if record.get('archive_sha256') != SHA256 or record.get('url') != URL:
            return False
        files = record.get('files', {})
        if not files.get('bin/ffmpeg.exe'):
            return False
        for relative, expected in files.items():
            path = (directory / relative).resolve()
            if not path.is_relative_to(directory.resolve()) or not path.is_file() or digest(path) != expected:
                return False
        return True
    except (OSError, ValueError, TypeError, AttributeError):
        return False


def download(path):
    for attempt in range(3):
        try:
            print(f'Downloading pinned 32-bit FFmpeg (attempt {attempt + 1}/3)...', flush=True)
            request = Request(URL, headers={'User-Agent': 'RemoteControlHost-build/2.0'})
            with urlopen(request, timeout=30) as response, path.open('wb') as output:
                if not response.geturl().startswith('https://'):
                    raise ValueError('FFmpeg download must remain on HTTPS')
                total = 0
                started = last_report = time.monotonic()
                while chunk := response.read(1024 * 1024):
                    total += len(chunk)
                    if total > 200 * 1024 * 1024 or time.monotonic() - started > 600:
                        raise ValueError('FFmpeg download exceeded its size or time limit')
                    output.write(chunk)
                    if time.monotonic() - last_report >= 10:
                        print(f'FFmpeg downloaded: {total // (1024 * 1024)} MiB', flush=True)
                        last_report = time.monotonic()
            if digest(path) != SHA256:
                raise ValueError('FFmpeg archive SHA-256 mismatch; refusing to use the download')
            return
        except (URLError, TimeoutError, ConnectionError) as exc:
            if attempt == 2:
                raise RuntimeError('Cannot download x86 FFmpeg. Check the connection or supply --ffmpeg-x86 PATH.') from exc


def ensure_ffmpeg_x86(root):
    cache = root / '.build' / 'dependencies'
    cache.mkdir(parents=True, exist_ok=True)
    # A ready marker is written last. Interrupted downloads cannot become a cache hit.
    for candidate in sorted(cache.glob(f'ffmpeg-x86-{SHA256[:12]}-*')):
        if candidate.is_dir() and valid_cache(candidate):
            print('Using cached 32-bit FFmpeg.', flush=True)
            return candidate / 'bin/ffmpeg.exe'
    with tempfile.TemporaryDirectory(prefix='ffmpeg-download-', dir=cache) as temporary:
        temporary = Path(temporary)
        archive_path = temporary / 'ffmpeg.zip'
        download(archive_path)
        staging = temporary / 'package'
        staging.mkdir()
        with zipfile.ZipFile(archive_path) as archive:
            executables = [entry for entry in archive.infolist()
                           if PurePosixPath(entry.filename).parts[-2:] == ('bin', 'ffmpeg.exe')]
            if len(executables) != 1:
                raise ValueError('Expected exactly one bin/ffmpeg.exe in the FFmpeg archive')
            prefix = PurePosixPath(executables[0].filename).parent.parent
            total = 0
            for entry in archive.infolist():
                if entry.is_dir():
                    continue
                name = PurePosixPath(entry.filename)
                if not name.is_relative_to(prefix):
                    continue
                relative = name.relative_to(prefix)
                # This is a static distribution. Do not extract ffplay, ffprobe,
                # documentation trees, links or arbitrary archive paths.
                if relative.as_posix() not in ('bin/ffmpeg.exe', 'LICENSE', 'LICENSE.txt', 'README.txt'):
                    continue
                if relative.as_posix() == 'LICENSE.txt':
                    relative = PurePosixPath('LICENSE')
                if (entry.external_attr >> 16) & 0o170000 == 0o120000:
                    raise ValueError('Symlinks are not allowed in the FFmpeg package')
                total += entry.file_size
                if total > 512 * 1024 * 1024:
                    raise ValueError('FFmpeg package is too large')
                target = staging.joinpath(*relative.parts)
                target.parent.mkdir(parents=True, exist_ok=True)
                with archive.open(entry) as source, target.open('xb') as output:
                    shutil.copyfileobj(source, output)
        if not (staging / 'LICENSE').is_file():
            raise ValueError('The FFmpeg archive is missing its license')
        provenance = f'\nDownload source: {URL}\nArchive SHA-256: {SHA256}\n'
        with (staging / 'README.txt').open('a', encoding='utf-8') as readme:
            readme.write(provenance)
        files = {path.relative_to(staging).as_posix(): digest(path)
                 for path in staging.rglob('*') if path.is_file()}
        (staging / 'download.json').write_text(json.dumps({
            'url': URL, 'archive_sha256': SHA256, 'files': files,
        }, indent=2), encoding='utf-8')
        # A unique destination avoids collisions between simultaneous invocations.
        destination = cache / f'ffmpeg-x86-{SHA256[:12]}-{temporary.name}'
        staging.rename(destination)
        print('32-bit FFmpeg downloaded and SHA-256 verified.', flush=True)
        return destination / 'bin/ffmpeg.exe'


if __name__ == '__main__':
    print(ensure_ffmpeg_x86(Path(__file__).resolve().parents[1]))
