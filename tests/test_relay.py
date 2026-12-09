"""Behavioral relay tests: real Flask/Socket.IO clients, no public services."""

from concurrent.futures import ThreadPoolExecutor
import base64
import hashlib
import hmac
import os
import secrets
import tempfile
import time
import unittest
from unittest.mock import patch

with patch.dict(os.environ, {'RTC_ASYNC_MODE': 'threading'}):
    import web_server as relay


class RelayTests(unittest.TestCase):
    def setUp(self):
        relay.app.config.update(TESTING=True, HOST_REGISTRATION_TOKEN='', TURN_URLS=[],
                                TURN_SHARED_SECRET='', TURN_USERNAME='', TURN_PASSWORD='', CLIENT_ORIGIN=None)
        account_db = tempfile.NamedTemporaryFile(prefix='remote-control-test-', suffix='.sqlite3', delete=False)
        account_db.close()
        relay.ACCOUNT_DB = account_db.name
        relay._init_account_db()
        with relay.state_lock:
            for mapping in (relay.registered_hosts, relay.host_socket_ids,
                            relay.browser_sessions, relay.socket_owners,
                            relay.connection_attempts, relay.relay_code_hosts,
                            relay.relay_lookup_attempts, relay.account_attempts):
                mapping.clear()
            relay.active_socket_ids.clear()
        self.pool = ThreadPoolExecutor(max_workers=2)
        self.clients = []
        self.http, self.browser, self.sid = self.new_browser()
        self.host = relay.socketio.test_client(relay.app)
        self.clients.append(self.host)
        ack = self.host.emit('register_host', {
            'host_id': 'desktop', 'host_name': 'Desktop', 'server_public_key': 'A' * 43,
        }, callback=True)
        self.assertEqual(ack['status'], 'registered')
        self.relay_code = ack['relay_code']

    def test_temporary_pc_id_resolves_and_expires_on_host_disconnect(self):
        self.assertRegex(self.relay_code, r'^[0-9]{12}$')
        found = self.http.get(f'/api/relay/lookup/{self.relay_code}')
        self.assertEqual(found.status_code, 200)
        self.assertEqual(found.get_json(), {
            'relay_code': self.relay_code,
            'host_id': 'desktop',
            'host_name': 'Desktop',
            'server_public_key': 'A' * 43,
        })
        self.host.disconnect()
        expired = self.http.get(f'/api/relay/lookup/{self.relay_code}')
        self.assertEqual(expired.status_code, 404)

    def test_temporary_pc_id_lookup_is_rate_limited(self):
        with patch.object(relay, 'RELAY_LOOKUPS_PER_MINUTE', 1):
            first = self.http.get(f'/api/relay/lookup/{self.relay_code}')
            second = self.http.get(f'/api/relay/lookup/{self.relay_code}')
        self.assertEqual(first.status_code, 200)
        self.assertEqual(second.status_code, 429)
        self.assertEqual(second.headers['Retry-After'], '60')

    def test_legacy_host_registration_keeps_existing_invitation_support(self):
        legacy = relay.socketio.test_client(relay.app)
        self.clients.append(legacy)
        ack = legacy.emit('register_host', {'host_id': 'legacy-host'}, callback=True)
        self.assertEqual(ack['status'], 'registered')
        self.assertNotIn('relay_code', ack)

    def test_client_origin_must_be_an_exact_https_origin(self):
        with patch.dict(os.environ, {'RTC_CLIENT_ORIGIN': 'https://client.example.test'}):
            self.assertEqual(relay._client_origin(), 'https://client.example.test')
        for value in ('http://client.example.test', 'https://client.example.test/path',
                      'https://user:pass@client.example.test', 'https://client.example.test:bad'):
            with self.subTest(value=value), patch.dict(os.environ, {'RTC_CLIENT_ORIGIN': value}):
                with self.assertRaises(ValueError):
                    relay._client_origin()

    def test_account_register_login_save_and_delete_invitation(self):
        email = f"test-{secrets.token_hex(6)}@example.test"
        verifier = 'a' * 64
        register = self.http.post('/api/account/register', json={
            'email': email, 'password_verifier': verifier, 'kdf_salt': 'MDAwMDAwMDAwMDAwMDAwMA',
        })
        self.assertEqual(register.status_code, 200)
        token = register.get_json()['account_token']
        headers = {'Authorization': 'Bearer ' + token}
        saved = self.http.put('/api/account/invitations', headers=headers, json={
            'invitation_id': 'invite-test',
            'host_id': 'desktop',
            'host_name': 'Office PC',
            'expires_at': '2027-01-01T00:00:00Z',
            'ciphertext': 'YWJj',
            'nonce': 'MTIz',
        })
        self.assertEqual(saved.status_code, 200)
        listed = self.http.get('/api/account/invitations', headers=headers)
        self.assertEqual(listed.status_code, 200)
        self.assertEqual(listed.get_json()['invitations'][0]['invitation_id'], 'invite-test')
        deleted = self.http.delete('/api/account/invitations/invite-test', headers=headers)
        self.assertEqual(deleted.status_code, 200)

    def test_account_login_and_saved_pc_isolation(self):
        first_email = f"first-{secrets.token_hex(4)}@example.test"
        second_email = f"second-{secrets.token_hex(4)}@example.test"
        verifier = 'b' * 64
        first = self.http.post('/api/account/register', json={
            'email': first_email, 'password_verifier': verifier, 'kdf_salt': 'Zmlyc3QtMTIzNDU2Nzg',
        })
        second = self.http.post('/api/account/register', json={
            'email': second_email, 'password_verifier': 'c' * 64,
            'kdf_salt': 'c2Vjb25kLTEyMzQ1Njc4',
        })
        self.assertEqual(first.status_code, 200)
        self.assertEqual(second.status_code, 200)
        wrong = self.http.post('/api/account/login', json={
            'email': first_email, 'password_verifier': 'd' * 64,
        })
        self.assertEqual(wrong.status_code, 401)
        first_login = self.http.post('/api/account/login', json={
            'email': first_email, 'password_verifier': verifier,
        })
        self.assertEqual(first_login.status_code, 200)
        first_token = first_login.get_json()['account_token']
        saved = self.http.put('/api/account/invitations',
                              headers={'Authorization': 'Bearer ' + first_token}, json={
            'invitation_id': 'private-invite',
            'host_id': 'desktop',
            'host_name': 'Private PC',
            'ciphertext': 'YWJjZA',
            'nonce': 'MTIzNA',
        })
        self.assertEqual(saved.status_code, 200)
        second_token = second.get_json()['account_token']
        isolated = self.http.get('/api/account/invitations',
                                 headers={'Authorization': 'Bearer ' + second_token})
        self.assertEqual(isolated.status_code, 200)
        self.assertEqual(isolated.get_json()['invitations'], [])

    def test_account_delete_and_revoke_other_sessions(self):
        email = f"delete-{secrets.token_hex(4)}@example.test"
        verifier = 'e' * 64
        register = self.http.post('/api/account/register', json={
            'email': email, 'password_verifier': verifier,
            'kdf_salt': 'ZGVsZXRlLTEyMzQ1Njc4',
        })
        self.assertEqual(register.status_code, 200)
        first_token = register.get_json()['account_token']
        login = self.http.post('/api/account/login', json={
            'email': email, 'password_verifier': verifier,
        })
        self.assertEqual(login.status_code, 200)
        second_token = login.get_json()['account_token']
        revoke = self.http.post('/api/account/sessions/revoke',
                                headers={'Authorization': 'Bearer ' + second_token},
                                json={})
        self.assertEqual(revoke.status_code, 200)
        first = self.http.get('/api/account/me',
                              headers={'Authorization': 'Bearer ' + first_token})
        self.assertEqual(first.status_code, 401)
        deleted = self.http.delete('/api/account',
                                   headers={'Authorization': 'Bearer ' + second_token},
                                   json={'password_verifier': verifier})
        self.assertEqual(deleted.status_code, 200)
        missing = self.http.get('/api/account/me',
                                headers={'Authorization': 'Bearer ' + second_token})
        self.assertEqual(missing.status_code, 401)

    def tearDown(self):
        for client in self.clients:
            if client.is_connected():
                client.disconnect()
        self.pool.shutdown(wait=True)
        try:
            os.unlink(relay.ACCOUNT_DB)
        except (FileNotFoundError, PermissionError):
            pass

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
        pending = self.pool.submit(http.post, '/api/opaque/start', json={
            'host_id': 'desktop', 'socket_id': sid, 'invitation_id': 'invite-123',
            'start_login_request': 'client-opaque-request',
        })
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            packets = self.received(self.host, 'opaque_login_start')
            if packets:
                return pending, packets[-1]
            time.sleep(0.005)
        self.fail('Host never received the OPAQUE challenge')

    def finish_connect(self, start_response, http=None, sid=None):
        http = http or self.http
        sid = sid or self.sid
        pending = self.pool.submit(http.post, '/api/opaque/finish', json={
            'socket_id': sid, 'session_id': start_response['session_id'],
            'finish_login_request': 'client-opaque-proof',
        })
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            packets = self.received(self.host, 'opaque_login_finish')
            if packets:
                return pending, packets[-1]
            time.sleep(0.005)
        self.fail('Host never received the OPAQUE login proof')

    def authorize(self):
        pending, challenge = self.begin_connect()
        self.assertEqual(self.host.emit('opaque_login_response', {
            **{key: challenge[key] for key in ('browser_sid', 'host_id', 'session_id')},
            'login_response': 'opaque-server-response',
        }, callback=True)['status'], 'ok')
        response = pending.result(timeout=2)
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json['session_id'], challenge['session_id'])
        self.assertIn('rtc_config', challenge)
        self.assertNotIn('password', relay.browser_sessions[self.sid])
        finish, finish_request = self.finish_connect(response.json)
        self.assertEqual(finish_request['finish_login_request'], 'client-opaque-proof')
        self.assertEqual(self.host.emit('session_ready', {
            key: finish_request[key] for key in ('browser_sid', 'host_id', 'session_id')
        }, callback=True)['status'], 'ok')
        self.assertEqual(finish.result(timeout=2).status_code, 200)
        self.browser.get_received()
        return {key: challenge[key] for key in ('host_id', 'browser_sid', 'session_id')}

    def test_opaque_challenge_and_finish_are_relayed_without_invitation_secret(self):
        challenge = self.pool.submit(self.http.post, '/api/opaque/start', json={
            'host_id': 'desktop', 'socket_id': self.sid, 'invitation_id': 'invite-123',
            'start_login_request': 'client-opaque-request',
        })
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            requests = self.received(self.host, 'opaque_login_start')
            if requests:
                break
            time.sleep(0.005)
        else:
            self.fail('Host never received the OPAQUE challenge request')
        request = requests[-1]
        self.assertNotIn('password', request)
        self.assertNotIn('invitation_code', request)
        self.assertEqual(request['invitation_id'], 'invite-123')
        self.assertEqual(self.host.emit('opaque_login_response', {
            **{key: request[key] for key in ('browser_sid', 'host_id', 'session_id')},
            'login_response': 'opaque-server-response',
            'server_login_state': 'must-not-be-sent',
        }, callback=True)['status'], 'ok')

        challenge_response = challenge.result(timeout=2)
        self.assertEqual(challenge_response.status_code, 200)
        self.assertEqual(challenge_response.json['login_response'], 'opaque-server-response')
        self.assertNotIn('server_login_state', challenge_response.json)
        current = relay.browser_sessions[self.sid]
        self.assertNotIn('invitation_code', current)
        self.assertNotIn('password', current)

        finished = self.pool.submit(self.http.post, '/api/opaque/finish', json={
            'socket_id': self.sid, 'session_id': challenge_response.json['session_id'],
            'finish_login_request': 'client-opaque-proof',
        })
        finish_requests = []
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            finish_requests = self.received(self.host, 'opaque_login_finish')
            if finish_requests:
                break
            time.sleep(0.005)
        self.assertTrue(finish_requests, 'Host never received the OPAQUE proof')
        self.assertEqual(finish_requests[-1]['finish_login_request'], 'client-opaque-proof')
        envelope = {key: finish_requests[-1][key] for key in ('browser_sid', 'host_id', 'session_id')}
        self.assertEqual(self.host.emit('session_ready', envelope, callback=True)['status'], 'ok')
        self.assertEqual(finished.result(timeout=2).status_code, 200)

    def test_http_cannot_spoof_another_browsers_socket(self):
        other_http, _, _ = self.new_browser()
        for url in ('/api/opaque/start', '/api/disconnect'):
            result = other_http.post(url, json={
                'socket_id': self.sid, 'host_id': 'desktop', 'invitation_id': 'invite-123',
                'start_login_request': 'client-opaque-request',
            })
            self.assertEqual(result.status_code, 403)
        self.assertFalse(relay.browser_sessions)
        self.assertFalse(self.received(self.host, 'opaque_login_start'))

    def test_uncookied_socket_cannot_connect(self):
        http = relay.app.test_client()
        browser = relay.socketio.test_client(relay.app, flask_test_client=http)
        self.clients.append(browser)
        sid = relay.socketio.server.manager.sid_from_eio_sid(browser.eio_sid, '/')
        response = http.post('/api/opaque/start', json={
            'socket_id': sid, 'host_id': 'desktop', 'invitation_id': 'invite-123',
            'start_login_request': 'client-opaque-request',
        })
        self.assertEqual(response.status_code, 403)

    def test_separate_client_origin_uses_socket_owner_token_without_cookies(self):
        origin = 'https://client.example.test'
        token = 'a' * 64
        with patch.dict(relay.app.config, {
            'CLIENT_ORIGIN': origin, 'PUBLIC_ORIGIN': 'https://relay.example.test',
        }):
            http = relay.app.test_client()
            browser = relay.socketio.test_client(relay.app, flask_test_client=http,
                                                 auth={'browser_token': token})
            self.clients.append(browser)
            sid = relay.socketio.server.manager.sid_from_eio_sid(browser.eio_sid, '/')
            response = http.post('/api/disconnect', json={
                'socket_id': sid, 'browser_token': token,
            }, headers={'Origin': origin})
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.headers['Access-Control-Allow-Origin'], origin)
            self.assertIn('Origin', response.headers['Vary'])

            forged = http.post('/api/disconnect', json={
                'socket_id': sid, 'browser_token': 'b' * 64,
            }, headers={'Origin': origin})
            self.assertEqual(forged.status_code, 403)
            hostile = http.post('/api/disconnect', json={
                'socket_id': sid, 'browser_token': token,
            }, headers={'Origin': 'https://attacker.example.test'})
            self.assertEqual(hostile.status_code, 403)

    def test_same_origin_and_json_are_required(self):
        response = self.http.post('/api/disconnect', json={'socket_id': self.sid}, headers={'Origin': 'https://evil.invalid'})
        self.assertEqual(response.status_code, 403)
        response = self.http.post('/api/disconnect', data={'socket_id': self.sid})
        self.assertEqual(response.status_code, 415)
        response = self.http.post('/api/disconnect', json=['not an object'])
        self.assertEqual(response.status_code, 400)

    def test_client_origin_validation_redirect_and_preflight(self):
        origin = 'https://client.example.test'
        with patch.dict(relay.app.config, {'CLIENT_ORIGIN': origin}):
            root = self.http.get('/')
            self.assertEqual(root.status_code, 302)
            self.assertEqual(root.location, origin + '/')

            preflight = self.http.options('/api/opaque/start', headers={
                'Origin': origin,
                'Access-Control-Request-Method': 'POST',
                'Access-Control-Request-Headers': 'content-type',
            })
            self.assertEqual(preflight.headers['Access-Control-Allow-Origin'], origin)
            self.assertIn('POST', preflight.headers['Access-Control-Allow-Methods'])

            hostile = self.http.options('/api/opaque/start', headers={
                'Origin': 'https://attacker.example.test',
                'Access-Control-Request-Method': 'POST',
            })
            self.assertNotIn('Access-Control-Allow-Origin', hostile.headers)
            relay_origin = self.http.post('/api/disconnect', json={
                'socket_id': self.sid,
            }, headers={'Origin': 'https://relay.example.test'})
            self.assertEqual(relay_origin.status_code, 403)

    def test_unregistered_or_wrong_host_cannot_authorize(self):
        pending, message = self.begin_connect()
        _, attacker, _ = self.new_browser()
        challenge = dict({key: message[key] for key in ('browser_sid', 'host_id', 'session_id')},
                         login_response='attacker-response')
        self.assertIn('error', attacker.emit('opaque_login_response', challenge, callback=True))
        attacker.emit('register_host', {'host_id': 'different-host'})
        self.assertIn('error', attacker.emit('opaque_login_response', challenge, callback=True))
        self.assertFalse(relay.browser_sessions[self.sid]['authorized'])
        self.assertEqual(self.host.emit('opaque_login_response', dict(
            {key: message[key] for key in ('browser_sid', 'host_id', 'session_id')},
            login_response='valid-response',
        ), callback=True)['status'], 'ok')
        challenge_response = pending.result(timeout=2)
        finish, finish_message = self.finish_connect(challenge_response.json)
        self.assertIn('error', attacker.emit('session_ready', finish_message, callback=True))
        self.host.emit('session_denied', message)
        self.assertEqual(finish.result(timeout=2).status_code, 401)
        self.assertNotIn(self.sid, relay.browser_sessions)

    def test_sdp_before_authentication_is_blocked(self):
        pending, message = self.begin_connect()
        ack = self.browser.emit('webrtc_offer', dict(message, offer={'type': 'offer', 'sdp': 'v=0\r\n'}), callback=True)
        self.assertIn('error', ack)
        self.assertFalse(self.received(self.host, 'webrtc_offer'))
        self.host.emit('opaque_login_response', dict(
            {key: message[key] for key in ('browser_sid', 'host_id', 'session_id')},
            login_response='valid-response',
        ))
        self.assertEqual(pending.result(timeout=2).status_code, 200)
        self.host.emit('session_denied', message)

    def test_valid_sdp_and_ice_route_only_between_authorized_peers(self):
        envelope = self.authorize()
        _, attacker, _ = self.new_browser()
        missing_tag = dict(envelope, offer={'type': 'offer', 'sdp': 'v=0\r\n'})
        self.assertIn('error', self.browser.emit('webrtc_offer', missing_tag, callback=True))
        offer = dict(envelope, offer={'type': 'offer', 'sdp': 'v=0\r\n'}, auth_tag='A' * 43)
        answer = dict(envelope, answer={'type': 'answer', 'sdp': 'v=0\r\n'}, auth_tag='B' * 43)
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

    def test_duplicate_invitation_login_cannot_overwrite_pending_authentication(self):
        pending, message = self.begin_connect()
        duplicate = self.http.post('/api/opaque/start', json={
            'socket_id': self.sid, 'host_id': 'desktop', 'invitation_id': 'another-invite',
            'start_login_request': 'another-client-request',
        })
        self.assertEqual(duplicate.status_code, 409)
        self.assertEqual(relay.browser_sessions[self.sid]['session_id'], message['session_id'])
        self.host.emit('session_denied', {
            key: message[key] for key in ('browser_sid', 'host_id', 'session_id')
        })
        self.assertEqual(pending.result(timeout=2).status_code, 401)

    def test_timeout_cleans_both_peers(self):
        with patch.object(relay, 'HOST_RESPONSE_TIMEOUT', 0.02):
            pending, message = self.begin_connect()
            self.assertEqual(pending.result(timeout=2).status_code, 504)
        self.assertNotIn(self.sid, relay.browser_sessions)
        self.assertEqual(self.received(self.host, 'session_ended')[0]['reason'], 'host_timeout')
        self.assertEqual(self.received(self.browser, 'session_ended')[0]['session_id'], message['session_id'])

    def test_host_disconnect_wakes_pending_http_and_public_discovery_is_removed(self):
        pending, _ = self.begin_connect()
        self.host.disconnect()
        self.assertEqual(pending.result(timeout=2).status_code, 503)
        self.assertFalse(relay.browser_sessions)
        self.assertEqual(self.http.get('/api/discover-hosts').status_code, 404)
        self.assertEqual(self.http.post('/api/connect', json={}).status_code, 404)
        self.assertEqual(self.received(self.browser, 'session_ended')[0]['reason'], 'host_disconnected')

    def test_browser_disconnect_releases_session_but_not_host(self):
        self.authorize()
        self.browser.disconnect()
        self.assertFalse(relay.browser_sessions)
        self.assertEqual(self.received(self.host, 'session_ended')[0]['reason'], 'browser_disconnected')
        self.assertEqual(self.http.get('/api/discover-hosts').status_code, 404)

    def test_host_identity_cannot_be_replaced_while_online(self):
        second = relay.socketio.test_client(relay.app)
        self.clients.append(second)
        registration = {'host_name': 'Other', 'server_public_key': 'B' * 43}
        self.assertIn('error', second.emit(
            'register_host', {'host_id': 'desktop', **registration}, callback=True))
        self.assertIn('error', self.host.emit(
            'register_host', {'host_id': 'new-id', **registration}, callback=True))
        self.assertEqual(len(relay.registered_hosts), 1)

    def test_optional_registration_token(self):
        relay.app.config['HOST_REGISTRATION_TOKEN'] = 'test-secret'
        second = relay.socketio.test_client(relay.app)
        self.clients.append(second)
        registration = {'host_id': 'new', 'host_name': 'New', 'server_public_key': 'C' * 43}
        self.assertIn('error', second.emit('register_host', registration, callback=True))
        ack = second.emit('register_host', {
            **registration, 'registration_token': 'test-secret',
        }, callback=True)
        self.assertEqual(ack['status'], 'registered')

    def test_connection_attempts_are_rate_limited(self):
        with patch.object(relay, 'CONNECT_ATTEMPTS_PER_MINUTE', 1):
            payload = {
                'host_id': 'missing', 'socket_id': self.sid, 'invitation_id': 'invite-123',
                'start_login_request': 'client-opaque-request',
            }
            first = self.http.post('/api/opaque/start', json=payload)
            second = self.http.post('/api/opaque/start', json=payload)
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
