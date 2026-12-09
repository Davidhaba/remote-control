# Relay deployment and protocol

The relay serves the browser page, keeps host registrations private, and forwards invitation-authentication and WebRTC signaling messages. Screen video, audio, and keyboard/mouse data go directly between browser and host over WebRTC. If NAT/firewalls prevent a direct connection, a TURN server from the ICE configuration carries encrypted WebRTC traffic. The HTTP relay is not a video transport.

## Local launch

Install Python 3.13 or 3.14 and the pinned relay dependencies:

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements_web_server.txt
.\.venv\Scripts\python.exe web_server.py
```

Open `http://127.0.0.1:5000`. Start the native host against that same relay URL. The server binds to `0.0.0.0` by default and uses gevent when installed. Set `HOST=127.0.0.1` for access only from this PC. To specify the address and port:

```powershell
$env:HOST = '0.0.0.0'
$env:PORT = '5000'
.\.venv\Scripts\python.exe web_server.py
```

Allow the chosen port in your firewall only for the intended network. Use HTTPS for Internet access. The relay forwards OPAQUE challenge/proof messages and signaling, but long invitation secrets are not sent to it. Hosts are not enumerated: an online host can be resolved only by its temporary 12-digit PC ID, which the relay removes when that host's socket disconnects. The ID provides a temporary direct path that still requires the host password and owner approval; it does not expose or alter saved invitations.

The host invitation manager permits HTTP origins only for loopback addresses such as `127.0.0.1` or `localhost`. Use HTTPS for a client page reached through a LAN address: the invitation is a bearer credential, and an unencrypted HTTP page can be intercepted or replaced.

## Production process

Run **exactly one process / replica**, behind a TLS reverse proxy. With the pinned dependencies, the direct entry point uses gevent and handles SIGINT/SIGTERM shutdown:

```sh
python -m pip install -r requirements_web_server.txt
RTC_ASYNC_MODE=gevent python web_server.py
```

`HOST` and `PORT` apply to both direct startup modes. `RTC_ASYNC_MODE` accepts `auto` (default, gevent if installed), `gevent`, or `threading`. Monkey-patching runs before Flask, threading and networking imports. An explicitly requested but unavailable gevent backend fails at startup; bind/startup errors are not hidden. The requirements include `gevent-websocket`; if it is absent, direct gevent startup can use `simple-websocket`.

Alternatively, use the matching gevent WebSocket worker on Linux:

```sh
RTC_ASYNC_MODE=gevent gunicorn -k geventwebsocket.gunicorn.workers.GeventWebSocketWorker --workers 1 --bind 0.0.0.0:5000 --timeout 120 web_server:app
```

For a threaded Gunicorn process, explicitly select threading so installing gevent does not switch the application's concurrency backend:

```sh
python -m pip install -r requirements_web_server.txt
RTC_ASYNC_MODE=threading gunicorn --worker-class gthread --workers 1 --threads 100 --bind 0.0.0.0:5000 --timeout 120 web_server:app
```

Use your platform's assigned port instead of `5000` when applicable. On Render, `python web_server.py` reads the assigned `PORT`; keep one instance. Do not use `--preload` or add workers/replicas: host registration, browser ownership, pending authentication, and routing are held in this process's memory. Scaling requires a coordinated state/routing design; adding a Socket.IO message queue alone does not replace these dictionaries. A process restart ends current sessions; both peers must reconnect. Direct threading startup uses Flask's development server and is not intended for production.

Forward WebSocket upgrade headers and disable proxy buffering for `/socket.io/`. Give that route a read timeout longer than 45 seconds. Example nginx location inside an existing HTTPS server:

```nginx
location / {
    proxy_pass http://127.0.0.1:5000;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-Host $host;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_buffering off;
    proxy_read_timeout 120s;
}
```

Set `RTC_TRUST_PROXY=1` only behind exactly one trusted proxy which overwrites those headers and blocks direct backend access. Otherwise an attacker could spoof the client address or origin. Set `RTC_SECURE_COOKIES=1` with HTTPS. Set a long, random `RTC_SECRET_KEY` in deployment secrets; without it, the relay generates a secret per start, invalidating old browser cookies on restart. `/healthz` returns `{"status":"ok"}` for readiness checks.

The page, HTTP APIs, and browser Socket.IO endpoint must share one origin. The relay uses same-origin Socket.IO protection, JSON-only POSTs, origin checks, and signed HttpOnly/SameSite=Strict cookies. Wildcard browser CORS is intentionally not enabled.

### Independent static client origin

The browser client can be built as a static site hosted separately from the relay:

```powershell
python tools/build_client.py --relay https://relay.example.com --output .build/client
```

Publish the contents of `.build/client` at a dedicated HTTPS origin controlled by the client publisher, then set `RTC_CLIENT_ORIGIN` on the relay to that exact origin (scheme and host, with an optional port; no path or query). When configured, `/` redirects to the static client. The relay adds CORS permission only for its configured origins and supports browser ownership via an ephemeral per-page token, so cross-origin requests do not depend on third-party cookies. The token associates API calls with their Socket.IO connection; it is not host authorization.

Use this deployment when the relay operator must not control the browser code. The invitation includes the host's pinned public key; the browser verifies it before completing OPAQUE authentication. The peers authenticate SDP descriptions with the OPAQUE session key so a relay cannot silently substitute WebRTC fingerprints. The static client origin and its publishing account remain trusted. A relay can still deny service, and an invitation link/code is a bearer credential: share it privately and revoke it if exposed.

### Public origin behind HTTPS proxies

Set `RTC_PUBLIC_ORIGIN=https://relay.example.com` to the exact public website origin (no path or query) when HTTPS terminates at a reverse proxy. Both HTTP API and Socket.IO origin checks use this configured value, even if the backend receives HTTP. On Render, the default is automatically taken from `RENDER_EXTERNAL_URL` when `RENDER=true`; a custom domain can override it with `RTC_PUBLIC_ORIGIN`. These are [Render-provided environment variables](https://render.com/docs/environment-variables).

Without a configured public origin, HTTP API checks compare against the request URL, including the proxy corrections enabled by `RTC_TRUST_PROXY`. An `Origin is not allowed` error behind HTTPS termination usually indicates that the public HTTPS origin is being compared with an internal HTTP URL. Configure the public origin instead of allowing all origins. Changing this setting requires a relay restart, not a host rebuild.

## ICE / TURN configuration

`GET /api/rtc-config` returns the browser-compatible object `{"iceServers":[...]}` with `Cache-Control: no-store`. The relay includes this object as `rtc_config` in each `opaque_login_start` message to a host. Both peers receive the same configuration. The default list in `web_server.py` contains seven Google and Metered URLs, with static Metered credentials on each TURN entry:

- `stun:stun.l.google.com:19302`
- `stun:stun1.l.google.com:19302`
- `stun:stun.relay.metered.ca:80`
- `turn:standard.relay.metered.ca:80`
- `turn:standard.relay.metered.ca:80?transport=tcp`
- `turn:standard.relay.metered.ca:443`
- `turns:standard.relay.metered.ca:443?transport=tcp`

STUN discovers candidates for direct connections; TURN relays encrypted media when direct connectivity fails. Listing an endpoint does not guarantee service availability or quota. An explicit `RTC_ICE_SERVERS` environment variable overrides the entire default list. Independent deployments should configure their own TURN service and credentials.

| Variable | Meaning |
| --- | --- |
| `RTC_ICE_SERVERS` | JSON array of RTCIceServer objects replacing the entire default Google/Metered list. Set `[]` for LAN-only host candidates. |
| `RTC_TURN_URLS` | Optional comma-separated TURN URLs, appended to the above array. Example: `turn:turn.example.com:3478?transport=udp,turns:turn.example.com:5349?transport=tcp`. |
| `RTC_TURN_SHARED_SECRET` | Shared secret matching a TURN server's REST/HMAC authentication configuration. Generates random usernames and credentials expiring in one hour. Preferred over fixed credentials. |
| `RTC_TURN_USERNAME` / `RTC_TURN_PASSWORD` | Alternative static credentials when a shared secret is unavailable. Both required when TURN URLs are set without a shared secret. |

Supply actual TURN service URLs and secrets; example domains above are placeholders. UDP gives the best opportunity for low latency, while TURN/TLS is useful on restrictive networks. Both browser and native host use the same server configuration. No TURN server is installed or operated by the relay itself.

The configuration endpoint is intentionally public so native hosts can read it without browser cookies. Anyone able to access the relay can obtain its TURN credentials. With public deployment, apply TURN bandwidth/connection quotas and protect access to the relay if it is only for your devices. Temporary credentials reduce exposure but do not constitute an access-control system. Long-running sessions may need reconnection when a TURN service rejects expired credentials.

## Host registration and ownership

Hosts connect to `/socket.io/?EIO=4&transport=websocket` using Socket.IO protocol version 4 / Engine.IO 4. Native clients need no browser cookie and should omit the `Origin` header. Register using:

```json
{"host_id":"office-pc","name":"Office PC","hostname":"office-pc","registration_token":"optional deployment token"}
```

`register_host` acknowledges with `{"status":"registered","host_id":"office-pc"}` or `{"error":"..."}`. A socket can own only one host ID. An online host ID cannot be replaced by another socket. Set `RTC_HOST_REGISTRATION_TOKEN` to require the `registration_token` field and restrict host registrations. This token controls host registration; invitations independently authorize remote sessions. Host identity is not permanently reserved after disconnect. Host IDs and names are not returned by a public listing endpoint.

## Session protocol

1. The browser loads the page and opens Socket.IO. Its signed ownership cookie (or the cross-origin client token) binds HTTP requests to that live browser socket.
2. The browser POSTs `/api/opaque/start` with `{host_id,invitation_id,socket_id,start_login_request}`. The relay rate-limits attempts and forwards the OPAQUE request to that host with an unpredictable `session_id` and `rtc_config`. The relay does not receive the invitation code.
3. The host checks that the invitation is active and starts OPAQUE authentication. It returns `opaque_login_response` to the relay, which returns the login response and session envelope to the browser. The browser compares the host public key with the key pinned in the invitation before continuing.
4. The browser POSTs `/api/opaque/finish` with `{socket_id,session_id,finish_login_request}`. The host verifies the OPAQUE proof, checks the invitation again, and (by default) asks the owner to approve each connection. The host then sends `session_ready`; only that host socket can authorize the request.
5. Once authorized, the browser creates its offer and each peer authenticates SDP with the OPAQUE-derived session key. The relay checks for a well-formed authentication tag and routes offers, answers, and ICE only between the authorized peer sockets. The peers verify SDP authentication; this prevents an untrusted relay from silently substituting DTLS fingerprints. Session messages carry the `{browser_sid,host_id,session_id}` envelope.
6. POST `/api/disconnect` with `{socket_id,session_id}` to end a session. Closing either socket releases the session and notifies its peer. Pending authentication calls are woken on denial/disconnect or time out after 40 seconds.

An invitation link or code contains a random high-entropy secret and the host's pinned public key. It is valid for first acceptance for 24 hours from creation, unless revoked earlier. Reusable invitations remain active until revoked. A one-time invitation permits reconnection for five minutes after the session disconnects; after that, create a new invitation. Owner approval is enabled by default and applies to every connection until changed on the host. Revoking an invitation blocks future logins and ends any active session authorized by that invitation.

Signals with missing/wrong nonces, wrong peer sockets, conflicting host IDs, or expired sessions are rejected. Session descriptions are capped at 96 KiB, ICE candidate strings at 8 KiB, and Socket.IO messages at 128 KiB. Each connection allows eight offers and 256 candidates per peer per negotiation. These limits apply to signaling only; WebRTC media and control never pass through this queue.

Legacy Python hosts do not implement the session nonce required by this protocol. Use compatible versions of the native host, browser client, and relay.

## Optional cloud accounts

The browser can create or sign in to an account and save encrypted invitations in SQLite:

- `POST /api/account/register` creates an account from an email, PBKDF2 password verifier, and client KDF salt.
- `GET /api/account/kdf-salt?email=...` returns the account salt needed for sign-in derivation.
- `POST /api/account/login` creates a 30-day bearer session.
- `GET /api/account/me` validates the bearer session or same-origin Flask cookie.
- `GET /api/account/invitations`, `PUT /api/account/invitations`, and `DELETE /api/account/invitations/<id>` manage encrypted saved PCs.
- `POST /api/account/sessions/revoke` revokes every other account bearer session while keeping the current browser session.
- `DELETE /api/account` deletes the account and all saved PCs after password-verifier confirmation.

Account registration and login attempts are limited to 12 attempts per email/address pair in 15 minutes. The SQLite database stores session token hashes, never bearer tokens.

The browser derives separate verifier and AES-GCM keys with PBKDF2-SHA256 (310,000 iterations). It encrypts the invitation token before `PUT`; the relay stores ciphertext and nonce but never the plaintext invitation or browser-derived AES key. Account passwords are not sent to the relay.

Set `RTC_ACCOUNT_DB` to a writable persistent SQLite path. The default is `remote-control-accounts.sqlite3` beside `web_server.py`. Production deployments need HTTPS, persistent storage, database backups, and one process/replica. Bearer sessions expire after 30 days. A relay process restart does not invalidate SQLite account sessions, unlike the ephemeral browser-owner cookie.

## Download and checks

Downloads use HTTP 302 redirects to GitHub Releases; the relay does not store or proxy the binaries. Redirects use `Cache-Control: no-store`.

| Relay endpoint | Default GitHub asset |
| --- | --- |
| `/download/RemoteControlHost.zip` | `Davidhaba/remote-control`, tag `latest`, asset `RemoteControlHost.zip` |
| `/download/RemoteControlCertificate.crt` | `Davidhaba/remote-control`, tag `certificate`, asset `RemoteControlCertificate.crt` |
| `/download/RemoteControlHost.exe` | Compatibility redirect to the ZIP endpoint |

The tag named `latest` is intentional; it is different from GitHub's `/releases/latest/download/` alias, which could pick a certificate-only release. Publish the ZIP with its stable asset name. A combined archive contains `RemoteControlHost_win64.exe` in its main folder and `x86/RemoteControlHost_win32.exe`, each with its matching FFmpeg. Both EXEs share the version/build number and signing certificate. Publish the matching public CRT under the `certificate` tag. Both tags/assets must exist in a public repository for unauthenticated downloads. This build does not upload assets automatically.

Override destinations with `RTC_HOST_DOWNLOAD_URL` and `RTC_CERTIFICATE_DOWNLOAD_URL` (absolute HTTPS URLs). The website's **How to start** dialog links to both relay download routes. Certificate installation is optional; a self-signed certificate does not guarantee SmartScreen or antivirus approval.

Run the relay's authorization, routing, rate-limit, timeout, lifecycle, ICE, and download tests:

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests -p test_relay.py -v
```

The OPAQUE interoperability test checks that the pinned browser client and native helper can
authenticate a host-created invitation and agree on a session key. It requires Rust with the
`x86_64-pc-windows-msvc` target and an installed Chrome or Edge browser:

```powershell
cargo build --manifest-path native\OpaqueServer\Cargo.toml --target x86_64-pc-windows-msvc
python tests\test_opaque_interop.py
```

The end-to-end test additionally exercises a real Chromium, relay, and native host connection, including
video, control-channel input acknowledgement, and reconnect with the same one-time invitation. It requires
the Windows native build, the x64 OPAQUE helper (the test copies it beside the host), and Chrome/Chromium.
Keep the relay and client assets on compatible versions.

Threaded deployment follows the [Flask-SocketIO deployment documentation](https://flask-socketio.readthedocs.io/en/latest/deployment.html). Dependency release information: [Flask](https://pypi.org/project/Flask/), [Flask-SocketIO](https://pypi.org/project/Flask-SocketIO/), [simple-websocket](https://pypi.org/project/simple-websocket/), [Gunicorn](https://pypi.org/project/gunicorn/).
