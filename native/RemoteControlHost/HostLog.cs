using System.Text;
using System.Threading.Channels;

namespace RemoteControlHost;

internal static class HostLog
{
    private static readonly Channel<string> lines = Channel.CreateBounded<string>(new BoundedChannelOptions(2048)
    { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private static Task? writer;
    private static string? password;
    internal static bool DebugEnabled { get; set; }
    internal static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "RemoteControlHost", "logs");
    internal static string FilePath { get; private set; } = "";

    internal static void Start(bool debug)
    {
        DebugEnabled = debug;
        Directory.CreateDirectory(DirectoryPath);
        // Include rotated parts in retention. Files from active instances are skipped.
        foreach (var file in new DirectoryInfo(DirectoryPath).GetFiles("host-*.log*")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(30))
        {
            try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        FilePath = Path.Combine(DirectoryPath, $"host-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.log");
        // Open before launching the worker so a logging failure is visible at startup.
        var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous);
        writer = WriteAsync(stream);
    }

    internal static void ProtectPassword(string value) => password = value;
    internal static void Info(string message) => Write("INFO", message);
    internal static void Debug(string message) { if (DebugEnabled) Write("DEBUG", message); }
    internal static void Error(string message, Exception? error = null) =>
        Write("ERROR", message + (error is null ? "" : ": " + (DebugEnabled ? error.ToString() : error.Message)));

    private static void Write(string level, string message)
    {
        if (!string.IsNullOrEmpty(password)) message = message.Replace(password, "[redacted]", StringComparison.Ordinal);
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
        lines.Writer.TryWrite(line);
        HostConsole.WriteLine(line);
    }

    private static async Task WriteAsync(FileStream stream)
    {
        var output = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        var count = 0L;
        var part = 0;
        try
        {
            await foreach (var line in lines.Reader.ReadAllAsync())
            {
                // Close before rotating so Windows file-sharing rules are respected.
                if (count >= 5 * 1024 * 1024)
                {
                    await output.DisposeAsync();
                    File.Move(FilePath, FilePath + $".{part++ % 5}", overwrite: true);
                    stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                        16 * 1024, FileOptions.Asynchronous);
                    output = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    count = 0;
                }
                await output.WriteLineAsync(line);
                count += Encoding.UTF8.GetByteCount(line) + 2;
            }
        }
        catch (Exception ex) { HostConsole.WriteLine("Log writer failed: " + ex.Message); }
        finally { await output.DisposeAsync(); }
    }

    internal static async Task StopAsync()
    {
        lines.Writer.TryComplete();
        if (writer is not null)
        {
            try { await writer; }
            catch (Exception ex) { HostConsole.WriteLine("Log writer failed: " + ex.Message); }
        }
        password = null;
    }
}
