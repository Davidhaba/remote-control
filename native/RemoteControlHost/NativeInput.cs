using System.Runtime.InteropServices;

namespace RemoteControlHost;

/// <summary>Win32 input structures shared by the host process and the SYSTEM desktop agent.</summary>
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

    internal const uint TOUCH_FEEDBACK_DEFAULT = 0x1;
    internal enum POINTER_INPUT_TYPE : uint { PT_TOUCH = 2 }
    [Flags] internal enum POINTER_FLAGS : uint
    {
        POINTER_FLAG_INRANGE = 0x00000002,
        POINTER_FLAG_INCONTACT = 0x00000004,
        POINTER_FLAG_CANCELED = 0x00008000,
        POINTER_FLAG_DOWN = 0x00010000,
        POINTER_FLAG_UPDATE = 0x00020000,
        POINTER_FLAG_UP = 0x00040000,
    }
    internal enum TOUCH_FLAGS : uint { TOUCH_FLAG_NONE = 0 }
    [Flags] internal enum TOUCH_MASK : uint
    {
        TOUCH_MASK_CONTACTAREA = 0x1,
        TOUCH_MASK_ORIENTATION = 0x2,
        TOUCH_MASK_PRESSURE = 0x4,
    }

    [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] internal struct RECT { public int left, top, right, bottom; }

    // winuser.h uses two pointer-sized handles and an 8-byte aligned UINT64 even on x86.
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINTER_INFO
    {
        public POINTER_INPUT_TYPE pointerType;
        public uint pointerId, frameId;
        public POINTER_FLAGS pointerFlags;
        public nint sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public TOUCH_FLAGS touchFlags;
        public TOUCH_MASK touchMask;
        public RECT rcContact, rcContactRaw;
        public uint orientation, pressure;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InitializeTouchInjection(uint maxCount, uint dwMode);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] contacts);

    internal static INPUT AbsoluteMouse(double x, double y, uint buttons = 0)
    {
        static int Scale(double pixel, int origin, int extent) => (int)Math.Round(Math.Clamp(
            (pixel - DisplayGeometry.GetSystemMetrics(origin)) / Math.Max(1, DisplayGeometry.GetSystemMetrics(extent) - 1), 0, 1) * 65535);
        return new INPUT { data = new() { mouse = new() { dx = Scale(x, 76, 78), dy = Scale(y, 77, 79), flags = 0xc001 | buttons } } };
    }
}
