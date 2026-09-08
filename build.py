"""Build a numbered, Authenticode-signed Windows x64 host and portable ZIP.

Usage: python build.py [--ffmpeg PATH] [--no-restore]
Requires .NET 10 SDK and a Windows FFmpeg build with ddagrab and H.264 encoders.
"""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile
import xml.etree.ElementTree as ET

from tools.windows_version import write_version_resource

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / 'native/RemoteControlHost/RemoteControlHost.csproj'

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
        source = ffmpeg.parent.parent / name
        if source.is_file():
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
    parser.add_argument('--ffmpeg', default=shutil.which('ffmpeg'))
    parser.add_argument('--no-restore', action='store_true')
    args = parser.parse_args()
    if os.name != 'nt':
        parser.error('Release signing requires Windows and the Windows certificate store.')
    if not shutil.which('dotnet'):
        parser.error('Install the .NET 10 SDK first.')
    if not args.ffmpeg or not Path(args.ffmpeg).is_file():
        parser.error('Install FFmpeg or pass --ffmpeg C:\\path\\ffmpeg.exe')
    ffmpeg = Path(args.ffmpeg).resolve()
    ffmpeg_version = subprocess.check_output([str(ffmpeg), '-version'], text=True, errors='replace')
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
        filename = f'RemoteControlHost_v{base_version}_b{build_number:03d}_win64.exe'
        resource = temporary / 'host-version.res'
        write_version_resource(resource, version, filename)
        certificate = temporary / 'RemoteControlCertificate.crt'
        sign_command = ['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                        '-File', str(ROOT / 'tools/sign_release.ps1'),
                        '-CertificatePath', str(release / certificate.name), '-ExportPath', str(certificate)]
        # Resolve the old certificate/key before the expensive publish operation.
        subprocess.run(sign_command, cwd=ROOT, check=True)
        output = temporary / 'RemoteControlHost'
        print(f'Building {filename} (file/product version {version})', flush=True)
        command = ['dotnet', 'publish', str(PROJECT), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
                   '-p:PublishSingleFile=true', '-p:PublishReadyToRun=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
                   '-p:DebugType=None', '-p:DebugSymbols=false', f'-p:Win32Resource={resource}',
                   f'-p:FileVersion={version}', f'-p:AssemblyVersion={version}',
                   f'-p:InformationalVersion={version}', '-p:IncludeSourceRevisionInInformationalVersion=false',
                   '-o', str(output)]
        if args.no_restore: command.append('--no-restore')
        subprocess.run(command, cwd=ROOT, env=env, check=True)
        executable = output / filename
        (output / 'RemoteControlHost.exe').rename(executable)
        subprocess.run(sign_command + ['-ExecutablePath', str(executable), '-ExpectedVersion', version,
                                      '-ExpectedFilename', filename], cwd=ROOT, check=True)
        shutil.copy2(ffmpeg, output / 'ffmpeg.exe')
        copy_licenses(output, ffmpeg, ffmpeg_version)
        (output / 'README.txt').write_text(
            f'Remote Control Host {version} (build {build_number})\n\n'
            f'Extract the whole ZIP, then run {filename}.\n'
            'Keep ffmpeg.exe beside the host: it captures and encodes the screen.\n'
            'Python and a separate .NET installation are not required.\n'
            'Default relay: https://remote-control-ee7w.onrender.com\n'
            'Set a password of at least 8 characters. Ctrl+C stops sharing.\n'
            f'Arguments: .\\{filename} --help\n\n'
            'The host is signed with the Remote Control Server self-signed certificate.\n'
            'Download RemoteControlCertificate.crt separately from the relay website.\n'
            'Trusting the certificate is optional and does not guarantee SmartScreen/antivirus approval.\n'
            'See LICENSE and licenses/ for third-party notices.\n', encoding='utf-8')
        # Publish should bundle runtime DLLs. Fail instead of silently removing any
        # unexpected native dependency from a future SDK/package version.
        allowed = {filename, 'ffmpeg.exe', 'README.txt', 'LICENSE', 'licenses'}
        unexpected = [path.name for path in output.iterdir() if path.name not in allowed]
        if unexpected:
            raise RuntimeError(f'Unexpected publish files; review before packaging: {unexpected}')
        staged_zip = temporary / 'RemoteControlHost.zip'
        with zipfile.ZipFile(staged_zip, 'w', zipfile.ZIP_DEFLATED, compresslevel=5) as archive:
            for path in sorted(output.rglob('*')):
                if path.is_file(): archive.write(path, Path('RemoteControlHost') / path.relative_to(output))
        staged_counter = temporary / 'build_number.txt'
        staged_counter.write_text(str(build_number), encoding='utf-8')
        install_release(release, [(output, 'RemoteControlHost'), (staged_zip, staged_zip.name),
                                 (certificate, certificate.name), (staged_counter, counter.name)], temporary)
        print(f'Built: {release / "RemoteControlHost" / filename}')
        print(f'Archive: {release / "RemoteControlHost.zip"}')
        print(f'Certificate: {release / certificate.name}')
        print(f'Build counter: {build_number}')

if __name__ == '__main__':
    main()
