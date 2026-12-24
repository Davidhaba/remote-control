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
    import gevent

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
from dotenv import load_dotenv
import firebase_admin
from firebase_admin import credentials, firestore
from firebase_admin.exceptions import FirebaseError
from google.api_core.exceptions import AlreadyExists, Conflict, GoogleAPICallError
from google.api_core.retry import Retry
from google.cloud.firestore_v1 import Client as GoogleFirestoreClient
from google.cloud.firestore_v1.base_query import FieldFilter
from google.cloud.firestore_v1.services.firestore import client as firestore_gapic_client
from google.cloud.firestore_v1.services.firestore.transports import FirestoreRestTransport
from requests.exceptions import RequestException
from werkzeug.middleware.proxy_fix import ProxyFix

load_dotenv(
    os.path.join(os.path.dirname(os.path.abspath(__file__)), '.env'),
    override=False,
)


class FirestoreRestClient(GoogleFirestoreClient):
    """Use REST because Firestore gRPC requests time out in the relay environment."""

    @property
    def _firestore_api(self):
        if self._firestore_api_internal is None:
            self._transport = FirestoreRestTransport(
                host=self._target,
                credentials=self._credentials,
                client_info=self._client_info,
            )
            self._firestore_api_internal = firestore_gapic_client.FirestoreClient(
                transport=self._transport,
                client_info=self._client_info,
            )
        return self._firestore_api_internal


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


def _client_origin():
    value = os.environ.get('RTC_CLIENT_ORIGIN', '').strip()
    if not value:
        return None
    parsed = urlsplit(value)
    if (parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password
            or parsed.path not in ('', '/') or parsed.query or parsed.fragment
            or any(character.isspace() for character in value)):
        raise ValueError('RTC_CLIENT_ORIGIN must be an HTTPS origin, for example https://client.example.com')
    try:
        parsed.port
    except ValueError as exc:
        raise ValueError('RTC_CLIENT_ORIGIN contains an invalid port.') from exc
    return value.rstrip('/')


def _configured_origins():
    client_origin = app.config.get('CLIENT_ORIGIN')
    if client_origin:
        return [client_origin]
    public_origin = app.config.get('PUBLIC_ORIGIN')
    return [public_origin] if public_origin else []


def _origin_allowed(origin):
    if not origin:
        return False
    normalized = origin.rstrip('/')
    allowed = _configured_origins()
    return normalized in allowed or normalized == request.host_url.rstrip('/')


def _socket_origin_allowed(origin, environ):
    if not origin:
        return True
    trusted_proxy_scheme = (
        environ.get('HTTP_X_FORWARDED_PROTO', '').split(',')[0].strip()
        if app.config['TRUST_PROXY'] else ''
    )
    public_scheme = urlsplit(app.config['PUBLIC_ORIGIN'] or '').scheme
    scheme = trusted_proxy_scheme or public_scheme or environ.get('wsgi.url_scheme', '')
    trusted_proxy_host = (
        environ.get('HTTP_X_FORWARDED_HOST', '').split(',')[0].strip()
        if app.config['TRUST_PROXY'] else ''
    )
    host = trusted_proxy_host or environ.get('HTTP_HOST', '')
    request_origin = f'{scheme}://{host}' if scheme and host else ''
    return origin.rstrip('/') in _configured_origins() or (
        request_origin and origin.rstrip('/') == request_origin.rstrip('/')
    )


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
    CLIENT_ORIGIN=_client_origin(),
    TRUST_PROXY=os.environ.get('RTC_TRUST_PROXY') == '1',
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
    FIREBASE_SERVICE_ACCOUNT_FILE=os.environ.get('FIREBASE_SERVICE_ACCOUNT_FILE', '').strip(),
    # "latest" and "certificate" are explicit GitHub release tags. Keep these
    # separate: /releases/latest/download could select the certificate-only release.
    HOST_DOWNLOAD_URL=_download_url('RTC_HOST_DOWNLOAD_URL',
        'https://github.com/Davidhaba/remote-control/releases/download/latest/RemoteControlHost.zip'),
    CERTIFICATE_DOWNLOAD_URL=_download_url('RTC_CERTIFICATE_DOWNLOAD_URL',
        'https://github.com/Davidhaba/remote-control/releases/download/certificate/RemoteControlCertificate.crt'),
)
if app.config['TRUST_PROXY']:
    app.wsgi_app = ProxyFix(app.wsgi_app, x_for=1, x_proto=1, x_host=1)

_FIREBASE_APP = None
_FIRESTORE_DB = None
_FIRESTORE_LOCK = threading.RLock()
_FIREBASE_STORAGE_ERRORS = (FirebaseError, GoogleAPICallError, RequestException)
_FIRESTORE_RPC_TIMEOUT_SECONDS = 5
_FIRESTORE_RETRY = Retry(deadline=_FIRESTORE_RPC_TIMEOUT_SECONDS)


class AccountStorageUnavailable(RuntimeError):
    pass


def _firestore_admin_credential():
    credential_file = app.config['FIREBASE_SERVICE_ACCOUNT_FILE']
    if credential_file:
        if not os.path.isfile(credential_file):
            raise AccountStorageUnavailable(
                'Firestore Admin SDK key file is missing; check FIREBASE_SERVICE_ACCOUNT_FILE.')
        return credentials.Certificate(credential_file)

    service_account_json = os.environ.get('FIREBASE_SERVICE_ACCOUNT_JSON', '').strip()
    if service_account_json:
        try:
            service_accounts = json.loads(service_account_json)
        except ValueError as exc:
            raise AccountStorageUnavailable(
                'FIREBASE_SERVICE_ACCOUNT_JSON must contain a JSON array with one service account.') from exc
        if (not isinstance(service_accounts, list) or len(service_accounts) != 1
                or not isinstance(service_accounts[0], dict)):
            raise AccountStorageUnavailable(
                'FIREBASE_SERVICE_ACCOUNT_JSON must contain a JSON array with one service-account object.')
        return credentials.Certificate(service_accounts[0])

    raise AccountStorageUnavailable(
        'Firestore Admin SDK credentials are missing; configure FIREBASE_SERVICE_ACCOUNT_JSON in .env.')


class AccountAlreadyExists(Exception):
    pass


def _firestore_db():
    global _FIREBASE_APP, _FIRESTORE_DB
    if _FIRESTORE_DB is not None:
        return _FIRESTORE_DB
    with _FIRESTORE_LOCK:
        if _FIRESTORE_DB is not None:
            return _FIRESTORE_DB
        try:
            credential = _firestore_admin_credential()
            try:
                _FIREBASE_APP = firebase_admin.get_app('remote-control')
            except ValueError:
                _FIREBASE_APP = firebase_admin.initialize_app(
                    credential, name='remote-control')
            _FIRESTORE_DB = FirestoreRestClient(
                project=credential.project_id,
                credentials=credential.get_credential(),
            )
        except (ValueError, FirebaseError, GoogleAPICallError, OSError) as exc:
            app.logger.error('Firestore initialization failed (%s)', type(exc).__name__)
            raise AccountStorageUnavailable('Could not initialize Firestore account storage.') from exc
    return _FIRESTORE_DB


def _firebase_document_id(value):
    return hashlib.sha256(value.encode('utf-8')).hexdigest()


def _firestore_account_ref(account_id):
    return _firestore_db().collection('accounts').document(account_id)


def _firestore_email_ref(email):
    return _firestore_db().collection('account_email_index').document(
        _firebase_document_id(email.strip().lower()))


def _firestore_session_ref(token_hash):
    return _firestore_db().collection('account_sessions').document(token_hash)


def _firestore_call_options():
    return {'timeout': _FIRESTORE_RPC_TIMEOUT_SECONDS, 'retry': _FIRESTORE_RETRY}


def _firestore_call(operation, *args, **kwargs):
    return operation(*args, **kwargs)


def _firestore_stream(query):
    return _firestore_call(lambda: list(query.stream(**_firestore_call_options())))


def _firebase_exception_response(exc):
    app.logger.error('Firestore account request failed (%s)', type(exc).__name__)
    return jsonify(error='Firestore account storage is temporarily unavailable.'), 503


app.register_error_handler(AccountStorageUnavailable, _firebase_exception_response)
for _firebase_exception_type in _FIREBASE_STORAGE_ERRORS:
    app.register_error_handler(_firebase_exception_type, _firebase_exception_response)


def _b64_random(bytes_count=32):
    return base64.urlsafe_b64encode(secrets.token_bytes(bytes_count)).decode().rstrip('=')


def _account_from_request():
    authorization = request.headers.get('Authorization', '')
    token = authorization.removeprefix('Bearer ').strip() if authorization.startswith('Bearer ') else ''
    if not token:
        token = session.get('rtc_account_token', '')
    if not isinstance(token, str) or len(token) < 32 or len(token) > 128:
        return None
    token_hash = hashlib.sha256(token.encode()).hexdigest()
    now = time.time()
    session_ref = _firestore_session_ref(token_hash)
    session_snapshot = _firestore_call(session_ref.get, **_firestore_call_options())
    session_data = session_snapshot.to_dict() if session_snapshot.exists else None
    if not session_data or not isinstance(session_data.get('expires_at'), (int, float)):
        return None
    if session_data['expires_at'] <= now:
        _firestore_call(session_ref.delete, **_firestore_call_options())
        return None
    account_id = session_data.get('account_id')
    email = session_data.get('email')
    kdf_salt = session_data.get('kdf_salt')
    if not (isinstance(account_id, str) and account_id
            and _valid_account_email(email)
            and isinstance(kdf_salt, str) and 16 <= len(kdf_salt) <= 128):
        account_ref = _firestore_account_ref(account_id or '')
        account_snapshot = _firestore_call(account_ref.get, **_firestore_call_options())
        account_data = account_snapshot.to_dict() if account_snapshot.exists else None
        if not account_data:
            _firestore_call(session_ref.delete, **_firestore_call_options())
            return None
        email = account_data['email']
        kdf_salt = account_data['kdf_salt']
    return {
        'id': account_id,
        'email': email,
        'kdf_salt': kdf_salt,
    }

socketio = SocketIO(
    app, async_mode=ASYNC_MODE, logger=False, engineio_logger=False,
    cors_allowed_origins=_socket_origin_allowed,
    max_http_buffer_size=128 * 1024, ping_interval=25, ping_timeout=20,
    http_compression=False,
)

registered_hosts = {}
host_socket_ids = {}
relay_code_hosts = {}
browser_sessions = {}
socket_owners = {}
active_socket_ids = set()
connection_attempts = {}
relay_lookup_attempts = {}
account_attempts = {}
state_lock = threading.RLock()
HOST_RESPONSE_TIMEOUT = 40
CONNECT_ATTEMPTS_PER_MINUTE = 12
RELAY_LOOKUPS_PER_MINUTE = 30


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


def _new_relay_code():
    while True:
        code = f'{secrets.randbelow(10**12):012d}'
        if code not in relay_code_hosts:
            return code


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
        current['challenge_result'] = 'unavailable'
        challenge_event = current.get('challenge_event')
        if challenge_event is not None:
            challenge_event.set()
        payload = dict(_envelope(current), reason=reason)
        socketio.emit('session_ended', payload, to=current['host_sid'])
        socketio.emit('session_ended', payload, to=browser_sid)


def _owned_socket(data):
    """HTTP callers must possess the owner token associated with their socket."""
    sid = data.get('socket_id')
    owner = data.get('browser_token')
    if not _text(owner, 128):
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
        if origin and not _origin_allowed(origin):
            return jsonify(error='Origin is not allowed'), 403
    return None


@app.after_request
def response_headers(response):
    response.headers['X-Content-Type-Options'] = 'nosniff'
    response.headers['X-Frame-Options'] = 'DENY'
    response.headers['Referrer-Policy'] = 'same-origin'
    if request.path == '/' or request.path.startswith(('/api/', '/download/')):
        response.headers['Cache-Control'] = 'no-store'
    origin = request.headers.get('Origin')
    if request.path.startswith('/api/') and _origin_allowed(origin):
        response.headers['Access-Control-Allow-Origin'] = origin.rstrip('/')
        response.headers['Access-Control-Allow-Methods'] = 'GET, POST, PUT, DELETE, OPTIONS'
        response.headers['Access-Control-Allow-Headers'] = 'Content-Type, Authorization'
        response.vary.add('Origin')
    return response


@app.get('/')
def index():
    if app.config['CLIENT_ORIGIN']:
        return redirect(app.config['CLIENT_ORIGIN'] + '/', code=302)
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


def _valid_account_email(value):
    if not isinstance(value, str):
        return False
    value = value.strip().lower()
    return 3 <= len(value) <= 254 and '@' in value and '.' in value.rsplit('@', 1)[-1]


def _valid_verifier(value):
    return isinstance(value, str) and len(value) == 64 and all(c in '0123456789abcdef' for c in value.lower())


def _account_attempt_allowed(email):
    now = time.monotonic()
    key = (request.remote_addr, email)
    with state_lock:
        for attempt_key, bucket in list(account_attempts.items()):
            if now - bucket[0] >= 15 * 60:
                account_attempts.pop(attempt_key, None)
        bucket = account_attempts.get(key)
        if bucket is None:
            if len(account_attempts) >= 4096:
                return False
            bucket = account_attempts[key] = [now, 0]
        if bucket[1] >= 12:
            return False
        bucket[1] += 1
        return True


def _account_by_email(email):
    email_ref = _firestore_email_ref(email)
    email_snapshot = _firestore_call(email_ref.get, **_firestore_call_options())
    if not email_snapshot.exists:
        return None
    email_data = email_snapshot.to_dict() or {}
    account_id = email_data.get('account_id')
    if not isinstance(account_id, str) or not account_id:
        return None
    email_value = email_data.get('email')
    password_verifier = email_data.get('password_verifier')
    kdf_salt = email_data.get('kdf_salt')
    if (_valid_account_email(email_value) and _valid_verifier(password_verifier)
            and isinstance(kdf_salt, str) and 16 <= len(kdf_salt) <= 128):
        return {
            'id': account_id,
            'email': email_value,
            'password_verifier': password_verifier,
            'kdf_salt': kdf_salt,
        }
    account_snapshot = _firestore_call(
        _firestore_account_ref(account_id).get, **_firestore_call_options())
    if not account_snapshot.exists:
        return None
    account = account_snapshot.to_dict() or {}
    account['id'] = account_id
    return account


def _create_account_session(account):
    token = _b64_random(32)
    token_hash = hashlib.sha256(token.encode()).hexdigest()
    _firestore_call(_firestore_session_ref(token_hash).create, {
        'account_id': account['id'],
        'email': account['email'],
        'kdf_salt': account['kdf_salt'],
        'expires_at': time.time() + 30 * 24 * 60 * 60,
    }, **_firestore_call_options())
    return token


def _delete_firestore_refs(references):
    references = list(references)
    database = _firestore_db()
    for offset in range(0, len(references), 400):
        batch = database.batch()
        for reference in references[offset:offset + 400]:
            batch.delete(reference)
        _firestore_call(batch.commit, **_firestore_call_options())


@app.post('/api/account/register')
def account_register():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    email = data.get('email', '').strip().lower() if isinstance(data.get('email'), str) else ''
    password_verifier = data.get('password_verifier', '')
    kdf_salt = data.get('kdf_salt', '')
    if not _valid_account_email(email):
        return jsonify(error='Enter a valid email address'), 400
    if not _valid_verifier(password_verifier):
        return jsonify(error='Invalid password verifier'), 400
    if not isinstance(kdf_salt, str) or not 16 <= len(kdf_salt) <= 128:
        return jsonify(error='Invalid key derivation salt'), 400
    if not _account_attempt_allowed(email):
        return jsonify(error='Too many account attempts. Wait fifteen minutes.'), 429
    account_id = _b64_random(24)
    now = time.time()
    email_ref = _firestore_email_ref(email)
    account_ref = _firestore_account_ref(account_id)
    token = _b64_random(32)
    token_hash = hashlib.sha256(token.encode()).hexdigest()
    session_ref = _firestore_session_ref(token_hash)
    batch = _firestore_db().batch()
    batch.create(email_ref, {
        'account_id': account_id,
        'email': email,
        'password_verifier': password_verifier.lower(),
        'kdf_salt': kdf_salt,
    })
    batch.create(account_ref, {
        'email': email,
        'password_verifier': password_verifier.lower(),
        'kdf_salt': kdf_salt,
        'created_at': now,
    })
    batch.create(session_ref, {
        'account_id': account_id,
        'email': email,
        'kdf_salt': kdf_salt,
        'expires_at': now + 30 * 24 * 60 * 60,
    })
    try:
        _firestore_call(batch.commit, **_firestore_call_options())
    except (AlreadyExists, Conflict):
        return jsonify(error='An account already exists for this email'), 409
    except _FIREBASE_STORAGE_ERRORS:
        raise
    session['rtc_account_token'] = token
    return jsonify(status='registered', account={'id': account_id, 'email': email},
                   kdf_salt=kdf_salt, account_token=token)


@app.get('/api/account/kdf-salt')
def account_kdf_salt():
    email = request.args.get('email', '').strip().lower()
    if not _valid_account_email(email):
        return jsonify(error='Account not found'), 404
    account = _account_by_email(email)
    if not account:
        return jsonify(error='Invalid email or password'), 404
    return jsonify(kdf_salt=account['kdf_salt'])


@app.post('/api/account/login')
def account_login():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    email = data.get('email', '').strip().lower() if isinstance(data.get('email'), str) else ''
    password_verifier = data.get('password_verifier', '')
    if not _valid_account_email(email) or not _valid_verifier(password_verifier):
        return jsonify(error='Invalid email or password'), 401
    if not _account_attempt_allowed(email):
        return jsonify(error='Too many account attempts. Wait fifteen minutes.'), 429
    account = _account_by_email(email)
    if not account or not hmac.compare_digest(
            account['password_verifier'], password_verifier.lower()):
        return jsonify(error='Invalid email or password'), 401
    token = _create_account_session(account)
    session['rtc_account_token'] = token
    return jsonify(status='logged_in', account={'id': account['id'], 'email': email},
                   kdf_salt=account['kdf_salt'], account_token=token)


@app.post('/api/account/logout')
def account_logout():
    account = _account_from_request()
    authorization = request.headers.get('Authorization', '')
    token = authorization.removeprefix('Bearer ').strip() if authorization.startswith('Bearer ') else ''
    if not token:
        token = session.get('rtc_account_token', '')
    if isinstance(token, str) and 32 <= len(token) <= 128:
        token_hash = hashlib.sha256(token.encode()).hexdigest()
        _firestore_call(
            _firestore_session_ref(token_hash).delete, **_firestore_call_options())
    session.pop('rtc_account_token', None)
    return jsonify(status='logged_out' if account else 'already_logged_out')


@app.post('/api/account/sessions/revoke')
def account_revoke_sessions():
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    authorization = request.headers.get('Authorization', '')
    token = authorization.removeprefix('Bearer ').strip() if authorization.startswith('Bearer ') else ''
    if not token:
        token = session.get('rtc_account_token', '')
    current_hash = hashlib.sha256(token.encode()).hexdigest() if isinstance(token, str) else ''
    sessions = _firestore_stream(
        _firestore_db().collection('account_sessions')
        .where(filter=FieldFilter('account_id', '==', account['id'])))
    _delete_firestore_refs(
        snapshot.reference for snapshot in sessions
        if snapshot.reference.id != current_hash)
    return jsonify(status='other_sessions_revoked')


@app.delete('/api/account')
def account_delete():
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    password_verifier = data.get('password_verifier')
    if not _valid_verifier(password_verifier):
        return jsonify(error='Password verification failed'), 401
    account_ref = _firestore_account_ref(account['id'])
    account_snapshot = _firestore_call(
        account_ref.get, **_firestore_call_options())
    account_data = account_snapshot.to_dict() if account_snapshot.exists else None
    if not account_data or not hmac.compare_digest(
            account_data['password_verifier'], password_verifier.lower()):
        return jsonify(error='Password verification failed'), 401
    invitations = _firestore_stream(account_ref.collection('saved_invitations'))
    sessions = _firestore_stream(
        _firestore_db().collection('account_sessions')
        .where(filter=FieldFilter('account_id', '==', account['id'])))
    _delete_firestore_refs(
        [snapshot.reference for snapshot in invitations]
        + [snapshot.reference for snapshot in sessions]
    )
    _firestore_call(
        _firestore_email_ref(account_data['email']).delete, **_firestore_call_options())
    _firestore_call(account_ref.delete, **_firestore_call_options())
    session.pop('rtc_account_token', None)
    return jsonify(status='account_deleted')


@app.get('/api/account/me')
def account_me():
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    return jsonify(account=account)


def _validate_ciphertext(value, maximum):
    if not isinstance(value, str) or not 1 <= len(value) <= maximum:
        return False
    try:
        if not all(character in 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_'
                   for character in value):
            return False
        padded = value + '=' * ((4 - len(value) % 4) % 4)
        decoded = base64.urlsafe_b64decode(padded)
        return 1 <= len(decoded) <= maximum
    except Exception:
        return False


@app.get('/api/account/invitations')
def account_invitations():
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    query = (_firestore_account_ref(account['id'])
             .collection('saved_invitations')
             .order_by('updated_at', direction=firestore.Query.DESCENDING)
             .limit(24))
    rows = [snapshot.to_dict() for snapshot in _firestore_stream(query)]
    return jsonify(invitations=rows)


@app.put('/api/account/invitations')
def account_save_invitation():
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    invitation_id = data.get('invitation_id')
    host_id = data.get('host_id')
    host_name = data.get('host_name')
    ciphertext = data.get('ciphertext')
    nonce = data.get('nonce')
    expires_at = data.get('expires_at')
    if (not isinstance(invitation_id, str) or not 1 <= len(invitation_id) <= 128
            or not isinstance(host_id, str) or not 1 <= len(host_id) <= 128
            or not isinstance(host_name, str) or not 1 <= len(host_name) <= 128
            or not _validate_ciphertext(ciphertext, 8192)
            or not _validate_ciphertext(nonce, 64)):
        return jsonify(error='Invalid saved invitation'), 400
    if expires_at is not None and (not isinstance(expires_at, str) or len(expires_at) > 64):
        return jsonify(error='Invalid invitation expiry'), 400
    invitation = {
        'invitation_id': invitation_id,
        'host_id': host_id,
        'host_name': host_name,
        'expires_at': expires_at,
        'ciphertext': ciphertext,
        'nonce': nonce,
        'updated_at': time.time(),
    }
    invitation_ref = (_firestore_account_ref(account['id'])
                      .collection('saved_invitations')
                      .document(_firebase_document_id(invitation_id)))
    _firestore_call(invitation_ref.set, invitation, **_firestore_call_options())
    return jsonify(status='saved')


@app.delete('/api/account/invitations/<invitation_id>')
def account_delete_invitation(invitation_id):
    account = _account_from_request()
    if not account:
        return jsonify(error='Not logged in'), 401
    if len(invitation_id) > 128:
        return jsonify(error='Invalid invitation'), 400
    invitation_ref = (_firestore_account_ref(account['id'])
                      .collection('saved_invitations')
                      .document(_firebase_document_id(invitation_id)))
    _firestore_call(invitation_ref.delete, **_firestore_call_options())
    return jsonify(status='deleted')


@app.post('/api/opaque/start')
def opaque_login_start():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    if not _owned_socket(data):
        return jsonify(error='Browser socket is not owned by this session. Reload the page.'), 403
    host_id = data.get('host_id')
    invitation_id = data.get('invitation_id')
    start_request = data.get('start_login_request')
    if not _text(host_id, 128) or not _text(invitation_id, 128):
        return jsonify(error='Host and invitation are required'), 400
    if not _text(start_request, 64 * 1024):
        return jsonify(error='Invalid OPAQUE login request'), 400

    browser_sid = data['socket_id']
    now = time.monotonic()
    rtc_settings = _rtc_config()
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
        if browser_sid in browser_sessions:
            return jsonify(error='End the existing session before reconnecting'), 409
        current = {
            'host_id': host_id, 'host_sid': host['sid'], 'browser_sid': browser_sid,
            'session_id': secrets.token_urlsafe(24), 'authorized': False, 'protocol': 'opaque',
            'connect_event': threading.Event(), 'connect_result': None,
            'challenge_event': threading.Event(), 'challenge_result': None,
            'offer_count': 0, 'candidate_counts': {'host': 0, 'browser': 0},
        }
        browser_sessions[browser_sid] = current
        socketio.emit('opaque_login_start', dict(
            _envelope(current), invitation_id=invitation_id,
            start_login_request=start_request, rtc_config=rtc_settings,
        ), to=host['sid'])

    if not current['challenge_event'].wait(timeout=HOST_RESPONSE_TIMEOUT):
        _finish_session(browser_sid, 'host_timeout', current)
        return jsonify(error='Host did not respond'), 504
    with state_lock:
        if current['challenge_result'] == 'unavailable':
            return jsonify(error='Session ended before the host responded'), 503
        if current['challenge_result'] != 'ready':
            return jsonify(error='Invitation could not be authenticated'), 401
        if browser_sessions.get(browser_sid) is not current:
            return jsonify(error='Session ended before the host responded'), 503
        return jsonify(
            status='challenge_ready',
            **_envelope(current),
            login_response=current['login_response'],
        )


@app.get('/api/relay/lookup/<relay_code>')
def relay_lookup(relay_code):
    if len(relay_code) != 12 or not all('0' <= character <= '9' for character in relay_code):
        return jsonify(error='Enter a 12-digit PC ID.'), 400
    now = time.monotonic()
    remote_address = request.remote_addr or 'unknown'
    with state_lock:
        for key, bucket in list(relay_lookup_attempts.items()):
            if now - bucket[0] >= 60:
                relay_lookup_attempts.pop(key, None)
        bucket = relay_lookup_attempts.get(remote_address)
        if bucket is None and len(relay_lookup_attempts) < 4096:
            bucket = relay_lookup_attempts[remote_address] = [now, 0]
        if bucket is None or bucket[1] >= RELAY_LOOKUPS_PER_MINUTE:
            return jsonify(error='Too many PC ID lookups. Wait one minute.'), 429, {'Retry-After': '60'}
        bucket[1] += 1
        host_id = relay_code_hosts.get(relay_code)
        host = registered_hosts.get(host_id) if host_id else None
        if (not host or host['sid'] not in active_socket_ids
                or host.get('relay_code') != relay_code
                or not host.get('server_public_key')):
            return jsonify(error='PC is not online or its ID has expired.'), 404
        return jsonify(
            relay_code=relay_code,
            host_id=host_id,
            host_name=host['host_name'],
            server_public_key=host['server_public_key'],
        )


@app.post('/api/opaque/finish')
def opaque_login_finish():
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify(error='Invalid JSON object'), 400
    if not _owned_socket(data):
        return jsonify(error='Browser socket is not owned by this session'), 403
    finish_request = data.get('finish_login_request')
    session_id = data.get('session_id')
    if not _text(finish_request, 64 * 1024) or not _text(session_id, 128):
        return jsonify(error='Invalid OPAQUE login proof'), 400
    browser_sid = data['socket_id']
    with state_lock:
        current = browser_sessions.get(browser_sid)
        if (current is None or current['protocol'] != 'opaque'
                or current['session_id'] != session_id or current['challenge_result'] != 'ready'):
            return jsonify(error='No matching OPAQUE login is pending'), 409
        host = registered_hosts.get(current['host_id'])
        if not host or host['sid'] != current['host_sid'] or host['sid'] not in active_socket_ids:
            _finish_session(browser_sid, 'host_disconnected', current)
            return jsonify(error='Host is no longer available'), 503
        socketio.emit('opaque_login_finish', dict(
            _envelope(current), finish_login_request=finish_request,
        ), to=current['host_sid'])

    if not current['connect_event'].wait(timeout=HOST_RESPONSE_TIMEOUT):
        _finish_session(browser_sid, 'host_timeout', current)
        return jsonify(error='Host did not complete the login'), 504
    with state_lock:
        result = current['connect_result']
        if result == 'denied':
            return jsonify(error='Invitation or host password was incorrect, or the owner denied the request'), 401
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
        owner = auth.get('browser_token') if isinstance(auth, dict) else None
        if _text(owner, 128):
            socket_owners[request.sid] = owner
        elif session.get('browser_owner'):
            socket_owners[request.sid] = session['browser_owner']


@socketio.on('register_host')
def handle_register_host(data):
    if not isinstance(data, dict) or not _text(data.get('host_id'), 128):
        return {'error': 'host_id is required (maximum 128 characters)'}
    host_name = data.get('host_name')
    public_key = data.get('server_public_key')
    has_host_metadata = host_name is not None or public_key is not None
    valid_public_key = (
        isinstance(public_key, str) and len(public_key) == 43
        and all(character in 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_' for character in public_key)
    )
    if has_host_metadata and (not _text(host_name, 128) or not valid_public_key):
        return {'error': 'host_name and a valid server_public_key are required'}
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
        if existing:
            response = {'status': 'registered', 'host_id': host_id}
            if existing.get('relay_code'):
                response['relay_code'] = existing['relay_code']
            return response
        host = {'sid': request.sid}
        if has_host_metadata:
            relay_code = _new_relay_code()
            host.update({
                'relay_code': relay_code,
                'host_name': host_name,
                'server_public_key': public_key,
            })
            relay_code_hosts[relay_code] = host_id
        registered_hosts[host_id] = host
        host_socket_ids[request.sid] = host_id
    response = {'status': 'registered', 'host_id': host_id}
    if host.get('relay_code'):
        response['relay_code'] = host['relay_code']
    return response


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


@socketio.on('opaque_login_response')
def handle_opaque_login_response(data):
    with state_lock:
        current = _signal_session(data, 'host', authorized=False)
        if (current is None or current.get('protocol') != 'opaque'
                or current['challenge_result'] is not None):
            return {'error': 'No matching OPAQUE challenge is pending'}
        login_response = data.get('login_response')
        if not _text(login_response, 64 * 1024):
            return {'error': 'Invalid OPAQUE login response'}
        current['login_response'] = login_response
        current['challenge_result'] = 'ready'
        current['challenge_event'].set()
    return {'status': 'ok'}


@socketio.on('session_denied')
def handle_session_denied(data):
    with state_lock:
        current = _signal_session(data, 'host', authorized=False)
        if current is None or current['connect_result'] is not None:
            return {'error': 'No matching pending session'}
        browser_sessions.pop(current['browser_sid'])
        current['connect_result'] = 'denied'
        current['challenge_result'] = 'denied'
        challenge_event = current.get('challenge_event')
        if challenge_event is not None:
            challenge_event.set()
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
        authentication_tag = data.get('auth_tag')
        if current.get('protocol') == 'opaque':
            if not isinstance(authentication_tag, str) or len(authentication_tag) != 43:
                return {'error': 'Authenticated signaling is required'}
        elif authentication_tag is not None and not _text(authentication_tag, 64):
            return {'error': 'Invalid signaling authentication tag'}
        if field == 'offer':
            if current['offer_count'] >= 8:
                return {'error': 'Offer limit exceeded; reconnect'}
            current['offer_count'] += 1
            current['candidate_counts'] = {'host': 0, 'browser': 0}
        target = current['host_sid'] if sender == 'browser' else current['browser_sid']
        payload = dict(_envelope(current), **{field: description})
        if authentication_tag is not None:
            payload['auth_tag'] = authentication_tag
        socketio.emit(event, payload, to=target)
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
            host = registered_hosts.pop(host_id, None)
            if host and host.get('relay_code'):
                relay_code_hosts.pop(host['relay_code'], None)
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
