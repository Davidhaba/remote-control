"""Fetch the pinned browser transport, verifying its upstream SRI digest."""
import base64
import hashlib
import io
import tarfile
from pathlib import Path
from urllib.request import urlopen

root = Path(__file__).resolve().parents[1]
target = root / 'static' / 'vendor'
target.mkdir(parents=True, exist_ok=True)
data = urlopen('https://cdn.socket.io/4.8.3/socket.io.min.js', timeout=30).read()
expected = 'kzavj5fiMwLKzzD1f8S7TeoVIEi7uKHvbTA3ueZkrzYq75pNQUiUi6Dy98Q3fxb0'
assert base64.b64encode(hashlib.sha384(data).digest()).decode() == expected, 'Socket.IO integrity mismatch'
(target / 'socket.io.min.js').write_bytes(data)
archive = urlopen('https://registry.npmjs.org/socket.io-client/-/socket.io-client-4.8.3.tgz', timeout=30).read()
with tarfile.open(fileobj=io.BytesIO(archive), mode='r:gz') as package:
    license_text = package.extractfile('package/LICENSE').read()
(target / 'socket.io.LICENSE').write_bytes(license_text)
print('Socket.IO 4.8.3 vendored; SHA-384 verified.')
