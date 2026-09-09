using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIPSorcery.Net;

namespace RemoteControlHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        using var console = new HostConsole(stop.Cancel);
        HostTray? tray = null;
        try
        {
            HostLog.Start(args.Contains("--debug"));
            var options = HostOptions.Parse(args);
            HostLog.DebugEnabled = options.Debug;
            if (!options.NoConsole) console.Show();
            if (options.Help) { HostLog.Info(HostOptions.Usage); return 0; }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The host requires Windows 10 or later.");
            InputController.SetProcessDpiAwarenessContext(-4);
            if (options.Diagnose)
            {
                var results = await VideoPipeline.DiagnoseAsync(options.Media, HostLog.Info, stop.Token);
                foreach (var result in results) HostLog.Info($"{(result.Available ? "PASS" : "FAIL")} {result.Encoder}/{result.Capture}: {result.Detail}");
                return results.Any(x => x.Available) ? 0 : 2;
            }
            if (!options.NoConsole && !args.Contains("--relay") && Environment.GetEnvironmentVariable("RELAY_URL") is null && !Console.IsInputRedirected)
            {
                Console.Write($"Relay URL [{HostOptions.DefaultRelay}]: ");
                var relayUrl = Console.ReadLine();
                if (!string.IsNullOrWhiteSpace(relayUrl)) options = HostOptions.Parse([.. args, "--relay", relayUrl.Trim()]);
            }
            if (options.NoConsole && options.Password is null)
                throw new ArgumentException("--no-console requires --password, --password-env NAME, or RC_PASSWORD. See the log file for startup errors.");
            var password = options.Password ?? ReadPassword();
            HostLog.ProtectPassword(password);
            if (password.Length < 8) throw new ArgumentException("Use a password of at least 8 characters.");
            var passwordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
            password = string.Empty;
            var version = typeof(Program).Assembly.GetName().Version;
            HostLog.Info($"Remote Control Host {version}; host: {options.Id}; relay: {options.Relay}");
            HostLog.Info($"Logs: {HostLog.FilePath}");
            HostLog.Debug($"PID: {Environment.ProcessId}; OS: {Environment.OSVersion}; runtime: {Environment.Version}; encoder: {options.Media.Encoder}; FPS: {options.Media.Fps}; bitrate: {options.Media.BitrateKbps}; audio: {options.Audio}");
            if (options.Media.TestSource) HostLog.Info("TEST MODE: synthetic video; Windows input injection is disabled.");
            if (!options.NoTray) tray = new HostTray(console, stop.Cancel);
            var delay = 1;
            while (!stop.IsCancellationRequested)
            {
                await using var relay = new RelayClient();
                await using var host = new HostController(options, passwordHash, relay);
                relay.Connected += async () => {
                    await relay.EmitAsync("register_host", new { host_id = options.Id, name = Environment.MachineName,
                        hostname = Environment.MachineName, address = options.Id, protocol = 2,
                        registration_token = Environment.GetEnvironmentVariable("RTC_HOST_REGISTRATION_TOKEN") });
                    HostLog.Info("Relay connected. Waiting for an authenticated browser."); delay = 1;
                };
                relay.Message += host.OnMessageAsync;
                try { await relay.RunAsync(options.Relay, stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex) { HostLog.Error("Relay connection lost", ex); }
                await host.DisposeAsync();
                if (!stop.IsCancellationRequested)
                {
                    Log($"Reconnecting in {delay} s…");
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), stop.Token); }
                    catch (OperationCanceledException) { break; }
                    delay = Math.Min(30, delay * 2);
                }
            }
            CryptographicOperations.ZeroMemory(passwordHash);
            HostLog.Info("Host stopped. Remote input released.");
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            if (!args.Contains("--no-console")) { try { console.Show(); } catch { } }
            HostLog.Error("Host error", ex);
            return 1;
        }
        finally { tray?.Dispose(); await HostLog.StopAsync(); }
    }

    private static string ReadPassword()
    {
        if (Console.IsInputRedirected)
            throw new ArgumentException("Set RC_PASSWORD (or --password-env NAME) for unattended launch.");
        Console.Write("Connection password (at least 8 characters): ");
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return password.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
            else if (!char.IsControl(key.KeyChar) && password.Length < 256) password.Append(key.KeyChar);
        }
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
    public const string DefaultRelay = "https://remote-control-ee7w.onrender.com";
    public Uri Relay { get; init; } = new(DefaultRelay);
    public string Id { get; init; } = Environment.MachineName.ToLowerInvariant();
    public string? Password { get; init; }
    public MediaOptions Media { get; init; } = new();
    public bool Audio { get; init; } = true;
    public bool Diagnose { get; init; }
    public bool Help { get; init; }
    public bool Debug { get; init; }
    public bool NoConsole { get; init; }
    public bool NoTray { get; init; }
    public const string Usage = """
        RemoteControlHost_win64.exe [options] (64-bit Windows)
        RemoteControlHost_win32.exe [options] (32-bit Windows, x86 folder)
          --relay URL         Relay URL (default RELAY_URL or https://remote-control-ee7w.onrender.com)
          --id ID             Stable host ID (default computer name)
          --password-env NAME Read password from an environment variable (default RC_PASSWORD)
          --password VALUE    Password argument (prefer prompt or environment variable)
          --debug             Detailed diagnostic console and file logging
          --no-console        Start without a console; password must be supplied
          --no-tray           Do not show the Windows tray icon
          --encoder NAME      auto, nvenc, qsv, amf, mf, software (default auto)
          --ffmpeg PATH       ffmpeg.exe (default alongside host, then PATH)
          --fps 15|30|60      Initial capture frame rate (default 60)
          --bitrate KBPS      Initial bitrate, 500..50000 (default 8000)
          --no-audio          Disable Windows system audio
          --audio             Enable audio, including with --test-source
          --diagnose          Test actual capture/encoders locally and exit
          --test-source       Synthetic screen, no injected input (testing only)
          --allow-insecure    Allow an HTTP relay outside loopback
          --help              Show this help
        Start the updated relay first. HTTPS is required outside localhost unless
        explicitly overridden. Input cannot bypass Windows UAC or secure desktops.
        """;

    public static HostOptions Parse(string[] args)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        var o = new HostOptions { Relay = new Uri(Environment.GetEnvironmentVariable("RELAY_URL") ?? DefaultRelay),
            Password = Environment.GetEnvironmentVariable("RC_PASSWORD"), Media = new MediaOptions { FfmpegPath = File.Exists(ffmpeg) ? ffmpeg : "ffmpeg" } };
        var insecure = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing value for " + args[i - 1]);
            o = args[i] switch {
                "--help" or "-h" => o with { Help = true }, "--relay" => o with { Relay = new Uri(Value()) },
                "--debug" => o with { Debug = true }, "--no-console" => o with { NoConsole = true },
                "--no-tray" => o with { NoTray = true },
                "--id" => o with { Id = Value() }, "--password" => o with { Password = Value() },
                "--password-env" => o with { Password = Environment.GetEnvironmentVariable(Value()) ?? throw new ArgumentException("Password environment variable is not set.") },
                "--encoder" => o with { Media = o.Media with { Encoder = Value() } },
                "--ffmpeg" => o with { Media = o.Media with { FfmpegPath = Value() } },
                "--fps" => o with { Media = o.Media with { Fps = int.Parse(Value()) } },
                "--bitrate" => o with { Media = o.Media with { BitrateKbps = int.Parse(Value()) } },
                "--no-audio" => o with { Audio = false }, "--diagnose" => o with { Diagnose = true },
                "--audio" => o with { Audio = true },
                "--test-source" => o with { Media = o.Media with { TestSource = true }, Audio = false },
                "--test-drop-every" => o with { Media = o.Media with { TestDropEvery = int.Parse(Value()) } },
                "--allow-insecure" => AllowInsecure(),
                _ => throw new ArgumentException("Unknown option: " + args[i]) };
            HostOptions AllowInsecure() { insecure = true; return o; }
        }
        if (o.Help) return o;
        o.Media.Validate();
        if (o.Relay.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(o.Relay.UserInfo) || !string.IsNullOrEmpty(o.Relay.Query))
            throw new ArgumentException("Relay must be an HTTP(S) URL without credentials or a query.");
        if (o.Relay.Scheme == "http" && !o.Relay.IsLoopback && !insecure)
            throw new ArgumentException("Use HTTPS for a remote relay, or explicitly --allow-insecure for a trusted test network.");
        if (o.Id.Length is < 1 or > 128 || o.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Host ID can contain letters, numbers, '-', '_' and '.'.");
        return o;
    }
}

internal sealed class HostController : IAsyncDisposable
{
    private readonly HostOptions options;
    private readonly byte[] passwordHash;
    private readonly RelayClient relay;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile RemoteSession? session;
    private readonly Queue<long> failures = new();
    private bool disposed;
    public HostController(HostOptions options, byte[] passwordHash, RelayClient relay)
    { this.options = options; this.passwordHash = passwordHash; this.relay = relay; }

    public async Task OnMessageAsync(string name, JsonElement data)
    {
        Program.Log("Relay event: " + name); // Never log payloads, passwords or SDP.
        if (data.ValueKind != JsonValueKind.Object || disposed) return;
        if (name == "request_session") { await RequestAsync(data); return; }
        var current = session;
        if (current is null || data.Text("browser_sid") != current.BrowserSid || data.Text("session_id") != current.SessionId) return;
        if (name == "webrtc_offer" && data.TryGetProperty("offer", out var offer))
            _ = AcceptOfferAsync(current, offer.Clone());
        else if (name == "webrtc_candidate" && data.TryGetProperty("candidate", out var candidate)) current.AddCandidate(candidate);
        else if (name == "session_ended") await EndAsync(current, "browser_disconnected");
    }
    private async Task AcceptOfferAsync(RemoteSession current, JsonElement offer)
    {
        try { await current.OfferAsync(offer); }
        catch (Exception ex) { HostLog.Error("Negotiation failed", ex); await EndAsync(current, "negotiation_failed"); }
    }
    private async Task RequestAsync(JsonElement request)
    {
        if (request.Text("host_id") != options.Id) return;
        var sid = request.Text("browser_sid"); var nonce = request.Text("session_id");
        if (sid.Length is < 1 or > 128 || nonce.Length is < 16 or > 128) return;
        await gate.WaitAsync();
        try
        {
            var now = Environment.TickCount64;
            while (failures.TryPeek(out var time) && now - time > 60000) failures.Dequeue();
            var provided = SHA256.HashData(Encoding.UTF8.GetBytes(request.Text("password")));
            var valid = CryptographicOperations.FixedTimeEquals(passwordHash, provided);
            CryptographicOperations.ZeroMemory(provided);
            if (!valid || failures.Count >= 10 || session is not null || disposed)
            {
                if (!valid && failures.Count < 10) failures.Enqueue(now);
                await relay.EmitAsync("session_denied", new { browser_sid = sid, host_id = options.Id, session_id = nonce,
                    reason = session is not null ? "host_busy" : "authentication_failed" });
                return;
            }
            var ice = ParseIce(request);
            Program.Log($"Session configuration: {ice.Count} ICE URLs; audio: {options.Audio}; encoder: {options.Media.Encoder}");
            session = new RemoteSession(options.Id, sid, nonce, relay, ice, options.Media, options.Audio, Program.Log, EndAsync);
            await relay.EmitAsync("session_ready", new { browser_sid = sid, host_id = options.Id, session_id = nonce });
            HostLog.Info("Browser authenticated. Remote session starting.");
        }
        finally { gate.Release(); }
    }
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
            try { await relay.EmitAsync("session_ended", new { browser_sid = current.BrowserSid, host_id = options.Id,
                session_id = current.SessionId, reason = reason }); } catch { }
            HostLog.Info("Session ended: " + reason);
        }
        finally { gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { disposed = true; var current = session; session = null; if (current is not null) await current.DisposeAsync(); }
        finally { gate.Release(); }
    }
}
