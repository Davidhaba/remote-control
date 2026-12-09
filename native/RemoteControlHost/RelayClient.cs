using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RemoteControlHost;

/// <summary>Minimal Socket.IO JSON transport over Engine.IO v4 WebSocket.
/// Video and input never travel through this connection.</summary>
public sealed class RelayClient : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private bool registered;
    public event Func<string, JsonElement, Task>? Message;
    public event Func<Task>? Connected;
    public event Func<string, Task>? Registered;

    public async Task RunAsync(Uri relay, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var uri = new UriBuilder(relay) { Scheme = relay.Scheme == "https" ? "wss" : "ws",
            Path = relay.AbsolutePath.TrimEnd('/') + "/socket.io/", Query = "EIO=4&transport=websocket" };
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await socket.ConnectAsync(uri.Uri, linked.Token);
        _ = CheckRegistrationAsync(linked.Token);
        var chunk = new byte[16 * 1024];
        while (!linked.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(chunk, linked.Token);
                if (part.MessageType == WebSocketMessageType.Close) return;
                if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > 256 * 1024)
                    throw new InvalidDataException("Invalid relay message.");
                message.Write(chunk, 0, part.Count);
            } while (!part.EndOfMessage);
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            if (text.StartsWith('0')) await SendRawAsync("40", linked.Token);
            else if (text.StartsWith('2')) await SendRawAsync("3" + text[1..], linked.Token);
            else if (text.StartsWith("40", StringComparison.Ordinal))
            {
                if (Connected is not null) await Connected();
            }
            else if (text.StartsWith("42[", StringComparison.Ordinal))
            {
                using var json = JsonDocument.Parse(text.AsMemory(2), new JsonDocumentOptions { MaxDepth = 24 });
                if (json.RootElement.GetArrayLength() == 2 && Message is not null)
                    await Message(json.RootElement[0].GetString() ?? "", json.RootElement[1].Clone());
            }
            else if (text.StartsWith("431[", StringComparison.Ordinal))
            {
                using var ack = JsonDocument.Parse(text.AsMemory(3));
                var result = ack.RootElement[0];
                if (result.Text("status") != "registered") throw new IOException("Host registration rejected: " + result.Text("error", "Unknown reason"));
                var relayCode = result.Text("relay_code");
                if (relayCode.Length != 0)
                {
                    if (relayCode.Length != 12 || relayCode.Any(character => character is < '0' or > '9'))
                        throw new IOException("Relay returned an invalid temporary PC ID.");
                    if (Registered is not null) await Registered(relayCode);
                }
                registered = true;
            }
            else if (text.StartsWith("41", StringComparison.Ordinal) || text.StartsWith("44", StringComparison.Ordinal))
                throw new IOException("Relay disconnected or rejected the host.");
        }
    }

    public Task EmitAsync(string name, object value) =>
        SendRawAsync((name == "register_host" ? "421" : "42") + JsonSerializer.Serialize(new object[] { name, value }), lifetime.Token);

    private async Task CheckRegistrationAsync(CancellationToken cancellation)
    {
        try { await Task.Delay(10000, cancellation); if (!registered) socket.Abort(); }
        catch (OperationCanceledException) { }
    }

    private async Task SendRawAsync(string text, CancellationToken cancellation)
    {
        await writer.WaitAsync(cancellation);
        try
        {
            if (socket.State != WebSocketState.Open) throw new IOException("Relay socket is closed.");
            await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellation);
        }
        finally { writer.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        socket.Abort();
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal static class JsonValue
{
    public static string Text(this JsonElement value, string key, string fallback = "") =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? fallback : fallback;
    public static double Number(this JsonElement value, string key, double fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) && double.IsFinite(d) ? d : fallback;
    public static bool Bool(this JsonElement value, string key, bool fallback = false) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : fallback;
}
