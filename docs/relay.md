# Relay deployment and protocol

The relay serves the browser page, discovers online hosts, verifies which sockets belong to a session, and exchanges SDP/ICE. Screen video, audio, and keyboard/mouse data go directly between browser and host over WebRTC. If NAT/firewalls prevent a direct connection, a TURN server from the ICE configuration carries encrypted WebRTC traffic. The HTTP relay is not a video transport.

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

Allow the chosen port in your firewall only for the intended network. Use HTTPS for Internet access; the session password is submitted to the relay and forwarded to the host, so the relay operator and TLS endpoint must be trusted. Passwords are not stored in relay session state or logged by this application.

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

Use your platform's assigned port instead of `5000` when applicable. On Render, `python web_server.py` reads the assigned `PORT`; keep one instance. Do not use `--preload` or add workers/replicas: discovery, ownership, pending authentication, and routing are held in this process's memory. Scaling requires a coordinated state/routing design; adding a Socket.IO message queue alone does not replace these dictionaries. A process restart ends current sessions; both peers must reconnect. Direct threading startup uses Flask's development server and is not intended for production.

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

### Public origin behind HTTPS proxies

Set `RTC_PUBLIC_ORIGIN=https://relay.example.com` to the exact public website origin (no path or query) when HTTPS terminates at a reverse proxy. Both HTTP API and Socket.IO origin checks use this configured value, even if the backend receives HTTP. On Render, the default is automatically taken from `RENDER_EXTERNAL_URL` when `RENDER=true`; a custom domain can override it with `RTC_PUBLIC_ORIGIN`. These are [Render-provided environment variables](https://render.com/docs/environment-variables).

Without a configured public origin, HTTP API checks compare against the request URL, including the proxy corrections enabled by `RTC_TRUST_PROXY`. An `Origin is not allowed` error behind HTTPS termination usually indicates that the public HTTPS origin is being compared with an internal HTTP URL. Configure the public origin instead of allowing all origins. Changing this setting requires a relay restart, not a host rebuild.

## ICE / TURN configuration

`GET /api/rtc-config` returns the browser-compatible object `{"iceServers":[...]}` with `Cache-Control: no-store`. The relay also includes that object as `rtc_config` in every host `request_session`. Both peers receive the same configuration. The default list in `web_server.py` contains seven Google and Metered URLs, with static Metered credentials on each TURN entry:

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

`register_host` acknowledges with `{"status":"registered","host_id":"office-pc"}` or `{"error":"..."}`. A socket can own only one host ID. An online host ID cannot be replaced by another socket. Set `RTC_HOST_REGISTRATION_TOKEN` to require the `registration_token` field and restrict host registrations. This optional shared token is distinct from the password used to authorize a remote-control session. Host identity is not permanently reserved after disconnect; choose trusted hosts and deployment access controls accordingly.

The discovery endpoint intentionally lists online host IDs/names publicly to users of the relay. Disconnected hosts are removed immediately, and their pending/active sessions are ended immediately. There is no misleading minute-long online grace period.

## Session protocol

1. The browser loads `/`, establishing its signed ownership cookie, and opens Socket.IO with that same cookie.
2. It POSTs `/api/connect` with `{host_id,socket_id,password}`. The relay verifies that the caller owns the live browser socket, limits connection attempts to 12 per minute per client-address/host pair, and rejects overlapping sessions for the same socket.
3. The relay generates an unpredictable `session_id` and sends `request_session` to the selected host with `{browser_sid,host_id,session_id,password,rtc_config}`. The host must verify the password before replying.
4. The host sends `session_ready` or `session_denied`, echoing `{browser_sid,host_id,session_id}`. Only that host socket can authorize the request. Successful HTTP responses and the browser `session_ready` event include the same envelope. The browser stores this nonce before creating its offer.
5. Every `webrtc_offer`, `webrtc_answer`, `webrtc_candidate`, and `session_ended` message must include that envelope. Offers carry `offer:{type:"offer",sdp:"..."}`; answers carry `answer:{type:"answer",sdp:"..."}`; ICE messages carry a standard `candidate` object (or `null` for end-of-candidates). Browser-to-host offers and host-to-browser answers only route after authorization. ICE direction derives from the actual sender; payload `target` never grants routing permission.
6. POST `/api/disconnect` with `{socket_id,session_id}` to end a session. The nonce is optional for older HTTP callers, but including it prevents delayed requests from cancelling a replacement session. Closing either socket releases the session and notifies its peer. Pending HTTP calls are woken immediately on denial/disconnect and otherwise time out after 15 seconds.

Signals with missing/wrong nonces, wrong peer sockets, conflicting host IDs, or expired sessions are rejected. Session descriptions are capped at 96 KiB, ICE candidate strings at 8 KiB, and Socket.IO messages at 128 KiB. Each connection allows eight offers and 256 candidates per peer per negotiation. These limits apply to signaling only; WebRTC media and control never pass through this queue.

Legacy Python hosts do not implement the session nonce required by this protocol. Use compatible versions of the native host, browser client, and relay.

## Download and checks

Downloads use HTTP 302 redirects to GitHub Releases; the relay does not store or proxy the binaries. Redirects use `Cache-Control: no-store`.

| Relay endpoint | Default GitHub asset |
| --- | --- |
| `/download/RemoteControlHost.zip` | `Davidhaba/remote-control`, tag `latest`, asset `RemoteControlHost.zip` |
| `/download/RemoteControlCertificate.crt` | `Davidhaba/remote-control`, tag `certificate`, asset `RemoteControlCertificate.crt` |
| `/download/RemoteControlHost.exe` | Compatibility redirect to the ZIP endpoint |

The tag named `latest` is intentional; it is different from GitHub's `/releases/latest/download/` alias, which could pick a certificate-only release. Publish the ZIP with its stable asset name; the EXE **inside** it includes the version/build number. Publish the public CRT matching the EXE's signing certificate under the `certificate` tag. Both tags/assets must exist in a public repository for unauthenticated downloads. This build does not upload assets automatically.

Override destinations with `RTC_HOST_DOWNLOAD_URL` and `RTC_CERTIFICATE_DOWNLOAD_URL` (absolute HTTPS URLs). The website's **How to start** dialog links to both relay download routes. Certificate installation is optional; a self-signed certificate does not guarantee SmartScreen or antivirus approval.

Run the relay's authorization, routing, rate-limit, timeout, lifecycle, ICE, and download tests:

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests -p test_relay.py -v
```

Threaded deployment follows the [Flask-SocketIO deployment documentation](https://flask-socketio.readthedocs.io/en/latest/deployment.html). Dependency release information: [Flask](https://pypi.org/project/Flask/), [Flask-SocketIO](https://pypi.org/project/Flask-SocketIO/), [simple-websocket](https://pypi.org/project/simple-websocket/), [Gunicorn](https://pypi.org/project/gunicorn/).
