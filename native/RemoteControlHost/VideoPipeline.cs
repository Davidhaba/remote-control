using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RemoteControlHost;

public sealed record EncoderProbeResult(string Encoder, string Capture, bool Available, string Detail);

/// <summary>
/// FFmpeg captures and encodes without copying desktop frames through managed memory.
/// Only small, already packetized H264 RTP payloads cross the loopback socket.
/// </summary>
public sealed class VideoPipeline : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<(string Ffmpeg, string Encoder, int Output, bool Test), CaptureCandidate> workingPaths = new();
    private static (string, string, int, bool) CacheKey(MediaOptions options) => (options.FfmpegPath, options.Encoder, options.OutputIndex, options.TestSource);
    private readonly MediaOptions _options;
    private readonly Action<byte[], uint, int> _onRtp;
    private readonly Action<string> _log;
    private readonly ICaptureProcessFactory _factory;
    private readonly RtpTimestampSplicer _splicer = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CaptureAttempt? _attempt;
    private CancellationToken _lifetime;
    private bool _disposed;
    private bool _started;

    /// <summary>How long a capture that failed after a successful start may keep recovering.</summary>
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(20);

    public string ActiveEncoder { get; private set; } = "none";
    public string ActiveCapture { get; private set; } = "none";
    public Task Completion => _completion.Task;
    public event Action<Exception>? Failed;

    public VideoPipeline(MediaOptions options, Action<byte[], uint, int> onRtp, Action<string>? log = null)
        : this(options, onRtp, log, null) { }

    internal VideoPipeline(MediaOptions options, Action<byte[], uint, int> onRtp, Action<string>? log,
        ICaptureProcessFactory? factory)
    {
        options.Validate();
        _options = options;
        _onRtp = onRtp ?? throw new ArgumentNullException(nameof(onRtp));
        _log = log ?? (_ => { });
        _factory = factory ?? LocalCaptureProcessFactory.Instance;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Video capture has already started.");
            _started = true;
            _lifetime = cancellationToken;
            var errors = new List<string>();
            var attempt = await TryStartAnyAsync(cancellationToken, errors)
                ?? throw new InvalidOperationException("No capture/encoder combination produced H264 RTP.\n" + string.Join("\n", errors));
            _attempt = attempt;
            _ = ObserveAsync(attempt);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Starts the first capture/encoder combination that produces two complete frames.</summary>
    private async Task<CaptureAttempt?> TryStartAnyAsync(CancellationToken cancellationToken, List<string> errors)
    {
        foreach (var candidate in GetCandidates(_options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = new CaptureAttempt(_options, candidate, OnPacket, _factory, cancellationToken);
            var started = false;
            try
            {
                _log($"Trying {candidate.Encoder} with {candidate.Capture} capture…");
                // A new encoder starts a new RTP timeline; keep the one the consumer sees continuous.
                _splicer.MarkDiscontinuity();
                await attempt.StartAsync();
                attempt.Restarted += _splicer.MarkDiscontinuity;
                ActiveEncoder = candidate.Encoder;
                ActiveCapture = candidate.Capture;
                workingPaths[CacheKey(_options)] = candidate;
                _log($"Video ready: {ActiveCapture} → {ActiveEncoder}, {_options.Fps} FPS, {_options.BitrateKbps} kbps, width ≤ {_options.MaxWidth}.");
                started = true;
                return attempt;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var detail = attempt.ErrorDetail;
                errors.Add($"{candidate.Capture}/{candidate.Encoder}: {ex.Message} {detail}");
                _log($"Unavailable: {candidate.Capture}/{candidate.Encoder}: {detail.OrElse(ex.Message)}");
            }
            finally
            {
                if (!started) await attempt.DisposeAsync();
            }
        }
        return null;
    }

    private void OnPacket(byte[] payload, uint timestamp, int marker) =>
        _onRtp(payload, _splicer.Map(timestamp, Stopwatch.GetTimestamp()), marker);

    private async Task ObserveAsync(CaptureAttempt attempt)
    {
        try
        {
            while (true)
            {
                Exception? failure = null;
                try
                {
                    await attempt.Completion;
                    if (!attempt.IsStopping) failure = new IOException("Video capture stopped unexpectedly. " + attempt.ErrorDetail);
                }
                catch (Exception ex) when (attempt.IsStopping)
                {
                    _ = ex;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                if (failure is null) return;
                var recovered = await TryRecoverAsync(attempt, failure);
                if (recovered is null)
                {
                    _log("Video capture failed: " + failure.Message);
                    try { Failed?.Invoke(failure); } catch { /* A consumer must not prevent media cleanup. */ }
                    return;
                }
                attempt = recovered;
            }
        }
        finally
        {
            await attempt.DisposeAsync();
            _completion.TrySetResult();
        }
    }

    /// <summary>
    /// Restarts capture after it was interrupted mid-session, for example by a UAC prompt, the lock screen or
    /// an encoder driver reset, without ending the remote session.
    /// </summary>
    private async Task<CaptureAttempt?> TryRecoverAsync(CaptureAttempt failed, Exception failure)
    {
        if (_options.TestSource || _disposed || _lifetime.IsCancellationRequested) return null;
        _log($"Video capture interrupted: {failure.Message} Recovering…");
        await failed.DisposeAsync();
        var budget = Stopwatch.StartNew();
        var delay = 250;
        try
        {
            while (!_disposed && budget.Elapsed < RecoveryWindow)
            {
                if (!_factory.FollowsDesktopSwitches && InteractiveDesktop.IsSecureDesktopActive())
                {
                    // A user-level process cannot capture the lock screen, UAC or Ctrl+Alt+Del. Keep the
                    // session alive and resume when the secure desktop closes; waiting is not a failure.
                    budget.Restart();
                    await Task.Delay(250, _lifetime);
                    continue;
                }
                var errors = new List<string>();
                try
                {
                    var next = await TryStartAnyAsync(_lifetime, errors);
                    if (next is not null)
                    {
                        await _gate.WaitAsync(_lifetime);
                        try
                        {
                            if (_disposed)
                            {
                                await next.DisposeAsync();
                                return null;
                            }
                            _attempt = next;
                        }
                        finally { _gate.Release(); }
                        return next;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log("Video recovery attempt failed: " + ex.Message);
                }
                await Task.Delay(delay, _lifetime);
                delay = Math.Min(2000, delay * 2);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_attempt is not null) await _attempt.DisposeAsync();
            _completion.TrySetResult();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Runs every selected combination until it produces two complete encoded frames.</summary>
    public static async Task<IReadOnlyList<EncoderProbeResult>> DiagnoseAsync(MediaOptions options, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        options.Validate();
        var results = new List<EncoderProbeResult>();
        foreach (var candidate in GetCandidates(options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var attempt = new CaptureAttempt(options, candidate, (_, _, _) => { }, LocalCaptureProcessFactory.Instance, cancellationToken);
            try
            {
                await attempt.StartAsync();
                results.Add(new(candidate.Encoder, candidate.Capture, true, "Captured and encoded two complete H264 frames."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                results.Add(new(candidate.Encoder, candidate.Capture, false, attempt.ErrorDetail.OrElse(ex.Message)));
            }
            log?.Invoke($"{candidate.Capture}/{candidate.Encoder}: {(results[^1].Available ? "PASS" : "unavailable")} — {results[^1].Detail}");
        }
        return results;
    }

    public sealed record CaptureCandidate(string Capture, string Encoder);

    public static IReadOnlyList<CaptureCandidate> GetCandidates(MediaOptions options)
    {
        string[] hardware = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf"];
        var requested = options.Encoder switch
        {
            "nvenc" => "h264_nvenc", "qsv" => "h264_qsv", "amf" => "h264_amf", "mf" => "h264_mf", "software" => "libx264", _ => options.Encoder
        };
        var encoders = requested == "auto" ? hardware : [requested];
        if (options.TestSource)
            return (requested == "auto" ? hardware.Append("libx264") : encoders).Select(e => new CaptureCandidate("test", e)).ToArray();
        var result = encoders.Select(e => new CaptureCandidate("ddagrab", e)).ToList();
        result.AddRange(encoders.Where(e => e != "libx264").Select(e => new CaptureCandidate("ddagrab-cpu-scale", e)));
        // GDI fallback is primary-display-only; never silently stream the wrong display.
        if (options.OutputIndex == 0) result.AddRange(encoders.Where(e => e != "libx264").Select(e => new CaptureCandidate("gdigrab", e)));
        if (requested == "auto") result.Add(new("ddagrab", "libx264"));
        if (requested is "auto" or "libx264")
        {
            result.Add(new("ddagrab-cpu-scale", "libx264"));
            if (options.OutputIndex == 0) result.Add(new("gdigrab", "libx264"));
        }
        workingPaths.TryGetValue(CacheKey(options), out var working);
        // Reuse a successful device path across reconnects, retaining all fallback candidates.
        return result.OrderBy(c => c == working ? 0 : c.Capture == options.PreferredCapture ? 1 : 2).ToArray();
    }

    /// <summary>ArgumentList avoids quoting and command-shell interpretation of paths/options.</summary>
    public static IReadOnlyList<string> BuildArguments(MediaOptions options, CaptureCandidate candidate, int rtpPort)
    {
        options.Validate();
        if (rtpPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(rtpPort));
        var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-fflags", "nobuffer", "-flags", "low_delay" };
        var width = $"trunc(min(iw,min({options.MaxWidth},{options.MaxHeight}*iw/ih))/2)*2";
        var height = "trunc(ih*ow/iw/2)*2";
        var gpuScale = $"scale_d3d11=width='{width}':height='{height}':format=nv12";
        var cpuScale = $"scale=w='{width}':h='{height}':flags=fast_bilinear";
        string filter;
        if (candidate.Capture.StartsWith("ddagrab", StringComparison.Ordinal))
        {
            a.AddRange(["-f", "lavfi", "-i", $"ddagrab=output_idx={options.OutputIndex}:framerate={options.Fps}:draw_mouse=0:dup_frames=1"]);
            filter = candidate.Capture == "ddagrab-cpu-scale" ? $"hwdownload,format=bgra,{cpuScale},format={(candidate.Encoder == "libx264" ? "yuv420p" : "nv12")}" : gpuScale;
            if (candidate.Capture == "ddagrab") filter += candidate.Encoder switch
            {
                "h264_qsv" => ",hwmap=derive_device=qsv",
                "libx264" => ",hwdownload,format=nv12,format=yuv420p",
                _ => ""
            };
        }
        else
        {
            if (candidate.Capture == "test") a.AddRange(["-re", "-f", "lavfi", "-i", $"testsrc2=size=1280x720:rate={options.Fps}"]);
            else if (candidate.Capture == "gdigrab")
            {
                var display = DisplayGeometry.Read(options.OutputIndex);
                a.AddRange(["-f", "gdigrab", "-framerate", options.Fps.ToString(), "-draw_mouse", "0",
                    "-offset_x", display.X.ToString(), "-offset_y", display.Y.ToString(), "-video_size", $"{display.Width}x{display.Height}", "-i", "desktop"]);
            }
            else throw new ArgumentException("Unknown capture source.");
            filter = cpuScale + (candidate.Encoder == "libx264" ? ",format=yuv420p" : ",format=nv12");
        }
        a.AddRange(["-an", "-vf", filter, "-c:v", candidate.Encoder, "-b:v", $"{options.BitrateKbps}k", "-maxrate", $"{options.BitrateKbps}k", "-bufsize", $"{Math.Max(100, options.BitrateKbps / 4)}k", "-g", options.Fps.ToString(), "-bf", "0"]);
        switch (candidate.Encoder)
        {
            case "h264_nvenc":
                a.AddRange(["-profile:v", "baseline", "-preset", "p1", "-tune", "ull", "-rc", "cbr", "-rc-lookahead", "0", "-zerolatency", "1", "-delay", "0", "-forced-idr", "1"]);
                break;
            case "h264_qsv":
                a.AddRange(["-profile:v", "baseline", "-preset", "veryfast", "-async_depth", "1", "-look_ahead", "0", "-look_ahead_depth", "0", "-low_delay_brc", "1", "-repeat_pps", "1"]);
                break;
            case "h264_amf":
                a.AddRange(["-profile:v", "constrained_baseline", "-usage", "ultralowlatency", "-quality", "speed", "-rc", "cbr", "-preanalysis", "0", "-preencode", "0", "-async_depth", "1", "-header_spacing", options.Fps.ToString()]);
                break;
            case "libx264":
                a.AddRange(["-profile:v", "baseline", "-preset", "ultrafast", "-tune", "zerolatency", "-x264-params", $"repeat-headers=1:scenecut=0:keyint={options.Fps}:min-keyint={options.Fps}:bframes=0:rc-lookahead=0:sync-lookahead=0", "-threads", "4"]);
                break;
            case "h264_mf":
                a.AddRange(["-profile:v", "66", "-hw_encoding", "1", "-rate_control", "cbr", "-scenario", "display_remoting"]);
                break;
            default: throw new ArgumentException("Unknown encoder.");
        }
        a.AddRange(["-fps_mode", "passthrough", "-flush_packets", "1", "-f", "rtp", "-payload_type", "96", "-rtpflags", "skip_rtcp", $"rtp://127.0.0.1:{rtpPort}?pkt_size=1200&buffer_size=65536&connect=1"]);
        return a;
    }

    /// <summary>Validates the variable RTP header, returning payload without copying.</summary>
    public static bool TryParseRtp(ReadOnlySpan<byte> packet, out int payloadOffset, out int payloadLength, out uint timestamp, out int marker)
    {
        payloadOffset = payloadLength = marker = 0;
        timestamp = 0;
        if (packet.Length < 12 || (packet[0] >> 6) != 2 || (packet[1] & 0x7f) != 96) return false;
        int offset = 12 + (packet[0] & 15) * 4;
        if (offset > packet.Length) return false;
        if ((packet[0] & 0x10) != 0)
        {
            if (offset + 4 > packet.Length) return false;
            offset += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2)) * 4;
            if (offset > packet.Length) return false;
        }
        var length = packet.Length - offset;
        if ((packet[0] & 0x20) != 0)
        {
            var padding = packet[^1];
            if (padding == 0 || padding > length) return false;
            length -= padding;
        }
        if (length <= 0) return false;
        payloadOffset = offset;
        payloadLength = length;
        timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        marker = packet[1] >> 7;
        return true;
    }

    private sealed class CaptureAttempt : IAsyncDisposable
    {
        private readonly MediaOptions _options;
        private readonly CaptureCandidate _candidate;
        private readonly Action<byte[], uint, int> _send;
        private readonly ICaptureProcessFactory _factory;
        private readonly CancellationTokenSource _stop;
        private readonly CancellationToken _callerCancellation;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _disposeGate = new(1, 1);
        private ICaptureProcess? _process;
        private UdpClient? _socket;
        private Task _receive = Task.CompletedTask;
        private Task _completion = Task.CompletedTask;
        private CancellationTokenRegistration _cancelRegistration;
        private bool _disposed;
        public Task Completion => _completion;
        public bool IsStopping => _disposed || _callerCancellation.IsCancellationRequested;
        public string ErrorDetail => _process?.ErrorDetail ?? "";
        /// <summary>Raised when the desktop agent restarted capture on another desktop.</summary>
        public event Action? Restarted;

        public CaptureAttempt(MediaOptions options, CaptureCandidate candidate, Action<byte[], uint, int> send,
            ICaptureProcessFactory factory, CancellationToken cancellationToken)
        {
            _options = options;
            _candidate = candidate;
            _send = send;
            _factory = factory;
            _callerCancellation = cancellationToken;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        public async Task StartAsync()
        {
            _socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _socket.Client.ReceiveBufferSize = 256 * 1024;
            var port = ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;
            _process = await _factory.StartAsync(_options, _candidate, port, _stop.Token);
            _process.Restarted += () => Restarted?.Invoke();
            _cancelRegistration = _stop.Token.Register(_process.Kill);
            _receive = ReceiveAsync();
            _completion = MonitorAsync();
            try { await _ready.Task.WaitAsync(TimeSpan.FromSeconds(_options.StartupTimeoutSeconds), _stop.Token); }
            catch (TimeoutException) { throw new TimeoutException($"No complete video frames within {_options.StartupTimeoutSeconds} seconds."); }
        }

        private async Task ReceiveAsync()
        {
            var frames = 0;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var packet = await _socket!.ReceiveAsync(_stop.Token);
                    if (!IPAddress.IsLoopback(packet.RemoteEndPoint.Address)) continue;
                    if (!TryParseRtp(packet.Buffer, out var offset, out var length, out var timestamp, out var marker)) continue;
                    _send(packet.Buffer.AsSpan(offset, length).ToArray(), timestamp, marker);
                    if (marker != 0 && ++frames >= 2) _ready.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
        }

        private async Task MonitorAsync()
        {
            var process = _process!;
            try
            {
                var exit = process.Exited;
                await Task.WhenAny(exit, _receive);
                if (!_stop.IsCancellationRequested)
                {
                    if (_receive.IsFaulted) await _receive;
                    try { await exit.WaitAsync(TimeSpan.FromSeconds(1)); } catch (TimeoutException) { }
                    throw new IOException("FFmpeg exited or stopped sending RTP. " + process.ErrorDetail);
                }
            }
            catch (Exception ex)
            {
                _ready.TrySetException(ex);
                throw;
            }
            finally
            {
                process.Kill();
                _stop.Cancel();
                try { await process.Exited.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _disposeGate.WaitAsync();
            try
            {
                if (_disposed) return;
                _disposed = true;
                _stop.Cancel();
                _process?.Kill();
                _socket?.Dispose();
                try { await Task.WhenAll(_completion, _receive).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                if (_process is not null)
                {
                    try { await _process.DisposeAsync(); } catch { }
                }
                _cancelRegistration.Dispose();
            }
            finally { _disposeGate.Release(); }
        }
    }
}

internal static class MediaStringExtensions
{
    public static string OrElse(this string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
