using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using SIPSorcery.Net;

namespace RemoteControlHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // The service, its desktop agent and the installer never touch the UI stack.
        if (args.Contains("--service")) return WindowsServiceHost.Run(args);
        if (args.Contains("--desktop-agent")) return await DesktopAgent.RunAsync(args);
        if (args.Contains("--install-service")) return ServiceInstaller.RunInstallCommand(args);
        if (args.Contains("--uninstall-service")) return ServiceInstaller.RunUninstallCommand(args);
        if (args.Contains("--service-status")) return PrintServiceStatus();

        using var stop = new CancellationTokenSource();
        HostTray? tray = null;
        FullControlClient? fullControl = null;
        var showStartupError = !args.Contains("--no-tray")
            && !args.Contains("--test-create-invitation");
        try
        {
            HostLog.Start(args.Contains("--debug"));
            var options = HostOptions.Parse(args);
            options = options with
            {
                Password = string.IsNullOrEmpty(options.Password)
                    ? HostOptions.GeneratePassword()
                    : options.Password,
            };
            HostLog.DebugEnabled = options.Debug;
            if (options.Help)
            {
                if (options.NoTray)
                    Console.WriteLine(HostOptions.Usage);
                else
                    MessageBox.Show(HostOptions.Usage, "Remote Control Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The host requires Windows 10 or later.");
            InputController.SetProcessDpiAwarenessContext(-4);
            if (options.Diagnose)
            {
                var results = await VideoPipeline.DiagnoseAsync(options.Media, HostLog.Info, stop.Token);
                foreach (var result in results) HostLog.Info($"{(result.Available ? "PASS" : "FAIL")} {result.Encoder}/{result.Capture}: {result.Detail}");
                var anyAvailable = results.Any(x => x.Available);
                var report = string.Join(Environment.NewLine, results.Select(result =>
                    $"{(result.Available ? "PASS" : "FAIL")} {result.Encoder}/{result.Capture}: {result.Detail}"));
                if (options.NoTray)
                    Console.WriteLine(report);
                else
                    MessageBox.Show(report, "Capture diagnostics", MessageBoxButtons.OK,
                        anyAvailable ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return anyAvailable ? 0 : 2;
            }
            if (options.DiagnoseFullControl)
            {
                var (passed, fullControlReport) = await FullControlDiagnostics.RunAsync(options.Media, stop.Token);
                HostLog.Info(fullControlReport);
                if (options.NoTray)
                    Console.WriteLine(fullControlReport);
                else
                    MessageBox.Show(fullControlReport, "Full control diagnostics", MessageBoxButtons.OK,
                        passed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return passed ? 0 : 2;
            }
            if (options.TestCreateInvitation)
            {
                await using var testHelper = OpaqueServerProcess.Start();
                var testIdentity = await HostAccessStore.LoadOrCreateAsync(testHelper);
                await HostAccessStore.ConfigurePasswordAsync(testHelper, options.Password);
                var testInvitation = await HostAccessStore.CreateInvitationAsync(
                    testHelper, name: "Test invitation", oneTime: true,
                    requireOwnerApproval: !options.TestNoOwnerApproval,
                    password: options.Password);
                Console.WriteLine(HostInvitationForm.BuildToken(options, testIdentity, testInvitation));
                return 0;
            }
            if (options.OpaqueInfo)
            {
                await using var identityHelper = OpaqueServerProcess.Start();
                var storedIdentity = await HostAccessStore.LoadOrCreateAsync(identityHelper);
                HostLog.Info($"OPAQUE host identity fingerprint: {storedIdentity.Fingerprint}");
                if (options.NoTray)
                    Console.WriteLine(storedIdentity.Fingerprint);
                else
                    MessageBox.Show(storedIdentity.Fingerprint, "OPAQUE host identity fingerprint",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            await using var opaque = OpaqueServerProcess.Start();
            var identity = await HostAccessStore.LoadOrCreateAsync(opaque);
            await HostAccessStore.ConfigurePasswordAsync(opaque, options.Password);
            HostLog.Debug($"OPAQUE host identity fingerprint: {identity.Fingerprint}");
            var version = typeof(Program).Assembly.GetName().Version;
            HostLog.Info($"Remote Control Host {version}; host: {options.Id}; relay: {options.Relay}");
            HostLog.Info($"Logs: {HostLog.FilePath}");
            HostLog.Debug($"PID: {Environment.ProcessId}; OS: {Environment.OSVersion}; runtime: {Environment.Version}; encoder: {options.Media.Encoder}; FPS: {options.Media.Fps}; bitrate: {options.Media.BitrateKbps}; audio: {options.Audio}");
            if (options.Media.TestSource) HostLog.Info("TEST MODE: synthetic video; Windows input injection is disabled.");
            if (!options.NoService && !options.Media.TestSource)
                fullControl = FullControlClient.Start(HostLog.Info);
            if (!options.NoTray)
            {
                tray = new HostTray(stop.Cancel, opaque, options, identity, fullControl);
                tray.SetConnectionStatus("Connecting to relay…", connected: false);
            }
            var delay = 1;
            while (!stop.IsCancellationRequested)
            {
                await using var relay = new RelayClient();
                await using var host = new HostController(options, relay, opaque, tray);
                relay.Connected += async () => {
                tray?.SetRelayIdentifier(null);
                await relay.EmitAsync("register_host", new { host_id = options.Id,
                        host_name = Environment.MachineName,
                        server_public_key = identity.ServerStaticPublicKey,
                        protocol = 3,
                        registration_token = Environment.GetEnvironmentVariable("RTC_HOST_REGISTRATION_TOKEN") });
                HostLog.Info("Relay connected. Waiting for an authenticated browser.");
                tray?.SetConnectionStatus("Connected to relay; waiting for an invitation.", connected: true);
                delay = 1;
                };
                relay.Registered += async relayCode => {
                    await host.SetRelayIdentifierAsync(relayCode);
                    tray?.SetRelayIdentifier(relayCode);
                };
                relay.Message += host.OnMessageAsync;
                try { await relay.RunAsync(options.Relay, stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                HostLog.Error("Relay connection lost", ex);
                tray?.SetConnectionStatus("Relay connection lost; reconnecting.", connected: false);
                }
                tray?.SetRelayIdentifier(null);
                await host.DisposeAsync();
                if (!stop.IsCancellationRequested)
                {
                tray?.SetConnectionStatus($"Disconnected; reconnecting in {delay}s.", connected: false);
                    Log($"Reconnecting in {delay} s…");
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), stop.Token); }
                    catch (OperationCanceledException) { break; }
                    delay = Math.Min(30, delay * 2);
                }
            }
            HostLog.Info("Host stopped. Remote input released.");
            tray?.SetConnectionStatus("Host stopped.", connected: false);
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            HostLog.Error("Host error", ex);
            if (showStartupError)
            {
                var logLocation = string.IsNullOrEmpty(HostLog.FilePath)
                    ? "The log file could not be created."
                    : $"Logs: {HostLog.FilePath}";
                MessageBox.Show(
                    $"The host could not start.{Environment.NewLine}{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}{logLocation}",
                    "Remote Control Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
        finally
        {
            tray?.Dispose();
            if (fullControl is not null) await fullControl.DisposeAsync();
            await HostLog.StopAsync();
        }
    }

    /// <summary>Prints whether full control is installed and running, for diagnostics and scripts.</summary>
    private static int PrintServiceStatus()
    {
        var state = ServiceInstaller.QueryState();
        Console.WriteLine($"{{\"state\":\"{state}\",\"installDirectory\":{System.Text.Json.JsonSerializer.Serialize(ServiceInstaller.InstallDirectory)},"
            + $"\"elevated\":{Elevation.IsElevated().ToString().ToLowerInvariant()},\"protocol\":{AgentProtocol.Version}}}");
        return state == ServiceInstallState.Running ? 0 : 3;
    }

    internal static void Log(string message)
    {
        // Encoder probing and routine transport changes are diagnostic details;
        // capture/connection failures remain visible without --debug.
        if (new[] { "Video capture failed:", "Audio capture failed:", "Audio encoding failed:",
                    "Media error:", "Audio unavailable:", "Data channel:", "Signaling:",
                    "Control command rejected:", "WebRTC: failed" }
            .Any(prefix => message.StartsWith(prefix, StringComparison.Ordinal)))
            HostLog.Error(message);
        else HostLog.Debug(message);
    }
}

internal sealed record HostOptions
{
    public const string DefaultRelay = "https://remote-control-jsz3.onrender.com/";
    public Uri Relay { get; init; } = new(DefaultRelay);
    public string Id { get; init; } = Environment.MachineName.ToLowerInvariant();
    public string Password { get; init; } = "";
    public MediaOptions Media { get; init; } = new();
    public bool Audio { get; init; } = true;
    public bool Diagnose { get; init; }
    public bool DiagnoseFullControl { get; init; }
    public bool OpaqueInfo { get; init; }
    public bool TestCreateInvitation { get; init; }
    public bool TestNoOwnerApproval { get; init; }
    public bool Help { get; init; }
    public bool Debug { get; init; }
    public bool NoTray { get; init; }
    public bool NoWindow { get; init; }
    public bool NoService { get; init; }
    public const string Usage = """
        RemoteControlHost_win64.exe [options] (64-bit Windows)
        RemoteControlHost_win32.exe [options] (32-bit Windows, x86 folder)
          --relay URL         Relay URL (default RELAY_URL or https://remote-control-jsz3.onrender.com)
          --id ID             Stable host ID (default computer name)
          --password TEXT     Host connection password (default: random 12-character password at startup)
          --debug             Detailed diagnostic file logging
          --no-window         Hide the host window at startup; keep the tray icon
          --no-tray           Do not show the host window or tray icon
          --no-service        Do not use the full-control service, even when it is installed
          --install-service   Install full control (a Windows service) after administrator approval
          --uninstall-service Remove full control
          --service-status    Print whether full control is installed and running
          --encoder NAME      auto, nvenc, qsv, amf, mf, software (default auto)
          --ffmpeg PATH       ffmpeg.exe (default alongside host, then PATH)
          --fps 15|30|60      Initial capture frame rate (default 60)
          --bitrate KBPS      Initial bitrate, 500..50000 (default 8000)
          --no-audio          Disable Windows system audio
          --audio             Enable audio, including with --test-source
          --diagnose          Test actual capture/encoders locally and show results
          --diagnose-full-control Test the full-control service, its desktop agent and capture through it
          --opaque-info       Create or verify the local OPAQUE host identity and show its fingerprint
          --test-create-invitation Create a test-only invitation code on stdout, then exit
          --test-no-owner-approval Allow a test invitation without host approval (test-only)
          --test-source       Synthetic screen, no injected input (testing only)
          --allow-insecure    Allow an HTTP relay outside loopback
          --help              Show this help
        Start the updated relay first. HTTPS is required outside localhost unless
        explicitly overridden. Without full control, input and screen capture cannot reach
        UAC prompts, Ctrl+Alt+Del, the lock screen or windows running as administrator.
        """;

    public static string GeneratePassword()
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(9));
        return value.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static HostOptions Parse(string[] args)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        var o = new HostOptions { Relay = new Uri(Environment.GetEnvironmentVariable("RELAY_URL") ?? DefaultRelay),
            Media = new MediaOptions { FfmpegPath = File.Exists(ffmpeg) ? ffmpeg : "ffmpeg" } };
        var insecure = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing value for " + args[i - 1]);
            o = args[i] switch {
                "--help" or "-h" => o with { Help = true }, "--relay" => o with { Relay = new Uri(Value()) },
                "--debug" => o with { Debug = true },
                "--opaque-info" => o with { OpaqueInfo = true },
                "--test-create-invitation" => o with { TestCreateInvitation = true },
                "--test-no-owner-approval" => o with { TestNoOwnerApproval = true },
                "--no-window" => o with { NoWindow = true },
                "--no-tray" => o with { NoTray = true },
                "--no-service" => o with { NoService = true },
                "--id" => o with { Id = Value() },
                "--password" => o with { Password = Value() },
                "--encoder" => o with { Media = o.Media with { Encoder = Value() } },
                "--ffmpeg" => o with { Media = o.Media with { FfmpegPath = Value() } },
                "--fps" => o with { Media = o.Media with { Fps = int.Parse(Value()) } },
                "--bitrate" => o with { Media = o.Media with { BitrateKbps = int.Parse(Value()) } },
                "--no-audio" => o with { Audio = false }, "--diagnose" => o with { Diagnose = true },
                "--diagnose-full-control" => o with { DiagnoseFullControl = true },
                "--audio" => o with { Audio = true },
                "--test-source" => o with { Media = o.Media with { TestSource = true }, Audio = false },
                "--test-drop-every" => o with { Media = o.Media with { TestDropEvery = int.Parse(Value()) } },
                "--allow-insecure" => AllowInsecure(),
                _ => throw new ArgumentException("Unknown option: " + args[i]) };
            HostOptions AllowInsecure() { insecure = true; return o; }
        }
        if (o.Help) return o;
        if (o.TestNoOwnerApproval && !o.TestCreateInvitation)
            throw new ArgumentException("--test-no-owner-approval requires --test-create-invitation.");
        o.Media.Validate();
        if (o.Relay.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(o.Relay.UserInfo) || !string.IsNullOrEmpty(o.Relay.Query))
            throw new ArgumentException("Relay must be an HTTP(S) URL without credentials or a query.");
        if (o.Relay.Scheme == "http" && !o.Relay.IsLoopback && !insecure)
            throw new ArgumentException("Use HTTPS for a remote relay, or explicitly --allow-insecure for a trusted test network.");
        if (o.Id.Length is < 1 or > 128 || o.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Host ID can contain letters, numbers, '-', '_' and '.'.");
        if (o.Password.Length != 0
            && (o.Password.Length is < 12 or > 128 || o.Password.Any(char.IsControl)))
            throw new ArgumentException("Host password must contain 12 to 128 characters and no control characters.");
        return o;
    }
}

internal sealed class HostController : IAsyncDisposable
{
    private readonly HostOptions options;
    private readonly RelayClient relay;
    private readonly OpaqueServerProcess opaque;
    private readonly HostTray? tray;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, PendingOpaqueLogin> pendingLogins = new(StringComparer.Ordinal);
    private readonly Queue<long> opaqueAttempts = new();
    private volatile RemoteSession? session;
    private string? sessionInvitationId;
    private HostInvitation? relayInvitation;
    private bool disposed;
    public HostController(HostOptions options, RelayClient relay,
        OpaqueServerProcess opaque, HostTray? tray)
    {
        this.options = options;
        this.relay = relay;
        this.opaque = opaque;
        this.tray = tray;
        HostAccessStore.InvitationRevoked += OnInvitationRevoked;
    }

    internal async Task SetRelayIdentifierAsync(string relayCode)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(HostController));
            relayInvitation = await HostAccessStore.CreateRelayInvitationAsync(opaque, relayCode, options.Password);
        }
        finally { gate.Release(); }
    }

    private void OnInvitationRevoked(string invitationId)
    {
        var current = session;
        if (sessionInvitationId == invitationId && current is not null)
            _ = EndAsync(current, "invitation_revoked");
    }

    public async Task OnMessageAsync(string name, JsonElement data)
    {
        Program.Log("Relay event: " + name); // Never log payloads, invitation secrets or SDP.
        if (data.ValueKind != JsonValueKind.Object || disposed) return;
        if (name == "opaque_login_start") { await StartOpaqueLoginAsync(data); return; }
        if (name == "opaque_login_finish") { await FinishOpaqueLoginAsync(data); return; }
        if (name == "session_ended")
        {
            var pendingId = data.Text("session_id");
            await gate.WaitAsync();
            try
            {
                if (pendingLogins.TryGetValue(pendingId, out var pending)
                    && pending.BrowserSid == data.Text("browser_sid"))
                    pendingLogins.Remove(pendingId);
            }
            finally { gate.Release(); }
        }
        var current = session;
        if (current is null || data.Text("browser_sid") != current.BrowserSid || data.Text("session_id") != current.SessionId) return;
        if (name == "webrtc_offer" && data.TryGetProperty("offer", out var offer))
            _ = AcceptOfferAsync(current, offer.Clone(), data.Text("auth_tag"));
        else if (name == "webrtc_candidate" && data.TryGetProperty("candidate", out var candidate)) current.AddCandidate(candidate);
        else if (name == "session_ended") await EndAsync(current, "browser_disconnected");
    }
    private async Task AcceptOfferAsync(RemoteSession current, JsonElement offer, string authenticationTag)
    {
        try { await current.OfferAsync(offer, authenticationTag); }
        catch (Exception ex) { HostLog.Error("Negotiation failed", ex); await EndAsync(current, "negotiation_failed"); }
    }
    private async Task StartOpaqueLoginAsync(JsonElement request)
    {
        if (request.Text("host_id") != options.Id) return;
        var sid = request.Text("browser_sid");
        var nonce = request.Text("session_id");
        var invitationId = request.Text("invitation_id");
        var loginRequest = request.Text("start_login_request", "");
        if (sid.Length is < 1 or > 128 || nonce.Length is < 16 or > 128
            || invitationId.Length is < 1 or > 128 || loginRequest.Length is < 1 or > 64 * 1024)
            return;

        await gate.WaitAsync();
        try
        {
            PruneAttempts(opaqueAttempts);
            if (disposed || session is not null || pendingLogins.Count != 0 || opaqueAttempts.Count >= 10)
            {
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }
            opaqueAttempts.Enqueue(Environment.TickCount64);
            var isRelayInvitation = relayInvitation?.Id == invitationId;
            if (!isRelayInvitation && !await HostAccessStore.CanUseInvitationAsync(opaque, invitationId))
            {
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }
            var invitation = isRelayInvitation
                ? relayInvitation
                : await HostAccessStore.GetInvitationAsync(opaque, invitationId);
            if (invitation is null)
            {
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }

            try
            {
                var ice = ParseIce(request);
                var result = await opaque.RequestAsync(new
                {
                    op = "startLogin",
                    serverSetup = (await HostAccessStore.LoadOrCreateAsync(opaque)).ServerSetup,
                    registrationRecord = invitation.RegistrationRecord,
                    startLoginRequest = loginRequest,
                    userIdentifier = invitation.Id,
                });
                var serverState = result.GetProperty("serverLoginState").GetString()
                    ?? throw new InvalidDataException("The OPAQUE helper returned no login state.");
                var loginResponse = result.GetProperty("loginResponse").GetString()
                    ?? throw new InvalidDataException("The OPAQUE helper returned no login response.");
                pendingLogins.Add(nonce, new PendingOpaqueLogin(sid, invitationId, serverState, ice));
                await relay.EmitAsync("opaque_login_response", new
                {
                    browser_sid = sid, host_id = options.Id, session_id = nonce, login_response = loginResponse,
                });
                _ = ExpirePendingLoginAsync(nonce, sid);
            }
            catch (Exception ex)
            {
                pendingLogins.Remove(nonce);
                HostLog.Error("OPAQUE invitation login could not be started.", ex);
                await DenyAsync(sid, nonce, "invitation_unavailable");
            }
        }
        finally { gate.Release(); }
    }

    private async Task FinishOpaqueLoginAsync(JsonElement request)
    {
        if (request.Text("host_id") != options.Id) return;
        var sid = request.Text("browser_sid");
        var nonce = request.Text("session_id");
        var finishRequest = request.Text("finish_login_request", "");
        if (sid.Length is < 1 or > 128 || nonce.Length is < 16 or > 128
            || finishRequest.Length is < 1 or > 64 * 1024)
            return;

        await gate.WaitAsync();
        try
        {
            if (!pendingLogins.TryGetValue(nonce, out var pending) || pending.BrowserSid != sid
                || session is not null || disposed)
                return;
            pendingLogins.Remove(nonce);
            string sessionKey;
            try
            {
                var result = await opaque.RequestAsync(new
                {
                    op = "finishLogin",
                    serverLoginState = pending.ServerLoginState,
                    finishLoginRequest = finishRequest,
                });
                sessionKey = result.GetProperty("sessionKey").GetString()
                    ?? throw new InvalidDataException("The OPAQUE helper returned no session key.");
            }
            catch (Exception ex)
            {
                HostLog.Debug($"OPAQUE proof rejected for session {nonce}.");
                if (ex is not InvalidOperationException and not InvalidDataException)
                    HostLog.Error("OPAQUE invitation login verification failed.", ex);
                await DenyAsync(sid, nonce, "authentication_failed");
                return;
            }

            var isRelayInvitation = relayInvitation?.Id == pending.InvitationId;
            if (!isRelayInvitation && !await HostAccessStore.CanUseInvitationAsync(opaque, pending.InvitationId))
            {
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }
            var invitation = isRelayInvitation
                ? relayInvitation
                : await HostAccessStore.GetInvitationAsync(opaque, pending.InvitationId);
            if (invitation is null)
            {
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }
            if (invitation.RequireOwnerApproval)
            {
                tray?.SetConnectionStatus("Waiting for your connection approval.", connected: true);
                if (tray is null)
                {
                    await DenyAsync(sid, nonce, "owner_denied");
                    return;
                }
                var approval = await tray.ConfirmConnectionAsync("an invited browser user", CancellationToken.None);
                if (!approval.Approved)
                {
                    await DenyAsync(sid, nonce, "owner_denied");
                    return;
                }
                if (approval.AlwaysAllow && isRelayInvitation)
                    relayInvitation = invitation with { RequireOwnerApproval = false };
                else if (approval.AlwaysAllow
                    && !await HostAccessStore.MarkInvitationAlwaysAllowedAsync(opaque, pending.InvitationId))
                {
                    await DenyAsync(sid, nonce, "invitation_unavailable");
                    return;
                }
            }
            var sessionKeyBytes = DecodeToken(sessionKey);
            try
            {
                session = new RemoteSession(options.Id, sid, nonce, relay, pending.IceServers, options.Media,
                    options.Audio, Program.Log, EndAsync, sessionKeyBytes);
            }
            finally { CryptographicOperations.ZeroMemory(sessionKeyBytes); }
            sessionInvitationId = pending.InvitationId;
            if (!isRelayInvitation && !await HostAccessStore.MarkInvitationAcceptedAsync(opaque, pending.InvitationId))
            {
                await session.DisposeAsync();
                session = null;
                sessionInvitationId = null;
                await DenyAsync(sid, nonce, "invitation_unavailable");
                return;
            }
            await relay.EmitAsync("session_ready", new { browser_sid = sid, host_id = options.Id, session_id = nonce });
            HostLog.Info("Invited browser authenticated. Remote session starting.");
            tray?.SetConnectionStatus("Remote control session active.", connected: true);
        }
        finally { gate.Release(); }
    }

    private async Task DenyAsync(string sid, string nonce, string reason) =>
        await relay.EmitAsync("session_denied", new
        {
            browser_sid = sid, host_id = options.Id, session_id = nonce, reason,
        });

    private async Task ExpirePendingLoginAsync(string nonce, string sid)
    {
        await Task.Delay(TimeSpan.FromSeconds(60));
        await gate.WaitAsync();
        try
        {
            if (pendingLogins.TryGetValue(nonce, out var pending) && pending.BrowserSid == sid)
            {
                pendingLogins.Remove(nonce);
                await DenyAsync(sid, nonce, "login_timeout");
            }
        }
        finally { gate.Release(); }
    }

    private static void PruneAttempts(Queue<long> attempts)
    {
        var now = Environment.TickCount64;
        while (attempts.TryPeek(out var time) && now - time > 60000) attempts.Dequeue();
    }

    private static byte[] DecodeToken(string value)
    {
        var encoded = value.Replace('-', '+').Replace('_', '/');
        encoded += new string('=', (4 - encoded.Length % 4) % 4);
        return Convert.FromBase64String(encoded);
    }

    private sealed record PendingOpaqueLogin(
        string BrowserSid, string InvitationId, string ServerLoginState, List<RTCIceServer> IceServers);
    private static List<RTCIceServer> ParseIce(JsonElement request)
    {
        var result = new List<RTCIceServer>();
        if (request.TryGetProperty("rtc_config", out var config) && config.TryGetProperty("iceServers", out var servers))
        {
            foreach (var server in servers.EnumerateArray())
            {
                if (!server.TryGetProperty("urls", out var urls)) continue;
                var list = urls.ValueKind == JsonValueKind.Array ? urls.EnumerateArray().Select(x => x.GetString() ?? "") : [urls.GetString() ?? ""];
                foreach (var url in list)
                    if (url.StartsWith("stun:") || url.StartsWith("turn:") || url.StartsWith("turns:"))
                        result.Add(new RTCIceServer { urls = url, username = server.Text("username"), credential = server.Text("credential") });
            }
        }
        return result;
    }
    private async Task EndAsync(RemoteSession current, string reason)
    {
        await gate.WaitAsync();
        try
        {
            if (session != current) return;
            session = null;
            await current.DisposeAsync();
            if (sessionInvitationId is { } invitationId)
            {
                sessionInvitationId = null;
                if (relayInvitation?.Id != invitationId)
                    await HostAccessStore.MarkInvitationDisconnectedAsync(opaque, invitationId);
            }
            try { await relay.EmitAsync("session_ended", new { browser_sid = current.BrowserSid, host_id = options.Id,
                session_id = current.SessionId, reason = reason }); } catch { }
            HostLog.Info("Session ended: " + reason);
            tray?.SetConnectionStatus("Connected to relay; waiting for an invitation.", connected: true);
        }
        finally { gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        HostAccessStore.InvitationRevoked -= OnInvitationRevoked;
        await gate.WaitAsync();
        try
        {
            disposed = true;
            pendingLogins.Clear();
            var current = session;
            session = null;
            if (current is not null) await current.DisposeAsync();
            if (sessionInvitationId is { } invitationId)
            {
                sessionInvitationId = null;
                if (relayInvitation?.Id != invitationId)
                    await HostAccessStore.MarkInvitationDisconnectedAsync(opaque, invitationId);
            }
            relayInvitation = null;
        }
        finally { gate.Release(); }
    }
}
