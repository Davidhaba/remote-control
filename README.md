# Remote Control

Control a Windows PC from a desktop or mobile browser. Remote Control combines a C#/.NET host, a Python signaling relay, and a WebRTC browser client. FFmpeg captures and encodes the screen as H.264; system audio uses Opus.

The relay serves the website, lists available hosts, and exchanges connection information. Screen video, audio, and input travel over WebRTC, directly between peers when possible or through a TURN server when required.

## Features

- H.264 screen streaming with Desktop Duplication capture and hardware encoding through NVENC, QSV, AMF, or Media Foundation, depending on hardware and drivers. Software x264 is available as a fallback.
- Separate data channels for mouse movement and reliable keyboard/button events, with automatic release of held inputs on disconnect.
- Physical keyboard input, Unicode text, mouse dragging, and touch controls.
- Windows system audio through WASAPI and Opus.
- Adjustable quality, frame rate, and bitrate, with packet recovery and network adaptation.
- Browser statistics for decoded FPS, bitrate, round-trip time, packet loss, jitter, and video buffering.
- Portable Windows releases with the .NET runtime and FFmpeg included.

## Quick start

The host targets Windows 10 or later. Releases can include x64 and x86 hosts in one archive; use the executable matching the Windows architecture. The controller needs a browser with WebRTC support.

1. Open the [default relay website](https://remote-control-ee7w.onrender.com), or use a self-hosted relay.
2. On the PC to control, download `RemoteControlHost.zip` from **How to start** or the [host release](https://github.com/Davidhaba/remote-control/releases/tag/latest).
3. Extract the entire ZIP. On 64-bit Windows, run `RemoteControlHost_win64.exe` inside `RemoteControlHost`. On 32-bit Windows, open `x86` and run `RemoteControlHost_win32.exe`. Keep each host beside its matching `ffmpeg.exe` and any included DLLs; FFmpeg is required for screen capture and encoding.
4. Accept the default relay address or enter a different relay URL, then choose a password of at least eight characters.
5. Open the same relay in the controlling browser, select the host, and enter its password. Use **Controls** to adjust streaming settings or enable system audio playback.

Keep the host running during the session. Use **Exit** in the Windows tray menu, press **Ctrl+C** in the console, or close its console window to stop sharing. Python and a separate .NET installation are not required to run the portable host.

Releases use a self-signed `Remote Control Server` certificate. The website provides the public certificate and installation instructions. Installing it is optional; trusting a self-signed certificate does not guarantee that SmartScreen or antivirus warnings will disappear.

## Host options

Run the downloaded executable with `--help` for usage:

```powershell
.\RemoteControlHost_win64.exe --relay https://relay.example.com --id office-pc
```

| Option | Purpose |
| --- | --- |
| `--relay URL` | Relay address. Defaults to `RELAY_URL`, or `https://remote-control-ee7w.onrender.com`. |
| `--id ID` | Host identifier; defaults to the computer name. |
| `--password-env NAME` | Read the password from the named environment variable. `RC_PASSWORD` is read automatically by default. |
| `--password VALUE` | Supply a password directly. Prefer the prompt or an environment variable to avoid exposing it in the process command line. |
| `--debug` | Enable detailed diagnostic output in the console and log files. Without it, only startup, session status, and errors are logged. |
| `--no-console` | Start without a console window. Supply the password through an argument or environment variable. |
| `--no-tray` | Disable the Windows tray icon. The icon is shown by default. |
| `--encoder NAME` | `auto`, `nvenc`, `qsv`, `amf`, `mf`, or `software`. Default: `auto`. |
| `--ffmpeg PATH` | Path to FFmpeg. Defaults to `ffmpeg.exe` beside the host, then the system PATH. |
| `--fps 15\|30\|60` | Initial frame rate. Default: `60`. |
| `--bitrate KBPS` | Initial bitrate from `500` to `50000` Kbps. Default: `8000`. |
| `--no-audio` / `--audio` | Disable or enable system audio capture. |
| `--diagnose` | Probe local screen capture and encoders, then exit without connecting to a relay. |
| `--test-source` | Use synthetic video and disable Windows input injection. Audio defaults to off in this mode. |
| `--allow-insecure` | Permit an HTTP relay outside loopback for trusted test networks. |
| `--help` | Display command-line help. |

To launch without interactive prompts in PowerShell:

```powershell
$env:RC_PASSWORD = 'replace-with-a-unique-password'
.\RemoteControlHost_win64.exe --relay https://relay.example.com
Remove-Item Env:RC_PASSWORD
```

For a custom variable, set `$env:REMOTE_HOST_PASSWORD` and pass `--password-env REMOTE_HOST_PASSWORD`. Replace the example password before use.

### Background mode and logs

The Windows tray menu provides **Open console**, **Open logs folder**, and **Exit**. Double-clicking the icon also opens the console. **Exit** stops the relay connection and media capture and releases held remote inputs.

For background operation with a tray icon:

```powershell
$env:RC_PASSWORD = 'replace-with-a-unique-password'
.\RemoteControlHost_win64.exe --no-console
```

Add `--debug` for more detailed diagnostics or `--no-tray` to omit the icon. With both `--no-console` and `--no-tray`, use Task Manager or the launching process supervisor to stop the host. Background mode does not install a service or enable automatic startup.

Logs are stored in `%LOCALAPPDATA%\Temp\RemoteControlHost\logs`, including when no console is open. Log filenames include the timestamp and process ID. Files rotate at approximately 5 MB, with up to five rotated parts per running instance; older files are pruned at startup. Debug output includes encoder selection, connection events, ICE negotiation progress, and exception details. Passwords, raw signaling payloads, SDP, and remote keystrokes are not intentionally logged.

`--no-console` skips interactive prompts and uses the configured or default relay address. If no password is provided, the host records a startup error and exits. The GUI executable creates a console only when requested, avoiding a console flash during background startup. For shell scripts that need to wait for it, use `Start-Process -Wait`.

## Run a relay

The relay requires Python 3.13 or 3.14. From the repository root on Windows:

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements_web_server.txt
.\.venv\Scripts\python.exe web_server.py
```

Open `http://127.0.0.1:5000` and start the host with `--relay http://127.0.0.1:5000` for local use. The server binds to `0.0.0.0` by default; set `HOST=127.0.0.1` to restrict it to local access. `PORT` selects the listening port.

With the listed dependencies, direct startup uses gevent. Production deployments need HTTPS and **one process/replica**, because discovery and session state are held in memory. The relay receives the connection password during authentication, so use a trusted relay and TLS endpoint. Host, relay, and browser client must use compatible protocol versions.

See [relay deployment and protocol](docs/relay.md) for Linux/Gunicorn startup, reverse-proxy settings, cookies, registration controls, and download configuration.

### STUN and TURN

The default configuration contains two Google STUN endpoints, one Metered STUN endpoint, and four Metered TURN URLs with static credentials. STUN helps establish direct connections; TURN relays encrypted WebRTC traffic when direct connectivity fails. Service availability depends on valid credentials and available quota.

For an independent deployment, configure its TURN service through `RTC_ICE_SERVERS` or `RTC_TURN_URLS` and the associated credential settings. `RTC_ICE_SERVERS` replaces the default list; `RTC_TURN_URLS` appends TURN servers. Both peers receive the relay's configuration. See the [ICE/TURN configuration reference](docs/relay.md#ice--turn-configuration).

## Build a Windows release

Build on 64-bit Windows with the .NET 10 SDK, Python 3.13+, and a 64-bit Windows FFmpeg distribution with screen-capture support and H.264 encoders. The build automatically downloads a pinned 32-bit FFmpeg distribution when no local override is available:

```powershell
python build.py
# Or specify both FFmpeg executables explicitly:
python build.py --ffmpeg C:\Tools\ffmpeg-x64\bin\ffmpeg.exe --ffmpeg-x86 C:\Tools\ffmpeg-x86\bin\ffmpeg.exe
```

The build produces:

```text
release/
  build_number.txt
  RemoteControlCertificate.crt
  RemoteControlHost.zip
  RemoteControlHost/
    RemoteControlHost_win64.exe
    ffmpeg.exe
    README.txt
    LICENSE
    licenses/
    x86/
      RemoteControlHost_win32.exe
      ffmpeg.exe
      LICENSE
      licenses/
```

Both hosts are packaged in the same `RemoteControlHost.zip`, with a separate FFmpeg for each architecture. Shared FFmpeg distributions also include the DLLs from their executable directory; standalone distributions need no additional DLLs. The build verifies the PE architecture of both hosts and both FFmpeg distributions.

`--ffmpeg` (also `--ffmpeg-x64`) defaults to FFmpeg on PATH. The x86 dependency is selected from `--ffmpeg-x86`, `FFMPEG_X86`, `tools/ffmpeg-x86/bin/ffmpeg.exe`, or an existing `release/RemoteControlHost/x86/ffmpeg.exe`. If none is available, `tools/fetch_ffmpeg.py` downloads a pinned static GPL build from [defisym/FFmpeg-Builds-Win32](https://github.com/defisym/FFmpeg-Builds-Win32/releases/tag/autobuild-2026-08-31-18-58), verifies its SHA-256, and caches it under `.build/dependencies/`. Later builds reuse the verified cache without downloading it again. The first automatic download requires Internet access; cache contents can be prepared with `python build.py --prepare-dependencies` without creating a release or incrementing the counter.

A 64-bit FFmpeg cannot substitute for a 32-bit build. An invalid explicit path, architecture mismatch, or failed download stops packaging before the release counter is changed. Use `--x64-only` when only a 64-bit archive is needed. Downloaded binaries are build dependencies and are not committed to the repository. Their license and download provenance are included in the release's FFmpeg notices. Updating the pinned dependency requires updating both its URL and SHA-256 in `tools/fetch_ffmpeg.py`.

Each successful combined build increments `release/build_number.txt` once. Both executables use the same FileVersion and ProductVersion, including the build number as the fourth component. OriginalFilename matches each EXE name. For example, build `17` has version `2.0.0.17` in both files. Both hosts must publish and sign successfully before the archive and counter are replaced. Concurrent release builds are blocked.

`--no-restore` is available when dependencies have already been restored. Omit it after deleting `obj`, `bin`, or package caches. Generated build directories do not belong in source control; preserve `release/build_number.txt` to continue a release sequence.

### Release signing

`build.py` generates version resources through `tools/windows_version.py` and signs each executable with SHA256 Authenticode through `tools/sign_release.ps1` before packaging it. Both architectures use the same signing certificate.

If `release/RemoteControlCertificate.crt` exists, its matching private key must be available in `Cert:\CurrentUser\My`. Without an existing CRT, the build reuses a valid `CN=Remote Control Server` code-signing certificate or creates a self-signed certificate. A missing key, expired certificate, or signing error stops the build.

Set `RC_SIGNING_THUMBPRINT` to select a different code-signing certificate. Independent builds require their own signing key; the public CRT cannot be used to sign files. Only the public certificate is exported, and trusted certificate stores are not modified automatically. Signatures are not timestamped, so their validity depends on the certificate's validity period.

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
