using System.Runtime.InteropServices;
using static RemoteControlHost.NativeInput;
using static RemoteControlHost.NativeInput.POINTER_FLAGS;
using static RemoteControlHost.NativeInput.TOUCH_MASK;

namespace RemoteControlHost;

internal enum TouchAction : byte { Down = 1, Move, Up, Cancel }

// Coordinates are integral physical pixels. The wire uses binary32 so invalid/nonfinite
// coordinates can be rejected before conversion to a Windows LONG.
internal readonly record struct TouchContact(byte Slot, TouchAction Action, int X, int Y,
    ushort Pressure = 512, ushort Orientation = 90, byte RadiusX = 2, byte RadiusY = 2)
{
    internal const int MaxRadius = 64;
    internal bool Ending => Action is TouchAction.Up or TouchAction.Cancel;

    internal INPUT AsMouse() => Action switch
    {
        TouchAction.Down => AbsoluteMouse(X, Y, 2),
        TouchAction.Move => AbsoluteMouse(X, Y),
        TouchAction.Up => AbsoluteMouse(X, Y, 4),
        _ => new INPUT { data = new() { mouse = new() { flags = 4 } } },
    };

    internal POINTER_TOUCH_INFO Native()
    {
        var flags = Action switch
        {
            TouchAction.Down => POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT,
            TouchAction.Move => POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT,
            TouchAction.Up => POINTER_FLAG_UP,
            TouchAction.Cancel => POINTER_FLAG_UP | POINTER_FLAG_CANCELED,
            _ => throw new ArgumentOutOfRangeException(nameof(Action)),
        };
        return new()
        {
            pointerInfo = new()
            {
                pointerType = POINTER_INPUT_TYPE.PT_TOUCH, pointerId = Slot, pointerFlags = flags,
                ptPixelLocation = new() { x = X, y = Y },
            },
            touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_ORIENTATION | TOUCH_MASK_PRESSURE,
            rcContact = new() { left = X - RadiusX, top = Y - RadiusY, right = X + RadiusX, bottom = Y + RadiusY },
            orientation = Orientation, pressure = Pressure,
        };
    }
}

/// <summary>One serialized input stream. All callbacks run on the caller's thread.</summary>
internal sealed class TouchInjector
{
    internal const int MaxTouchContacts = 10;
    internal const int RefreshMs = 50;
    private const int NotReady = 21, NotSupported = 50, InvalidParameter = 87;
    private static readonly object initGate = new();
    private static bool initialized;

    // Allocate before crossing the pipe. Safari identifiers are unrelated to Windows slots.
    internal sealed class Slots
    {
        private readonly long?[] ids = new long?[MaxTouchContacts];
        private readonly long[] starts = new long[MaxTouchContacts];
        internal int Count { get; private set; }

        internal bool TryMap(long id, TouchAction action, long sequence, long? downSeq, out byte slot)
        {
            slot = 0;
            var index = Array.IndexOf(ids, id);
            if (action == TouchAction.Down)
            {
                if (index >= 0 || Count == ids.Length) return false;
                index = Array.IndexOf(ids, null);
                ids[index] = id;
                starts[index] = sequence;
                Count++;
            }
            else
            {
                if (index < 0 || sequence <= starts[index] || (downSeq.HasValue && downSeq != starts[index])) return false;
                if (action is TouchAction.Up or TouchAction.Cancel)
                {
                    ids[index] = null;
                    Count--;
                }
            }
            slot = (byte)index;
            return true;
        }

        internal TouchContact[] CancelAll()
        {
            var result = new TouchContact[Count];
            var next = 0;
            for (byte i = 0; i < ids.Length; i++)
                if (ids[i].HasValue) result[next++] = new(i, TouchAction.Cancel, 0, 0);
            Array.Clear(ids);
            Count = 0;
            return result;
        }
    }

    private TouchContact?[] active = new TouchContact?[MaxTouchContacts];
    private readonly Func<int> initialize;
    private readonly Func<POINTER_TOUCH_INFO[], int> inject;
    private readonly Action<TouchContact> mouse;
    private readonly Action<int> fallback;
    private readonly Func<int, bool>? resync;
    private int? primary;
    private bool hasContacts;
    private bool ready;
    private bool mouseMode;
    private bool mouseDown;
    private long lastFrame;
    internal bool NeedsRefresh => !mouseMode && hasContacts;

    internal TouchInjector(Action<TouchContact> mouse, Action<int> fallback, Func<int, bool>? resync = null,
        Func<int>? initialize = null, Func<POINTER_TOUCH_INFO[], int>? inject = null)
    {
        this.mouse = mouse;
        this.fallback = fallback;
        this.resync = resync;
        this.initialize = initialize ?? Initialize;
        this.inject = inject ?? Inject;
    }

    private static int Initialize()
    {
        lock (initGate)
        {
            if (initialized) return 0;
            if (!InitializeTouchInjection(MaxTouchContacts, TOUCH_FEEDBACK_DEFAULT)) return LastError();
            initialized = true;
            return 0;
        }
    }

    private static int LastError()
    {
        var error = Marshal.GetLastWin32Error();
        return error != 0 ? error : NotSupported;
    }
    private static int Inject(POINTER_TOUCH_INFO[] frame) =>
        InjectTouchInput((uint)frame.Length, frame) ? 0 : LastError();

    private int EnsureReady()
    {
        if (ready) return 0;
        try
        {
            var error = initialize();
            ready = error == 0;
            return error;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return NotSupported; }
    }

    private int Send(POINTER_TOUCH_INFO[] frame)
    {
        try
        {
            var error = inject(frame);
            // Windows timestamps frames automatically. Calls <0.1 ms apart can require an identical retry.
            if (error == NotReady)
            {
                Thread.Sleep(1);
                error = inject(frame);
            }
            return error;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return NotSupported; }
    }

    internal void Refresh()
    {
        if (NeedsRefresh && Environment.TickCount64 - lastFrame >= RefreshMs) Apply([]);
    }

    // A null result means Sync switched desktops and already released this gesture.
    private int? Submit(POINTER_TOUCH_INFO[] frame)
    {
        var error = Send(frame);
        if (error == 0 || resync is null) return error;
        if (!resync(error)) return null;
        // Windows can invalidate the entire contact set on ERROR_INVALID_PARAMETER.
        return error == InvalidParameter ? error : Send(frame);
    }

    internal void Apply(ReadOnlySpan<TouchContact> changes, bool mouseOnly = false)
    {
        // The pipe carries deltas. Only the injector knows which moves reached this desktop.
        // Build the snapshot transactionally; a failed frame must not change the last good positions.
        if (changes.Length > MaxTouchContacts || (!hasContacts && changes.IsEmpty)) return;
        var next = (TouchContact?[])active.Clone();
        var first = primary;
        TouchContact?[]? beforeUp = null;
        foreach (var change in changes)
        {
            if (change.Slot >= MaxTouchContacts) return;
            var previous = active[change.Slot];
            if (change.Action == TouchAction.Down)
            {
                if (previous.HasValue) return;
                if (!hasContacts) first ??= change.Slot;
                next[change.Slot] = change;
                continue;
            }
            if (previous is not { } held) continue; // orphan after desktop switch
            // UP must exactly match the last injected position, even after a lost pointer packet.
            if (change.Action == TouchAction.Up && (held.X != change.X || held.Y != change.Y))
            {
                beforeUp ??= (TouchContact?[])active.Clone();
                beforeUp[change.Slot] = change with { Action = TouchAction.Move };
            }
            next[change.Slot] = change.Action == TouchAction.Cancel ? held with { Action = TouchAction.Cancel } : change;
        }
        if (!hasContacts && first is null) return;
        if (!hasContacts) mouseMode = mouseOnly;
        if (!mouseMode)
        {
            int? error = EnsureReady();
            if (error == 0 && beforeUp is not null)
            {
                error = Submit(Snapshot(beforeUp));
                if (error == 0) active = beforeUp;
            }
            if (error == 0) error = Submit(Snapshot(next));
            if (error is null) return;
            if (error != 0)
            {
                if (hasContacts) Send(Snapshot(active, TouchAction.Cancel));
                mouseMode = true;
                fallback(error.Value);
            }
        }

        lastFrame = Environment.TickCount64;
        var main = first.HasValue ? next[first.Value] : null;
        primary = main is { Ending: true } ? null : first; // never promote a second finger to a left click
        for (var i = 0; i < next.Length; i++)
            next[i] = next[i] is { Ending: false } held ? held with { Action = TouchAction.Move } : null;
        active = next;
        hasContacts = Array.Exists(active, item => item.HasValue);
        if (mouseMode && main is { } contact && (!contact.Ending || mouseDown))
        {
            if (!mouseDown) contact = contact with { Action = TouchAction.Down };
            mouseDown = !contact.Ending;
            mouse(contact);
        }
    }

    private static POINTER_TOUCH_INFO[] Snapshot(TouchContact?[] contacts, TouchAction? ending = null)
    {
        var frame = new POINTER_TOUCH_INFO[contacts.Count(c => c.HasValue)];
        var index = 0;
        foreach (var item in contacts)
            if (item is { } contact)
                frame[index++] = (ending.HasValue ? contact with { Action = ending.Value } : contact).Native();
        return frame;
    }

    internal void ReleaseAll(bool canceled = true)
    {
        var frame = NeedsRefresh ? Snapshot(active, canceled ? TouchAction.Cancel : TouchAction.Up) : null;
        var release = mouseDown;
        mouseDown = mouseMode = false;
        primary = null;
        hasContacts = false;
        Array.Clear(active);
        // Clear first. A failed cancellation can cause Sync to call ReleaseAll again.
        if (frame is not null)
        {
            var error = Submit(frame);
            if (resync is null && error is > 0) fallback(error.Value);
        }
        if (release) mouse(new(0, TouchAction.Cancel, 0, 0));
    }
}
