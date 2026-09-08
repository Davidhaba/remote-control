"""Create native VERSIONINFO/manifest resources before .NET bundles the apphost.

Using a compiler resource avoids rewriting the finished single-file executable,
which would risk corrupting its embedded bundle offsets or Authenticode signature.
Only the Python standard library is needed (no Windows SDK resource compiler).
"""
import struct


def _aligned(data):
    return data + b'\0' * (-len(data) % 4)


def _wide(text):
    return (text + '\0').encode('utf-16le')


def _block(key, value=b'', children=(), text=False):
    value_length = len(value) // 2 if text else len(value)
    data = _aligned(struct.pack('<HHH', 0, value_length, int(text)) + _wide(key))
    data += value
    for child in children:
        data = _aligned(data) + child
    return struct.pack('<H', len(data)) + data[2:]


def _resource(kind, name, data, language=0x0409):
    header = struct.pack('<IIHHHHIHHII', len(data), 32,
                         0xffff, kind, 0xffff, name, 0, 0x0030, language, 0, 0)
    return header + _aligned(data)


def write_version_resource(path, version, filename):
    parts = tuple(int(part) for part in version.split('.'))
    if len(parts) != 4 or any(part < 0 or part > 65535 for part in parts):
        raise ValueError('Windows file versions require four components in 0..65535')
    major, minor, patch, build = parts
    high, low = (major << 16) | minor, (patch << 16) | build
    fixed = struct.pack('<13I', 0xFEEF04BD, 0x00010000, high, low, high, low,
                        0x3f, 0, 0x00040004, 1, 0, 0, 0)
    strings = {
        'CompanyName': 'Remote Control',
        'FileDescription': f'Remote Control Host (build {build})',
        'FileVersion': version,
        'InternalName': filename,
        'OriginalFilename': filename,
        'ProductName': 'Remote Control Host',
        'ProductVersion': version,
    }
    table = _block('040904B0', children=[
        _block(key, _wide(value), text=True) for key, value in strings.items()
    ], text=True)
    info = _block('VS_VERSION_INFO', fixed, [
        _block('StringFileInfo', children=[table], text=True),
        _block('VarFileInfo', children=[
            _block('Translation', struct.pack('<HH', 0x0409, 1200))
        ], text=True),
    ])
    # /win32res replaces the compiler-generated resources, including its manifest.
    manifest = b'''<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="RemoteControlHost.app"/>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges>
    <requestedExecutionLevel level="asInvoker" uiAccess="false"/>
  </requestedPrivileges></security></trustInfo>
  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1"><application>
    <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/>
  </application></compatibility>
</assembly>'''
    # Every .res starts with a null header; RT_VERSION=16, RT_MANIFEST=24.
    null_header = struct.pack('<IIHHHHIHHII', 0, 32, 0xffff, 0, 0xffff, 0, 0, 0, 0, 0, 0)
    path.write_bytes(null_header + _resource(16, 1, info) + _resource(24, 1, manifest))
