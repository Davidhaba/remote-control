namespace RemoteControlHost;

internal sealed record CursorSnapshot(bool Available, int Width, int Height, int HotspotX, int HotspotY, string Image);

/// <summary>Source of the native cursor appearance that is sent to the browser separately from video.</summary>
internal interface ICursorSource
{
    bool TryReadChanged(out CursorSnapshot snapshot, bool force = false);
    void Reset();
}
