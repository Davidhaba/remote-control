using System.Runtime.InteropServices;

namespace RemoteControlHost;

/// <summary>Win32 SendInput structures shared by the host process and the SYSTEM desktop agent.</summary>
internal static class NativeInput
{
    internal const uint MouseType = 0;
    internal const uint KeyboardType = 1;

    [StructLayout(LayoutKind.Sequential)] internal struct INPUT { public uint type; public InputUnion data; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion {
        [FieldOffset(0)] public MOUSEINPUT mouse; [FieldOffset(0)] public KEYBDINPUT keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct MOUSEINPUT { public int dx, dy; public uint mouseData, flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] internal struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public UIntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint count, INPUT[] inputs, int size);

    internal static int InputSize { get; } = Marshal.SizeOf<INPUT>();
}
