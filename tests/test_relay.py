"""Behavioral relay tests: real Flask/Socket.IO clients, no public services."""

from concurrent.futures import ThreadPoolExecutor
import base64
import hashlib
import hmac
import os
import time
import unittest
from unittest.mock import patch

with patch.dict(os.environ, {'RTC_ASYNC_MODE': 'threading'}):
    import web_server as relay


class RelayTests(unittest.TestCase):
    def setUp(self):
        relay.app.config.update(TESTING=True, HOST_REGISTRATION_TOKEN='', TURN_URLS=[],
                                TURN_SHARED_SECRET='', TURN_USERNAME='', TURN_PASSWORD='')
        with relay.state_lock:
            for mapping in (relay.registered_hosts, relay.host_socket_ids,
                            relay.browser_sessions, relay.socket_owners,
                            relay.connection_attempts):
                mapping.clear()
            relay.active_socket_ids.clear()
        self.pool = ThreadPoolExecutor(max_workers=2)
        self.clients = []
        self.http, self.browser, self.sid = self.new_browser()
        self.host = relay.socketio.test_client(relay.app)
        self.clients.append(self.host)
        ack = self.host.emit('register_host', {'host_id': 'desktop', 'name': 'Desktop'}, callback=True)
        self.assertEqual(ack['status'], 'registered')

    def tearDown(self):
        for client in self.clients:
            if client.is_connected():
                client.disconnect()
        self.pool.shutdown(wait=True)

    def new_browser(self):
        http = relay.app.test_client()
        http.get('/')
        browser = relay.socketio.test_client(relay.app, flask_test_client=http)
        self.clients.append(browser)
        sid = relay.socketio.server.manager.sid_from_eio_sid(browser.eio_sid, '/')
        return http, browser, sid

    def received(self, client, event):
        return [packet['args'][0] for packet in client.get_received() if packet['name'] == event]

    def begin_connect(self, http=None, sid=None):
        http = http or self.http
        sid = sid or self.sid
        pending = self.pool.submit(http.post, '/api/connect', json={
            'host_id': 'desktop', 'socket_id': sid, 'password': 'correct horse battery staple',
        })
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            packets = self.received(self.host, 'request_session')
            if packets:
                return pending, packets[-1]
            time.sleep(0.005)
        self.fail('Host never received request_session')

    def authorize(self):
        pending, message = self.begin_connect()
        self.assertEqual(self.host.emit('session_ready', message, callback=True)['status'], 'ok')
        response = pending.result(timeout=2)
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json['session_id'], message['session_id'])
        self.assertIn('rtc_config', message)
        self.assertNotIn('password', relay.browser_sessions[self.sid])
        self.browser.get_received()
        return {key: message[key] for key in ('host_id', 'browser_sid', 'session_id')}

    def test_http_cannot_spoof_another_browsers_socket(self):
        other_http, _, _ = self.new_browser()
        for url in ('/api/connect', '/api/disconnect'):
            result = other_http.post(url, json={
                'socket_id': self.sid, 'host_id': 'desktop', 'password': 'password',
            })
            self.assertEqual(result.status_code, 403)
        self.assertFalse(relay.browser_sessions)
        self.assertFalse(self.received(self.host, 'request_session'))

    def test_uncookied_socket_cannot_connect(self):
        http = relay.app.test_client()
        browser = relay.socketio.test_client(relay.app, flask_test_client=http)
        self.clients.append(browser)
        sid = relay.socketio.server.manager.sid_from_eio_sid(browser.eio_sid, '/')
        response = http.post('/api/connect', json={'socket_id': sid, 'host_id': 'desktop', 'password': 'password'})
        self.assertEqual(response.status_code, 403)

    def test_same_origin_and_json_are_required(self):
        response = self.http.post('/api/disconnect', json={'socket_id': self.sid}, headers={'Origin': 'https://evil.invalid'})
        self.assertEqual(response.status_code, 403)
        response = self.http.post('/api/disconnect', data={'socket_id': self.sid})
        self.assertEqual(response.status_code, 415)
        response = self.http.post('/api/disconnect', json=['not an object'])
        self.assertEqual(response.status_code, 400)

    def test_unregistered_or_wrong_host_cannot_authorize(self):
        pending, message = self.begin_connect()
        _, attacker, _ = self.new_browser()
        self.assertIn('error', attacker.emit('session_ready', message, callback=True))
        attacker.emit('register_host', {'host_id': 'different-host'})
        self.assertIn('error', attacker.emit('session_ready', message, callback=True))
        self.assertIn('error', attacker.emit('session_denied', message, callback=True))
        self.assertFalse(relay.browser_sessions[self.sid]['authorized'])
        self.host.emit('session_denied', message)
        self.assertEqual(pending.result(timeout=2).status_code, 401)
        self.assertNotIn(self.sid, relay.browser_sessions)

    def test_sdp_before_authentication_is_blocked(self):
        pending, message = self.begin_connect()
        ack = self.browser.emit('webrtc_offer', dict(message, offer={'type': 'offer', 'sdp': 'v=0\r\n'}), callback=True)
        self.assertIn('error', ack)
        self.assertFalse(self.received(self.host, 'webrtc_offer'))
        self.host.emit('session_denied', message)
        self.assertEqual(pending.result(timeout=2).status_code, 401)

    def test_valid_sdp_and_ice_route_only_between_authorized_peers(self):
        envelope = self.authorize()
        _, attacker, _ = self.new_browser()
        offer = dict(envelope, offer={'type': 'offer', 'sdp': 'v=0\r\n'})
        answer = dict(envelope, answer={'type': 'answer', 'sdp': 'v=0\r\n'})
        candidate = dict(envelope, candidate={'candidate': 'candidate:1 1 udp 1 127.0.0.1 1234 typ host'}, target='browser')
        for event, payload in (('webrtc_offer', offer), ('webrtc_answer', answer), ('webrtc_candidate', candidate), ('session_ended', envelope)):
            self.assertIn('error', attacker.emit(event, payload, callback=True))
        self.assertFalse(self.host.get_received())
        self.assertFalse(self.browser.get_received())
        self.assertEqual(self.browser.emit('webrtc_offer', offer, callback=True)['status'], 'ok')
        self.assertEqual(self.received(self.host, 'webrtc_offer'), [offer])
        self.assertEqual(self.host.emit('webrtc_answer', answer, callback=True)['status'], 'ok')
        self.assertEqual(self.received(self.browser, 'webrtc_answer'), [answer])
        self.browser.emit('webrtc_candidate', candidate)
        routed = self.received(self.host, 'webrtc_candidate')
        self.assertEqual(routed[0]['target'], 'host')
        self.host.emit('webrtc_candidate', dict(candidate, target='host'))
        self.assertEqual(self.received(self.browser, 'webrtc_candidate')[0]['target'], 'browser')
        self.assertFalse(attacker.get_received())

    def test_nonce_blocks_stale_signaling_and_disconnect(self):
        old = self.authorize()
        self.http.post('/api/disconnect', json={'socket_id': self.sid, 'session_id': old['session_id']})
        new = self.authorize()
        self.assertNotEqual(old['session_id'], new['session_id'])
        self.assertIn('error', self.host.emit('session_ended', old, callback=True))
        stale = self.http.post('/api/disconnect', json={'socket_id': self.sid, 'session_id': old['session_id']})
        self.assertEqual(stale.status_code, 409)
        self.assertEqual(relay.browser_sessions[self.sid]['session_id'], new['session_id'])

    def test_duplicate_connect_cannot_overwrite_pending_authentication(self):
        pending, message = self.begin_connect()
        duplicate = self.http.post('/api/connect', json={'socket_id': self.sid, 'host_id': 'desktop', 'password': 'different'})
        self.assertEqual(duplicate.status_code, 409)
        self.assertEqual(relay.browser_sessions[self.sid]['session_id'], message['session_id'])
        self.host.emit('session_denied', message)
        self.assertEqual(pending.result(timeout=2).status_code, 401)

    def test_timeout_cleans_both_peers(self):
        with patch.object(relay, 'HOST_RESPONSE_TIMEOUT', 0.02):
            pending, message = self.begin_connect()
            self.assertEqual(pending.result(timeout=2).status_code, 504)
        self.assertNotIn(self.sid, relay.browser_sessions)
        self.assertEqual(self.received(self.host, 'session_ended')[0]['reason'], 'host_timeout')
        self.assertEqual(self.received(self.browser, 'session_ended')[0]['session_id'], message['session_id'])

    def test_host_disconnect_wakes_pending_http_and_removes_discovery(self):
        pending, _ = self.begin_connect()
        self.host.disconnect()
        self.assertEqual(pending.result(timeout=2).status_code, 503)
        self.assertFalse(relay.browser_sessions)
        self.assertEqual(self.http.get('/api/discover-hosts').json, {'hosts': []})
        self.assertEqual(self.received(self.browser, 'session_ended')[0]['reason'], 'host_disconnected')

    def test_browser_disconnect_releases_session_but_not_host(self):
        self.authorize()
        self.browser.disconnect()
        self.assertFalse(relay.browser_sessions)
        self.assertEqual(self.received(self.host, 'session_ended')[0]['reason'], 'browser_disconnected')
        self.assertEqual(len(self.http.get('/api/discover-hosts').json['hosts']), 1)

    def test_host_identity_cannot_be_replaced_while_online(self):
        second = relay.socketio.test_client(relay.app)
        self.clients.append(second)
        self.assertIn('error', second.emit('register_host', {'host_id': 'desktop'}, callback=True))
        self.assertIn('error', self.host.emit('register_host', {'host_id': 'new-id'}, callback=True))
        self.assertEqual(len(relay.registered_hosts), 1)

    def test_optional_registration_token(self):
        relay.app.config['HOST_REGISTRATION_TOKEN'] = 'test-secret'
        second = relay.socketio.test_client(relay.app)
        self.clients.append(second)
        self.assertIn('error', second.emit('register_host', {'host_id': 'new'}, callback=True))
        ack = second.emit('register_host', {'host_id': 'new', 'registration_token': 'test-secret'}, callback=True)
        self.assertEqual(ack['status'], 'registered')

    def test_connection_attempts_are_rate_limited(self):
        with patch.object(relay, 'CONNECT_ATTEMPTS_PER_MINUTE', 1):
            first = self.http.post('/api/connect', json={'host_id': 'missing', 'socket_id': self.sid, 'password': 'wrong'})
            second = self.http.post('/api/connect', json={'host_id': 'missing', 'socket_id': self.sid, 'password': 'wrong'})
        self.assertEqual(first.status_code, 404)
        self.assertEqual(second.status_code, 429)
        self.assertEqual(second.headers['Retry-After'], '60')

    def test_ice_config_and_expiring_turn_credentials(self):
        relay.app.config.update(TURN_URLS=['turn:turn.example.test:3478'], TURN_SHARED_SECRET='turn-secret')
        response = self.http.get('/api/rtc-config')
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers['Cache-Control'], 'no-store')
        turn = response.json['iceServers'][-1]
        expected = base64.b64encode(hmac.new(b'turn-secret', turn['username'].encode(), hashlib.sha1).digest()).decode()
        self.assertEqual(turn['credential'], expected)
        self.assertGreater(int(turn['username'].split(':')[0]), time.time())

    def test_invalid_ice_configuration_fails_clearly(self):
        for value in ('invalid', '{}', '[{"urls":"https://example.test"}]'):
            with self.subTest(value=value), patch.dict(os.environ, {'RTC_ICE_SERVERS': value}):
                with self.assertRaises(ValueError):
                    relay._read_ice_servers()

    def test_downloads_redirect_to_configured_github_assets(self):
        destinations = {
            'HOST_DOWNLOAD_URL': 'https://github.com/owner/project/releases/download/latest/RemoteControlHost.zip',
            'CERTIFICATE_DOWNLOAD_URL': 'https://github.com/owner/project/releases/download/certificate/RemoteControlCertificate.crt',
        }
        with patch.dict(relay.app.config, destinations):
            for route, key in [('/download/RemoteControlHost.zip', 'HOST_DOWNLOAD_URL'),
                               ('/download/RemoteControlCertificate.crt', 'CERTIFICATE_DOWNLOAD_URL')]:
                response = self.http.get(route)
                self.assertEqual(response.status_code, 302)
                self.assertEqual(response.location, destinations[key])
                self.assertEqual(response.headers['Cache-Control'], 'no-store')
        self.assertEqual(self.http.get('/download/RemoteControlHost.exe').location, '/download/RemoteControlHost.zip')


if __name__ == '__main__':
    unittest.main()
