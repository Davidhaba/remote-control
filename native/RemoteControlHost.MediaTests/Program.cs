using System.Buffers.Binary;
using Concentus;
using RemoteControlHost;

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
