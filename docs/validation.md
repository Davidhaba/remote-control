# Validation record — September 8, 2026

This record describes a local validation run, not a guarantee for every release or deployment. The tests ran on Windows with Intel HD Graphics 4000 / NVIDIA GeForce GT 740M and installed Chrome. A local relay, native host, and browser ran on the same PC. The video source was an animated synthetic 1280×720 screen, with Windows keyboard and mouse injection disabled. WASAPI system audio was transmitted to the local browser as Opus.

| Test conditions | Encoder | Target | FPS in the final short interval | Received bitrate | Unrecovered video packet loss |
| --- | --- | --- | --- | --- | --- |
| No injected packet loss | Hardware `h264_mf` | 60 FPS, 2.5 Mbps | 62.7 | 2.61 Mbps | 0 |
| Every 40th original RTP packet dropped (2.5%) | Hardware `h264_mf` | 60 FPS, 2.5 Mbps | 50.6 | 2.51 Mbps | 0 after NACK recovery |

FPS values come from `getStats()` over a short interval rather than an average across the session. Short samples can exceed the target because packet arrival and decoding are uneven. These measurements describe local functionality and do not predict performance on other PCs or over a WAN.

The packet-loss run confirmed at least 116 retransmissions by the command-validation checkpoint. Its full report recorded 343 decoded video frames, compared with 337 in the run without injected loss. Changing stream settings during the test restarts the encoder; the resulting pause is included in cumulative freeze statistics.

Both end-to-end runs passed checks for H.264 decoding, Opus reception, command acknowledgements, quality/FPS changes, stream pause/resume, disconnection, and reconnection with a different session identifier. The original reports were written to `.build/e2e-result.json` and `.build/e2e-loss-result.json`. These are local generated artifacts and are not included in the release ZIP.

Additional checks recorded for this run:

- 17 relay tests covering authorization, socket ownership, expired sessions, SDP/ICE routing, attempt limits, and TURN configuration.
- 7 browser checks covering coordinates, mouse-movement freshness, statistics, channels, physical keys, history, and session cleanup.
- Native tests covering variable RTP headers, bounded buffers, Opus, compound NACK/PLI feedback, sequence-number wraparound, and randomized malformed input.
- Local FFmpeg probes confirming desktop capture and hardware H.264 through Media Foundation with CPU color conversion. The drivers on this test machine did not support the tested NVENC/QSV paths or GPU NV12 conversion.

Physical input-to-pixel latency, WAN/TURN behavior under real load, and comparisons with Chrome Remote Desktop were not measured. Command acknowledgements in synthetic mode do not demonstrate SendInput delivery to arbitrary applications or privileged windows. The browser's RTT value measures network round-trip time rather than complete control latency.
