using System.Diagnostics;
using System.Text.Json;

namespace RemoteControlHost;

internal sealed class OpaqueServerProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;
    private int disposeStarted;

    private OpaqueServerProcess(Process process) => this.process = process;

    internal static OpaqueServerProcess Start()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "opaque-server.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("The bundled OPAQUE helper is missing.", executable);
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the bundled OPAQUE helper.");
        return new OpaqueServerProcess(process);
    }

    internal async Task<JsonElement> RequestAsync(object request, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref disposeStarted) != 0, this);
            if (process.HasExited)
                throw new InvalidOperationException($"The OPAQUE helper exited with code {process.ExitCode}.");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
            if (line is null)
                throw new EndOfStreamException("The OPAQUE helper closed its response stream.");
            using var response = JsonDocument.Parse(line);
            var result = response.RootElement;
            if (result.ValueKind != JsonValueKind.Object || result.TryGetProperty("error", out _))
                throw new InvalidOperationException("The OPAQUE helper rejected the operation.");
            return result.Clone();
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0) return;
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            process.Dispose();
        }
        finally
        {
            gate.Release();
            gate.Dispose();
        }
    }
}
