# Native media path

The Windows host is C#/.NET 10. Capture, scaling, color conversion and H.264 encoding run in native FFmpeg; managed code forwards encoded RTP packets into SIPSorcery's DTLS/SRTP WebRTC transport. No raw screen bitmap passes through Python or JSON. The relay carries authentication and SDP/ICE only. The browser renders an actual H.264 media track; there is no JPEG/base64 transport.

Capture tries Desktop Duplication with Direct3D11 scaling, then a CPU scaling path for drivers which cannot produce an NV12 texture. Encoding tries NVENC, Quick Sync, AMF and hardware Media Foundation. Each attempt must produce complete encoded RTP frames before it is selected. Successful device paths are cached in the host process across settings changes and reconnects; the original fallback policy remains available. Software x264 and GDI capture provide explicit fallbacks. The default DXGI output rectangle is also used for input coordinates. This version shares one display and accepts one controller at a time.

The encoder disables B frames and lookahead where supported, uses a one-second GOP and a bounded rate-control buffer. FFmpeg sends 1200-byte RTP datagrams over loopback; only their encoded payloads enter C#. Capture is supervised by a Windows job object, so closing/crashing the host also closes its encoder. Audio uses 20 ms WASAPI speaker-loopback capture, a 60 ms bounded PCM buffer and stereo 48 kHz Opus. Microphone capture is not requested.

Mouse motion uses an unordered, non-retransmitting WebRTC data channel and monotonically increasing sequence numbers. The browser coalesces movement to the most recent coordinates each animation frame and discards stale/backpressured movement. Reliable button events carry coordinates plus a sequence barrier. Physical keyboard scan codes, mouse buttons and text use a separate reliable channel. Blur, hidden page, disconnect and a host watchdog release held keys/buttons. Input uses Windows SendInput and cannot bypass UAC, the lock screen, or applications at a higher integrity level.

Network adaptation uses measured receiver packet loss/jitter; reductions are quicker than increases and are capped by the user's selected bitrate. Changing encoding parameters restarts FFmpeg with an IDR and a continuous session RTP clock. This can cause a brief visible pause. NACK recovery retains at most 2048 compressed packets, permits recovery only within 500 ms, and limits retries and retransmission rate. Regular IDRs and rate-limited PLI responses recover broken prediction chains. This is a bounded feedback controller, not Chromium's full native congestion-control/pacing implementation.

The pinned SIPSorcery version exposes only the first NACK FCI through its report event and can route bundled video feedback to the audio stream. `RtcpFeedbackReader` reads all NACK FCIs and PLI by media SSRC after the existing SRTCP authentication/decryption delegate returns success. Encryption, authentication, replay checks and the library's normal report handling are preserved. Compound packets, wraparound, padding, unrelated SSRCs and malformed input have focused regression tests. This adapter should be reconsidered when updating SIPSorcery.

The browser attaches audio to a separate audio element. The video element remains muted so the audio playout clock does not hold up screen presentation. Both use the same encrypted peer connection.

The browser requests a short playout buffer where supported, but displays the actual decoder FPS, received bitrate, RTT, packet loss and jitter-buffer delay. RTT is network round-trip time; it is not input-to-photon latency. Frame rate targets do not guarantee achieved frame rate. GPU capability, driver, display size, CPU, network route and browser all affect results. TURN must be configured for networks that cannot connect directly.

## Host process and diagnostics

The host is built as a Windows GUI executable and never allocates or attaches a console. Its dashboard is shown by default; `--no-window` starts with the dashboard hidden while keeping the tray icon, and `--no-tray` disables both. `--debug` enables detailed file logging. This mode does not create a Windows service or a startup entry.

Unless `--no-tray` is specified, a dedicated STA thread runs the dashboard and Windows Forms notification icon. The dashboard is shown unless `--no-window` is specified; the tray menu's **Open window** command can show it later. The dashboard shows relay status, host ID, relay URL, current host password, and a temporary 12-digit PC ID issued by the relay. The PC ID is available only while the host's relay socket is connected; the tray menu can copy it. Closing the dashboard hides it rather than stopping the host. Cancellation follows the host's normal session disposal path, closing media capture and releasing remote inputs before the tray thread exits.

Each invitation's OPAQUE credential is the invitation secret concatenated with the host password. A random password is generated on each startup unless `--password` is supplied; the current value is shown in the dashboard and is never logged. The combined secret is verified using the existing OPAQUE exchange, so the relay sees only OPAQUE messages. Per-invitation approval is enabled by default and stored with the invitation in DPAPI-protected host state. The owner may disable prompting per invitation or select **Always allow** after approving a request.

Normal logging covers startup, session lifecycle, and failures. `--debug` adds encoder probing, signaling event names, ICE progress, and exception details. File writes use a bounded asynchronous queue in `%LOCALAPPDATA%\Temp\RemoteControlHost\logs`; rotation limits each active log file to approximately 5 MB and retains up to five parts per run. Older files are pruned at startup. Signaling payloads, SDP, passwords, and remote input content are not diagnostic log fields.

## Validation

`tests/test_relay.py` exercises authorization, sender ownership, nonces, signaling, timeout/disconnect, rate limiting and TURN credentials. `tests/test_frontend.py` runs JavaScript behavior checks in an isolated Chromium profile. `native/RemoteControlHost.MediaTests` checks variable RTP headers, malformed packets, PCM bounds, Opus round trips and real FFmpeg/Windows audio smoke tests.

`tests/test_e2e.py` launches an isolated local relay, native host and real Chromium, verifies H.264 decoding, input acknowledgements in dry-run mode, live settings, pause/resume and a new session after reconnect. It blocks external page resources and uses no public server. Results are written to `.build/e2e-result.json`. Add `--loss` to this test for intentional packet loss and NACK recovery. Native `--test-source` disables Windows input injection; test results do not assert that real input was delivered to arbitrary Windows applications.

Hardware probes on the development PC (Intel HD Graphics 4000 / GeForce GT 740M with old drivers) rejected modern NVENC/QSV and Direct3D11 NV12 scaling, while hardware Media Foundation with CPU conversion successfully encoded the captured desktop. Other GPUs require their own `--diagnose` run. No claim of outperforming Chrome Remote Desktop has been established by these tests.

Measured results and their scope are recorded in [validation.md](validation.md).

## Dependency references

- [FFmpeg Desktop Duplication and filters](https://ffmpeg.org/ffmpeg-filters.html#ddagrab)
- [SIPSorcery source and examples](https://github.com/sipsorcery-org/sipsorcery)
- [Windows SendInput](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-sendinput)
- [Socket.IO client distribution](https://socket.io/docs/v4/client-installation/)

Source code here is covered by the repository LICENSE. Dependencies retain their own terms; the portable bundle includes license files and a compact `licenses/THIRD-PARTY-NOTICES.txt`, without NuGet `.nuspec` files or development reports. SIPSorcery 10.0.16 includes an additional geographic use restriction; the included FFmpeg distribution is GPL-enabled. For redistribution of FFmpeg, provide the corresponding source/build materials required by that distribution; its upstream build origin and configuration are included in `licenses/FFmpeg-build.txt` and `licenses/FFmpeg-README.txt`.
