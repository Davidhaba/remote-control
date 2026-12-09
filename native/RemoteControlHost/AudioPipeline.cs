using System.Diagnostics;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RemoteControlHost;

/// <summary>Default Windows speaker loopback → 48 kHz stereo Opus, one 20 ms RTP payload at a time.</summary>
public sealed class AudioPipeline : IAsyncDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int FrameSamples = 960;
    private const int FrameBytes = FrameSamples * Channels * sizeof(short);
    private readonly Action<byte[], uint, int> _onRtp;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PcmFrameBuffer _buffer = new(FrameBytes, 3);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LowLatencyLoopbackCapture? _capture;
    private MMDevice? _device;
    private IOpusEncoder? _encoder;
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private volatile bool _disposed;
    private bool _started;
    public Task Completion => _completion.Task;
    public event Action<Exception>? Failed;
    public long DroppedFrames => _buffer.DroppedFrames;

    public AudioPipeline(Action<byte[], uint, int> onRtp, Action<string>? log = null)
    {
        _onRtp = onRtp ?? throw new ArgumentNullException(nameof(onRtp));
        _log = log ?? (_ => { });
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Audio capture has already started.");
            _started = true;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var enumerator = new MMDeviceEnumerator();
            _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _capture = new LowLatencyLoopbackCapture(_device) { WaveFormat = new WaveFormat(SampleRate, 16, Channels) };
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
            _encoder.Bitrate = 96000;
            _encoder.Complexity = 5;
            _encoder.UseVBR = true;
            _encoder.UseConstrainedVBR = true;
            _encoder.UseDTX = false;
            _capture.StartRecording();
            _worker = EncodeAsync(_stop.Token);
            _log($"System audio ready: {_device.FriendlyName}, Opus stereo 48 kHz / 96 kbps / 20 ms.");
        }
        catch
        {
            _stop?.Cancel();
            CleanupCapture();
            _encoder?.Dispose();
            _encoder = null;
            throw;
        }
        finally { _gate.Release(); }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        if (!_disposed && args.BytesRecorded > 0) _buffer.Write(args.Buffer.AsSpan(0, args.BytesRecorded));
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        if (_disposed || _stop?.IsCancellationRequested == true) return;
        var error = args.Exception ?? new IOException("Windows system audio capture stopped unexpectedly.");
        _log("Audio capture failed: " + error.Message);
        _stop?.Cancel();
        try { Failed?.Invoke(error); } catch { }
    }

    private async Task EncodeAsync(CancellationToken cancellationToken)
    {
        var pcm = new byte[FrameBytes];
        var encoded = new byte[1275];
        var clock = Stopwatch.StartNew();
        uint timestamp = 0;
        bool first = true;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                // After a scheduler pause, discard old PCM and skip the same time on the RTP clock.
                // Never drain a backlog in a burst: bounded latency matters more than stale sound.
                uint now = (uint)(clock.Elapsed.TotalSeconds * SampleRate);
                if (now > timestamp + FrameSamples * 4)
                {
                    timestamp = now / FrameSamples * FrameSamples;
                    _buffer.KeepNewestFrame();
                }
                if (!_buffer.TryReadFrame(pcm)) Array.Clear(pcm);
                var count = _encoder!.Encode(MemoryMarshal.Cast<byte, short>(pcm), FrameSamples, encoded.AsSpan(), encoded.Length);
                if (count > 0) _onRtp(encoded.AsSpan(0, count).ToArray(), timestamp, first ? 1 : 0);
                first = false;
                timestamp = unchecked(timestamp + FrameSamples);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log("Audio encoding failed: " + ex.Message);
            _stop?.Cancel();
            try { Failed?.Invoke(ex); } catch { }
        }
        finally
        {
            _capture?.StopRecording();
            _completion.TrySetResult();
        }
    }

    private void CleanupCapture()
    {
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.Dispose();
            _capture = null;
        }
        _device?.Dispose();
        _device = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _stop?.Cancel();
            await _worker;
            CleanupCapture();
            _encoder?.Dispose();
            _encoder = null;
            _stop?.Dispose();
            _completion.TrySetResult();
        }
        finally { _gate.Release(); }
    }

    // WasapiLoopbackCapture has a fixed 100 ms buffer in NAudio 2.2.1. These are the same
    // loopback flags with a 20 ms shared buffer; Windows converts endpoint formats to PCM16.
    private sealed class LowLatencyLoopbackCapture(MMDevice device) : WasapiCapture(device, false, 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }
}

/// <summary>A fixed PCM ring. Overflow removes complete oldest frames, preserving sample alignment.</summary>
public sealed class PcmFrameBuffer
{
    private readonly byte[] _bytes;
    private readonly int _frameBytes;
    private int _head;
    private int _count;
    private readonly object _sync = new();
    private long _dropped;
    public long DroppedFrames { get { lock (_sync) return _dropped; } }
    public int BufferedBytes { get { lock (_sync) return _count; } }

    public PcmFrameBuffer(int frameBytes, int capacityFrames)
    {
        if (frameBytes <= 0 || capacityFrames < 1) throw new ArgumentOutOfRangeException(nameof(frameBytes));
        _frameBytes = frameBytes;
        _bytes = new byte[checked(frameBytes * capacityFrames)];
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            while (!data.IsEmpty)
            {
                if (_count == _bytes.Length)
                {
                    _head = (_head + _frameBytes) % _bytes.Length;
                    _count -= _frameBytes;
                    _dropped++;
                }
                var tail = (_head + _count) % _bytes.Length;
                var n = Math.Min(data.Length, Math.Min(_bytes.Length - _count, _bytes.Length - tail));
                data[..n].CopyTo(_bytes.AsSpan(tail, n));
                _count += n;
                data = data[n..];
            }
        }
    }

    public bool TryReadFrame(Span<byte> destination)
    {
        if (destination.Length < _frameBytes) throw new ArgumentException("PCM destination is too small.");
        lock (_sync)
        {
            if (_count < _frameBytes) return false;
            int first = Math.Min(_frameBytes, _bytes.Length - _head);
            _bytes.AsSpan(_head, first).CopyTo(destination);
            _bytes.AsSpan(0, _frameBytes - first).CopyTo(destination[first..]);
            _head = (_head + _frameBytes) % _bytes.Length;
            _count -= _frameBytes;
            return true;
        }
    }

    public void KeepNewestFrame()
    {
        lock (_sync)
        {
            while (_count >= _frameBytes * 2)
            {
                _head = (_head + _frameBytes) % _bytes.Length;
                _count -= _frameBytes;
                _dropped++;
            }
        }
    }
}
