using System.ComponentModel;
using System.Diagnostics;

namespace RemoteControlHost;

/// <summary>A running capture and encode process (FFmpeg), local or supervised by the SYSTEM desktop agent.</summary>
internal interface ICaptureProcess : IAsyncDisposable
{
    /// <summary>Completes when the process has ended, including its final diagnostic output.</summary>
    Task Exited { get; }
    string ErrorDetail { get; }
    /// <summary>The agent restarted capture on another desktop, so RTP timestamps are discontinuous.</summary>
    event Action? Restarted;
    void Kill();
}

internal interface ICaptureProcessFactory
{
    /// <summary>True when the factory moves capture to the current input desktop by itself.</summary>
    bool FollowsDesktopSwitches { get; }
    Task<ICaptureProcess> StartAsync(
        MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort, CancellationToken cancellationToken);
}

/// <summary>Runs FFmpeg as a child of this process. It cannot see secure desktops.</summary>
internal sealed class LocalCaptureProcessFactory : ICaptureProcessFactory
{
    internal static LocalCaptureProcessFactory Instance { get; } = new();

    public bool FollowsDesktopSwitches => false;

    public Task<ICaptureProcess> StartAsync(
        MediaOptions options, VideoPipeline.CaptureCandidate candidate, int rtpPort, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(options.FfmpegPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in VideoPipeline.BuildArguments(options, candidate, rtpPort)) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new IOException("Could not start FFmpeg.");
        return Task.FromResult<ICaptureProcess>(new LocalCaptureProcess(process));
    }
}

internal sealed class LocalCaptureProcess : ICaptureProcess
{
    private readonly Process process;
    private readonly ChildProcessJob job;
    private readonly Queue<string> errors = new();
    private readonly Task stderr;
    private readonly Task stdout;

    internal LocalCaptureProcess(Process process)
    {
        this.process = process;
        job = new ChildProcessJob(process);
        stderr = DrainAsync(process.StandardError, keep: true);
        stdout = DrainAsync(process.StandardOutput, keep: false);
        Exited = WaitForExitAsync();
    }

    public Task Exited { get; }

    public string ErrorDetail { get { lock (errors) return string.Join(" | ", errors); } }

    public event Action? Restarted { add { } remove { } }

    private async Task WaitForExitAsync()
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        try { await Task.WhenAll(stderr, stdout).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch { /* Diagnostics are best effort. */ }
    }

    private async Task DrainAsync(StreamReader reader, bool keep)
    {
        // Reading chunks bounds memory even when an encoder emits a huge line without newlines.
        var buffer = new char[1024];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                if (!keep) continue;
                var message = new string(buffer, 0, n).Trim();
                if (message.Length == 0) continue;
                lock (errors)
                {
                    errors.Enqueue(message);
                    while (errors.Count > 8) errors.Dequeue();
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void Kill()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        catch (AggregateException) { /* Part of the tree was already exiting. */ }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        try { await Exited.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        process.Dispose();
        job.Dispose();
    }
}

/// <summary>Keeps RTP timestamps monotonic when capture restarts, for example on another desktop.</summary>
internal sealed class RtpTimestampSplicer
{
    private const uint MinimumAdvance = 3000; // One frame at 30 FPS on the 90 kHz video clock.
    private readonly object gate = new();
    private bool hasPrevious, discontinuity;
    private uint offset, lastOutput;
    private long lastTicks;

    internal void MarkDiscontinuity()
    {
        lock (gate) discontinuity = true;
    }

    /// <summary>Maps a producer timestamp to the continuous output timeline.</summary>
    internal uint Map(uint timestamp, long ticks)
    {
        lock (gate)
        {
            if (!hasPrevious) offset = 0;
            else if (discontinuity)
            {
                var elapsed = Math.Max(0, ticks - lastTicks) * 90000L / Stopwatch.Frequency;
                var advance = (uint)Math.Clamp(elapsed, MinimumAdvance, int.MaxValue);
                offset = unchecked(lastOutput + advance - timestamp);
            }
            hasPrevious = true;
            discontinuity = false;
            var output = unchecked(timestamp + offset);
            lastOutput = output;
            lastTicks = ticks;
            return output;
        }
    }
}
