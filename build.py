"""Build signed Windows x64 and x86 hosts in one portable ZIP.

Usage: python build.py [--ffmpeg PATH] [--ffmpeg-x86 PATH] [--no-restore]
Requires .NET 10 SDK and x64 FFmpeg. Missing x86 FFmpeg is downloaded automatically.
"""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import time
import traceback
import zipfile
import xml.etree.ElementTree as ET

from tools.windows_version import write_version_resource
from tools.fetch_ffmpeg import ensure_ffmpeg_x86

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / 'native/RemoteControlHost/RemoteControlHost.csproj'


def require_architecture(path, architecture):
    """Reject a mismatched executable instead of packaging a broken 32-bit host."""
    with path.open('rb') as stream:
        if stream.read(2) != b'MZ':
            raise ValueError(f'Not a Windows executable: {path}')
        stream.seek(0x3c)
        offset = stream.read(4)
        if len(offset) != 4:
            raise ValueError(f'Invalid PE header: {path}')
        stream.seek(struct.unpack('<I', offset)[0])
        if stream.read(4) != b'PE\0\0':
            raise ValueError(f'Invalid PE signature: {path}')
        machine = stream.read(2)
    expected = {'x64': 0x8664, 'x86': 0x014c}[architecture]
    if len(machine) != 2 or struct.unpack('<H', machine)[0] != expected:
        raise ValueError(f'{path} must be a Windows {architecture} executable')


def default_ffmpeg_x86():
    configured = os.environ.get('FFMPEG_X86')
    if configured:
        return configured
    return next((str(path) for path in (
        ROOT / 'tools/ffmpeg-x86/bin/ffmpeg.exe',
        ROOT / 'release/RemoteControlHost/x86/ffmpeg.exe',
    ) if path.is_file()), None)

@contextmanager
def release_lock(build):
    import msvcrt
    with (build / 'release.lock').open('a+b') as lock:
        lock.seek(0)
        if not lock.read(1):
            lock.write(b'0')
            lock.flush()
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as exc:
            raise RuntimeError('Another release build is already running.') from exc
        try:
            yield
        finally:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)


def copy_licenses(output, ffmpeg, ffmpeg_version):
    licenses = output / 'licenses'
    licenses.mkdir()
    shutil.copy2(ROOT / 'LICENSE', output / 'LICENSE')
    (licenses / 'FFmpeg-build.txt').write_text(ffmpeg_version, encoding='utf-8')
    for name in ('LICENSE', 'README.txt'):
        source = next((path for path in (
            ffmpeg.parent / 'licenses' / ('FFmpeg-' + name),
            ffmpeg.parent.parent / name,
            ffmpeg.parent / name,
        ) if path.is_file()), None)
        if source is not None:
            shutil.copy2(source, licenses / ('FFmpeg-' + name))
    packages = json.loads((PROJECT.parent / 'packages.lock.json').read_text(encoding='utf-8'))['dependencies']
    dependencies = {}
    for group in packages.values():
        for name, info in group.items():
            version = info.get('resolved')
            if version:
                dependencies[name] = version
    notices = ['Third-party dependencies (license files are included where supplied by the package):', '']
    for name, version in sorted(dependencies.items()):
        directory = ROOT / '.packages' / name.lower() / version
        nuspec = directory / (name.lower() + '.nuspec')
        if not nuspec.exists():
            raise RuntimeError(f'Missing dependency license metadata: {nuspec}')
        metadata = ET.parse(nuspec).find('{*}metadata')
        license_node = metadata.find('{*}license') if metadata is not None else None
        description = 'See package license URL'
        if license_node is not None:
            description = license_node.text or ''
            if license_node.get('type') == 'file':
                source = (directory / description).resolve()
                if not source.is_relative_to(directory.resolve()) or not source.is_file():
                    raise RuntimeError(f'Missing dependency license: {name}')
                filename = f'{name}-{version}-{source.name}'
                shutil.copy2(source, licenses / filename)
                description = filename
        license_url = metadata.findtext('{*}licenseUrl', '') if metadata is not None else ''
        notices.append(f'{name} {version}: {description}\n  {license_url or f"https://www.nuget.org/packages/{name}/{version}"}')
    (licenses / 'THIRD-PARTY-NOTICES.txt').write_text('\n'.join(notices) + '\n', encoding='utf-8')


def install_release(release, items, temporary):
    """Keep the previous release if any replacement fails; commit the counter last."""
    installed, backups = [], []
    try:
        for source, name in items:
            target = (release / name).resolve()
            if target.parent != release.resolve():
                raise RuntimeError('Invalid release destination')
            if target.exists():
                backup = temporary / ('previous-' + name)
                os.replace(target, backup)
                backups.append((backup, target))
            os.replace(source, target)
            installed.append(target)
    except BaseException:
        for target in reversed(installed):
            if target.is_dir():
                shutil.rmtree(target)
            else:
                target.unlink()
        for backup, target in reversed(backups):
            os.replace(backup, target)
        raise

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--ffmpeg', '--ffmpeg-x64', dest='ffmpeg', default=shutil.which('ffmpeg'),
                        help='Path to the 64-bit FFmpeg executable (default: PATH)')
    parser.add_argument('--ffmpeg-x86', default=default_ffmpeg_x86(),
                        help='32-bit FFmpeg override; otherwise discover locally or download the pinned build')
    parser.add_argument('--x64-only', action='store_true', help='Build only the 64-bit host instead of both architectures')
    parser.add_argument('--no-restore', action='store_true')
    parser.add_argument('--prepare-dependencies', action='store_true',
                        help='Prepare FFmpeg dependencies without building or changing the release counter')
    args = parser.parse_args()
    if os.name != 'nt':
        parser.error('Release signing requires Windows and the Windows certificate store.')
    if not shutil.which('dotnet'):
        parser.error('Install the .NET 10 SDK first.')
    variants = [('x64', args.ffmpeg)]
    if not args.x64_only:
        variants.append(('x86', args.ffmpeg_x86))
    encoders = {}
    for architecture, value in variants:
        if architecture == 'x86' and not value:
            value = ensure_ffmpeg_x86(ROOT)
        if not value or not Path(value).is_file():
            parser.error(f'Supply a Windows {architecture} FFmpeg with --ffmpeg-{architecture} PATH'
                         + (' (or use --x64-only for a 64-bit-only archive)' if architecture == 'x86' else ''))
        ffmpeg = Path(value).resolve()
        try:
            require_architecture(ffmpeg, architecture)
        except ValueError as exc:
            parser.error(str(exc))
        encoders[architecture] = (ffmpeg, subprocess.check_output(
            [str(ffmpeg), '-version'], text=True, errors='replace'))
    if args.prepare_dependencies:
        print('FFmpeg dependencies ready for: ' + ', '.join(encoders), flush=True)
        return
    build, release = ROOT / '.build', ROOT / 'release'
    build.mkdir(exist_ok=True)
    release.mkdir(exist_ok=True)
    env = dict(os.environ, DOTNET_CLI_HOME=str(build / 'dotnet'), DOTNET_CLI_TELEMETRY_OPTOUT='1',
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1', DOTNET_GENERATE_ASPNET_CERTIFICATE='false')
    with release_lock(build), tempfile.TemporaryDirectory(prefix='publish-', dir=build) as temp:
        temporary = Path(temp)
        counter = release / 'build_number.txt'
        previous = counter.read_text(encoding='utf-8-sig').strip() if counter.exists() else '0'
        if not previous.isascii() or not previous.isdecimal():
            raise ValueError('release/build_number.txt must contain a non-negative integer')
        build_number = int(previous) + 1
        if build_number > 65534:
            raise ValueError('Build number exceeds the supported .NET version component (65534)')
        base_version = ET.parse(PROJECT).findtext('./PropertyGroup/Version')
        version = f'{base_version}.{build_number}'
        certificate = temporary / 'RemoteControlCertificate.crt'
        sign_command = ['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                        '-File', str(ROOT / 'tools/sign_release.ps1'),
                        '-CertificatePath', str(release / certificate.name), '-ExportPath', str(certificate)]
        # Resolve the old certificate/key before the expensive publish operation.
        subprocess.run(sign_command, cwd=ROOT, check=True)
        output = temporary / 'RemoteControlHost'
        built_executables = []
        for architecture, (ffmpeg, ffmpeg_version) in encoders.items():
            filename = f'RemoteControlHost_win{64 if architecture == "x64" else 32}.exe'
            destination = output if architecture == 'x64' else output / 'x86'
            resource = temporary / f'host-version-{architecture}.res'
            write_version_resource(resource, version, filename)
            print(f'Building {filename} (file/product version {version})', flush=True)
            command = ['dotnet', 'publish', str(PROJECT), '-c', 'Release', '-r', f'win-{architecture}', '--self-contained', 'true',
                       '-p:PublishSingleFile=true', '-p:PublishReadyToRun=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
                       '-p:DebugType=None', '-p:DebugSymbols=false', f'-p:Win32Resource={resource}',
                       f'-p:FileVersion={version}', f'-p:AssemblyVersion={version}',
                       f'-p:InformationalVersion={version}', '-p:IncludeSourceRevisionInInformationalVersion=false',
                       '-o', str(destination)]
            if args.no_restore: command.append('--no-restore')
            subprocess.run(command, cwd=ROOT, env=env, check=True)
            executable = destination / filename
            (destination / 'RemoteControlHost.exe').rename(executable)
            require_architecture(executable, architecture)
            subprocess.run(sign_command + ['-ExecutablePath', str(executable), '-ExpectedVersion', version,
                                          '-ExpectedFilename', filename], cwd=ROOT, check=True)
            shutil.copy2(ffmpeg, destination / 'ffmpeg.exe')
            # Shared FFmpeg distributions need their architecture-specific DLLs too.
            # Static distributions have none; never copy FFmpeg tools such as ffplay.
            ffmpeg_dlls = list(ffmpeg.parent.glob('*.dll'))
            for library in ffmpeg_dlls:
                require_architecture(library, architecture)
                shutil.copy2(library, destination / library.name)
            copy_licenses(destination, ffmpeg, ffmpeg_version)
            allowed = {filename, 'ffmpeg.exe', 'LICENSE', 'licenses', *(library.name for library in ffmpeg_dlls)}
            unexpected = [path.name for path in destination.iterdir() if path.name not in allowed]
            if unexpected:
                raise RuntimeError(f'Unexpected {architecture} publish files; review before packaging: {unexpected}')
            built_executables.append(executable.relative_to(output))
        startup = '64-bit Windows: run RemoteControlHost_win64.exe.\n'
        if 'x86' in encoders:
            startup += '32-bit Windows: open x86 and run RemoteControlHost_win32.exe.\n'
        (output / 'README.txt').write_text(
            f'Remote Control Host {version} (build {build_number})\n\n'
            'Extract the whole ZIP before starting the host.\n' + startup +
            'Keep each host with its matching ffmpeg.exe and any DLLs in the same folder.\n'
            'Python and a separate .NET installation are not required.\n'
            'Default relay: https://remote-control-ee7w.onrender.com\n'
            'Set a password of at least 8 characters. Ctrl+C stops sharing.\n'
            'Arguments: pass --help to either host executable.\n\n'
            'The Windows tray menu opens the console, opens the logs folder, or exits the host.\n'
            '--debug enables detailed diagnostics; the default output is minimal.\n'
            '--no-console starts in the background (supply RC_PASSWORD or --password-env NAME).\n'
            '--no-tray disables the tray icon. With both flags, stop the host using Task Manager.\n'
            'Logs: %LOCALAPPDATA%\\Temp\\RemoteControlHost\\logs\n\n'
            'The host is signed with the Remote Control Server self-signed certificate.\n'
            'Download RemoteControlCertificate.crt separately from the relay website.\n'
            'Trusting the certificate is optional and does not guarantee SmartScreen/antivirus approval.\n'
            'See LICENSE and licenses/ for third-party notices.\n', encoding='utf-8')
        staged_zip = temporary / 'RemoteControlHost.zip'
        with zipfile.ZipFile(staged_zip, 'w', zipfile.ZIP_DEFLATED, compresslevel=5) as archive:
            for path in sorted(output.rglob('*')):
                if path.is_file(): archive.write(path, Path('RemoteControlHost') / path.relative_to(output))
        staged_counter = temporary / 'build_number.txt'
        staged_counter.write_text(str(build_number), encoding='utf-8')
        install_release(release, [(output, 'RemoteControlHost'), (staged_zip, staged_zip.name),
                                 (certificate, certificate.name), (staged_counter, counter.name)], temporary)
        for executable in built_executables:
            print(f'Built: {release / "RemoteControlHost" / executable}')
        print(f'Archive: {release / "RemoteControlHost.zip"}')
        print(f'Certificate: {release / certificate.name}')
        print(f'Build counter: {build_number}')

if __name__ == '__main__':
    try:
        main()
    except Exception:
        traceback.print_exc()
        raise SystemExit(1)
    finally:
        print('Closing in 3 seconds...', flush=True)
        time.sleep(3)
