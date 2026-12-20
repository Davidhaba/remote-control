using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Concentus;
using RemoteControlHost;
using static RemoteControlHost.NativeInput;

var tests = 0;
void Check(bool condition, string description)
{
    tests++;
    if (!condition) throw new Exception("FAIL: " + description);
}

byte[] Rtp(byte flags = 0x80, byte markerPayload = 0xe0, int length = 16)
{
    var packet = new byte[length];
    packet[0] = flags;
    packet[1] = markerPayload;
    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), 0xf1234567);
    return packet;
}

var simple = Rtp();
Check(VideoPipeline.TryParseRtp(simple, out var offset, out var length, out var timestamp, out var marker), "ordinary RTP parses");
Check(offset == 12 && length == 4 && timestamp == 0xf1234567 && marker == 1, "payload and unsigned RTP timestamp preserved");
var extended = Rtp(0xb2, 0x60, 35); // Two CSRCs, one extension word, three padding bytes.
extended[22] = 0; extended[23] = 1; extended[^1] = 3;
Check(VideoPipeline.TryParseRtp(extended, out offset, out length, out timestamp, out marker), "CSRC+extension+padding parses");
Check(offset == 28 && length == 4 && marker == 0, "variable header and padding excluded from payload");
extended[23] = 255;
Check(!VideoPipeline.TryParseRtp(extended, out _, out _, out _, out _), "truncated extension rejected");
var badPadding = Rtp(0xa0); badPadding[^1] = 9;
Check(!VideoPipeline.TryParseRtp(badPadding, out _, out _, out _, out _), "oversized padding rejected");
badPadding[^1] = 0;
Check(!VideoPipeline.TryParseRtp(badPadding, out _, out _, out _, out _), "zero padding rejected");
Check(!VideoPipeline.TryParseRtp(Rtp(0x40), out _, out _, out _, out _), "wrong RTP version rejected");
Check(!VideoPipeline.TryParseRtp(Rtp(markerPayload: 200), out _, out _, out _, out _), "RTCP rejected");
Check(!VideoPipeline.TryParseRtp(Rtp(length: 12), out _, out _, out _, out _), "empty RTP payload rejected");
var random = new Random(429);
for (var i = 0; i < 10000; i++)
{
    var bytes = new byte[random.Next(0, 128)];
    random.NextBytes(bytes);
    if (VideoPipeline.TryParseRtp(bytes, out offset, out length, out _, out _))
        Check(offset >= 12 && length > 0 && offset + length <= bytes.Length, "fuzzed payload stays within datagram");
}

var ring = new PcmFrameBuffer(4, 2);
ring.Write([1, 2, 3]);
var frame = new byte[4];
Check(!ring.TryReadFrame(frame), "partial PCM frame waits");
ring.Write([4, 5, 6, 7, 8, 9, 10, 11, 12]);
Check(ring.BufferedBytes == 8 && ring.DroppedFrames == 1, "PCM overflow is bounded and drops oldest whole frame");
Check(ring.TryReadFrame(frame) && frame.SequenceEqual(new byte[] { 5, 6, 7, 8 }), "PCM alignment preserved after overflow");
Check(ring.TryReadFrame(frame) && frame.SequenceEqual(new byte[] { 9, 10, 11, 12 }), "wrapped PCM frame reconstructed");
ring.Write([20, 21, 22, 23, 24, 25, 26, 27]);
ring.KeepNewestFrame();
Check(ring.TryReadFrame(frame) && frame[0] == 24, "scheduler stall discards stale PCM");

foreach (var encoder in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" })
{
    var arguments = VideoPipeline.BuildArguments(new(), new("ddagrab", encoder), 45678);
    var text = string.Join(" ", arguments);
    Check(text.Contains("scale_d3d11") && text.Contains("format=nv12"), encoder + " uses GPU color conversion/scale");
    Check(text.Contains("-bf 0") && text.Contains("-g 60"), encoder + " disables B frames and uses one-second GOP");
    Check(text.Contains("127.0.0.1:45678") && text.Contains("skip_rtcp"), encoder + " sends RTP only to loopback");
    Check(text.Contains("draw_mouse=0"), encoder + " excludes the delayed cursor from video frames");
}
var gdiArguments = string.Join(" ", VideoPipeline.BuildArguments(new(), new("gdigrab", "libx264"), 45678));
Check(gdiArguments.Contains("-draw_mouse 0"), "GDI capture excludes the cursor from video frames");
Check(VideoPipeline.GetCandidates(new() { OutputIndex = 1 }).All(c => c.Capture != "gdigrab"), "display fallback never selects wrong display");

using (var encoder = OpusCodecFactory.CreateEncoder(48000, 2))
using (var decoder = OpusCodecFactory.CreateDecoder(48000, 2))
{
    var pcm = new short[1920];
    for (var i = 0; i < 960; i++) pcm[2 * i] = pcm[2 * i + 1] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 12000);
    var packet = new byte[1275];
    var count = encoder.Encode(pcm.AsSpan(), 960, packet.AsSpan(), packet.Length);
    var decoded = new short[1920];
    var decodedCount = decoder.Decode(packet.AsSpan(0, count), decoded.AsSpan(), 960, false);
    Check(count > 0 && decodedCount == 960 && decoded.Any(v => v != 0), "20ms stereo Opus round trip");
}

Console.WriteLine($"PASS: {tests} media parser, buffer, argument and Opus checks.");

var recovery = new RtpRecoveryBuffer();
recovery.Store(new(65535, 123, 1, 96, [1, 2, 3], 100));
Check(recovery.Recover(0, 101) is null, "unknown NACK cannot cause retransmission");
Check(recovery.Recover(65535, 101)?.Timestamp == 123, "NACK retains timestamp and sequence at wrap boundary");
Check(recovery.Recover(65535, 200) is not null && recovery.Recover(65535, 201) is null, "NACK retry count bounded");
recovery.Store(new(1, 124, 0, 96, [4], 100));
Check(recovery.Recover(1, 601) is null, "stale video never retransmitted");
recovery.Store(new(1, 124, 0, 96, [4], 1000));
recovery.Store(new(2049, 125, 0, 96, [5], 1000));
Check(recovery.Recover(1, 1001) is null && recovery.Recover(2049, 1001) is not null, "bounded NACK ring cannot confuse replaced packets");
Console.WriteLine("PASS: NACK history, expiration, retry bound, ring collision and wrap checks.");

var requests = new List<ushort>();
var keyframeRequests = 0;
byte[] Feedback(byte type, uint ssrc, params ushort[] fields)
{
    var result = new byte[12 + fields.Length * 2];
    result[0] = 0x81; result[1] = type;
    BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)(result.Length / 4 - 1));
    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), 99); // Unrelated sender SSRC in a BUNDLE.
    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), ssrc);
    for (var i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(12 + i * 2), fields[i]);
    return result;
}
void ReadFeedback(byte[] data) => RtcpFeedbackReader.Read(data, 1234, requests.Add, () => keyframeRequests++);
ReadFeedback([.. Feedback(205, 1234, 65535, 3, 100, 0x8000), .. Feedback(206, 1234)]);
Check(requests.SequenceEqual(new ushort[] { 65535, 0, 1, 100, 116 }) && keyframeRequests == 1,
    "all NACK FCI blocks, wrap and subsequent compound PLI handled by media SSRC");
requests.Clear(); keyframeRequests = 0;
ReadFeedback(Feedback(205, 4321, 10, 65535));
ReadFeedback(Feedback(206, 4321));
Check(requests.Count == 0 && keyframeRequests == 0, "feedback for another stream ignored");
var truncatedFeedback = Feedback(205, 1234, 10, 0);
ReadFeedback(truncatedFeedback[..^1]);
truncatedFeedback[0] = 0xa1; // Invalid padding length.
ReadFeedback(truncatedFeedback);
Check(requests.Count == 0, "truncated feedback and invalid padding ignored");
var paddedFeedback = new byte[20]; Feedback(205, 1234, 20, 0).CopyTo(paddedFeedback, 0);
paddedFeedback[0] = 0xa1; paddedFeedback[3] = 4; paddedFeedback[^1] = 4;
ReadFeedback(paddedFeedback);
Check(requests.SequenceEqual(new ushort[] { 20 }), "valid final RTCP padding accepted");
for (var i = 0; i < 2000; i++) { var data = new byte[i % 256]; Random.Shared.NextBytes(data); ReadFeedback(data); }
Console.WriteLine("PASS: compound RTCP, multiple NACK FCIs, media SSRC, padding, wrap and malformed datagram fuzz.");

// MSVC / Windows SDK 10.0.26100.0, default packing. Run in both win-x64 and win-x86 processes.
{
    var x64 = IntPtr.Size == 8;
    int Offset<T>(string field) => (int)Marshal.OffsetOf<T>(field);
    Check(Marshal.SizeOf<POINT>() == 8 && Marshal.SizeOf<RECT>() == 16 && TOUCH_FEEDBACK_DEFAULT == 1, "touch ABI primitives");
    Check(Marshal.SizeOf<POINTER_INFO>() == (x64 ? 96 : 88)
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.sourceDevice)) == 16
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.hwndTarget)) == (x64 ? 24 : 20)
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.ptPixelLocation)) == (x64 ? 32 : 24)
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.dwTime)) == (x64 ? 64 : 56)
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.PerformanceCount)) == (x64 ? 80 : 72)
        && Offset<POINTER_INFO>(nameof(POINTER_INFO.ButtonChangeType)) == (x64 ? 88 : 80), "POINTER_INFO ABI");
    Check(Marshal.SizeOf<POINTER_TOUCH_INFO>() == (x64 ? 144 : 136)
        && Offset<POINTER_TOUCH_INFO>(nameof(POINTER_TOUCH_INFO.touchMask)) == (x64 ? 100 : 92)
        && Offset<POINTER_TOUCH_INFO>(nameof(POINTER_TOUCH_INFO.rcContact)) == (x64 ? 104 : 96)
        && Offset<POINTER_TOUCH_INFO>(nameof(POINTER_TOUCH_INFO.pressure)) == (x64 ? 140 : 132), "POINTER_TOUCH_INFO ABI");
    var monitor = new DisplayGeometry(-1920, -100, 1920, 1080);
    Check(monitor.ToPixels(-.1, 0) == (-1920, -100) && monitor.ToPixels(1, 2) == (-1, 979)
        && monitor.ToPixels(.5, .5) == (-960.5, 439.5), "physical pixels include negative monitor origins and both edges");
    Console.WriteLine($"PASS: {IntPtr.Size * 8}-bit Win32 touch ABI, alignment and monitor geometry.");
}

{
    TouchContact[] batch = [new(0, TouchAction.Down, -1320, 80, 1024, 359, 1, 64),
        new(7, TouchAction.Move, 123, -70, 0, 0), new(9, TouchAction.Up, 120, 10), new(4, TouchAction.Cancel, 0, 0)];
    var wire = AgentProtocol.EncodeTouch(batch);
    Check(AgentProtocol.Version == 1 && AgentProtocol.TouchFrame == 3 && wire.Length == 65
        && AgentProtocol.TryDecodeTouch(wire, out var roundTrip) && batch.SequenceEqual(roundTrip), "touch wire round trip");
    void Reject(byte[] bytes, string reason) =>
        Check(!AgentProtocol.TryDecodeTouch(bytes, out var partial) && partial is null, "reject complete touch batch with " + reason);
    for (var i = 0; i < wire.Length; i++) Reject(wire[..i], "truncation");
    Reject([.. wire, 0], "trailing byte");
    Reject([0], "zero contacts");
    var excessive = new byte[1 + 16 * 11]; excessive[0] = 11;
    Reject(excessive, "too many contacts");
    foreach (var (index, value) in new (int, byte)[] { (1, 10), (2, 0), (2, 0x81), (17, 0), (18, 5), (15, 0), (16, 65) })
    {
        var damaged = wire.ToArray();
        damaged[index] = value;
        Reject(damaged, $"invalid slot, action or radius at {index}");
    }
    foreach (var value in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, float.MaxValue, .25f })
    foreach (var index in new[] { 3, 7 })
    {
        var damaged = wire.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(damaged.AsSpan(index), value);
        Reject(damaged, "invalid pixel");
    }
    var badPressure = wire.ToArray();
    BinaryPrimitives.WriteUInt16LittleEndian(badPressure.AsSpan(11), 1025);
    Reject(badPressure, "bad pressure");
    var badAngle = wire.ToArray();
    BinaryPrimitives.WriteUInt16LittleEndian(badAngle.AsSpan(13), 360);
    Reject(badAngle, "bad orientation");
}

{
    var slots = new TouchInjector.Slots();
    const long largeId = 8_000_000_000_000;
    for (byte i = 0; i < 10; i++)
        Check(slots.TryMap(largeId + i, TouchAction.Down, 20 + i, null, out var slot) && slot == i, "distinct large ID mapped");
    Check(!slots.TryMap(largeId, TouchAction.Down, 31, null, out _)
        && !slots.TryMap(-1, TouchAction.Down, 32, null, out _) && slots.Count == 10, "duplicate and overflow do not evict other fingers");
    Check(slots.TryMap(largeId + 3, TouchAction.Up, 33, 23, out var oldSlot) && oldSlot == 3
        && slots.TryMap(largeId + 3, TouchAction.Down, 34, null, out var reused) && reused == 3
        && !slots.TryMap(largeId + 3, TouchAction.Move, 35, 23, out _)
        && !slots.TryMap(largeId + 3, TouchAction.Move, 33, null, out _), "slot reuse rejects earlier gesture and stale sequence");
    var cancels = slots.CancelAll();
    Check(slots.Count == 0 && cancels.Length == 10 && cancels.All(c => c.Action == TouchAction.Cancel)
        && !slots.TryMap(largeId, TouchAction.Move, 40, null, out _), "release invalidates all IDs");

    var calls = new List<POINTER_TOUCH_INFO[]>();
    var inits = 0;
    var injector = new TouchInjector(_ => throw new Exception("unexpected mouse"), _ => throw new Exception("unexpected fallback"),
        initialize: () => { inits++; return 0; }, inject: data => { calls.Add(data); return 0; });
    uint Flags(int finger) => (uint)calls[^1][finger].pointerInfo.pointerFlags;
    injector.ReleaseAll();
    Check(calls.Count == 0 && inits == 0, "lazy touch initialization");
    injector.Apply([new(0, TouchAction.Down, -120, 80)]);
    var initial = calls.Single().Single();
    Check(Flags(0) == 0x10006 && (uint)initial.pointerInfo.pointerType == 2 && initial.pointerInfo.pointerId == 0
        && initial.pointerInfo.dwTime == 0 && initial.pointerInfo.PerformanceCount == 0 && (uint)initial.touchMask == 7
        && initial.orientation == 90 && initial.pressure == 512 && initial.rcContact.left == -122
        && initial.rcContact.bottom == 82, "DOWN flags, masks, defaults and contact area");
    injector.Apply([new(9, TouchAction.Down, 70, 10)]);
    Check(inits == 1 && calls[^1].Length == 2 && Flags(0) == 0x20006 && Flags(1) == 0x10006
        && calls[^1][1].pointerInfo.pointerId == 9, "held finger included with second DOWN");
    injector.Apply([new(9, TouchAction.Move, 75, 12)]);
    Check(Flags(0) == 0x20006 && Flags(1) == 0x20006 && calls[^1][0].pointerInfo.ptPixelLocation.x == -120,
        "stationary finger included with MOVE");
    injector.Apply([]); // stationary refresh
    Check(calls[^1].Length == 2 && Flags(0) == 0x20006 && Flags(1) == 0x20006, "long press refresh includes every finger");
    injector.Apply([new(0, TouchAction.Up, -100, 60)]);
    Check(Flags(0) == 0x40000 && Flags(1) == 0x20006 && calls[^1].Length == 2
        && (uint)calls[^2][0].pointerInfo.pointerFlags == 0x20006
        && calls[^2][0].pointerInfo.ptPixelLocation.x == -100 && calls[^1][0].pointerInfo.ptPixelLocation.x == -100,
        "lost last move restored before UP");
    injector.Apply([new(9, TouchAction.Cancel, 0, 0)]);
    Check(calls[^1].Length == 1 && Flags(0) == 0x48000 && calls[^1][0].pointerInfo.ptPixelLocation.x == 75,
        "CANCELED uses last injected position");
    injector.Apply([new(3, TouchAction.Down, 0, 0), new(8, TouchAction.Down, 55, 55)]);
    injector.ReleaseAll();
    var count = calls.Count;
    injector.ReleaseAll();
    injector.Apply([new(3, TouchAction.Move, 55, 55)]);
    Check(calls.Count == count && calls[^1].Length == 2 && Flags(0) == 0x48000 && Flags(1) == 0x48000
        && !injector.NeedsRefresh, "release cancels all contacts once and ignores orphan moves");
    injector.Apply([new(2, TouchAction.Down, 2, 7)]);
    injector.ReleaseAll(false);
    Check(Flags(0) == 0x40000, "explicit non-cancelled release");
    injector.Apply(Enumerable.Range(0, 10).Select(i => new TouchContact((byte)i, TouchAction.Down, i * 10, 0)).ToArray());
    injector.Apply([new(10, TouchAction.Down, 150, 0)]);
    Check(inits == 1 && calls[^1].Length == 10 && calls[^1].All(c => (uint)c.pointerInfo.pointerFlags == 0x10006),
        "one initialization across gestures and full capacity without an eleventh slot");
    injector.ReleaseAll();
    Check(calls[^1].Length == 10 && calls[^1].All(c => (uint)c.pointerInfo.pointerFlags == 0x48000), "release all ten slots");
}

{
    var mouse = new List<TouchContact>();
    var errors = new List<int>();
    var blocked = new TouchInjector(mouse.Add, errors.Add, initialize: () => 5, inject: _ => throw new Exception("failed init"));
    blocked.Apply([new(0, TouchAction.Down, 3, 4), new(1, TouchAction.Down, 8, 9)]);
    blocked.Apply([new(0, TouchAction.Move, 4, 6)]);
    blocked.Apply([new(0, TouchAction.Up, 4, 6)]);
    blocked.Apply([new(1, TouchAction.Move, 9, 9)]);
    blocked.ReleaseAll();
    Check(errors.SequenceEqual([5]) && mouse.All(c => c.Slot == 0)
        && mouse.Select(c => c.Action).SequenceEqual([TouchAction.Down, TouchAction.Move, TouchAction.Up]),
        "access denied uses just the primary mouse button");
    var results = new Queue<int>([21, 0, 5, 0, 87, 0]);
    var attempts = new List<uint>();
    var syncs = new List<int>();
    var retry = new TouchInjector(mouse.Add, errors.Add, code => { syncs.Add(code); return true; }, () => 0,
        data => { attempts.Add((uint)data[0].pointerInfo.pointerFlags); return results.Dequeue(); });
    retry.Apply([new(0, TouchAction.Down, 20, 20)]);
    retry.Apply([new(0, TouchAction.Move, 21, 22)]);
    retry.Apply([new(0, TouchAction.Move, 23, 24)]);
    retry.ReleaseAll();
    Check(syncs.SequenceEqual([5, 87]) && attempts.SequenceEqual(new uint[] { 0x10006, 0x10006, 0x20006, 0x20006, 0x20006, 0x48000 })
        && errors[^1] == 87 && mouse[^2].Action == TouchAction.Down && mouse[^1].Action == TouchAction.Cancel,
        "timestamp retry, one desktop resync, failed MOVE cancels touch and releases mouse fallback");
    var missing = new TouchInjector(mouse.Add, errors.Add, initialize: () => throw new EntryPointNotFoundException(),
        inject: _ => throw new Exception("missing API must never be called"));
    missing.Apply([new(2, TouchAction.Down, -300, 900)]);
    missing.ReleaseAll();
    Check(errors[^1] == 50 && mouse[^2].Action == TouchAction.Down && mouse[^1].Action == TouchAction.Cancel,
        "missing user32 entry point falls back and releases on disconnect");
    var switched = new List<uint>();
    TouchInjector? switching = null;
    switching = new TouchInjector(_ => throw new Exception("mouse replay on another desktop"),
        _ => throw new Exception("unexpected fallback"), _ => { switching!.ReleaseAll(); return false; }, () => 0,
        data => { switched.Add((uint)data[0].pointerInfo.pointerFlags); return switched.Count == 2 ? 5 : 0; });
    switching.Apply([new(0, TouchAction.Down, 6, 8)]);
    switching.Apply([new(0, TouchAction.Move, 7, 9)]);
    switching.Apply([new(0, TouchAction.Up, 7, 9)]);
    Check(switched.SequenceEqual(new uint[] { 0x10006, 0x20006, 0x48000 }) && !switching.NeedsRefresh,
        "desktop change during failed move cancels and never replays input");
    Console.WriteLine("PASS: touch wire validation, slots, complete contact frames, cancellation, retry and mouse fallback.");
}

// ---- Full control: wire format, validation, timestamp splicing and mid-session capture recovery ----
NativeInput.INPUT MouseInput(int dx, int dy, uint data, uint flags) => new()
{ type = NativeInput.MouseType, data = new() { mouse = new() { dx = dx, dy = dy, mouseData = data, flags = flags } } };
NativeInput.INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
{ type = NativeInput.KeyboardType, data = new() { keyboard = new() { vk = vk, scan = scan, flags = flags } } };

var inputBatch = new[] { MouseInput(-5, 65535, unchecked((uint)-120), 0xC801), KeyInput(0, 0x1d, 0x0008), KeyInput(0x13, 0, 0x0003) };
var inputWire = AgentProtocol.EncodeInput(inputBatch);
Check(AgentProtocol.TryDecodeInput(inputWire, out var decodedInput) && decodedInput.Length == 3
    && decodedInput[0].data.mouse.dx == -5 && decodedInput[0].data.mouse.dy == 65535
    && decodedInput[0].data.mouse.mouseData == unchecked((uint)-120) && decodedInput[0].data.mouse.flags == 0xC801
    && decodedInput[1].data.keyboard.scan == 0x1d && decodedInput[1].data.keyboard.flags == 8
    && decodedInput[2].data.keyboard.vk == 0x13 && decodedInput[2].data.keyboard.flags == 3, "input wire format round trip");
Check(!AgentProtocol.TryDecodeInput(AgentProtocol.EncodeInput([MouseInput(0, 0, 0, 0x0400)]), out _), "unknown mouse flag rejected");
Check(!AgentProtocol.TryDecodeInput(AgentProtocol.EncodeInput([KeyInput(0, 1, 0x0010)]), out _), "unknown keyboard flag rejected");
Check(!AgentProtocol.TryDecodeInput(inputWire.AsSpan(0, inputWire.Length - 1), out _), "truncated input batch rejected");
Check(!AgentProtocol.TryDecodeInput([.. inputWire, 0], out _), "trailing bytes rejected");
Check(!AgentProtocol.TryDecodeInput([0, 0], out _) && !AgentProtocol.TryDecodeInput([1], out _), "empty or tiny input batch rejected");
Check(!AgentProtocol.TryDecodeInput([1, 0, 9, 0, 0, 0, 0, 0, 0, 0, 0], out _), "unknown input record type rejected");
var oversizedBatch = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(oversizedBatch, AgentProtocol.MaxInputEvents + 1);
Check(!AgentProtocol.TryDecodeInput(oversizedBatch, out _), "input batch above the event limit rejected");
for (var i = 0; i < 5000; i++)
{
    var bytes = new byte[random.Next(0, 80)];
    random.NextBytes(bytes);
    if (AgentProtocol.TryDecodeInput(bytes, out var fuzzed))
        Check(fuzzed.All(e => e.type is NativeInput.MouseType or NativeInput.KeyboardType), "fuzzed input only yields mouse or keyboard records");
}

async Task<Exception?> Capture(Func<Task> action) { try { await action(); return null; } catch (Exception ex) { return ex; } }
var framed = new MemoryStream();
var framesOut = new FrameChannel(framed);
await framesOut.SendJsonAsync(new { type = "ping" });
await framesOut.SendAsync(AgentProtocol.InputFrame, new byte[] { 1, 2, 3 });
framed.Position = 0;
var framesIn = new FrameChannel(framed);
var firstFrame = await framesIn.ReceiveAsync();
var secondFrame = await framesIn.ReceiveAsync();
Check(firstFrame is { Kind: AgentProtocol.JsonFrame } && System.Text.Encoding.UTF8.GetString(firstFrame.Value.Payload) == "{\"type\":\"ping\"}"
    && secondFrame is { Kind: AgentProtocol.InputFrame } && secondFrame.Value.Payload.SequenceEqual(new byte[] { 1, 2, 3 }), "frames keep their kind and payload");
Check(await framesIn.ReceiveAsync() is null, "clean end of stream between frames returns null");
var truncatedFrame = new MemoryStream(new byte[] { 10, 0, 0, 0, 1, 7 });
Check(await Capture(() => new FrameChannel(truncatedFrame).ReceiveAsync()) is EndOfStreamException, "a frame cut in the middle is an error");
var hugeFrame = new MemoryStream(new byte[] { 0xff, 0xff, 0xff, 0x7f, 1 });
Check(await Capture(() => new FrameChannel(hugeFrame).ReceiveAsync()) is InvalidDataException, "an oversized frame length is rejected before allocation");
var zeroFrame = new MemoryStream(new byte[] { 0, 0, 0, 0, 1 });
Check(await Capture(() => new FrameChannel(zeroFrame).ReceiveAsync()) is InvalidDataException, "a zero-length frame is rejected");

JsonElement CaptureMessage(Func<string, string> edit)
{
    var text = JsonSerializer.Serialize(CaptureRequest.ToMessage(7, new MediaOptions { Fps = 30, BitrateKbps = 4000, MaxWidth = 1280, MaxHeight = 720 },
        new("ddagrab", "h264_nvenc"), 45678));
    return JsonDocument.Parse(edit(text)).RootElement;
}
Check(CaptureRequest.TryParse(CaptureMessage(text => text), out var captureRequest, out _)
    && captureRequest.Id == 7 && captureRequest.RtpPort == 45678 && captureRequest.Fps == 30 && captureRequest.BitrateKbps == 4000
    && captureRequest.Candidate == new VideoPipeline.CaptureCandidate("ddagrab", "h264_nvenc"), "valid capture request parses");
var agentArguments = string.Join(' ', VideoPipeline.BuildArguments(captureRequest!.ToOptions(@"C:\Program Files\RemoteControlHost\ffmpeg.exe"), captureRequest.Candidate, captureRequest.RtpPort));
Check(agentArguments.Contains("rtp://127.0.0.1:45678?") && !agentArguments.Contains("Program Files"), "agent command line targets loopback only and never embeds a caller path");
foreach (var (description, edit) in new (string, Func<string, string>)[] {
    ("privileged port", text => text.Replace("45678", "80")),
    ("synthetic test source", text => text.Replace("\"ddagrab\"", "\"test\"")),
    ("custom encoder", text => text.Replace("h264_nvenc", "evil.exe")),
    ("unsupported frame rate", text => text.Replace("\"fps\":30", "\"fps\":24")),
    ("odd width", text => text.Replace("1280", "1281")),
    ("huge display index", text => text.Replace("\"outputIndex\":0", "\"outputIndex\":99")),
    ("zero id", text => text.Replace("\"id\":7", "\"id\":0")),
    ("missing field", text => text.Replace("\"bitrateKbps\":4000,", "")),
})
    Check(!CaptureRequest.TryParse(CaptureMessage(edit), out _, out var rejection) && rejection.Length > 0, "capture request rejected: " + description);

Check(Elevation.QuoteArgument("plain") == "plain" && Elevation.QuoteArgument("two words") == "\"two words\""
    && Elevation.QuoteArgument("") == "\"\"" && Elevation.QuoteArgument("say \"hi\"") == "\"say \\\"hi\\\"\""
    && Elevation.QuoteArgument(@"C:\Program Files\x\") == "\"C:\\Program Files\\x\\\\\"", "command line quoting follows CommandLineToArgvW rules");
Check(AgentProtocol.IsValidAgentPipeName("RemoteControlHost.Agent.2.0123abcd")
    && !AgentProtocol.IsValidAgentPipeName("Other.Pipe") && !AgentProtocol.IsValidAgentPipeName(@"RemoteControlHost.Agent.1\..\x")
    && !AgentProtocol.IsValidAgentPipeName(null) && !AgentProtocol.IsValidAgentPipeName("RemoteControlHost.Agent." + new string('a', 200)),
    "agent pipe names are restricted");
Check(ServiceConfiguration.IsAccountSid("S-1-5-21-1-2-3-1001") && ServiceConfiguration.IsAccountSid("S-1-12-1-1-2-3-4")
    && !ServiceConfiguration.IsAccountSid("S-1-1-0") && !ServiceConfiguration.IsAccountSid("S-1-5-32-545")
    && !ServiceConfiguration.IsAccountSid("S-1-5-18") && !ServiceConfiguration.IsAccountSid("everyone") && !ServiceConfiguration.IsAccountSid(null),
    "only real accounts can be authorized for full control");

var splicer = new RtpTimestampSplicer();
var clock0 = Stopwatch.GetTimestamp();
Check(splicer.Map(1000, clock0) == 1000 && splicer.Map(4000, clock0 + Stopwatch.Frequency / 30) == 4000, "the first RTP timeline passes through unchanged");
splicer.MarkDiscontinuity();
var afterRestart = splicer.Map(3_000_000_000, clock0 + Stopwatch.Frequency / 30 + Stopwatch.Frequency);
Check(afterRestart == 4000 + 90000, "a restart one second later advances the RTP clock by one second");
Check(splicer.Map(3_000_000_000, clock0 + 2 * Stopwatch.Frequency) == afterRestart
    && splicer.Map(3_000_003_000, clock0 + 2 * Stopwatch.Frequency) == afterRestart + 3000, "the new timeline keeps its own spacing");
splicer.MarkDiscontinuity();
var immediate = splicer.Map(12, clock0 + 2 * Stopwatch.Frequency);
Check(unchecked(immediate - (afterRestart + 3000)) == 3000, "an instant restart still moves forward by at least one frame");
var wrapping = new RtpTimestampSplicer();
wrapping.Map(uint.MaxValue - 10, clock0);
wrapping.MarkDiscontinuity();
Check(unchecked(wrapping.Map(5, clock0 + Stopwatch.Frequency / 2) - (uint.MaxValue - 10)) == 45000, "RTP timestamp wrap is handled across a restart");
Console.WriteLine("PASS: input wire format, framing, capture request validation, quoting, account rules and RTP splicing.");

// A capture process that dies mid-session (a UAC prompt, a driver reset) must not end the remote session.
{
    var timeline = new List<uint>();
    var failures = new List<Exception>();
    var factory = new FakeCaptureFactory(index => new FakeCaptureProcess(index == 0 ? 6 : -1, index == 0 ? 1_000_000u : 3_900_000_000u));
    var pipeline = new VideoPipeline(new() { Encoder = "software", Fps = 30 }, (payload, ts, mark) => { lock (timeline) if (mark != 0) timeline.Add(ts); }, null, factory);
    pipeline.Failed += failures.Add;
    await pipeline.StartAsync();
    var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(10) && (factory.Starts < 2 || Volatile.Read(ref factory.FramesSent) < 20)) await Task.Delay(50);
    await pipeline.DisposeAsync();
    uint[] ordered; lock (timeline) ordered = [.. timeline];
    Check(factory.Starts == 2 && failures.Count == 0, "capture restarts after an unexpected exit without failing the session");
    Check(ordered.Length >= 12 && ordered.Zip(ordered.Skip(1), (a, b) => unchecked(b - a)).All(delta => delta is > 0 and < 450000),
        "RTP timestamps stay continuous across the capture restart");
}
{
    var failures = new List<Exception>();
    var factory = new FakeCaptureFactory(_ => new FakeCaptureProcess(4, 5000u));
    var pipeline = new VideoPipeline(new() { Encoder = "software", TestSource = true }, (_, _, _) => { }, null, factory);
    pipeline.Failed += failures.Add;
    await pipeline.StartAsync();
    await pipeline.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    Check(failures.Count == 1 && factory.Starts == 1, "the synthetic test source still fails fast instead of recovering");
    await pipeline.DisposeAsync();
}
{
    var timeline = new List<uint>();
    var process = new FakeCaptureProcess(-1, 700_000u);
    var factory = new FakeCaptureFactory(_ => process);
    var pipeline = new VideoPipeline(new() { Encoder = "software", Fps = 30 }, (payload, ts, mark) => { lock (timeline) if (mark != 0) timeline.Add(ts); }, null, factory);
    await pipeline.StartAsync();
    while (Volatile.Read(ref factory.FramesSent) < 8) await Task.Delay(20);
    process.RestartOnAnotherDesktop(2_500_000_000u); // The agent moved FFmpeg to the secure desktop.
    var target = Volatile.Read(ref factory.FramesSent) + 12;
    while (Volatile.Read(ref factory.FramesSent) < target) await Task.Delay(20);
    await pipeline.DisposeAsync();
    uint[] ordered; lock (timeline) ordered = [.. timeline];
    Check(factory.Starts == 1 && ordered.Zip(ordered.Skip(1), (a, b) => unchecked(b - a)).All(delta => delta is > 0 and < 450000),
        "an agent-side desktop restart keeps one capture handle and continuous timestamps");
}
Console.WriteLine("PASS: mid-session capture recovery, test-source fail-fast and agent desktop restart timestamps.");

if (args.Contains("--video-smoke"))
{
    var frames = 0;
    var bytes = 0L;
    var distinctTimestamps = new HashSet<uint>();
    var nalTypes = new HashSet<int>();
    var video = new VideoPipeline(new() { Encoder = "software", TestSource = true, Fps = 30 }, (payload, ts, mark) =>
    {
        Interlocked.Add(ref bytes, payload.Length);
        lock (distinctTimestamps) distinctTimestamps.Add(ts);
        lock (nalTypes)
        {
            int type = payload[0] & 31;
            nalTypes.Add(type);
            if (type == 24)
            {
                for (var pos = 1; pos + 2 <= payload.Length;)
                {
                    int size = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(pos));
                    pos += 2;
                    if (size <= 0 || pos + size > payload.Length) break;
                    nalTypes.Add(payload[pos] & 31);
                    pos += size;
                }
            }
        }
        if (mark != 0) Interlocked.Increment(ref frames);
    }, Console.WriteLine);
    using var cancel = new CancellationTokenSource();
    await video.StartAsync(cancel.Token);
    await Task.Delay(1500);
    cancel.Cancel();
    await video.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    await video.DisposeAsync();
    Check(frames >= 20 && bytes > 50000 && distinctTimestamps.Count >= 20, "synthetic video produces changing H264 RTP frames");
    Check(nalTypes.Contains(7) && nalTypes.Contains(8), "SPS and PPS are sent in band");
    Console.WriteLine($"PASS: synthetic H264/RTP {frames} frames, {bytes} payload bytes; cancellation cleanup completed.");
}

if (args.Contains("--diagnose-desktop"))
    await VideoPipeline.DiagnoseAsync(new() { Fps = 30 }, Console.WriteLine);

if (args.Contains("--audio-smoke"))
{
    int packets = 0;
    using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
    var audio = new AudioPipeline((payload, ts, marker) =>
    {
        var decoded = new short[1920];
        if (decoder.Decode(payload.AsSpan(), decoded.AsSpan(), 960, false) != 960) throw new Exception("Invalid Opus duration");
        Interlocked.Increment(ref packets);
    }, Console.WriteLine);
    await audio.StartAsync();
    await Task.Delay(1500);
    await audio.DisposeAsync();
    Check(packets >= 40, "Windows loopback emits decodable Opus");
    Console.WriteLine($"PASS: Windows loopback emitted {packets} decodable Opus packets; {audio.DroppedFrames} stale frames dropped.");
}

/// <summary>Starts fake capture processes that send RTP to the pipeline's loopback socket.</summary>
sealed class FakeCaptureFactory(Func<int, FakeCaptureProcess> create) : ICaptureProcessFactory
{
    public int Starts;
    public long FramesSent;

    public bool FollowsDesktopSwitches => true;

    public Task<ICaptureProcess> StartAsync(MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort, CancellationToken cancellationToken)
    {
        var process = create(Interlocked.Increment(ref Starts) - 1);
        process.Begin(rtpPort, () => Interlocked.Increment(ref FramesSent));
        return Task.FromResult<ICaptureProcess>(process);
    }
}

/// <summary>One H.264 "frame" (a single marked RTP packet) every 20 ms, optionally dying after a few frames.</summary>
sealed class FakeCaptureProcess(int framesBeforeExit, uint baseTimestamp) : ICaptureProcess
{
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop = new();
    private uint timestamp = baseTimestamp;
    private volatile bool paused;

    public Task Exited => exited.Task;
    public string ErrorDetail => "fake capture process exited";
    public event Action? Restarted;

    public void Kill()
    {
        stop.Cancel();
        exited.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        return ValueTask.CompletedTask;
    }

    public void RestartOnAnotherDesktop(uint newBase)
    {
        paused = true;
        Thread.Sleep(80); // The old process is gone before the new one produces anything.
        Restarted?.Invoke();
        Volatile.Write(ref timestamp, newBase);
        paused = false;
    }

    public void Begin(int port, Action onFrame) => _ = Task.Run(async () =>
    {
        using var udp = new UdpClient();
        udp.Connect(System.Net.IPAddress.Loopback, port);
        ushort sequence = 0;
        var sent = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!paused)
                {
                    var packet = new byte[16];
                    packet[0] = 0x80;
                    packet[1] = 0xE0; // Version 2, marker bit, payload type 96.
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence++);
                    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), Volatile.Read(ref timestamp));
                    packet[12] = 0x65;
                    await udp.SendAsync(packet, packet.Length);
                    onFrame();
                    Volatile.Write(ref timestamp, unchecked(Volatile.Read(ref timestamp) + 3000));
                    if (framesBeforeExit >= 0 && ++sent >= framesBeforeExit)
                    {
                        exited.TrySetResult();
                        return;
                    }
                }
                await Task.Delay(20, stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    });
}
