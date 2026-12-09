"""Verify the bundled browser OPAQUE client against the native host helper.

Build the helper first with Cargo for x86_64-pc-windows-msvc.
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import html
import json
import os
import subprocess
import sys
import tempfile
import threading

ROOT = Path(__file__).resolve().parents[1]
HELPER = ROOT / 'native' / 'OpaqueServer' / 'target' / 'x86_64-pc-windows-msvc' / 'debug' / 'remote-control-opaque-server.exe'
PAGE = b'''<!doctype html>
<meta charset="utf-8">
<pre id="test-results">running</pre>
<script type="module" src="/opaque-interop.js"></script>'''


class Handler(BaseHTTPRequestHandler):
    helper = None

    def log_message(self, *_):
        pass

    def do_GET(self):
        if self.path == '/':
            body, content_type = PAGE, 'text/html; charset=utf-8'
        elif self.path == '/opaque-interop.js':
            body, content_type = (ROOT / 'tests' / 'opaque-interop.js').read_bytes(), 'text/javascript'
        elif self.path == '/static/vendor/opaque-1.1.0.js':
            body, content_type = (ROOT / 'static' / 'vendor' / 'opaque-1.1.0.js').read_bytes(), 'text/javascript'
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Type', content_type)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        if self.path != '/opaque':
            self.send_error(404)
            return
        length = int(self.headers.get('Content-Length', '0'))
        if length <= 0 or length > 128 * 1024:
            self.send_error(413)
            return
        try:
            request = json.loads(self.rfile.read(length))
            self.helper.stdin.write(json.dumps(request) + '\n')
            self.helper.stdin.flush()
            response = json.loads(self.helper.stdout.readline())
            status = 400 if 'error' in response else 200
        except (BrokenPipeError, OSError, ValueError, json.JSONDecodeError):
            response, status = {'error': 'OPAQUE helper communication failed'}, 502
        body = json.dumps(response).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def main():
    candidates = [*sys.argv[1:], str(HELPER)]
    helper_path = next((Path(path) for path in candidates if Path(path).is_file()), None)
    if not helper_path:
        raise SystemExit(f'Build the OPAQUE helper first: {HELPER}')
    browsers = [r'C:\Program Files\Google\Chrome\Application\chrome.exe',
                r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe']
    browser = next((path for path in browsers if Path(path).is_file()), None)
    if not browser:
        raise SystemExit('Install Chrome or Edge to run the browser interoperability test.')

    helper = subprocess.Popen([str(helper_path)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL, text=True, encoding='utf-8', bufsize=1)
    Handler.helper = helper
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        with tempfile.TemporaryDirectory(prefix='opaque-interop-') as profile:
            process = subprocess.run(
                [browser, '--headless=new', '--disable-gpu', '--no-first-run',
                 '--disable-background-networking', f'--user-data-dir={profile}',
                 '--dump-dom', '--virtual-time-budget=120000',
                 f'http://127.0.0.1:{server.server_port}/'],
                capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=150,
                creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        start = process.stdout.find('<pre id="test-results">')
        end = process.stdout.find('</pre>', start)
        if start < 0 or end < 0:
            print(process.stderr[-4000:])
            raise SystemExit('Browser did not complete the OPAQUE interoperability test.')
        result = json.loads(html.unescape(process.stdout[start + len('<pre id="test-results">'):end]))
        for item in result:
            print(f"{'PASS' if item['passed'] else 'FAIL'} {item['name']}"
                  + (f": {item['error']}" if not item['passed'] else ''))
        return 0 if all(item['passed'] for item in result) else 1
    finally:
        server.shutdown()
        helper.stdin.close()
        helper.wait(timeout=5)


if __name__ == '__main__':
    raise SystemExit(main())
