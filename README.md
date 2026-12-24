# Remote Control

Control a Windows PC from a desktop or mobile browser. Remote Control combines a C#/.NET host, a Python signaling relay, and a WebRTC browser client. FFmpeg captures and encodes the screen as H.264; system audio uses Opus.

The relay serves the website and exchanges invitation-authentication and WebRTC signaling messages. Hosts are not publicly listed; a temporary 12-digit PC ID can find one host while it is connected. Screen video, audio, and input travel over WebRTC, directly between peers when possible or through a TURN server when required.

## Features

- H.264 screen streaming with Desktop Duplication capture and hardware encoding through NVENC, QSV, AMF, or Media Foundation, depending on hardware and drivers. Software x264 is available as a fallback.
- Separate data channels for mouse movement and reliable keyboard/button events, with automatic release of held inputs on disconnect.
- Native Windows cursor appearance is sent separately from video and positioned locally by the browser, avoiding duplicate cursors and video-encoding latency.
- Physical keyboard input, Unicode text, mouse dragging, and touch controls.
- Windows system audio through WASAPI and Opus.
- Adjustable quality, frame rate, and bitrate, with packet recovery and network adaptation.
- Browser statistics for decoded FPS, bitrate, round-trip time, packet loss, jitter, and video buffering.
- Portable Windows releases with the .NET runtime and FFmpeg included.

## Quick start

The host targets Windows 10 or later. Releases can include x64 and x86 hosts in one archive; use the executable matching the Windows architecture. The controller needs a browser with WebRTC support.

1. Open the [default relay website](https://remote-control-jsz3.onrender.com), or use a self-hosted relay.
2. On the PC to control, download `RemoteControlHost.zip` from **How to start** or the [host release](https://github.com/Davidhaba/remote-control/releases/tag/latest).
3. Extract the entire ZIP. On 64-bit Windows, run `RemoteControlHost_win64.exe` inside `RemoteControlHost`. On 32-bit Windows, open `x86` and run `RemoteControlHost_win32.exe`. Keep each host beside its matching `ffmpeg.exe` and any included DLLs; FFmpeg is required for screen capture and encoding.
4. In the host window, note the generated connection password (or set one with `--password`). When connected to the relay, the window and tray menu show a temporary 12-digit PC ID for manual lookup. For long-term access, choose **Manage invitations** and create a named one-time or reusable invitation; you can rename it later in **Edit settings**. Its link uses the host's configured relay URL, so no separate browser-page URL is needed. Share the link and password separately.
5. Open the same relay website and enter either the invitation or the temporary PC ID, then enter the host password. The PC ID only locates the online host; it expires when the host disconnects from the relay. An unused invitation must be accepted within 24 hours. Once accepted, reusable invitations remain valid until revoked; one-time invitations have only a short reconnect window after disconnect. Each invitation can require host approval; the owner can choose **Always allow** for that invitation. Use **Controls** to adjust streaming settings or enable system audio playback.

After a successful connection, the browser can save the invitation on this device for quick reuse. It is stored in browser local storage; it is a bearer credential and must not be left in a shared browser profile.

An optional account can sync saved PCs through the relay. Firestore is the only server-side account store: account records, email lookup indexes, bearer-session hashes, and AES-GCM-encrypted invitations are written there; the relay does not use a local account database. The browser derives a PBKDF2 verifier and AES-GCM key, so the raw account password, invitation token, and encryption key are not sent to the relay. Firestore stores the verifier and KDF salt. After sign-in, the browser keeps a non-extractable encryption key in IndexedDB keyed by the stable account ID, so saved PCs restore without another account-password prompt; connecting still requires the host's password. The key and active session token remain browser-local, are removed on sign-out, and must be established by signing in on each new browser. Anyone with access to the signed-in browser profile can use its saved PCs.

The relay loads Firebase Admin SDK credentials from the project-root `.env` using `python-dotenv`; variables set by the hosting environment take precedence. Store the service-account JSON as a one-item array in the single `FIREBASE_SERVICE_ACCOUNT_JSON` variable. `.env` is excluded by `.gitignore`; keep it private and never commit or share it. Deployments can set `FIREBASE_SERVICE_ACCOUNT_JSON` as an environment secret. Set `FIREBASE_SERVICE_ACCOUNT_FILE` explicitly to use a JSON key file instead. Create a Cloud Firestore database and apply the rules and IAM guidance in [Firestore account setup](docs/relay.md#firestore-account-storage). If credentials are missing or Firestore is unavailable, account APIs return an error instead of falling back to local storage.

The account dialog can revoke other Firestore-backed sessions and delete an account after password-verifier confirmation. Login and registration attempts are rate-limited. Existing SQLite account files are no longer read or updated; they are left untouched and are not automatically migrated.

Keep the host running during the session. The host window and tray icon appear by default. Closing the window hides it but keeps the host running; use **Exit host** in the window or **Exit** in the tray menu to stop sharing. Python and a separate .NET installation are not required to run the portable host.

Releases use a self-signed `Remote Control Server` certificate. The website provides the public certificate and installation instructions. Installing it is optional; trusting a self-signed certificate does not guarantee that SmartScreen or antivirus warnings will disappear.

## Host options

Run the downloaded executable with `--help` for usage:

```powershell
.\RemoteControlHost_win64.exe --relay https://relay.example.com --id office-pc
```

| Option | Purpose |
| --- | --- |
| `--relay URL` | Relay address. Defaults to `RELAY_URL`, or `https://remote-control-jsz3.onrender.com`. |
| `--id ID` | Host identifier; defaults to the computer name. |
| `--password TEXT` | Host connection password. Defaults to a cryptographically random password generated at startup and shown in the host window. Custom passwords must be 12–128 characters and contain no control characters. |
| `--debug` | Enable detailed diagnostic logging in log files. Without it, only startup, session status, and errors are logged. |
| `--no-window` | Keep the tray icon but hide the host dashboard at startup. Open it later from the tray menu. |
| `--no-tray` | Disable both the host window and Windows tray icon. |
| `--encoder NAME` | `auto`, `nvenc`, `qsv`, `amf`, `mf`, or `software`. Default: `auto`. |
| `--ffmpeg PATH` | Path to FFmpeg. Defaults to `ffmpeg.exe` beside the host, then the system PATH. |
| `--fps 15\|30\|60` | Initial frame rate. Default: `60`. |
| `--bitrate KBPS` | Initial bitrate from `500` to `50000` Kbps. Default: `8000`. |
| `--no-audio` / `--audio` | Disable or enable system audio capture. |
| `--diagnose` | Probe local screen capture and encoders, then exit without connecting to a relay. |
| `--opaque-info` | Create or verify the local OPAQUE host identity and print its public-key fingerprint. |
| `--test-source` | Use synthetic video and disable Windows input injection. Audio defaults to off in this mode. |
| `--allow-insecure` | Permit an HTTP relay outside loopback for trusted test networks. |
| `--help` | Display command-line help. |

With `--no-tray`, there is no invitation-management or owner-approval UI. A host started this way can use pre-created invitations only when their per-invitation approval setting allows it. `--no-window` keeps the tray icon and all tray actions available while hiding only the dashboard at startup.

The host creates a stable OPAQUE identity on first launch and protects its private setup with Windows DPAPI
for the current Windows user. Invitation codes are random, high-entropy secrets; OPAQUE authenticates them
without sending the code to the relay. The browser also pins the host's public key from the invitation, and
the peers authenticate WebRTC session descriptions. Use the separately hosted static client (see
[relay deployment](docs/relay.md#independent-static-client-origin)) if the relay operator should not control
the browser code. When the relay itself serves the page, its operator remains trusted to deliver that code.

### Background mode and logs

The host window shows relay connection status, host ID, relay URL, and the connection password with a copy button. Share the password separately from invitation links. Closing the window hides it; double-click the tray icon or select **Open window** to show it again. The tray menu provides invitation management, logs, and **Exit**. The host does not open a console; diagnostic details are written to log files.

The host window and tray icon are available by default. Add `--debug` to write detailed diagnostics to the log files. Add `--no-window` to start with the dashboard hidden while keeping the tray icon; select **Open window** to show it. Add `--no-tray` to run without either interface; use Task Manager or the launching process supervisor to stop it. Background mode does not install a service or enable automatic startup.

Logs are stored in `%LOCALAPPDATA%\Temp\RemoteControlHost\logs`. Log filenames include the timestamp and process ID. Files rotate at approximately 5 MB, with up to five rotated parts per running instance; older files are pruned at startup. Debug output includes encoder selection, connection events, ICE negotiation progress, and exception details. Invitation codes, connection passwords, raw signaling payloads, SDP, and remote keystrokes are not intentionally logged.

The browser combines the invitation secret and host password into an OPAQUE credential. The password is not sent to or stored by the relay in plain text. The generated 12-character password changes when the host restarts; share the currently displayed password with the intended controller. A custom `--password` is visible in the host process command line while it runs, so use it only on a trusted PC and avoid exposing it in shared scripts.

## Run a relay

The relay requires Python 3.13 or 3.14. From the repository root on Windows:

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements_web_server.txt
.\.venv\Scripts\python.exe web_server.py
```

Open `http://127.0.0.1:5000` and start the host with `--relay http://127.0.0.1:5000` for local use. The server binds to `0.0.0.0` by default; set `HOST=127.0.0.1` to restrict it to local access. `PORT` selects the listening port.

With the listed dependencies, direct startup uses gevent. Production deployments need HTTPS and **one process/replica**, because host registrations, pending authentication, and session state are held in memory. The relay forwards OPAQUE messages and WebRTC signaling but does not receive invitation codes. Host, relay, and browser client must use compatible protocol versions.

Set `RTC_PUBLIC_ORIGIN` to the exact public HTTPS origin when the relay is served through a custom domain, for example `https://rc.example.com`. Forwarded proxy headers are ignored by default; set `RTC_TRUST_PROXY=1` only when every request reaches the relay through a trusted proxy.

See [relay deployment and protocol](docs/relay.md) for Linux/Gunicorn startup, reverse-proxy settings, cookies, registration controls, and download configuration.

### STUN and TURN

The default configuration contains two Google STUN endpoints, one Metered STUN endpoint, and four Metered TURN URLs with static credentials. STUN helps establish direct connections; TURN relays encrypted WebRTC traffic when direct connectivity fails. Service availability depends on valid credentials and available quota.

For an independent deployment, configure its TURN service through `RTC_ICE_SERVERS` or `RTC_TURN_URLS` and the associated credential settings. `RTC_ICE_SERVERS` replaces the default list; `RTC_TURN_URLS` appends TURN servers. Both peers receive the relay's configuration. See the [ICE/TURN configuration reference](docs/relay.md#ice--turn-configuration).

## Build a Windows release

Build on 64-bit Windows with the .NET 10 SDK, Rust 1.85 or later with the Windows MSVC build tools, Python 3.13+, and a 64-bit Windows FFmpeg distribution with screen-capture support and H.264 encoders. The script finds FFmpeg on PATH, in `tools/ffmpeg-x64`, in a previous package under `.build`, or in `release/RemoteControlHost`. It also finds an existing Rust installation on PATH or the local toolchain under `.build/opaque-toolchain/rustup-home`; when using the local toolchain, it configures its PATH, `CARGO_HOME`, and `RUSTUP_HOME` for the build. The local Rust targets must already be installed. For a combined x64/x86 release, install both Rust targets (`rustup target add x86_64-pc-windows-msvc i686-pc-windows-msvc`). The build automatically downloads a pinned 32-bit FFmpeg distribution when no local override is available:

```powershell
python build_host.py
# For a local, unsigned package with a version in its filename:
python build_host.py --unsigned --versioned-output
# Or specify both FFmpeg executables explicitly:
python build_host.py --ffmpeg C:\Tools\ffmpeg-x64\bin\ffmpeg.exe --ffmpeg-x86 C:\Tools\ffmpeg-x86\bin\ffmpeg.exe
# For a local package when the signing private key is unavailable:
python build_host.py --unsigned
```

The build produces:

```text
release/
  build_number.txt
  RemoteControlCertificate.crt
  RemoteControlHost.zip
  RemoteControlHost/
    RemoteControlHost_win64.exe
    opaque-server.exe
    ffmpeg.exe
    README.txt
    LICENSE
    licenses/
    x86/
      RemoteControlHost_win32.exe
      opaque-server.exe
      ffmpeg.exe
      LICENSE
      licenses/
```

Both hosts are packaged in the same `RemoteControlHost.zip`, with a matching OPAQUE helper and separate FFmpeg for each architecture. Rust dependency licenses are included under each architecture's `licenses/rust/` folder. Shared FFmpeg distributions also include the DLLs from their executable directory; standalone distributions need no additional DLLs. The build verifies the PE architecture of both hosts, both OPAQUE helpers, and both FFmpeg distributions.

`--ffmpeg` (also `--ffmpeg-x64`) defaults to FFmpeg on PATH. The x86 dependency is selected from `--ffmpeg-x86`, `FFMPEG_X86`, `tools/ffmpeg-x86/bin/ffmpeg.exe`, or an existing `release/RemoteControlHost/x86/ffmpeg.exe`. If none is available, `tools/fetch_ffmpeg.py` downloads a pinned static GPL build from [defisym/FFmpeg-Builds-Win32](https://github.com/defisym/FFmpeg-Builds-Win32/releases/tag/autobuild-2026-08-31-18-58), verifies its SHA-256, and caches it under `.build/dependencies/`. Later builds reuse the verified cache without downloading it again. The first automatic download requires Internet access; cache contents can be prepared with `python build_host.py --prepare-dependencies` without creating a release or incrementing the counter.

The host executable is published as a compressed single file with ReadyToRun enabled. This substantially reduces its download size at a small cost to process startup for decompression; FFmpeg and the OPAQUE helper remain separate architecture-matched files.

A 64-bit FFmpeg cannot substitute for a 32-bit build. An invalid explicit path, architecture mismatch, or failed download stops packaging before the release counter is changed. Use `--x64-only` when only a 64-bit archive is needed. Downloaded binaries are build dependencies and are not committed to the repository. Their license and download provenance are included in the release's FFmpeg notices. Updating the pinned dependency requires updating both its URL and SHA-256 in `tools/fetch_ffmpeg.py`.

Each successful combined build increments `release/build_number.txt` once. Both executables use the same FileVersion and ProductVersion, including the build number as the fourth component. OriginalFilename matches each EXE name. For example, build `17` has version `2.0.1.17` in both files. Both hosts must publish successfully (and, unless `--unsigned` is used, sign successfully) before the archive and counter are replaced. Concurrent release builds are blocked.

`--unsigned` creates a local ZIP without Authenticode signatures and leaves the existing signing certificate unchanged. Use it only when a local build is needed but the signing private key is unavailable; Windows may show additional warnings, and the ZIP is not suitable as a signed public release.

`--no-restore` is available when dependencies have already been restored. Omit it after deleting `obj`, `bin`, or package caches. Generated build directories do not belong in source control; preserve `release/build_number.txt` to continue a release sequence.

### Release signing

By default, `build_host.py` generates version resources through `tools/windows_version.py` and signs each executable with SHA256 Authenticode through `tools/sign_release.ps1` before packaging it. Both architectures use the same signing certificate. `--unsigned` skips signing for local-only builds and does not replace the public certificate.

If `release/RemoteControlCertificate.crt` exists, its matching private key must be available and usable in `Cert:\CurrentUser\My`. If Windows reports that the keyset is missing, restore the matching password-protected PFX backup from `%LOCALAPPDATA%\RemoteControlHost\signing`:

```powershell
$password = Read-Host 'PFX password' -AsSecureString
Import-PfxCertificate -FilePath "$env:LOCALAPPDATA\RemoteControlHost\signing\RemoteControlSigning-<thumbprint>.pfx" -CertStoreLocation Cert:\CurrentUser\My -Password $password
```

Replace `<thumbprint>` with the certificate thumbprint from the build error. Without an existing CRT, the build reuses a valid `CN=Remote Control Server` code-signing certificate or creates a self-signed certificate. A missing or unusable key, expired certificate, or signing error stops the build before publishing.

To create a replacement signing certificate with an exportable private key, run `.\tools\setup_release_signing.ps1` from PowerShell. It asks for a PFX password, installs the certificate for the current Windows user, saves an encrypted PFX backup under `%LOCALAPPDATA%\RemoteControlHost\signing`, backs up the old public CRT there, and updates `release/RemoteControlCertificate.crt`. The user-level `RC_SIGNING_THUMBPRINT` is set so normal release builds select this certificate and sign automatically. Then run `python build_host.py --versioned-output`. Back up the PFX and password separately; never commit or publish the PFX. Users who trusted the previous self-signed certificate must install the replacement public certificate.

Set `RC_SIGNING_THUMBPRINT` to select a different code-signing certificate. A process-level value overrides the user-level setting and can remain stale in an already-open terminal; clear it with `Remove-Item Env:RC_SIGNING_THUMBPRINT` or open a new terminal after changing the user-level value. Independent builds require their own signing key; the public CRT cannot be used to sign files. Only the public certificate is included in releases; the password-protected PFX backup remains outside the repository. Signatures are not timestamped, so their validity depends on the certificate's validity period.

### Publish release assets

The default download routes redirect to assets in `Davidhaba/remote-control`:

| Release tag | Asset name |
| --- | --- |
| `latest` | `RemoteControlHost.zip` |
| `certificate` | `RemoteControlCertificate.crt` |

Keep the ZIP and EXE names stable; the executable's file properties carry the version and build number. Update the certificate asset whenever the signing certificate changes. Uploading assets is a separate step from building.

Forks and self-hosted deployments can set `RTC_HOST_DOWNLOAD_URL` and `RTC_CERTIFICATE_DOWNLOAD_URL` to their own HTTPS asset URLs. The `latest` tag used here is a named release tag, not GitHub's automatic latest-release alias.

## Development and validation

Run the native executable directly (use `x86\RemoteControlHost_win32.exe` on 32-bit Windows):

```powershell
.\release\RemoteControlHost\RemoteControlHost_win64.exe --help
.\release\RemoteControlHost\RemoteControlHost_win64.exe --diagnose
```

Install test dependencies into the relay environment, then run the relevant checks:

```powershell
.\.venv\Scripts\python.exe -m pip install -r requirements_test.txt
.\.venv\Scripts\python.exe -m unittest discover -s tests -p test_relay.py -v
.\.venv\Scripts\python.exe tests/test_frontend.py
dotnet run --project native/RemoteControlHost.MediaTests -c Release -- --video-smoke --audio-smoke
```

Browser checks require installed Chrome or Edge. The end-to-end tests run a local relay, native host, and browser with synthetic video and Windows input injection disabled:

```powershell
cargo build --locked --release --manifest-path native\OpaqueServer\Cargo.toml --target x86_64-pc-windows-msvc
dotnet build native/RemoteControlHost -c Release
.\.venv\Scripts\python.exe tests/test_e2e.py
.\.venv\Scripts\python.exe tests/test_e2e.py --loss --audio
```

These checks cover decoding, command acknowledgements, stream settings, pause/resume, reconnection, and packet recovery. Reports are written to `.build/`. See [recorded validation results](docs/validation.md) for the test environment, measurements, and their scope.

## Limitations

The host supports one display and one controller at a time. Windows UAC, secure desktops, the lock screen, and applications running at higher privileges limit input delivery. Changing encoder settings may briefly interrupt video.

Performance depends on hardware, drivers, workload, and network conditions. Browser RTT measures network round-trip time, not total input-to-screen latency. The recorded local tests do not establish WAN performance or a comparison with Chrome Remote Desktop.

## License and dependencies

Project source is covered by [LICENSE](LICENSE). Dependencies retain their own licenses; portable releases include third-party notices and available license files. FFmpeg redistribution requires the corresponding source/build materials required by its distribution. SIPSorcery 10.0.16 includes an additional geographic use restriction.

See [architecture and dependency references](docs/architecture.md) for implementation details and dependency information.
