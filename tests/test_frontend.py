"""Run the real page and focused browser regressions using installed Chromium.

Usage: python tests/test_frontend.py [path-to-chrome-or-edge.exe]
No test dependencies or browser download are needed.
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import html
import json
import os
import re
import subprocess
import sys
import tempfile
import threading

ROOT = Path(__file__).resolve().parents[1]
PAGE = (ROOT / 'templates/index.html').read_text(encoding='utf-8')
PAGE = re.sub(r"\{\{ url_for\('static', filename='([^']+)'\) \}\}", r'/static/\1', PAGE)
PAGE = re.sub(r'<link[^>]+https://[^>]+>', '', PAGE)
PAGE = re.sub(r'<script src="(?:https://[^"]+|/static/vendor/socket.io.min.js)"></script>', '''<script>
window.__emitted = []; window.__handlers = {};
window.io = (...args) => { window.__socketArgs = args; return { id: 'test-browser', on: (name, handler) => { window.__handlers[name] = handler; }, emit: (name, data) => window.__emitted.push([name, data]) }; };
</script>''', PAGE)
PAGE = PAGE.replace('</body>', '<script src="/frontend-tests.js"></script></body>')


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        if self.path == '/':
            body, content_type = PAGE.encode(), 'text/html; charset=utf-8'
        elif self.path.startswith('/static/'):
            path = ROOT / 'static' / self.path.removeprefix('/static/')
            body = path.read_bytes()
            content_type = 'text/css' if path.suffix == '.css' else 'text/javascript'
        elif self.path == '/frontend-tests.js':
            body, content_type = (ROOT / 'tests/frontend-tests.js').read_bytes(), 'text/javascript'
        else:
            body, content_type = b'{"hosts":[]}', 'application/json'
        self.send_response(200)
        self.send_header('Content-Type', content_type)
        self.end_headers()
        self.wfile.write(body)


def main():
    candidates = [*sys.argv[1:], r'C:\Program Files\Google\Chrome\Application\chrome.exe',
                  r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe']
    browser = next((path for path in candidates if Path(path).is_file()), None)
    if not browser:
        raise SystemExit('Pass the path to an installed Chromium browser.')
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        with tempfile.TemporaryDirectory(prefix='remote-control-browser-') as profile:
            process = subprocess.run([browser, '--headless=new', '--disable-gpu', '--no-first-run',
                                      '--disable-background-networking', f'--user-data-dir={profile}',
                                      '--dump-dom', '--virtual-time-budget=3000',
                                      f'http://127.0.0.1:{server.server_port}/'],
                                     capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=30,
                                     creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
            match = re.search(r'<pre id="test-results">(.*?)</pre>', process.stdout, re.DOTALL)
            if not match:
                print(process.stderr[-4000:])
                raise SystemExit('Browser did not produce test results (page script may not parse).')
            results = json.loads(html.unescape(match.group(1)))
            for result in results:
                print(f"{'PASS' if result['passed'] else 'FAIL'} {result['name']}" + (f": {result['error']}" if not result['passed'] else ''))
            return 0 if all(result['passed'] for result in results) else 1
    finally:
        server.shutdown()


if __name__ == '__main__':
    raise SystemExit(main())
