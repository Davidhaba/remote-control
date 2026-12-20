using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;

namespace RemoteControlHost;

/// <summary>
/// The SYSTEM process that runs inside the user's session. It injects input and runs FFmpeg on whichever
/// desktop currently receives input, including the secure Winlogon desktop (UAC, Ctrl+Alt+Del, lock screen),
/// which a normal user process can neither see nor control. It serves exactly one authorized client.
/// </summary>
internal static class DesktopAgent
{
    internal static async Task<int> RunAsync(string[] args)
    {
        string? pipe = null, sid = null, ffmpeg = null;
        var debug = false;
        var userMode = false;
        var idleSeconds = 120;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--pipe": pipe = args[++i]; break;
                    case "--user-sid": sid = args[++i]; break;
                    case "--ffmpeg": ffmpeg = args[++i]; break;
                    case "--idle-seconds": idleSeconds = int.Parse(args[++i]); break;
                    case "--debug": debug = true; break;
                    case "--allow-user-mode": userMode = true; break;
                }
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException)
        {
            return 2;
        }

        var logDirectory = userMode
            ? Path.Combine(Path.GetTempPath(), "RemoteControlHost", "logs")
            : AgentProtocol.LogDirectory;
        try
        {
            if (!userMode) SecureDirectory.Ensure(logDirectory);
            HostLog.Start(debug, logDirectory, "agent");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Never write as SYSTEM into a folder an unprivileged user could have prepared.
            Trace.WriteLine("Agent logging disabled: " + ex.Message);
        }
        try
        {
            if (!AgentProtocol.IsValidAgentPipeName(pipe) || string.IsNullOrEmpty(sid))
                throw new ArgumentException("The agent needs --pipe and --user-sid.");
            if (!userMode && !Elevation.IsSystem())
                throw new InvalidOperationException("The desktop agent must run as SYSTEM.");
            // A caller-chosen FFmpeg path is accepted only for unprivileged test runs.
            var ffmpegPath = userMode && ffmpeg is not null ? ffmpeg : Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (!File.Exists(ffmpegPath)) throw new FileNotFoundException("The agent's FFmpeg is missing.", ffmpegPath);
            InputController.SetProcessDpiAwarenessContext(-4);
            HostLog.Info($"Desktop agent {typeof(DesktopAgent).Assembly.GetName().Version} started in session {Process.GetCurrentProcess().SessionId} as {WindowsIdentity.GetCurrent().Name}.");
            using var stop = new CancellationTokenSource();
            var server = new AgentServer(pipe!, new SecurityIdentifier(sid), ffmpegPath, TimeSpan.FromSeconds(Math.Clamp(idleSeconds, 5, 3600)));
            return await server.RunAsync(stop.Token);
        }
        catch (Exception ex)
        {
            HostLog.Error("Desktop agent failed", ex);
            return 1;
        }
        finally { await HostLog.StopAsync(); }
    }
}

internal sealed class AgentServer
{
    private readonly string pipeName;
    private readonly SecurityIdentifier allowedUser;
    private readonly string ffmpegPath;
    private readonly TimeSpan idleTimeout;
    private readonly int sessionId = Process.GetCurrentProcess().SessionId;

    internal AgentServer(string pipeName, SecurityIdentifier allowedUser, string ffmpegPath, TimeSpan idleTimeout)
    {
        this.pipeName = pipeName;
        this.allowedUser = allowedUser;
        this.ffmpegPath = ffmpegPath;
        this.idleTimeout = idleTimeout;
    }

    internal async Task<int> RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = CreatePipe();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
            idle.CancelAfter(idleTimeout);
            try { await pipe.WaitForConnectionAsync(idle.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                HostLog.Info("No client for " + idleTimeout.TotalSeconds + " s; the agent exits and is restarted on demand.");
                return 0;
            }
            try { await ServeAsync(pipe, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HostLog.Error("Client session failed", ex);
            }
        }
        return 0;
    }

    private NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            allowedUser, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 64 * 1024, 64 * 1024, security);
    }

    private bool Authenticate(NamedPipeServerStream pipe, out string failure)
    {
        failure = "";
        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var clientSession) || clientSession != (uint)sessionId)
        {
            failure = "The client is not in this session.";
            return false;
        }
        string? sid = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
        });
        if (!string.Equals(sid, allowedUser.Value, StringComparison.OrdinalIgnoreCase))
        {
            failure = "The client is not the authorized Windows user.";
            return false;
        }
        return true;
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        if (!Authenticate(pipe, out var failure))
        {
            HostLog.Error("Rejected a client: " + failure);
            return;
        }
        var channel = new FrameChannel(pipe);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = session.Token;
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var hello = await channel.ReceiveAsync(handshakeTimeout.Token);
        if (hello is not { Kind: AgentProtocol.JsonFrame }) return;
        using (var helloDocument = AgentProtocol.ParseJson(hello.Value.Payload))
        {
            var root = helloDocument.RootElement;
            if (root.ReadText("type") != "hello" || !root.TryGetInt("protocol", out var protocol) || protocol != AgentProtocol.Version)
            {
                await channel.SendJsonAsync(new { type = "hello_error", error = "protocol_mismatch", protocol = AgentProtocol.Version }, token);
                return;
            }
        }
        await channel.SendJsonAsync(new
        {
            type = "hello_ok", protocol = AgentProtocol.Version, touchInjection = true,
            agent = typeof(AgentServer).Assembly.GetName().Version?.ToString() ?? "",
            system = Elevation.IsSystem(), session = sessionId,
            desktop = InteractiveDesktop.GetInputDesktopName(),
        }, token);
        HostLog.Info("Client connected.");

        // Messages to the client never block the input or capture paths.
        void Notify(object message) => _ = NotifyAsync(message);
        async Task NotifyAsync(object message)
        {
            try { await channel.SendJsonAsync(message, token); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
        }

        using var worker = new DesktopWorker(
            name => Notify(new { type = "desktop", name, secure = !string.Equals(name, InteractiveDesktop.DefaultName, StringComparison.OrdinalIgnoreCase) }),
            snapshot => Notify(new
            {
                type = "cursor", available = snapshot.Available, width = snapshot.Width, height = snapshot.Height,
                hotspotX = snapshot.HotspotX, hotspotY = snapshot.HotspotY, image = snapshot.Image,
            }),
            message => Notify(new { type = "input_error", message }),
            () => Notify(new { type = "touch_fallback" }));
        await using var capture = new CaptureSupervisor(channel, ffmpegPath, () => worker.CurrentDesktop, token);
        var rejectedBatches = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = await channel.ReceiveAsync(token);
                if (frame is null) break;
                if (frame.Value.Kind == AgentProtocol.InputFrame)
                {
                    if (AgentProtocol.TryDecodeInput(frame.Value.Payload, out var events)) worker.Enqueue(events);
                    else if (++rejectedBatches <= 3) HostLog.Error("Rejected an invalid input batch.");
                    continue;
                }
                if (frame.Value.Kind == AgentProtocol.TouchFrame)
                {
                    if (AgentProtocol.TryDecodeTouch(frame.Value.Payload, out var contacts)) worker.EnqueueTouch(contacts);
                    else if (++rejectedBatches <= 3) HostLog.Error("Rejected an invalid touch batch.");
                    continue;
                }
                if (frame.Value.Kind != AgentProtocol.JsonFrame) continue;
                using var document = AgentProtocol.ParseJson(frame.Value.Payload);
                var message = document.RootElement;
                switch (message.ReadText("type"))
                {
                    case "ping": await channel.SendJsonAsync(new { type = "pong" }, token); break;
                    case "capture_start":
                        if (CaptureRequest.TryParse(message, out var request, out var error)) capture.Start(request);
                        else
                        {
                            message.TryGetInt("id", out var id);
                            HostLog.Error("Rejected a capture request: " + error);
                            await channel.SendJsonAsync(new { type = "capture_failed", id, error }, token);
                        }
                        break;
                    case "capture_stop":
                        if (message.TryGetInt("id", out var stoppedId)) capture.Stop(stoppedId);
                        break;
                    case "release_all": worker.ReleaseAll(); break;
                    case "cursor_reset": worker.ResetCursor(); break;
                }
            }
        }
        finally
        {
            session.Cancel();
            worker.ReleaseAll();
            HostLog.Info("Client disconnected. Releasing held keys, buttons and contacts.");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(
        Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint sessionId);
}

/// <summary>
/// One dedicated thread attaches to the input desktop and performs every desktop-bound operation:
/// SendInput, desktop-change detection and cursor reads. The thread never creates windows, which
/// would make SetThreadDesktop fail.
/// </summary>
internal sealed class DesktopWorker : IDisposable
{
    private const uint KeyUp = 0x0002, MouseLeftDown = 0x0002, MouseLeftUp = 0x0004, MouseRightDown = 0x0008,
        MouseRightUp = 0x0010, MouseMiddleDown = 0x0020, MouseMiddleUp = 0x0040;
    private abstract record Work;
    private sealed record InputWork(NativeInput.INPUT[] Events) : Work;
    private sealed record TouchWork(TouchContact[] Contacts) : Work;
    private sealed record ReleaseWork : Work;

    private readonly BlockingCollection<Work> queue = new(new ConcurrentQueue<Work>(), 4096);
    private readonly Thread thread;
    private readonly InteractiveDesktop.Binding binding = new();
    private readonly TouchInjector touch;
    private readonly CursorCapture cursor = new();
    private readonly Dictionary<ulong, NativeInput.INPUT> pressedKeys = [];
    private readonly HashSet<uint> pressedButtons = [];
    private readonly Action<string> desktopChanged;
    private readonly Action<CursorSnapshot> cursorChanged;
    private readonly Action<string> failed;
    private volatile string? currentDesktop;
    private volatile bool resetCursor = true;
    private long lastError;
    private volatile bool stop;

    internal DesktopWorker(Action<string> desktopChanged, Action<CursorSnapshot> cursorChanged, Action<string> failed,
        Action touchFallback)
    {
        this.desktopChanged = desktopChanged;
        this.cursorChanged = cursorChanged;
        this.failed = failed;
        // Lazy user32 initialization and all touch operations stay on Run's windowless thread.
        touch = new TouchInjector(contact => Inject(binding, [contact.AsMouse()], touchMouse: true), error =>
        {
            ReportError($"Windows touch unavailable on '{binding.Name}' (error {error}). Using mouse input.");
            touchFallback();
        }, error =>
        {
            ReportError($"InjectTouchInput failed on '{binding.Name}' (error {error}).");
            return !Sync(binding);
        });
        thread = new Thread(Run) { IsBackground = true, Name = "Desktop agent input" };
        thread.Start();
    }

    /// <summary>The desktop this worker is attached to, or null before the first attachment.</summary>
    internal string? CurrentDesktop => currentDesktop;

    internal void Enqueue(NativeInput.INPUT[] events)
    {
        if (!queue.TryAdd(new InputWork(events))) ReportError("The input queue is full; input was dropped.");
    }

    internal void EnqueueTouch(TouchContact[] contacts)
    {
        var work = new TouchWork(contacts);
        // Leave capacity for keys and transitions. Dropped moves never change the injector's snapshot.
        if (Array.TrueForAll(contacts, c => c.Action == TouchAction.Move))
        {
            if (queue.Count < 32) queue.TryAdd(work);
        }
        else queue.Add(work);
    }

    internal void ReleaseAll() => queue.Add(new ReleaseWork());

    internal void ResetCursor() => resetCursor = true;

    private void Run()
    {
        using (binding)
        {
            try { ProcessQueue(); }
            finally { ReleaseHeldInput(binding); }
        }
    }

    private void ProcessQueue()
    {
        long lastSync = 0, lastCursor = 0;
        while (!stop)
        {
            queue.TryTake(out var work, TouchInjector.RefreshMs);
            var now = Environment.TickCount64;
            if (work is not null || touch.NeedsRefresh || now - lastSync >= 100)
            {
                Sync(binding);
                lastSync = now;
            }
            switch (work)
            {
                case InputWork input: Inject(binding, input.Events); break;
                case TouchWork contacts: touch.Apply(contacts.Contacts); break;
                case ReleaseWork: ReleaseHeldInput(binding); break;
            }
            touch.Refresh();
            if (now - lastCursor >= 150 || resetCursor)
            {
                ReadCursor();
                lastCursor = now;
            }
        }
    }

    // True means a different desktop is active. Never replay a previous desktop's gesture there.
    private bool Sync(InteractiveDesktop.Binding binding)
    {
        if (binding.TrySync(out var changed))
        {
            if (!changed) return false;
            touch.ReleaseAll(canceled: true);
            currentDesktop = binding.Name;
            HostLog.Info($"Input desktop: {binding.Name}");
            cursor.Reset();
            resetCursor = true;
            desktopChanged(binding.Name ?? "");
            return true;
        }
        ReportError($"Cannot attach to the input desktop (error {binding.LastError}).");
        return false;
    }

    private void Inject(InteractiveDesktop.Binding binding, NativeInput.INPUT[] events, bool touchMouse = false)
    {
        var sent = (int)NativeInput.SendInput((uint)events.Length, events, NativeInput.InputSize);
        if (sent < events.Length)
        {
            var error = Marshal.GetLastWin32Error();
            // The input desktop may have switched between the check and the call: re-attach and retry once.
            // A touch-derived press or drag belongs only to its original desktop.
            if (Sync(binding) && touchMouse && (events[0].data.mouse.flags & MouseLeftUp) == 0) return;
            var remaining = events[sent..];
            var retried = (int)NativeInput.SendInput((uint)remaining.Length, remaining, NativeInput.InputSize);
            Track(events.AsSpan(0, sent + retried));
            if (sent + retried < events.Length)
                ReportError($"Windows blocked input on desktop '{binding.Name}' (error {error}).");
            return;
        }
        Track(events);
    }

    /// <summary>Remembers pressed keys and buttons so a vanished client cannot leave them stuck.</summary>
    private void Track(ReadOnlySpan<NativeInput.INPUT> events)
    {
        foreach (var item in events)
        {
            if (item.type == NativeInput.KeyboardType)
            {
                var key = item.data.keyboard;
                var id = ((ulong)key.flags & 0x5) << 40 | (ulong)key.vk << 16 | key.scan;
                if ((key.flags & KeyUp) != 0) pressedKeys.Remove(id);
                else pressedKeys[id] = item;
            }
            else if (item.type == NativeInput.MouseType)
            {
                var flags = item.data.mouse.flags;
                if ((flags & MouseLeftDown) != 0) pressedButtons.Add(MouseLeftUp);
                if ((flags & MouseRightDown) != 0) pressedButtons.Add(MouseRightUp);
                if ((flags & MouseMiddleDown) != 0) pressedButtons.Add(MouseMiddleUp);
                if ((flags & MouseLeftUp) != 0) pressedButtons.Remove(MouseLeftUp);
                if ((flags & MouseRightUp) != 0) pressedButtons.Remove(MouseRightUp);
                if ((flags & MouseMiddleUp) != 0) pressedButtons.Remove(MouseMiddleUp);
            }
        }
    }

    private void ReleaseHeldInput(InteractiveDesktop.Binding binding)
    {
        touch.ReleaseAll(canceled: true);
        if (pressedKeys.Count == 0 && pressedButtons.Count == 0) return;
        Sync(binding);
        var releases = new List<NativeInput.INPUT>();
        foreach (var key in pressedKeys.Values)
        {
            var release = key;
            release.data.keyboard.flags |= KeyUp;
            releases.Add(release);
        }
        foreach (var button in pressedButtons)
            releases.Add(new NativeInput.INPUT { type = NativeInput.MouseType, data = new NativeInput.InputUnion { mouse = new NativeInput.MOUSEINPUT { flags = button } } });
        pressedKeys.Clear();
        pressedButtons.Clear();
        var array = releases.ToArray();
        NativeInput.SendInput((uint)array.Length, array, NativeInput.InputSize);
    }

    private void ReadCursor()
    {
        var force = resetCursor;
        resetCursor = false;
        try
        {
            if (cursor.TryReadChanged(out var snapshot, force)) cursorChanged(snapshot);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            HostLog.Debug("Cursor read failed: " + ex.Message);
        }
    }

    private void ReportError(string message)
    {
        // Transitions between desktops can fail briefly; log and report at most every two seconds.
        var now = Environment.TickCount64;
        if (now - Interlocked.Exchange(ref lastError, now) < 2000) return;
        HostLog.Error(message);
        failed(message);
    }

    public void Dispose()
    {
        stop = true;
        queue.CompleteAdding();
        thread.Join(TimeSpan.FromSeconds(3));
    }
}

/// <summary>
/// Runs FFmpeg on the current input desktop and moves it to the new desktop whenever input switches
/// (for example to the UAC prompt). The host keeps receiving RTP on the same loopback port.
/// </summary>
internal sealed class CaptureSupervisor : IAsyncDisposable
{
    private readonly FrameChannel channel;
    private readonly string ffmpegPath;
    private readonly Func<string?> currentDesktop;
    private readonly CancellationToken sessionToken;
    private readonly Channel<Command> commands = Channel.CreateUnbounded<Command>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task processor;

    private readonly record struct Command(CaptureRequest? Start, int StopId);

    internal CaptureSupervisor(FrameChannel channel, string ffmpegPath, Func<string?> currentDesktop, CancellationToken sessionToken)
    {
        this.channel = channel;
        this.ffmpegPath = ffmpegPath;
        this.currentDesktop = currentDesktop;
        this.sessionToken = sessionToken;
        processor = Task.Run(ProcessCommandsAsync);
    }

    /// <summary>Starts capture, replacing a running one. Never blocks the caller.</summary>
    internal void Start(CaptureRequest request) => commands.Writer.TryWrite(new Command(request, 0));

    /// <summary>Stops the capture with this id. A late stop for an older capture is ignored.</summary>
    internal void Stop(int id) => commands.Writer.TryWrite(new Command(null, id));

    /// <summary>Applies start/stop commands in order so a restart never overlaps its predecessor.</summary>
    private async Task ProcessCommandsAsync()
    {
        CancellationTokenSource? current = null;
        var currentId = 0;
        var running = Task.CompletedTask;
        async Task StopCurrentAsync()
        {
            if (current is null) return;
            current.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            current.Dispose();
            current = null;
        }
        try
        {
            await foreach (var command in commands.Reader.ReadAllAsync(sessionToken))
            {
                if (command.Start is null)
                {
                    if (command.StopId == currentId) await StopCurrentAsync();
                    continue;
                }
                await StopCurrentAsync();
                var request = command.Start;
                currentId = request.Id;
                current = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                var token = current.Token;
                running = Task.Run(() => RunAsync(request, token), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally { await StopCurrentAsync(); }
    }

    private async Task RunAsync(CaptureRequest request, CancellationToken token)
    {
        string commandLine;
        try
        {
            commandLine = Elevation.QuoteArgument(ffmpegPath) + " " + Elevation.JoinArguments(
                VideoPipeline.BuildArguments(request.ToOptions(ffmpegPath), request.Candidate, request.RtpPort));
        }
        catch (ArgumentException ex)
        {
            await SendAsync(new { type = "capture_failed", id = request.Id, error = ex.Message });
            return;
        }
        var first = true;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var desktop = currentDesktop() ?? InteractiveDesktop.GetInputDesktopName() ?? InteractiveDesktop.DefaultName;
                var lifetime = Stopwatch.StartNew();
                LaunchedProcess child;
                try { child = Win32Process.StartOnDesktop(commandLine, desktop, captureStandardError: true, AppContext.BaseDirectory); }
                catch (Exception ex)
                {
                    HostLog.Error($"Cannot start FFmpeg on desktop '{desktop}'", ex);
                    await SendAsync(new { type = "capture_failed", id = request.Id, error = ex.Message });
                    return;
                }
                using (child)
                {
                    HostLog.Info($"FFmpeg {child.ProcessId} capturing desktop '{desktop}' ({request.Capture}/{request.Encoder}).");
                    await SendAsync(first
                        ? new { type = "capture_started", id = request.Id, pid = child.ProcessId, desktop }
                        : new { type = "capture_restarted", id = request.Id, pid = child.ProcessId, desktop });
                    first = false;
                    var desktopChanged = false;
                    while (!child.HasExited)
                    {
                        await Task.WhenAny(child.ExitCode, Task.Delay(50, token));
                        token.ThrowIfCancellationRequested();
                        var now = currentDesktop();
                        if (!child.HasExited && now is not null && !string.Equals(now, desktop, StringComparison.OrdinalIgnoreCase))
                        {
                            desktopChanged = true;
                            break;
                        }
                    }
                    if (desktopChanged)
                    {
                        await SendAsync(new { type = "capture_restarting", id = request.Id, reason = "desktop", desktop = currentDesktop() });
                        child.Kill();
                        await child.Exited;
                        continue;
                    }
                    await child.Exited;
                    var exitCode = await child.ExitCode;
                    if (lifetime.Elapsed < TimeSpan.FromSeconds(2))
                    {
                        // A capture path that fails immediately is reported; the host then tries the next one.
                        HostLog.Error($"FFmpeg exited with code {exitCode} right after starting: {child.ErrorDetail}");
                        await SendAsync(new { type = "capture_exited", id = request.Id, exitCode, stderr = child.ErrorDetail });
                        return;
                    }
                    HostLog.Info($"FFmpeg exited with code {exitCode}; restarting capture.");
                    await SendAsync(new { type = "capture_restarting", id = request.Id, reason = "exited", exitCode });
                }
                await Task.Delay(200, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            HostLog.Error("Capture supervisor failed", ex);
            await SendAsync(new { type = "capture_failed", id = request.Id, error = ex.Message });
        }
    }

    private async Task SendAsync(object message)
    {
        try { await channel.SendJsonAsync(message, sessionToken); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        commands.Writer.TryComplete();
        try { await processor.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
    }
}
