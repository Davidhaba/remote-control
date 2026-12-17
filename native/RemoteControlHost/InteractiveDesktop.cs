using System.Runtime.InteropServices;

namespace RemoteControlHost;

/// <summary>
/// Windows shows the lock screen, Ctrl+Alt+Del and UAC prompts on the "Winlogon" desktop. Only a SYSTEM
/// process attached to that desktop can see or control it, so everything here is desktop-name based.
/// </summary>
internal static class InteractiveDesktop
{
    internal const string DefaultName = "Default";
    private const uint MaximumAllowed = 0x02000000;
    private const uint DesktopReadObjects = 0x0001;
    private const int UserObjectName = 2;

    /// <summary>
    /// Name of the desktop that currently receives input, or null when it cannot be opened. A user-level
    /// process gets null (access denied) while a secure desktop is showing.
    /// </summary>
    internal static string? GetInputDesktopName()
    {
        var desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == 0) return null;
        try { return ReadName(desktop); }
        finally { CloseDesktop(desktop); }
    }

    /// <summary>True for Winlogon/screen-saver desktops and whenever the input desktop is not accessible.</summary>
    internal static bool IsSecureDesktopActive() =>
        !string.Equals(GetInputDesktopName(), DefaultName, StringComparison.OrdinalIgnoreCase);

    internal static string? CurrentThreadDesktopName()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop == 0 ? null : ReadName(desktop);
    }

    internal static string? ReadName(nint desktop)
    {
        var buffer = new char[256];
        if (!GetUserObjectInformationW(desktop, UserObjectName, buffer, (uint)(buffer.Length * sizeof(char)), out _))
            return null;
        var length = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, length < 0 ? buffer.Length : length);
    }

    /// <summary>
    /// Keeps the calling thread attached to the desktop that receives input. SetThreadDesktop fails while
    /// the thread owns windows or hooks, so bind only threads that never create any.
    /// </summary>
    internal sealed class Binding : IDisposable
    {
        private nint current;
        internal string? Name { get; private set; }
        internal int LastError { get; private set; }

        /// <returns>False when the input desktop could not be opened or attached; the old binding stays.</returns>
        internal bool TrySync(out bool changed)
        {
            changed = false;
            var next = OpenInputDesktop(0, false, MaximumAllowed);
            if (next == 0)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }
            var name = ReadName(next) ?? "";
            if (current != 0 && string.Equals(name, Name, StringComparison.OrdinalIgnoreCase))
            {
                CloseDesktop(next);
                return true;
            }
            if (!SetThreadDesktop(next))
            {
                LastError = Marshal.GetLastWin32Error();
                CloseDesktop(next);
                return false;
            }
            var previous = current;
            current = next;
            Name = name;
            changed = true;
            if (previous != 0) CloseDesktop(previous);
            return true;
        }

        public void Dispose()
        {
            // The handle stays assigned to its thread until the thread ends; closing is best effort.
            if (current != 0) CloseDesktop(current);
            current = 0;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(
        nint handle, int index, [Out] char[] info, uint length, out uint lengthNeeded);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
