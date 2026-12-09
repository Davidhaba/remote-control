"""Prepare the browser client as a static site hosted independently of the relay."""

import argparse
import json
from pathlib import Path
import re
import shutil
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[1]
STATIC_URL = re.compile(r"\{\{\s*url_for\('static', filename='([^']+)'\)\s*\}\}")
DOWNLOAD_URLS = {
    "{{ url_for('download_host') }}": "/download/RemoteControlHost.zip",
    "{{ url_for('download_certificate_file') }}": "/download/RemoteControlCertificate.crt",
}


def validate_relay_origin(value):
    parsed = urlsplit(value)
    if (parsed.scheme not in ('http', 'https') or not parsed.hostname or parsed.username or parsed.password
            or parsed.path not in ('', '/') or parsed.query or parsed.fragment
            or any(character.isspace() for character in value)
            or (parsed.scheme != 'https' and parsed.hostname not in ('localhost', '127.0.0.1', '::1'))):
        raise ValueError('Relay must be an HTTPS origin (HTTP is allowed only on loopback).')
    try:
        parsed.port
    except ValueError as exc:
        raise ValueError('Relay origin contains an invalid port.') from exc
    return value.rstrip('/')


def build_client(relay_origin, output):
    relay_origin = validate_relay_origin(relay_origin)
    output = Path(output).resolve()
    source_directories = (ROOT / 'templates', ROOT / 'static')
    if output == ROOT or any(source == output or source in output.parents for source in source_directories):
        raise ValueError('Output must be a separate directory, not a source directory.')

    page = (ROOT / 'templates' / 'index.html').read_text(encoding='utf-8')
    page = STATIC_URL.sub(lambda match: '/static/' + match.group(1), page)
    for template_url, route in DOWNLOAD_URLS.items():
        page = page.replace(template_url, relay_origin + route)
    if '{{' in page or '}}' in page:
        raise ValueError('Unresolved server template syntax remains in the static page.')

    output.mkdir(parents=True, exist_ok=True)
    shutil.copytree(ROOT / 'static', output / 'static', dirs_exist_ok=True)
    (output / 'static' / 'client-config.js').write_text(
        'window.RC_RELAY_ORIGIN = ' + json.dumps(relay_origin) + ';\n',
        encoding='utf-8',
    )
    (output / 'index.html').write_text(page, encoding='utf-8')
    return output


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--relay', required=True, help='HTTPS origin of the signaling relay')
    parser.add_argument('--output', type=Path, default=ROOT / '.build' / 'client',
                        help='Output directory (default: .build/client)')
    args = parser.parse_args()
    try:
        output = build_client(args.relay, args.output)
    except (OSError, ValueError) as exc:
        parser.error(str(exc))
    print(f'Static client written to {output}')


if __name__ == '__main__':
    main()
