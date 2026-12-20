using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace RemoteControlHost;

internal enum FullControlState { Disabled, NotInstalled, ServiceStopped, NotAuthorized, UpdateRequired, Connecting, Active, Error }

internal sealed record FullControlStatus(FullControlState State, string Message)
{
    internal bool IsActive => State == FullControlState.Active;
}

/// <summary>
/// Host side of full control. It finds the Windows service, asks it for a SYSTEM desktop agent inside this
/// user's session and keeps one connection to it. Input, screen capture and the cursor go through the agent
/// whenever it is connected, so UAC prompts, Ctrl+Alt+Del and administrator windows work; without it the host
/// falls back to its own, more limited, local implementations.
/// </summary>
internal sealed class FullControlClient : IAsyncDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(8);

    private readonly Action<string> log;
    private readonly string? directPipe;
    private readonly CancellationTokenSource stop = new();
    private readonly object sync = new();
    private readonly Dictionary<int, AgentCaptureProcess> captures = [];
    private readonly AgentCursorSource cursor = new();
    private readonly Task runner;
    private CancellationTokenSource? pendingWake;
    private volatile Connection? connection;
    private volatile FullControlStatus status = new(FullControlState.Connecting, "Looking for the full-control service…");
    private volatile bool sasAllowed;
    private int captureIds;

    private FullControlClient(Action<string> log, string? directPipe = null)
    {
        this.log = log;
        this.directPipe = directPipe;
        CaptureFactory = new AgentCaptureProcessFactory(this);
        runner = Task.Run(RunAsync);
    }

    internal static FullControlClient? Current { get; private set; }

    internal static FullControlClient Start(Action<string> log)
    {
        var client = new FullControlClient(log);
        Current = client;
        return client;
    }

    /// <summary>Connects straight to a desktop agent pipe, bypassing the service. For tests and diagnostics.</summary>
    internal static FullControlClient StartDirect(string agentPipe, Action<string> log) => new(log, agentPipe);

    internal FullControlStatus Status => status;
    internal bool IsActive => connection is not null;
    internal bool TouchAvailable => connection is { TouchInjection: true };
    /// <summary>True when Windows policy lets the service send Ctrl+Alt+Del.</summary>
    internal bool SasAvailable => sasAllowed && IsActive;
    internal ICaptureProcessFactory CaptureFactory { get; }
    internal ICursorSource Cursor => cursor;

    internal event Action<FullControlStatus>? StatusChanged;
    /// <summary>The agent link ended; callers should release keys they believe are held.</summary>
    internal event Action? Disconnected;
    internal event Action<string, bool>? DesktopChanged;
    internal event Action? TouchFallback;

    private void SetStatus(FullControlStatus next)
    {
        if (status == next) return;
        status = next;
        log($"Full control: {next.State}: {next.Message}");
        try { StatusChanged?.Invoke(next); }
        catch (Exception ex) { log("Full control status handler failed: " + ex.Message); }
    }

    internal bool TrySendInput(NativeInput.INPUT[] events, bool reliable = false)
    {
        var link = connection;
        return link is not null && events.Length <= AgentProtocol.MaxInputEvents
            && link.TryEnqueue(AgentProtocol.InputFrame, AgentProtocol.EncodeInput(events), reliable);
    }

    internal bool TrySendTouch(TouchContact[] contacts)
    {
        var link = connection;
        if (link is not { TouchInjection: true }) return false;
        var move = Array.TrueForAll(contacts, c => c.Action == TouchAction.Move);
        return link.TryEnqueue(AgentProtocol.TouchFrame, AgentProtocol.EncodeTouch(contacts), reliable: !move) || move;
    }

    internal void ReleaseAllInput() => connection?.TrySendJson(new { type = "release_all" }, reliable: true);

    internal void ResetCursor()
    {
        cursor.Reset();
        connection?.TrySendJson(new { type = "cursor_reset" });
    }

    /// <summary>Asks the service to send Ctrl+Alt+Del to this session.</summary>
    /// <returns>Null on success, otherwise a message for the user.</returns>
    internal async Task<string?> SendSecureAttentionAsync(CancellationToken cancellationToken = default)
    {
        using var reply = await ControlRequestAsync(new { op = "send_sas" }, TimeSpan.FromSeconds(2), cancellationToken);
        if (reply is null) return "The full-control service is not reachable.";
        var root = reply.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return null;
        return root.ReadText("error") == "sas_policy_disabled"
            ? "Windows does not allow Ctrl+Alt+Del from services. Reinstall full control to enable the policy."
            : root.ReadText("message", "Windows did not accept Ctrl+Alt+Del.");
    }

    private async Task RunAsync()
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var probe = directPipe is null
                    ? await ProbeAsync(stop.Token)
                    : new Probe(directPipe, status, TimeSpan.Zero);
                if (probe.Pipe is null)
                {
                    SetStatus(probe.Status);
                    await DelayOrWakeAsync(probe.RetryAfter);
                    continue;
                }
                SetStatus(new FullControlStatus(FullControlState.Connecting, "Connecting to the desktop agent…"));
                await ConnectAndServeAsync(probe.Pipe, stop.Token);
                delay = TimeSpan.FromSeconds(1);
                SetStatus(new FullControlStatus(FullControlState.Connecting, "Reconnecting to the desktop agent…"));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                SetStatus(new FullControlStatus(FullControlState.Error, "Full control is unavailable: " + ex.Message));
            }
            try { await DelayOrWakeAsync(delay); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(15, delay.TotalSeconds * 2));
        }
    }

    /// <summary>Waits, but ends early when <see cref="RequestRefresh"/> is called, for example after setup.</summary>
    private async Task DelayOrWakeAsync(TimeSpan delay)
    {
        using var wakeSource = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        lock (sync) pendingWake = wakeSource;
        try { await Task.Delay(delay, wakeSource.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        finally
        {
            lock (sync)
                if (ReferenceEquals(pendingWake, wakeSource)) pendingWake = null;
        }
    }

    /// <summary>Probes the service again right away instead of waiting for the next scheduled attempt.</summary>
    internal void RequestRefresh()
    {
        lock (sync) pendingWake?.Cancel();
    }

    private sealed record Probe(string? Pipe, FullControlStatus Status, TimeSpan RetryAfter);

    private async Task<Probe> ProbeAsync(CancellationToken cancellationToken)
    {
        using var hello = await ControlRequestAsync(new { op = "hello" }, TimeSpan.FromMilliseconds(500), cancellationToken);
        if (hello is null)
        {
            return ServiceInstaller.QueryState() switch
            {
                ServiceInstallState.NotInstalled => new Probe(null,
                    new FullControlStatus(FullControlState.NotInstalled, "Full control is not enabled."), TimeSpan.FromSeconds(10)),
                ServiceInstallState.Stopped => new Probe(null,
                    new FullControlStatus(FullControlState.ServiceStopped, "The full-control service is not running."), TimeSpan.FromSeconds(5)),
                _ => new Probe(null,
                    new FullControlStatus(FullControlState.Error, "The full-control service is not reachable."), TimeSpan.FromSeconds(5)),
            };
        }
        var root = hello.RootElement;
        if (!root.TryGetInt("protocol", out var protocol) || protocol != AgentProtocol.Version)
            return new Probe(null, new FullControlStatus(FullControlState.UpdateRequired,
                "The installed full-control service does not match this host. Update full control."), TimeSpan.FromSeconds(15));
        if (!root.TryGetProperty("authorized", out var authorized) || authorized.ValueKind != JsonValueKind.True)
            return new Probe(null, new FullControlStatus(FullControlState.NotAuthorized,
                "Full control is installed for other Windows accounts. Enable it for this account."), TimeSpan.FromSeconds(15));
        sasAllowed = root.TryGetProperty("sas", out var sas) && sas.ValueKind == JsonValueKind.True;

        using var open = await ControlRequestAsync(new { op = "open_agent" }, TimeSpan.FromSeconds(2), cancellationToken);
        var reply = open?.RootElement;
        var pipe = reply?.ReadText("pipe");
        if (reply is not { } answer || !answer.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
            || !AgentProtocol.IsValidAgentPipeName(pipe))
            return new Probe(null, new FullControlStatus(FullControlState.Error,
                reply?.ReadText("message", "The full-control service could not start its desktop agent.")
                ?? "The full-control service did not answer."), TimeSpan.FromSeconds(5));
        return new Probe(pipe, status, TimeSpan.Zero);
    }

    /// <summary>One request and one reply on the service's control pipe; null when the service is unreachable.</summary>
    private static async Task<JsonDocument?> ControlRequestAsync(object request, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", AgentProtocol.ControlPipe, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync((int)connectTimeout.TotalMilliseconds, cancellationToken); }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return null; }
        // Only a real service runs in session 0; refuse a look-alike pipe created by a user process.
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var serverSession) || serverSession != 0) return null;
        var channel = new FrameChannel(pipe);
        await channel.SendJsonAsync(request, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var frame = await channel.ReceiveAsync(timeout.Token);
        return frame is { Kind: AgentProtocol.JsonFrame } ? AgentProtocol.ParseJson(frame.Value.Payload) : null;
    }

    private async Task ConnectAndServeAsync(string pipeName, CancellationToken cancellationToken)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(5000, cancellationToken);
        var channel = new FrameChannel(client);
        await channel.SendJsonAsync(new
        {
            type = "hello", protocol = AgentProtocol.Version,
            host = typeof(FullControlClient).Assembly.GetName().Version?.ToString() ?? "",
        }, cancellationToken);
        bool touchInjection;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var reply = await channel.ReceiveAsync(timeout.Token);
            if (reply is not { Kind: AgentProtocol.JsonFrame }) throw new IOException("The desktop agent did not answer.");
            using var document = AgentProtocol.ParseJson(reply.Value.Payload);
            if (document.RootElement.ReadText("type") != "hello_ok")
                throw new IOException("The desktop agent refused this host.");
            touchInjection = document.RootElement.TryGetProperty("touchInjection", out var touch)
                && touch.ValueKind == JsonValueKind.True;
            log($"Desktop agent {document.RootElement.ReadText("agent")} ready on desktop '{document.RootElement.ReadText("desktop")}'.");
        }
        var link = new Connection(channel, touchInjection);
        connection = link;
        cursor.Reset();
        link.TrySendJson(new { type = "cursor_reset" });
        SetStatus(new FullControlStatus(FullControlState.Active,
            "Full Control is active. Protected screens and elevated apps are available."));
        try { await link.RunAsync(this, cancellationToken); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or JsonException)
        {
            log("Desktop agent link ended: " + ex.Message);
        }
        finally
        {
            connection = null;
            FailCaptures("The desktop agent disconnected.");
            try { Disconnected?.Invoke(); } catch (Exception ex) { log("Disconnect handler failed: " + ex.Message); }
        }
    }

    private void Dispatch(Connection link, Frame frame)
    {
        if (frame.Kind != AgentProtocol.JsonFrame) return;
        using var document = AgentProtocol.ParseJson(frame.Payload);
        var message = document.RootElement;
        var type = message.ReadText("type");
        switch (type)
        {
            case "pong": link.NotePong(); break;
            case "desktop":
                var name = message.ReadText("name");
                log($"Input desktop changed to '{name}'.");
                DesktopChanged?.Invoke(name, message.TryGetProperty("secure", out var secure) && secure.ValueKind == JsonValueKind.True);
                break;
            case "cursor": cursor.Update(ParseCursor(message)); break;
            case "input_error": log("Desktop agent: " + message.ReadText("message")); break;
            case "touch_fallback": TouchFallback?.Invoke(); break;
            default:
                if (type.StartsWith("capture_", StringComparison.Ordinal) && message.TryGetInt("id", out var id))
                {
                    AgentCaptureProcess? capture;
                    lock (sync) captures.TryGetValue(id, out capture);
                    capture?.OnMessage(type, message);
                }
                break;
        }
    }

    private static CursorSnapshot ParseCursor(JsonElement message)
    {
        var image = message.ReadText("image");
        if (image.Length > 100 * 1024 || !message.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True
            || !message.TryGetInt("width", out var width) || !message.TryGetInt("height", out var height)
            || !message.TryGetInt("hotspotX", out var hotspotX) || !message.TryGetInt("hotspotY", out var hotspotY))
            return new CursorSnapshot(false, 0, 0, 0, 0, "");
        return new CursorSnapshot(true, width, height, hotspotX, hotspotY, image);
    }

    private void FailCaptures(string reason)
    {
        AgentCaptureProcess[] all;
        lock (sync) all = [.. captures.Values];
        foreach (var capture in all) capture.Fail(reason);
    }

    internal void SendCaptureStop(int id) => connection?.TrySendJson(new { type = "capture_stop", id });

    internal void Forget(int id)
    {
        lock (sync) captures.Remove(id);
    }

    internal async Task<AgentCaptureProcess> StartCaptureAsync(
        MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort, CancellationToken cancellationToken)
    {
        var link = connection ?? throw new IOException("The desktop agent is not connected.");
        var id = Interlocked.Increment(ref captureIds);
        var process = new AgentCaptureProcess(this, id);
        lock (sync) captures[id] = process;
        try
        {
            if (!link.TrySendJson(CaptureRequest.ToMessage(id, options, candidate, rtpPort)))
                throw new IOException("The desktop agent connection is busy.");
            await process.Started.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return process;
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await runner.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        if (ReferenceEquals(Current, this)) Current = null;
    }

    /// <summary>One live link: an ordered outbound queue, a reader and a heartbeat.</summary>
    private sealed class Connection(FrameChannel channel, bool touchInjection)
    {
        internal bool TouchInjection { get; } = touchInjection;
        private readonly Channel<(byte Kind, byte[] Payload)> outbound = Channel.CreateBounded<(byte, byte[])>(
            new BoundedChannelOptions(4096) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private long lastPong = Environment.TickCount64;

        internal bool TryEnqueue(byte kind, byte[] payload, bool reliable = false)
        {
            if (kind == AgentProtocol.TouchFrame && !reliable && outbound.Reader.Count >= 32) return false;
            if (outbound.Writer.TryWrite((kind, payload))) return true;
            if (!reliable) return false;
            // Apply backpressure only to transitions. Disconnect completes the writer and releases waiters.
            try { outbound.Writer.WriteAsync((kind, payload)).AsTask().GetAwaiter().GetResult(); return true; }
            catch (ChannelClosedException) { return false; }
        }

        internal bool TrySendJson(object message, bool reliable = false) =>
            TryEnqueue(AgentProtocol.JsonFrame, JsonSerializer.SerializeToUtf8Bytes(message), reliable);

        internal void NotePong() => Volatile.Write(ref lastPong, Environment.TickCount64);

        internal async Task RunAsync(FullControlClient owner, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = linked.Token;
            var writer = Task.Run(async () =>
            {
                await foreach (var item in outbound.Reader.ReadAllAsync(token))
                    await channel.SendAsync(item.Kind, item.Payload, token);
            }, CancellationToken.None);
            var heartbeat = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(PingInterval);
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (Environment.TickCount64 - Volatile.Read(ref lastPong) > PongTimeout.TotalMilliseconds)
                        throw new IOException("The desktop agent stopped responding.");
                    TrySendJson(new { type = "ping" });
                }
            }, CancellationToken.None);
            var reader = Task.Run(async () =>
            {
                while (true)
                {
                    var frame = await channel.ReceiveAsync(token);
                    if (frame is null) return;
                    owner.Dispatch(this, frame.Value);
                }
            }, CancellationToken.None);
            try { await await Task.WhenAny(writer, heartbeat, reader); }
            finally
            {
                linked.Cancel();
                outbound.Writer.TryComplete();
                try { await Task.WhenAll(writer, heartbeat, reader); } catch { }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
}

/// <summary>Creates FFmpeg capture processes inside the SYSTEM agent, which follows the input desktop.</summary>
internal sealed class AgentCaptureProcessFactory(FullControlClient owner) : ICaptureProcessFactory
{
    public bool FollowsDesktopSwitches => true;

    public async Task<ICaptureProcess> StartAsync(
        MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort, CancellationToken cancellationToken) =>
        await owner.StartCaptureAsync(options, candidate, rtpPort, cancellationToken);
}

internal sealed class AgentCaptureProcess : ICaptureProcess
{
    private readonly FullControlClient owner;
    private readonly int id;
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string detail = "";
    private int stopped;

    internal AgentCaptureProcess(FullControlClient owner, int id)
    {
        this.owner = owner;
        this.id = id;
    }

    internal Task Started => started.Task;
    public Task Exited => exited.Task;
    public string ErrorDetail => detail;
    public event Action? Restarted;

    internal void OnMessage(string type, JsonElement message)
    {
        switch (type)
        {
            case "capture_started": started.TrySetResult(); break;
            case "capture_restarted": Restarted?.Invoke(); break;
            case "capture_exited":
                detail = message.ReadText("stderr");
                started.TrySetException(new IOException("FFmpeg exited right after starting. " + detail));
                exited.TrySetResult();
                break;
            case "capture_failed":
                detail = message.ReadText("error");
                started.TrySetException(new IOException(detail));
                exited.TrySetResult();
                break;
        }
    }

    internal void Fail(string reason)
    {
        detail = reason;
        started.TrySetException(new IOException(reason));
        exited.TrySetResult();
    }

    public void Kill()
    {
        // The agent ignores a stop for a capture that is no longer current, so repeating it is harmless.
        if (Interlocked.Exchange(ref stopped, 1) == 0) owner.SendCaptureStop(id);
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        owner.Forget(id);
        exited.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>The last cursor image pushed by the agent, which can read it on the secure desktop too.</summary>
internal sealed class AgentCursorSource : ICursorSource
{
    private readonly object gate = new();
    private CursorSnapshot? latest;
    private bool changed = true;

    internal void Update(CursorSnapshot snapshot)
    {
        lock (gate)
        {
            latest = snapshot;
            changed = true;
        }
    }

    public bool TryReadChanged(out CursorSnapshot snapshot, bool force = false)
    {
        lock (gate)
        {
            snapshot = latest ?? new CursorSnapshot(false, 0, 0, 0, 0, "");
            if (!force && !changed) return false;
            changed = false;
            return true;
        }
    }

    public void Reset()
    {
        lock (gate) changed = true;
    }
}

/// <summary>Reads the cursor from the agent while it is connected and from this process otherwise.</summary>
internal sealed class AdaptiveCursorSource(ICursorSource local, FullControlClient? full) : ICursorSource
{
    private bool lastWasAgent;

    public bool TryReadChanged(out CursorSnapshot snapshot, bool force = false)
    {
        var useAgent = full is { IsActive: true };
        // A switch of source changes what the browser should show, so resend the cursor once.
        if (useAgent != lastWasAgent) force = true;
        lastWasAgent = useAgent;
        return useAgent ? full!.Cursor.TryReadChanged(out snapshot, force) : local.TryReadChanged(out snapshot, force);
    }

    public void Reset()
    {
        local.Reset();
        full?.ResetCursor();
    }
}

/// <summary>--diagnose-full-control: checks the service, the desktop agent and capture through the agent.</summary>
internal static class FullControlDiagnostics
{
    internal static async Task<(bool Passed, string Report)> RunAsync(MediaOptions media, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var state = ServiceInstaller.QueryState();
        lines.Add($"Service: {state}");
        if (state != ServiceInstallState.Running)
        {
            lines.Add("FAIL: full control is not installed or not running. Run --install-service or use Enable full control.");
            return (false, string.Join(Environment.NewLine, lines));
        }
        await using var client = FullControlClient.Start(_ => { });
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (!client.IsActive && waiting.Elapsed < TimeSpan.FromSeconds(25))
            await Task.Delay(100, cancellationToken);
        lines.Add($"Desktop agent: {client.Status.State}: {client.Status.Message}");
        if (!client.IsActive) return (false, string.Join(Environment.NewLine, lines) + Environment.NewLine + "FAIL: no desktop agent.");
        lines.Add("Ctrl+Alt+Del: " + (client.SasAvailable ? "available" : "blocked by policy; run --install-service again"));

        long frames = 0, bytes = 0;
        var passed = true;
        await using var video = new VideoPipeline(media, (payload, _, marker) =>
        {
            Interlocked.Add(ref bytes, payload.Length);
            if (marker != 0) Interlocked.Increment(ref frames);
        }, null, client.CaptureFactory);
        try
        {
            await video.StartAsync(cancellationToken);
            await Task.Delay(3000, cancellationToken);
            var seen = Interlocked.Read(ref frames);
            passed = seen >= 10;
            lines.Add($"Capture through the agent ({video.ActiveCapture}/{video.ActiveEncoder}): {seen} frames, {Interlocked.Read(ref bytes)} bytes in 3 s: {(passed ? "PASS" : "FAIL")}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            passed = false;
            lines.Add("Capture through the agent: FAIL: " + ex.Message);
        }
        return (passed, string.Join(Environment.NewLine, lines));
    }
}
