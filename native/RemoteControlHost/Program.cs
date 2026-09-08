using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIPSorcery.Net;

namespace RemoteControlHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            var options = HostOptions.Parse(args);
            if (options.Help) { Console.WriteLine(HostOptions.Usage); return 0; }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The host requires Windows 10/11 x64.");
            InputController.SetProcessDpiAwarenessContext(-4);
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            if (options.Diagnose)
            {
                var results = await VideoPipeline.DiagnoseAsync(options.Media, Log, stop.Token);
                foreach (var result in results) Console.WriteLine($"{(result.Available ? "PASS" : "FAIL")} {result.Encoder}/{result.Capture}: {result.Detail}");
                return results.Any(x => x.Available) ? 0 : 2;
            }
            if (!args.Contains("--relay") && Environment.GetEnvironmentVariable("RELAY_URL") is null && !Console.IsInputRedirected)
            {
                Console.Write($"Relay URL [{HostOptions.DefaultRelay}]: ");
                var relayUrl = Console.ReadLine();
                if (!string.IsNullOrWhiteSpace(relayUrl)) options = HostOptions.Parse([.. args, "--relay", relayUrl.Trim()]);
            }
            var password = options.Password ?? ReadPassword();
            if (password.Length < 8) throw new ArgumentException("Use a password of at least 8 characters.");
            var passwordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
            password = string.Empty;
            var version = typeof(Program).Assembly.GetName().Version;
            Console.WriteLine($"Remote Control Host {version}\nHost ID: {options.Id}\nRelay: {options.Relay}\nCtrl+C stops sharing and releases all keys.");
            if (options.Media.TestSource) Console.WriteLine("TEST MODE: synthetic video; Windows input injection is disabled.");
            var delay = 1;
            while (!stop.IsCancellationRequested)
            {
                await using var relay = new RelayClient();
                await using var host = new HostController(options, passwordHash, relay);
                relay.Connected += async () => {
                    await relay.EmitAsync("register_host", new { host_id = options.Id, name = Environment.MachineName,
                        hostname = Environment.MachineName, address = options.Id, protocol = 2,
                        registration_token = Environment.GetEnvironmentVariable("RTC_HOST_REGISTRATION_TOKEN") });
                    Log("Relay connected. Waiting for an authenticated browser."); delay = 1;
                };
                relay.Message += host.OnMessageAsync;
                try { await relay.RunAsync(options.Relay, stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex) { Log("Relay connection lost: " + ex.Message); }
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
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex) { Console.Error.WriteLine("Error: " + ex.Message); return 1; }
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
    internal static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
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
    public const string Usage = """
        RemoteControlHost.exe [options]
          --relay URL         Relay URL (default RELAY_URL or https://remote-control-ee7w.onrender.com)
          --id ID             Stable host ID (default computer name)
          --password-env NAME Read password from an environment variable (default RC_PASSWORD)
          --password VALUE    Password argument (prefer prompt or environment variable)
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
        catch (Exception ex) { Program.Log("Negotiation failed: " + ex.Message); await EndAsync(current, "negotiation_failed"); }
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
            session = new RemoteSession(options.Id, sid, nonce, relay, ice, options.Media, options.Audio, Program.Log, EndAsync);
            await relay.EmitAsync("session_ready", new { browser_sid = sid, host_id = options.Id, session_id = nonce });
            Program.Log("Browser authenticated. A single controller is allowed; Ctrl+C ends sharing.");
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
            Program.Log("Session ended: " + reason);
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
