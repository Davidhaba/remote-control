"""Single-process discovery and authenticated WebRTC signaling relay.

Desktop video and control travel over WebRTC, never through this process.
See docs/relay.md before exposing the relay to the Internet.
"""

import os

ASYNC_MODE = 'gevent'
if ASYNC_MODE not in ('threading', 'gevent'):
    raise ValueError('ASYNC_MODE must be threading or gevent')
if ASYNC_MODE == 'gevent':
    from gevent import monkey
    monkey.patch_all()

import base64
import hashlib
import hmac
import json
import secrets
import threading
import time
import signal
from urllib.parse import urlsplit

from flask import Flask, jsonify, redirect, render_template, request, session
from flask_socketio import SocketIO
from werkzeug.middleware.proxy_fix import ProxyFix


DEFAULT_ICE_SERVERS = [
    {'urls': 'stun:stun.l.google.com:19302'},
    {'urls': 'stun:stun1.l.google.com:19302'},
    {'urls': 'stun:stun.relay.metered.ca:80'},
    *[{'urls': url, 'username': '5a6310f10b842c288e1acc1e', 'credential': 'mXbU+iDXu7mkOJRi'}
      for url in (
          'turn:standard.relay.metered.ca:80',
          'turn:standard.relay.metered.ca:80?transport=tcp',
          'turn:standard.relay.metered.ca:443',
          'turns:standard.relay.metered.ca:443?transport=tcp',
      )],
]


def _download_url(variable, default):
    url = os.environ.get(variable, default).strip()
    parsed = urlsplit(url)
    if parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password or any(c.isspace() for c in url):
        raise ValueError(f'{variable} must be an absolute HTTPS download URL')
    return url


def _public_origin():
    # Render terminates HTTPS before forwarding to the HTTP application. Use its
    # deployment-provided URL, never arbitrary client-supplied forwarded headers.
    default = os.environ.get('RENDER_EXTERNAL_URL', '') if os.environ.get('RENDER') == 'true' else ''
    value = os.environ.get('RTC_PUBLIC_ORIGIN', default).strip()
    if not value:
        return None
    parsed = urlsplit(value)
    if (parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password
            or parsed.path not in ('', '/') or parsed.query or parsed.fragment
            or any(character.isspace() for character in value)):
        raise ValueError('RTC_PUBLIC_ORIGIN must be an HTTPS origin, for example https://relay.example.com')
    return value.rstrip('/')


def _read_ice_servers():
    raw = os.environ.get('RTC_ICE_SERVERS', json.dumps(DEFAULT_ICE_SERVERS))
    try:
        servers = json.loads(raw)
    except ValueError as exc:
        raise ValueError('RTC_ICE_SERVERS must be a JSON array') from exc
    if not isinstance(servers, list) or len(servers) > 16:
        raise ValueError('RTC_ICE_SERVERS must be an array of at most 16 servers')
    for server in servers:
        if not isinstance(server, dict):
            raise ValueError('Every ICE server must be an object')
        urls = server.get('urls')
        urls = [urls] if isinstance(urls, str) else urls
        if not isinstance(urls, list) or not urls or not all(
            isinstance(url, str) and url.startswith(('stun:', 'stuns:', 'turn:', 'turns:'))
            for url in urls
        ):
            raise ValueError('Every ICE server needs valid stun:/turn: urls')
    return servers


app = Flask(__name__)
app.config.update(
    PUBLIC_ORIGIN=_public_origin(),
    SECRET_KEY=os.environ.get('RTC_SECRET_KEY') or secrets.token_hex(32),
    SESSION_COOKIE_HTTPONLY=True,
    SESSION_COOKIE_SAMESITE='Strict',
    SESSION_COOKIE_SECURE=os.environ.get('RTC_SECURE_COOKIES') == '1',
    MAX_CONTENT_LENGTH=16 * 1024,
    ICE_SERVERS=_read_ice_servers(),
    TURN_URLS=[url.strip() for url in os.environ.get('RTC_TURN_URLS', '').split(',') if url.strip()],
    TURN_USERNAME=os.environ.get('RTC_TURN_USERNAME', ''),
    TURN_PASSWORD=os.environ.get('RTC_TURN_PASSWORD', ''),
    TURN_SHARED_SECRET=os.environ.get('RTC_TURN_SHARED_SECRET', ''),
    HOST_REGISTRATION_TOKEN=os.environ.get('RTC_HOST_REGISTRATION_TOKEN', ''),
    # "latest" and "certificate" are explicit GitHub release tags. Keep these
    # separate: /releases/latest/download could select the certificate-only release.
    HOST_DOWNLOAD_URL=_download_url('RTC_HOST_DOWNLOAD_URL',
        'https://github.com/Davidhaba/remote-control/releases/download/latest/RemoteControlHost.zip'),
    CERTIFICATE_DOWNLOAD_URL=_download_url('RTC_CERTIFICATE_DOWNLOAD_URL',
        'https://github.com/Davidhaba/remote-control/releases/download/certificate/RemoteControlCertificate.crt'),
)
if os.environ.get('RTC_TRUST_PROXY') == '1':
    app.wsgi_app = ProxyFix(app.wsgi_app, x_for=1, x_proto=1, x_host=1)

socketio = SocketIO(
    app, async_mode=ASYNC_MODE, logger=False, engineio_logger=False,
    cors_allowed_origins=[app.config['PUBLIC_ORIGIN']] if app.config['PUBLIC_ORIGIN'] else None,
    max_http_buffer_size=128 * 1024, ping_interval=25, ping_timeout=20,
    http_compression=False,
)

registered_hosts = {}
host_socket_ids = {}
browser_sessions = {}
socket_owners = {}
active_socket_ids = set()
connection_attempts = {}
state_lock = threading.RLock()
HOST_RESPONSE_TIMEOUT = 15
CONNECT_ATTEMPTS_PER_MINUTE = 12


def _rtc_config():
    servers = [dict(server) for server in app.config['ICE_SERVERS']]
    urls = app.config['TURN_URLS']
    if urls:
        if not all(url.startswith(('turn:', 'turns:')) for url in urls):
            raise ValueError('RTC_TURN_URLS must contain turn:/turns: URLs')
        if app.config['TURN_SHARED_SECRET']:
            username = f'{int(time.time()) + 3600}:{secrets.token_urlsafe(12)}'
            credential = base64.b64encode(hmac.new(
                app.config['TURN_SHARED_SECRET'].encode(), username.encode(), hashlib.sha1
            ).digest()).decode()
        else:
            username = app.config['TURN_USERNAME']
            credential = app.config['TURN_PASSWORD']
        if not username or not credential:
            raise ValueError('Configure TURN_SHARED_SECRET or TURN_USERNAME and TURN_PASSWORD')
        servers.append({'urls': urls, 'username': username, 'credential': credential})
    return {'iceServers': servers}


def _text(value, limit=256):
    return isinstance(value, str) and bool(value.strip()) and len(value) <= limit


def _envelope(current):
    return {key: current[key] for key in ('browser_sid', 'host_id', 'session_id')}


def _finish_session(browser_sid, reason, expected=None):
    """Wake pending HTTP requests and notify both peers exactly once."""
    with state_lock:
        current = browser_sessions.get(browser_sid)
        if current is None or (expected is not None and current is not expected):
            return
        browser_sessions.pop(browser_sid)
        current['connect_result'] = 'unavailable'
        current['connect_event'].set()
        payload = dict(_envelope(current), reason=reason)
        socketio.emit('session_ended', payload, to=current['host_sid'])
        socketio.emit('session_ended', payload, to=browser_sid)


def _owned_socket(data):
    """HTTP callers must possess the cookie used when their socket connected."""
    sid = data.get('socket_id')
    owner = session.get('browser_owner')
    with state_lock:
        return bool(
            _text(sid) and owner and sid in active_socket_ids
            and sid not in host_socket_ids and socket_owners.get(sid) == owner
        )


def _signal_session(data, sender, authorized=True):
    """Called under state_lock; never trust host/SID/target in payload."""
    if not isinstance(data, dict) or not _text(data.get('browser_sid')):
        return None
    current = browser_sessions.get(data['browser_sid'])
    if not current or data.get('session_id') != current['session_id']:
        return None
    if data.get('host_id', current['host_id']) != current['host_id']:
        return None
    if authorized and not current['authorized']:
        return None
    host = registered_hosts.get(current['host_id'])
    if not host or host['sid'] != current['host_sid']:
        return None
    expected_sid = current['host_sid'] if sender == 'host' else current['browser_sid']
    if request.sid != expected_sid or request.sid not in active_socket_ids:
        return None
    return current


@app.before_request
def protect_browser_api():
    if request.path == '/':
        session.setdefault('browser_owner', secrets.token_urlsafe(32))
    if request.path.startswith('/api/') and request.method == 'POST':
        if not request.is_json:
            return jsonify(error='JSON request required'), 415
        origin = request.headers.get('Origin')
        expected_origin = app.config['PUBLIC_ORIGIN'] or request.host_url.rstrip('/')
        if origin and origin.rstrip('/') != expected_origin:
            return jsonify(error='Origin is not allowed'), 403
    return None


@app.after_request
def response_headers(response):
    response.headers['X-Content-Type-Options'] = 'nosniff'
    response.headers['X-Frame-Options'] = 'DENY'
    response.headers['Referrer-Policy'] = 'same-origin'
    if request.path == '/' or request.path.startswith(('/api/', '/download/')):
        response.headers['Cache-Control'] = 'no-store'
    return response


@app.get('/')
def index():
    return render_template('index.html')


@app.get('/healthz')
def health():
    return jsonify(status='ok')


@app.get('/api/rtc-config')
def rtc_config():
    return jsonify(_rtc_config())


@app.route('/download/RemoteControlHost.zip', methods=['GET'])
def download_host():
    return redirect(app.config['HOST_DOWNLOAD_URL'], code=302)


@app.get('/download/RemoteControlHost.exe')
def download_legacy_host():
    return redirect('/download/RemoteControlHost.zip', code=302)


@app.route('/download/RemoteControlCertificate.crt', methods=['GET'])
def download_certificate_file():
    return redirect(app.config['CERTIFICATE_DOWNLOAD_URL'], code=302)


@app.get('/api/discover-hosts')
def discover_hosts():
    with state_lock:
        hosts = [dict(host_id=host_id, **{
            key: host[key] for key in ('name', 'hostname', 'address', 'status')
        }) for host_id, host in registered_hosts.items() if host['sid'] in active_socket_ids]
    return jsonify(hosts=hosts)


@app.post('/api/connect')
def connect():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    if not _owned_socket(data):
        return jsonify(error='Browser socket is not owned by this session. Reload the page.'), 403
    host_id = data.get('host_id') or data.get('address')
    if not _text(host_id, 128):
        return jsonify(error='Missing host selection'), 400
    password = data.get('password')
    if not _text(password, 1024):
        return jsonify(error='Password is required (maximum 1024 characters)'), 400
    browser_sid = data['socket_id']
    rtc_settings = _rtc_config()
    now = time.monotonic()
    with state_lock:
        for key, bucket in list(connection_attempts.items()):
            if now - bucket[0] >= 60:
                connection_attempts.pop(key, None)
        key = (request.remote_addr, host_id)
        bucket = connection_attempts.get(key)
        if bucket is None and len(connection_attempts) < 4096:
            bucket = connection_attempts[key] = [now, 0]
        if bucket is None or bucket[1] >= CONNECT_ATTEMPTS_PER_MINUTE:
            return jsonify(error='Too many connection attempts. Wait one minute.'), 429, {'Retry-After': '60'}
        bucket[1] += 1
        host = registered_hosts.get(host_id)
        if not host or host['sid'] not in active_socket_ids:
            return jsonify(error='Selected host is not available'), 404
        if not _owned_socket(data):
            return jsonify(error='Browser socket disconnected'), 403
        if browser_sid in browser_sessions:
            return jsonify(error='End the existing session before reconnecting'), 409
        current = {
            'host_id': host_id, 'host_sid': host['sid'], 'browser_sid': browser_sid,
            'session_id': secrets.token_urlsafe(24), 'authorized': False,
            'connect_event': threading.Event(), 'connect_result': None,
            'offer_count': 0, 'candidate_counts': {'host': 0, 'browser': 0},
        }
        browser_sessions[browser_sid] = current
        socketio.emit('request_session', dict(
            _envelope(current), password=password, rtc_config=rtc_settings
        ), to=host['sid'])

    if not current['connect_event'].wait(timeout=HOST_RESPONSE_TIMEOUT):
        _finish_session(browser_sid, 'host_timeout', current)
        return jsonify(error='Host did not respond'), 504
    with state_lock:
        result = current['connect_result']
        if result == 'denied':
            return jsonify(error='Authentication failed'), 401
        if result != 'ready' or browser_sessions.get(browser_sid) is not current:
            return jsonify(error='Session ended before connection completed'), 503
        return jsonify(status='connected', **_envelope(current))


@app.post('/api/disconnect')
def api_disconnect():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    if not _owned_socket(data):
        return jsonify(error='Browser socket is not owned by this session'), 403
    with state_lock:
        current = browser_sessions.get(data['socket_id'])
        if current and data.get('session_id', current['session_id']) != current['session_id']:
            return jsonify(error='Session has changed'), 409
        _finish_session(data['socket_id'], 'browser_ended', current)
    return jsonify(status='disconnected')


@socketio.on('connect')
def handle_socket_connect(auth=None):
    with state_lock:
        active_socket_ids.add(request.sid)
        if session.get('browser_owner'):
            socket_owners[request.sid] = session['browser_owner']


@socketio.on('register_host')
def handle_register_host(data):
    if not isinstance(data, dict) or not _text(data.get('host_id'), 128):
        return {'error': 'host_id is required (maximum 128 characters)'}
    token = app.config['HOST_REGISTRATION_TOKEN']
    provided = data.get('registration_token', '')
    if token and (not isinstance(provided, str) or not hmac.compare_digest(provided.encode(), token.encode())):
        return {'error': 'Host registration token is invalid'}
    host_id = data['host_id']
    with state_lock:
        if request.sid not in active_socket_ids or request.sid in browser_sessions:
            return {'error': 'Socket cannot register as a host'}
        previous_id = host_socket_ids.get(request.sid)
        if previous_id and previous_id != host_id:
            return {'error': 'Socket already registered with a different host_id'}
        existing = registered_hosts.get(host_id)
        if existing and existing['sid'] != request.sid:
            return {'error': 'host_id is already online'}
        registered_hosts[host_id] = {
            'sid': request.sid, 'status': 'online',
            **{key: data[key] if _text(data.get(key)) else host_id
               for key in ('name', 'hostname', 'address')},
        }
        host_socket_ids[request.sid] = host_id
    return {'status': 'registered', 'host_id': host_id}


@socketio.on('session_ready')
def handle_session_ready(data):
    with state_lock:
        current = _signal_session(data, 'host', authorized=False)
        if current is None or current['connect_result'] is not None:
            return {'error': 'No matching pending session'}
        current['authorized'] = True
        current['connect_result'] = 'ready'
        socketio.emit('session_ready', _envelope(current), to=current['browser_sid'])
        current['connect_event'].set()
    return {'status': 'ok'}


@socketio.on('session_denied')
def handle_session_denied(data):
    with state_lock:
        current = _signal_session(data, 'host', authorized=False)
        if current is None or current['connect_result'] is not None:
            return {'error': 'No matching pending session'}
        browser_sessions.pop(current['browser_sid'])
        current['connect_result'] = 'denied'
        current['connect_event'].set()
        socketio.emit('session_denied', dict(_envelope(current), reason='Authentication failed'), to=current['browser_sid'])
    return {'status': 'ok'}


def _route_description(data, sender, event, field):
    with state_lock:
        current = _signal_session(data, sender)
        if current is None:
            return {'error': 'Unauthorized signaling'}
        description = data.get(field)
        if not isinstance(description, dict) or description.get('type') != field or not _text(description.get('sdp'), 96 * 1024):
            return {'error': 'Invalid session description'}
        if field == 'offer':
            if current['offer_count'] >= 8:
                return {'error': 'Offer limit exceeded; reconnect'}
            current['offer_count'] += 1
            current['candidate_counts'] = {'host': 0, 'browser': 0}
        target = current['host_sid'] if sender == 'browser' else current['browser_sid']
        socketio.emit(event, dict(_envelope(current), **{field: description}), to=target)
    return {'status': 'ok'}


@socketio.on('webrtc_offer')
def handle_webrtc_offer(data):
    return _route_description(data, 'browser', 'webrtc_offer', 'offer')


@socketio.on('webrtc_answer')
def handle_webrtc_answer(data):
    return _route_description(data, 'host', 'webrtc_answer', 'answer')


@socketio.on('webrtc_candidate')
def handle_webrtc_candidate(data):
    with state_lock:
        sender = 'host' if request.sid in host_socket_ids else 'browser'
        current = _signal_session(data, sender)
        if current is None:
            return {'error': 'Unauthorized signaling'}
        candidate = data.get('candidate')
        if candidate is not None and (
            not isinstance(candidate, dict)
            or not isinstance(candidate.get('candidate'), str)
            or len(candidate['candidate']) > 8192
        ):
            return {'error': 'Invalid ICE candidate'}
        if current['candidate_counts'][sender] >= 256:
            return {'error': 'ICE candidate limit exceeded'}
        current['candidate_counts'][sender] += 1
        target = current['host_sid'] if sender == 'browser' else current['browser_sid']
        socketio.emit('webrtc_candidate', dict(
            _envelope(current), candidate=candidate, target='host' if sender == 'browser' else 'browser'
        ), to=target)
    return {'status': 'ok'}


@socketio.on('session_ended')
def handle_session_ended(data):
    with state_lock:
        sender = 'host' if request.sid in host_socket_ids else 'browser'
        current = _signal_session(data, sender, authorized=False)
        if current is None:
            return {'error': 'Unauthorized signaling'}
        reason = data.get('reason') if _text(data.get('reason'), 128) else f'{sender}_ended'
        _finish_session(current['browser_sid'], reason, current)
    return {'status': 'ok'}


@socketio.on('disconnect')
def handle_socket_disconnect(reason=None):
    with state_lock:
        sid = request.sid
        active_socket_ids.discard(sid)
        socket_owners.pop(sid, None)
        _finish_session(sid, 'browser_disconnected')
        host_id = host_socket_ids.pop(sid, None)
        if host_id is not None:
            registered_hosts.pop(host_id, None)
            for browser_sid, current in list(browser_sessions.items()):
                if current['host_sid'] == sid:
                    _finish_session(browser_sid, 'host_disconnected', current)


def main():
    port = int(os.environ.get('PORT', 5000))
    host = os.environ.get('HOST', '0.0.0.0')
    if ASYNC_MODE == 'gevent':
        import gevent
        from gevent.pywsgi import WSGIServer
        from importlib.util import find_spec
        options = {}
        if find_spec('geventwebsocket') is not None:
            from geventwebsocket.handler import WebSocketHandler
            options['handler_class'] = WebSocketHandler
        # Without gevent-websocket, Engine.IO uses the installed simple-websocket.
        server = WSGIServer((host, port), app, **options)
        watchers = []
        previous_handlers = {}

        def shutdown(signum, _frame=None):
            print(f'[web_server] received signal {signum}; shutting down', flush=True)
            gevent.spawn(server.stop, timeout=5)

        try:
            server.start()  # Bind failures must propagate with a nonzero exit code.
            for signum in (signal.SIGINT, signal.SIGTERM):
                if os.name == 'nt':
                    previous_handlers[signum] = signal.signal(signum, shutdown)
                else:
                    watchers.append(gevent.signal_handler(signum, shutdown, signum))
            print(f'[web_server] gevent WebSocket server listening on {host}:{port}', flush=True)
            print(f'[web_server] you can access it at http://localhost:{port}', flush=True)
            server.serve_forever()
        except KeyboardInterrupt:
            pass
        finally:
            for watcher in watchers:
                watcher.cancel()
            for signum, handler in previous_handlers.items():
                signal.signal(signum, handler)
            server.stop(timeout=5)
    else:
        socketio.run(
            app, host=host,
            port=port, debug=False,
            use_reloader=False, allow_unsafe_werkzeug=False
        )


if __name__ == '__main__':
    main()
