using System.Runtime.InteropServices;

namespace RemoteControlHost;

public sealed record DisplayGeometry(int X, int Y, int Width, int Height)
{
    internal (double X, double Y) ToPixels(double x, double y) =>
        (X + Math.Clamp(x, 0, 1) * (Width - 1), Y + Math.Clamp(y, 0, 1) * (Height - 1));

    // FFmpeg ddagrab enumerates outputs of the default DXGI adapter. Use that
    // same output rectangle for SendInput, including negative desktop origins.
    public static DisplayGeometry Read(int outputIndex = 0)
    {
        nint factory = 0, adapter = 0, output = 0;
        try
        {
            var iid = new Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
            Marshal.ThrowExceptionForHR(CreateDXGIFactory(ref iid, out factory));
            Marshal.ThrowExceptionForHR(Method<Enumerate>(factory, 7)(factory, 0, out adapter));
            Marshal.ThrowExceptionForHR(Method<Enumerate>(adapter, 7)(adapter, (uint)outputIndex, out output));
            Marshal.ThrowExceptionForHR(Method<Describe>(output, 7)(output, out var info));
            var r = info.Rectangle;
            if (!info.Attached || r.Right <= r.Left || r.Bottom <= r.Top) throw new InvalidOperationException("Display is not attached.");
            return new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        catch (Exception) when (outputIndex == 0)
        { return new(0, 0, GetSystemMetrics(0), GetSystemMetrics(1)); }
        finally
        {
            if (output != 0) Marshal.Release(output);
            if (adapter != 0) Marshal.Release(adapter);
            if (factory != 0) Marshal.Release(factory);
        }
    }
    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Enumerate(nint self, uint index, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Describe(nint self, out OutputDesc result);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct OutputDesc {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public Rect Rectangle;
        [MarshalAs(UnmanagedType.Bool)] public bool Attached;
        public int Rotation;
        public nint Monitor;
    }
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory(ref Guid iid, out nint factory);
    [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
}
