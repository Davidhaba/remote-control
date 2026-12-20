using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace RemoteControlHost;

public sealed class RemoteSession : IAsyncDisposable
{
    public string BrowserSid { get; }
    public string SessionId { get; }
    private readonly string hostId;
    private readonly RelayClient relay;
    private readonly byte[]? sessionKey;
    private readonly RTCPeerConnection peer;
    private readonly InputController input;
    private readonly CancellationTokenSource stop = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly List<RTCIceCandidateInit> pendingIce = [];
    private readonly object gate = new();
    private readonly bool audioEnabled;
    private readonly Action<string> log;
    private readonly Func<RemoteSession, string, Task> end;
    private readonly Task worker;
    private readonly Task cursorWorker;
    private readonly RtpRecoveryBuffer recovery = new();
    private readonly ICursorSource cursor;
    private readonly FullControlClient? fullControl;
    private readonly HashSet<SecureContext> observedContexts = [];
    private readonly int testDropEvery;
    private bool secureScreenNoticeSent;
    private long packetsSent, recoveredPackets, lastKeyframeRequest;
    private bool forceKeyframe;
    private RTCDataChannel? control;
    private MediaOptions options;
    private int videoPayload = 96, audioPayload = 111;
    private bool remoteDescription, offered;
    private volatile bool connected, sending = true;
    private int disposed, failures;
    private int ceilingBitrate;
    private int healthyReports, unhealthyReports;
    private long lastAdaptation;
    private VideoPipeline? video;
    private AudioPipeline? audio;

    public RemoteSession(string hostId, string browserSid, string sessionId, RelayClient relay,
        List<RTCIceServer> iceServers, MediaOptions options, bool audioEnabled, Action<string> log,
        Func<RemoteSession, string, Task> end, byte[]? sessionKey = null)
    {
        this.hostId = hostId; BrowserSid = browserSid; SessionId = sessionId;
        this.relay = relay; this.options = options; this.audioEnabled = audioEnabled;
        this.sessionKey = sessionKey?.ToArray();
        this.log = log; this.end = end; ceilingBitrate = options.BitrateKbps;
        testDropEvery = options.TestDropEvery;
        // Synthetic test sessions never touch the real desktop, so they never use the SYSTEM agent either.
        fullControl = options.TestSource ? null : FullControlClient.Current;
        input = new InputController(options.TestSource, options.OutputIndex, fullControl);
        input.Notice += message => Send(new { type = "error", message });
        cursor = new AdaptiveCursorSource(new CursorCapture(), fullControl);
        if (fullControl is not null) fullControl.Disconnected += OnAgentDisconnected;
        peer = new RTCPeerConnection(new RTCConfiguration { iceServers = iceServers,
            X_ICEIncludeAllInterfaceAddresses = true, X_UseRtpFeedbackProfile = true });
        peer.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 96, 90000,
            "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"), MediaStreamStatusEnum.SendOnly));
        if (audioEnabled)
            peer.addTrack(new MediaStreamTrack(new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2,
                "minptime=10;useinbandfec=1;stereo=1"), MediaStreamStatusEnum.SendOnly));
        peer.OnVideoFormatsNegotiated += formats => videoPayload = formats.First(x => x.Codec == VideoCodecsEnum.H264).FormatID;
        peer.OnAudioFormatsNegotiated += formats => audioPayload = formats.First(x => x.Codec == AudioCodecsEnum.OPUS).FormatID;
        peer.onicecandidate += candidate => {
            log(candidate is null ? "Local ICE gathering complete." : "Local ICE candidate generated.");
            if (candidate is not null) _ = SignalSafelyAsync("webrtc_candidate", new {
                candidate = new { candidate = candidate.candidate.StartsWith("candidate:", StringComparison.Ordinal) ? candidate.candidate : "candidate:" + candidate.candidate,
                    sdpMid = (string?)null, sdpMLineIndex = 0 },
                target = "browser", browser_sid = BrowserSid, host_id = hostId, session_id = SessionId });
        };
        peer.onconnectionstatechange += state => {
            log($"WebRTC: {state}");
            connected = state == RTCPeerConnectionState.connected;
            if (connected) ObserveAuthenticatedRtcp();
            changes.Writer.TryWrite(true);
            if (!connected) input.ReleaseAll();
            if (state == RTCPeerConnectionState.failed) _ = EndAsync("webrtc_failed");
            if (state == RTCPeerConnectionState.disconnected) _ = CheckDisconnectedAsync();
        };
        peer.ondatachannel += OnDataChannel;
        worker = Task.Run(MediaWorkerAsync);
        cursorWorker = Task.Run(CursorWorkerAsync);
        _ = CheckConnectionDeadlineAsync();
    }

    public async Task OfferAsync(JsonElement offer, string authenticationTag = "")
    {
        await negotiation.WaitAsync(stop.Token);
        try
        {
            if (offered) throw new InvalidOperationException("An offer was already accepted for this session.");
            offered = true;
            var sdp = offer.Text("sdp");
            if (offer.Text("type") != "offer" || sdp.Length is < 20 or > 200000)
                throw new InvalidDataException("Invalid WebRTC offer.");
            if (sessionKey is not null && !VerifyAuthenticationTag("offer", sdp, authenticationTag))
                throw new CryptographicException("The WebRTC offer did not authenticate.");
            var result = peer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });
            log("Remote description: " + result);
            if (result != SetDescriptionResultEnum.OK) throw new InvalidOperationException("WebRTC offer rejected: " + result);
            lock (gate)
            {
                remoteDescription = true;
                foreach (var c in pendingIce) peer.addIceCandidate(c);
                pendingIce.Clear();
            }
            var answer = peer.createAnswer(null);
            var answerSdp = SDP.ParseSDPDescription(answer.sdp);
            var videoSection = answerSdp.Media.First(x => x.Media == SDPMediaTypesEnum.video);
            var offeredLines = sdp.Split('\n').Select(x => x.Trim()).ToHashSet();
            foreach (var format in videoSection.MediaFormats.Values)
                foreach (var feedback in new[] { "nack", "nack pli" })
                    if (offeredLines.Contains($"a=rtcp-fb:{format.ID} {feedback}")) videoSection.AddExtra($"a=rtcp-fb:{format.ID} {feedback}");
            answer.sdp = answerSdp.ToString();
            await peer.setLocalDescription(answer);
            log("Local WebRTC answer created; sending to browser.");
            await relay.EmitAsync("webrtc_answer", new { browser_sid = BrowserSid, host_id = hostId, session_id = SessionId,
                answer = new { type = "answer", sdp = answer.sdp },
                auth_tag = sessionKey is null ? null : CreateAuthenticationTag("answer", answer.sdp) });
        }
        finally { negotiation.Release(); }
    }

    public void AddCandidate(JsonElement candidate)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var text = candidate.Text("candidate");
        if (text.Length is 0 or > 4096) return;
        var ice = new RTCIceCandidateInit { candidate = text, sdpMid = candidate.Text("sdpMid", "0"),
            sdpMLineIndex = (ushort)Math.Clamp(candidate.Number("sdpMLineIndex"), 0, 16) };
        lock (gate)
        {
            if (remoteDescription) peer.addIceCandidate(ice);
            else if (pendingIce.Count < 128) pendingIce.Add(ice);
        }
    }

    private void OnDataChannel(RTCDataChannel channel)
    {
        if (channel.label is not ("control" or "pointer")) { channel.close(); return; }
        if (channel.label == "control")
        {
            if (control is not null) { channel.close(); return; }
            control = channel;
            channel.onopen += () => {
                cursor.Reset();
                SendScreenInfo();
                SendCursorInfo(force: true);
            };
            channel.onclose += () => { input.ReleaseAll(); _ = EndAsync("control_closed"); };
            if (channel.readyState == RTCDataChannelState.open) SendScreenInfo();
        }
        channel.onmessage += (_, _, bytes) => {
            if (Volatile.Read(ref disposed) != 0 || bytes.Length is 0 or > 32768) return;
            try
            {
                using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
                var cmd = json.RootElement;
                if (cmd.ValueKind != JsonValueKind.Object) return;
                if (channel.label == "pointer")
                {
                    if (cmd.Text("type") is "mouse_move" or "touch_move") input.Handle(cmd, pointerChannel: true);
                    return;
                }
                HandleControl(cmd);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                if (++failures <= 3) log("Control command rejected: " + ex.Message);
                if (failures == 3) Send(new { type = "error", message = "Some input was blocked by Windows. Check desktop and application privileges." });
            }
        };
    }

    private void HandleControl(JsonElement cmd)
    {
        switch (cmd.Text("type"))
        {
            case "ping":
                input.Heartbeat();
                Send(new { type = "pong", id = cmd.TryGetProperty("id", out var id) ? id.Clone() : default,
                    acceptedCommands = input.AcceptedCommands, recoveredPackets = Interlocked.Read(ref recoveredPackets) });
                break;
            case "set_quality_profile":
                lock (gate)
                {
                    options = cmd.Text("profile") switch {
                        "low" => options with { MaxWidth = 1280, MaxHeight = 720, BitrateKbps = 2500 },
                        "medium" => options with { MaxWidth = 1600, MaxHeight = 900, BitrateKbps = 5000 },
                        "high" => options with { MaxWidth = 1920, MaxHeight = 1080, BitrateKbps = 8000 }, _ => options };
                    ceilingBitrate = options.BitrateKbps;
                }
                changes.Writer.TryWrite(true); break;
            case "set_stream_setting":
                if (cmd.Text("setting") == "fps" && (int)cmd.Number("value") is 15 or 30 or 60)
                { lock (gate) options = options with { Fps = (int)cmd.Number("value") }; changes.Writer.TryWrite(true); }
                break;
            case "set_bitrate":
                lock (gate) { ceilingBitrate = Math.Clamp((int)cmd.Number("bitrateKbps", 8000), 500, 50000);
                    options = options with { BitrateKbps = ceilingBitrate }; }
                changes.Writer.TryWrite(true); break;
            case "set_host_data_sending":
                sending = cmd.Bool("enabled", true);
                if (!sending) input.ReleaseAll();
                changes.Writer.TryWrite(true); break;
            case "send_sas": input.SendSecureAttention(); break;
            case "receiver_report": Adapt(cmd); break;
            default: input.Handle(cmd, pointerChannel: false); break;
        }
    }

    private void Adapt(JsonElement report)
    {
        lock (gate)
        {
            if (!report.TryGetProperty("loss", out _)) return;
            var loss = Math.Clamp(report.Number("loss"), 0, 1);
            var jitter = report.Number("jitterMs");
            var bad = loss > .035 || jitter > 100;
            unhealthyReports = bad ? unhealthyReports + 1 : 0;
            healthyReports = loss < .005 && jitter < 40 ? healthyReports + 1 : 0;
            if (clock.ElapsedMilliseconds - lastAdaptation < 6000) return;
            var bitrate = options.BitrateKbps;
            if (unhealthyReports >= 2) bitrate = Math.Max(600, (int)(bitrate * .72));
            else if (healthyReports >= 8) bitrate = Math.Min(ceilingBitrate, (int)(bitrate * 1.12));
            if (bitrate == options.BitrateKbps) return;
            options = options with { BitrateKbps = bitrate };
            lastAdaptation = clock.ElapsedMilliseconds; healthyReports = unhealthyReports = 0;
            log($"Network adaptation: {bitrate} kbps");
            changes.Writer.TryWrite(true);
        }
    }

    private async Task MediaWorkerAsync()
    {
        MediaOptions? active = null;
        try
        {
            await foreach (var change in changes.Reader.ReadAllAsync(stop.Token))
            {
                // Coalesce paired profile/FPS messages into one encoder restart.
                await Task.Delay(120, stop.Token);
                while (changes.Reader.TryRead(out var ignored)) { }
                MediaOptions desired; lock (gate) desired = options;
                if (!connected || !sending)
                {
                    if (video is not null) { await video.DisposeAsync(); video = null; }
                    if (audio is not null) { await audio.DisposeAsync(); audio = null; }
                    active = null; continue;
                }
                bool refresh; lock (gate) { refresh = forceKeyframe; forceKeyframe = false; }
                if (active != desired || refresh)
                {
                    if (video is not null) { await video.DisposeAsync(); video = null; }
                    uint? sourceStart = null; uint outputStart = 0; long firstPacketAt = long.MaxValue;
                    void OnVideoPacket(byte[] payload, uint timestamp, int marker)
                    {
                        if (!connected || !sending || stop.IsCancellationRequested) return;
                        if (sourceStart is null) {
                            sourceStart = timestamp; firstPacketAt = clock.ElapsedMilliseconds;
                            outputStart = unchecked((uint)(clock.Elapsed.TotalSeconds * 90000));
                        }
                        SendVideoPacket(payload, unchecked(timestamp - sourceStart.Value + outputStart), marker);
                    }
                    void OnVideoFailed(Exception ex) { Send(new { type = "error", message = "Screen capture stopped: " + ex.Message }); _ = EndAsync("capture_failed"); }
                    // The SYSTEM agent follows the input desktop, so UAC and Ctrl+Alt+Del stay visible.
                    var agentCapture = !desired.TestSource && fullControl is { IsActive: true } link ? link.CaptureFactory : null;
                    video = new VideoPipeline(desired, OnVideoPacket, log, agentCapture);
                    video.Failed += OnVideoFailed;
                    try { await video.StartAsync(stop.Token); }
                    catch (Exception ex) when (agentCapture is not null && !stop.IsCancellationRequested)
                    {
                        log($"Media error: capture through the desktop agent failed ({ex.Message}); using local capture.");
                        await video.DisposeAsync();
                        sourceStart = null;
                        video = new VideoPipeline(desired, OnVideoPacket, log, null);
                        video.Failed += OnVideoFailed;
                        await video.StartAsync(stop.Token);
                    }
                    // Preserve settings received during startup and the user's encoder fallback policy.
                    lock (gate) {
                        if (options.Encoder == desired.Encoder) options = options with { PreferredCapture = video.ActiveCapture };
                        // A PLI received before the new encoder's initial IDR is already satisfied.
                        if (lastKeyframeRequest < firstPacketAt) forceKeyframe = false;
                    }
                    active = desired with { PreferredCapture = video.ActiveCapture };
                    SendScreenInfo();
                }
                if (audioEnabled && audio is null)
                {
                    try
                    {
                        uint? sourceStart = null; uint outputStart = 0;
                        audio = new AudioPipeline((payload, timestamp, marker) => {
                            if (!connected || !sending || stop.IsCancellationRequested) return;
                            if (sourceStart is null) { sourceStart = timestamp; outputStart = unchecked((uint)(clock.Elapsed.TotalSeconds * 48000)); }
                            peer.SendRtpRaw(SDPMediaTypesEnum.audio, payload, unchecked(timestamp - sourceStart.Value + outputStart), marker, audioPayload);
                        }, log);
                        audio.Failed += ex => Send(new { type = "error", message = "System audio stopped: " + ex.Message });
                        await audio.StartAsync(stop.Token);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        log("Audio unavailable: " + ex.Message);
                        Send(new { type = "error", message = "System audio unavailable. Video and control remain active." });
                        if (audio is not null) { await audio.DisposeAsync(); audio = null; }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            log("Media error: " + ex.Message);
            Send(new { type = "error", message = "Cannot start screen capture. Check the host log files." });
            _ = EndAsync("capture_failed");
        }
        finally
        {
            if (video is not null) await video.DisposeAsync();
            if (audio is not null) await audio.DisposeAsync();
        }
    }

    private void SendScreenInfo()
    {
        MediaOptions current; lock (gate) current = options;
        Send(new { type = "screen_info", width = current.TestSource ? 1280 : input.Width,
            height = current.TestSource ? 720 : input.Height, encoder = video?.ActiveEncoder ?? "starting",
            capture = video?.ActiveCapture ?? "starting", fps = current.Fps, bitrateKbps = current.BitrateKbps,
            testSource = current.TestSource });
    }
    private async Task CursorWorkerAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                SendCursorInfo();
                CheckSecureScreen();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    /// <summary>
    /// Without the SYSTEM agent the host cannot capture or control Winlogon (UAC, Ctrl+Alt+Del, lock screen).
    /// Tell the remote user why the picture froze instead of leaving them guessing.
    /// </summary>
    private void CheckSecureScreen()
    {
        if (!connected || options.TestSource || fullControl is { IsActive: true })
        {
            secureScreenNoticeSent = false;
            return;
        }
        var secure = InteractiveDesktop.IsSecureDesktopActive();
        if (secure && !secureScreenNoticeSent)
        {
            secureScreenNoticeSent = true;
            Send(new { type = "error", message = "Windows is showing a secure screen (UAC, Ctrl+Alt+Del or the lock screen). Enable full control in the host window to see and control it." });
        }
        else if (!secure) secureScreenNoticeSent = false;
    }

    private void OnAgentDisconnected() => input.ReleaseAll();
    private void SendCursorInfo(bool force = false)
    {
        if (!connected || control?.readyState != RTCDataChannelState.open || !cursor.TryReadChanged(out var snapshot, force))
            return;
        Send(new {
            type = "cursor",
            available = snapshot.Available,
            width = snapshot.Width,
            height = snapshot.Height,
            hotspotX = snapshot.HotspotX,
            hotspotY = snapshot.HotspotY,
            image = snapshot.Image,
        });
    }
    private void SendVideoPacket(byte[] payload, uint timestamp, int marker)
    {
        var sequence = peer.VideoLocalTrack.GetNextSeqNum();
        recovery.Store(new(sequence, timestamp, marker, videoPayload, payload, clock.ElapsedMilliseconds));
        var count = Interlocked.Increment(ref packetsSent);
        if (testDropEvery != 0 && count % testDropEvery == 0) return;
        peer.SendRtpRaw(SDPMediaTypesEnum.video, payload, timestamp, marker, videoPayload, sequence);
    }
    private void Recover(ushort sequence)
    {
        var packet = recovery.Recover(sequence, clock.ElapsedMilliseconds);
        if (packet is null) return;
        try {
            peer.SendRtpRaw(SDPMediaTypesEnum.video, packet.Payload, packet.Timestamp, packet.Marker, packet.PayloadType, packet.Sequence);
            Interlocked.Increment(ref recoveredPackets);
        } catch (Exception ex) { log("RTP recovery: " + ex.Message); }
    }
    private void RequestKeyframe()
    {
        lock (gate) {
            if (clock.ElapsedMilliseconds - lastKeyframeRequest < 2000) return;
            lastKeyframeRequest = clock.ElapsedMilliseconds; forceKeyframe = true;
        }
        changes.Writer.TryWrite(true);
    }
    private void ObserveAuthenticatedRtcp()
    {
        // SIPSorcery 10.0.16 exposes only the first NACK FCI and may associate bundled
        // feedback with the audio track. Read every FCI after its existing SRTCP verifier
        // succeeds. Preserve that verifier, its replay protection and all RTP delegates.
        foreach (var stream in new SIPSorcery.Net.MediaStream?[] { peer.AudioStream, peer.VideoStream })
        {
            var context = stream?.GetSecurityContext();
            if (context is null || observedContexts.Contains(context)) continue;
            int Observe(byte[] buffer, int length, out int decodedLength)
            {
                var result = context.UnprotectRtcpPacket(buffer, length, out decodedLength);
                if (result == 0 && connected && sending && !stop.IsCancellationRequested)
                    RtcpFeedbackReader.Read(buffer.AsSpan(0, decodedLength), peer.VideoLocalTrack.Ssrc, Recover, RequestKeyframe);
                return result;
            }
            stream!.SetSecurityContext(context.ProtectRtpPacket, context.UnprotectRtpPacket, context.ProtectRtcpPacket, Observe);
            observedContexts.Add(stream.GetSecurityContext());
        }
    }
    private void Send(object value)
    {
        try { if (control?.readyState == RTCDataChannelState.open && control.bufferedAmount < 64 * 1024) control.send(JsonSerializer.Serialize(value)); }
        catch (Exception ex) { log("Data channel: " + ex.Message); }
    }
    private async Task SignalSafelyAsync(string name, object value)
    { try { if (!stop.IsCancellationRequested) await relay.EmitAsync(name, value); } catch (Exception ex) { log("Signaling: " + ex.Message); } }
    private async Task CheckConnectionDeadlineAsync()
    { try { await Task.Delay(45000, stop.Token); if (!connected) await EndAsync("connection_timeout"); } catch (OperationCanceledException) { } }
    private async Task CheckDisconnectedAsync()
    { try { await Task.Delay(10000, stop.Token); if (!connected) await EndAsync("webrtc_disconnected"); } catch (OperationCanceledException) { } }
    private async Task EndAsync(string reason)
    { if (!stop.IsCancellationRequested) { try { await end(this, reason); } catch (Exception ex) { log(ex.Message); } } }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (fullControl is not null) fullControl.Disconnected -= OnAgentDisconnected;
        stop.Cancel(); changes.Writer.TryComplete(); input.ReleaseAll();
        await Task.WhenAll(worker, cursorWorker);
        peer.Close("Session ended"); peer.Dispose(); input.Dispose();
        if (sessionKey is not null) CryptographicOperations.ZeroMemory(sessionKey);
    }

    private string CreateAuthenticationTag(string type, string sdp)
    {
        var message = Encoding.UTF8.GetBytes($"remote-control/sdp/v1|{type}|{SessionId}|{sdp}");
        try
        {
            var tag = HMACSHA256.HashData(sessionKey!, message);
            return Convert.ToBase64String(tag).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        finally { CryptographicOperations.ZeroMemory(message); }
    }

    private bool VerifyAuthenticationTag(string type, string sdp, string authenticationTag)
    {
        if (authenticationTag.Length is < 40 or > 64) return false;
        byte[] actual;
        try
        {
            var encoded = authenticationTag.Replace('-', '+').Replace('_', '/');
            encoded += new string('=', (4 - encoded.Length % 4) % 4);
            actual = Convert.FromBase64String(encoded);
        }
        catch (FormatException) { return false; }
        var expected = Convert.FromBase64String(CreateAuthenticationTag(type, sdp)
            .Replace('-', '+').Replace('_', '/').PadRight(44, '='));
        try { return CryptographicOperations.FixedTimeEquals(actual, expected); }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(expected);
        }
    }
}
