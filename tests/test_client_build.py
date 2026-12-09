"""Tests for preparing the independently hosted static client."""

from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from tools.build_client import build_client, validate_relay_origin


class ClientBuildTests(unittest.TestCase):
    def test_build_replaces_templates_and_binds_relay_origin(self):
        with tempfile.TemporaryDirectory(prefix='remote-control-client-') as temporary:
            output = build_client('https://relay.example.test', Path(temporary) / 'site')
            page = (output / 'index.html').read_text(encoding='utf-8')
            config = (output / 'static' / 'client-config.js').read_text(encoding='utf-8')
            self.assertIn('href="/static/style.css"', page)
            self.assertIn('https://relay.example.test/download/RemoteControlHost.zip', page)
            self.assertIn('window.RC_RELAY_ORIGIN = "https://relay.example.test";', config)
            self.assertNotIn('{{', page)
            self.assertTrue((output / 'static' / 'vendor' / 'socket.io.min.js').is_file())
            self.assertTrue((output / 'static' / 'vendor' / 'opaque-1.1.0.js').is_file())
            self.assertTrue((output / 'static' / 'vendor' / 'opaque.LICENSE').is_file())

    def test_rejects_non_origin_and_insecure_remote_relay_urls(self):
        for value in ('https://relay.example.test/path', 'https://user:pass@relay.example.test',
                      'http://relay.example.test', 'https://relay.example.test/?x=1'):
            with self.subTest(value=value), self.assertRaises(ValueError):
                validate_relay_origin(value)

    def test_allows_loopback_http_for_local_development(self):
        self.assertEqual(validate_relay_origin('http://127.0.0.1:5000/'), 'http://127.0.0.1:5000')


if __name__ == '__main__':
    unittest.main()
