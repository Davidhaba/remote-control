using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteControlHost;

internal sealed class HostConsole : IDisposable
{
    private static readonly object gate = new();
    private static bool enabled;
    private readonly ConsoleCancelEventHandler cancelHandler;

    internal HostConsole(Action stop)
    {
        cancelHandler = (_, args) => { args.Cancel = true; stop(); };
    }

    internal bool IsVisible => GetConsoleWindow() != IntPtr.Zero && IsWindowVisible(GetConsoleWindow());

    internal void Show()
    {
        lock (gate)
        {
            if (!enabled)
            {
                // Preserve pipes/files inherited from a shell or a process supervisor.
                var input = IsRedirected(-10) ? Console.In : null;
                var output = IsRedirected(-11) ? Console.Out : null;
                var error = IsRedirected(-12) ? Console.Error : null;
                if (GetConsoleWindow() == IntPtr.Zero && !AttachConsole(uint.MaxValue) && !AllocConsole())
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the host console.");
                Console.InputEncoding = Encoding.UTF8;
                Console.OutputEncoding = Encoding.UTF8;
                Console.SetIn(input ?? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8));
                Console.SetOut(output ?? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(error ?? new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                // Attaching/allocating a console resets the native control handlers.
                Console.CancelKeyPress -= cancelHandler;
                Console.CancelKeyPress += cancelHandler;
                enabled = true;
            }
            var window = GetConsoleWindow();
            if (window != IntPtr.Zero) { ShowWindow(window, 9); SetForegroundWindow(window); }
        }
    }

    private static bool IsRedirected(int id)
    {
        var handle = GetStdHandle(id);
        return handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) is 1 or 3;
    }

    internal static void WriteLine(string message)
    {
        lock (gate)
        {
            if (!enabled) return;
            try { Console.WriteLine(message); } catch (IOException) { }
        }
    }

    public void Dispose() => Console.CancelKeyPress -= cancelHandler;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AllocConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
