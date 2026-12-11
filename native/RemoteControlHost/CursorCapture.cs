using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RemoteControlHost;

internal sealed record CursorSnapshot(bool Available, int Width, int Height, int HotspotX, int HotspotY, string Image);

internal sealed class CursorCapture
{
    private const uint CursorShowing = 0x00000001;
    private const int MaxPngBytes = 48 * 1024;
    private readonly object gate = new();
    private nint previousCursor = nint.MinValue;

    public bool TryReadChanged(out CursorSnapshot snapshot, bool force = false)
    {
        lock (gate)
        {
            snapshot = Unavailable;
            var info = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
            var cursor = GetCursorInfo(ref info) && (info.flags & CursorShowing) != 0
                ? info.hCursor
                : nint.Zero;
            if (!force && cursor == previousCursor) return false;
            previousCursor = cursor;
            if (cursor == nint.Zero) return true;

            var copy = CopyIcon(cursor);
            if (copy == nint.Zero) return true;
            try
            {
                if (!GetIconInfo(copy, out var iconInfo)) return true;
                try
                {
                    using var icon = Icon.FromHandle(copy);
                    using var bitmap = icon.ToBitmap();
                    using var stream = new MemoryStream();
                    bitmap.Save(stream, ImageFormat.Png);
                    if (stream.Length is <= 0 or > MaxPngBytes) return true;
                    snapshot = new CursorSnapshot(
                        true, bitmap.Width, bitmap.Height,
                        Math.Clamp(unchecked((int)iconInfo.xHotspot), 0, Math.Max(0, bitmap.Width - 1)),
                        Math.Clamp(unchecked((int)iconInfo.yHotspot), 0, Math.Max(0, bitmap.Height - 1)),
                        "data:image/png;base64," + Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length));
                    return true;
                }
                finally
                {
                    if (iconInfo.hbmMask != nint.Zero) DeleteObject(iconInfo.hbmMask);
                    if (iconInfo.hbmColor != nint.Zero) DeleteObject(iconInfo.hbmColor);
                }
            }
            catch (ExternalException)
            {
                return true;
            }
            finally
            {
                DestroyIcon(copy);
            }
        }
    }

    public void Reset()
    {
        lock (gate) previousCursor = nint.MinValue;
    }

    private static CursorSnapshot Unavailable => new(false, 0, 0, 0, 0, "");

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO cursorInfo);

    [DllImport("user32.dll")]
    private static extern nint CopyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint icon, out ICONINFO iconInfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
