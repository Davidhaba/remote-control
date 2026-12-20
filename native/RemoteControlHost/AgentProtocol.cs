using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace RemoteControlHost;

/// <summary>
/// Wire protocol shared by the user-level host, the Windows service and the SYSTEM desktop agent.
/// Every message is a length-prefixed frame; the agent never accepts paths, command lines or raw
/// FFmpeg arguments from its peer, only validated numeric parameters.
/// </summary>
internal static class AgentProtocol
{
    internal const int Version = 1;
    internal const string ServiceName = "RemoteControlHostService";
    internal const string ServiceDisplayName = "Remote Control Host Service";
    internal const string ControlPipe = "RemoteControlHost.Control";
    internal const string AgentPipePrefix = "RemoteControlHost.Agent.";
    internal const string InstalledExecutableName = "RemoteControlHostService.exe";
    internal const int MaxFrameBytes = 512 * 1024;
    internal const int MaxInputEvents = 8192;
    internal const byte JsonFrame = 1;
    internal const byte InputFrame = 2;
    // Optional v1 extension, used only after hello_ok advertises touchInjection.
    internal const byte TouchFrame = 3;
    private const int TouchRecordBytes = 16;

    // MOUSEEVENTF_* and KEYEVENTF_* bits the agent is willing to inject.
    internal const uint AllowedMouseFlags = 0xF9FF;
    internal const uint AllowedKeyboardFlags = 0x000F;

    internal static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteControlHost", "logs");

    internal static bool IsValidAgentPipeName(string? name) =>
        name is { Length: > 0 and <= 128 }
        && name.StartsWith(AgentPipePrefix, StringComparison.Ordinal)
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static JsonDocument ParseJson(byte[] payload) =>
        JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });

    internal static string ReadText(this JsonElement value, string name, string fallback = "") =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() ?? fallback : fallback;

    internal static bool TryGetInt(this JsonElement value, string name, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out result);
    }

    // Count followed by changed slots. Little-endian, independent of POINTER_INFO layout.
    internal static byte[] EncodeTouch(ReadOnlySpan<TouchContact> contacts)
    {
        if (contacts.Length is 0 or > TouchInjector.MaxTouchContacts)
            throw new ArgumentOutOfRangeException(nameof(contacts));
        var buffer = new byte[1 + contacts.Length * TouchRecordBytes];
        buffer[0] = (byte)contacts.Length;
        var dst = buffer.AsSpan(1);
        foreach (var contact in contacts)
        {
            dst[0] = contact.Slot;
            dst[1] = (byte)contact.Action;
            BinaryPrimitives.WriteSingleLittleEndian(dst[2..], contact.X);
            BinaryPrimitives.WriteSingleLittleEndian(dst[6..], contact.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[10..], contact.Pressure);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[12..], contact.Orientation);
            dst[14] = contact.RadiusX;
            dst[15] = contact.RadiusY;
            dst = dst[TouchRecordBytes..];
        }
        return buffer;
    }

    internal static bool TryDecodeTouch(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out TouchContact[]? contacts)
    {
        contacts = null;
        if (payload.IsEmpty || payload[0] is 0 or > TouchInjector.MaxTouchContacts
            || payload.Length != 1 + payload[0] * TouchRecordBytes) return false;
        var result = new TouchContact[payload[0]];
        var src = payload[1..];
        var used = 0;
        // Stay within exact binary32 integer precision and leave room for the contact rectangle.
        static bool Pixel(float value) => float.IsFinite(value) && Math.Abs(value) <= 16_777_215 && MathF.Truncate(value) == value;
        for (var i = 0; i < result.Length; i++, src = src[TouchRecordBytes..])
        {
            var slot = src[0];
            var action = (TouchAction)src[1];
            var x = BinaryPrimitives.ReadSingleLittleEndian(src[2..]);
            var y = BinaryPrimitives.ReadSingleLittleEndian(src[6..]);
            var pressure = BinaryPrimitives.ReadUInt16LittleEndian(src[10..]);
            var orientation = BinaryPrimitives.ReadUInt16LittleEndian(src[12..]);
            if (slot >= TouchInjector.MaxTouchContacts || (used & (1 << slot)) != 0
                || action is not (TouchAction.Down or TouchAction.Move or TouchAction.Up or TouchAction.Cancel)
                || !Pixel(x) || !Pixel(y) || pressure > 1024 || orientation >= 360
                || src[14] is 0 or > TouchContact.MaxRadius || src[15] is 0 or > TouchContact.MaxRadius) return false;
            used |= 1 << slot;
            result[i] = new(slot, action, (int)x, (int)y, pressure, orientation, src[14], src[15]);
        }
        contacts = result;
        return true;
    }

    /// <summary>Packs SendInput records into the compact, architecture-independent wire format.</summary>
    internal static byte[] EncodeInput(ReadOnlySpan<NativeInput.INPUT> events)
    {
        if (events.Length is 0 or > MaxInputEvents) throw new ArgumentOutOfRangeException(nameof(events));
        var size = 2;
        foreach (var item in events)
            size += item.type == NativeInput.MouseType ? 17 : item.type == NativeInput.KeyboardType
                ? 9 : throw new ArgumentException("Only mouse and keyboard input can be sent.", nameof(events));
        var buffer = new byte[size];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)events.Length);
        var offset = 2;
        foreach (var item in events)
        {
            if (item.type == NativeInput.MouseType)
            {
                var mouse = item.data.mouse;
                buffer[offset++] = 0;
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset), mouse.dx);
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset + 4), mouse.dy);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 8), mouse.mouseData);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 12), mouse.flags);
                offset += 16;
            }
            else
            {
                var keyboard = item.data.keyboard;
                buffer[offset++] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), keyboard.vk);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2), keyboard.scan);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4), keyboard.flags);
                offset += 8;
            }
        }
        return buffer;
    }

    /// <summary>Strict decoder: any unknown record type, flag or trailing byte rejects the whole batch.</summary>
    internal static bool TryDecodeInput(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out NativeInput.INPUT[]? events)
    {
        events = null;
        if (payload.Length < 2) return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (count is 0 or > MaxInputEvents) return false;
        var result = new NativeInput.INPUT[count];
        var offset = 2;
        for (var i = 0; i < count; i++)
        {
            if (offset >= payload.Length) return false;
            var kind = payload[offset++];
            if (kind == 0)
            {
                if (offset + 16 > payload.Length) return false;
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 12)..]);
                if ((flags & ~AllowedMouseFlags) != 0) return false;
                result[i] = new NativeInput.INPUT
                {
                    type = NativeInput.MouseType,
                    data = new NativeInput.InputUnion
                    {
                        mouse = new NativeInput.MOUSEINPUT
                        {
                            dx = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]),
                            dy = BinaryPrimitives.ReadInt32LittleEndian(payload[(offset + 4)..]),
                            mouseData = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 8)..]),
                            flags = flags,
                        },
                    },
                };
                offset += 16;
            }
            else if (kind == 1)
            {
                if (offset + 8 > payload.Length) return false;
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
                if ((flags & ~AllowedKeyboardFlags) != 0) return false;
                result[i] = new NativeInput.INPUT
                {
                    type = NativeInput.KeyboardType,
                    data = new NativeInput.InputUnion
                    {
                        keyboard = new NativeInput.KEYBDINPUT
                        {
                            vk = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]),
                            scan = BinaryPrimitives.ReadUInt16LittleEndian(payload[(offset + 2)..]),
                            flags = flags,
                        },
                    },
                };
                offset += 8;
            }
            else return false;
        }
        if (offset != payload.Length) return false;
        events = result;
        return true;
    }
}

internal readonly record struct Frame(byte Kind, byte[] Payload);

/// <summary>Length-prefixed frames over a byte stream. One reader and any number of writers.</summary>
internal sealed class FrameChannel : IDisposable
{
    private readonly Stream stream;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly byte[] header = new byte[5];

    internal FrameChannel(Stream stream) => this.stream = stream;

    internal async Task SendAsync(byte kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (payload.Length + 1 > AgentProtocol.MaxFrameBytes) throw new InvalidDataException("The frame is too large.");
        var buffer = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length + 1);
        buffer[4] = kind;
        payload.CopyTo(buffer.AsMemory(5));
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); }
        finally { writeGate.Release(); }
    }

    internal Task SendJsonAsync(object message, CancellationToken cancellationToken = default) =>
        SendAsync(AgentProtocol.JsonFrame, JsonSerializer.SerializeToUtf8Bytes(message), cancellationToken);

    /// <summary>Returns null when the peer closed the stream between two frames.</summary>
    internal async Task<Frame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (!await ReadExactlyAsync(header, 5, allowEndOfStream: true, cancellationToken).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > AgentProtocol.MaxFrameBytes) throw new InvalidDataException("Invalid frame length.");
        var payload = new byte[length - 1];
        if (payload.Length != 0)
            await ReadExactlyAsync(payload, payload.Length, allowEndOfStream: false, cancellationToken).ConfigureAwait(false);
        return new Frame(header[4], payload);
    }

    private async Task<bool> ReadExactlyAsync(byte[] buffer, int count, bool allowEndOfStream, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0 && allowEndOfStream) return false;
                throw new EndOfStreamException("The peer closed the connection in the middle of a frame.");
            }
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        stream.Dispose();
        writeGate.Dispose();
    }
}

/// <summary>Validated capture parameters. The agent builds the FFmpeg command line itself.</summary>
internal sealed record CaptureRequest(
    int Id, int RtpPort, string Capture, string Encoder, int Fps, int BitrateKbps, int MaxWidth, int MaxHeight, int OutputIndex)
{
    private static readonly string[] Captures = ["ddagrab", "ddagrab-cpu-scale", "gdigrab"];
    private static readonly string[] Encoders = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264"];

    internal VideoPipeline.CaptureCandidate Candidate => new(Capture, Encoder);

    internal static object ToMessage(int id, MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort) => new
    {
        type = "capture_start", id, rtpPort, capture = candidate.Capture, encoder = candidate.Encoder,
        fps = options.Fps, bitrateKbps = options.BitrateKbps, maxWidth = options.MaxWidth,
        maxHeight = options.MaxHeight, outputIndex = options.OutputIndex,
    };

    internal static bool TryParse(JsonElement message, [NotNullWhen(true)] out CaptureRequest? request, out string error)
    {
        request = null;
        error = "";
        if (!message.TryGetInt("id", out var id) || id < 1
            || !message.TryGetInt("rtpPort", out var port) || port is < 1024 or > 65535
            || !message.TryGetInt("fps", out var fps)
            || !message.TryGetInt("bitrateKbps", out var bitrate)
            || !message.TryGetInt("maxWidth", out var width)
            || !message.TryGetInt("maxHeight", out var height)
            || !message.TryGetInt("outputIndex", out var output) || output is < 0 or > 15)
        {
            error = "Capture parameters are missing or out of range.";
            return false;
        }
        var capture = message.ReadText("capture");
        var encoder = message.ReadText("encoder");
        if (!Captures.Contains(capture, StringComparer.Ordinal) || !Encoders.Contains(encoder, StringComparer.Ordinal))
        {
            error = "Unsupported capture path or encoder.";
            return false;
        }
        var candidate = new CaptureRequest(id, port, capture, encoder, fps, bitrate, width, height, output);
        try { candidate.ToOptions("ffmpeg").Validate(); }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
        request = candidate;
        return true;
    }

    internal MediaOptions ToOptions(string ffmpegPath) => new()
    {
        FfmpegPath = ffmpegPath, Fps = Fps, BitrateKbps = BitrateKbps, MaxWidth = MaxWidth,
        MaxHeight = MaxHeight, OutputIndex = OutputIndex, Encoder = Encoder,
    };
}
