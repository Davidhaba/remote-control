using System.Runtime.InteropServices;
using System.Text.Json;
using static RemoteControlHost.NativeInput;

namespace RemoteControlHost;

/// <summary>SendInput scan codes preserve physical keys and the remote keyboard layout.</summary>
public sealed class InputController : IDisposable
{
    private readonly object gate = new();
    private readonly HashSet<string> keys = [];
    private readonly HashSet<string> buttons = [];
    private readonly bool dryRun;
    private readonly FullControlClient? fullControl;
    private enum TouchRoute { Local, Agent, LegacyMouse }
    private TouchRoute touchRoute;
    private readonly TouchInjector.Slots touchSlots = new();
    private readonly TouchInjector localTouch;
    private readonly Timer touchRefresh;
    private int touchNotice;
    private long lastTouchBoundary = -1;
    private long lastPointer = -1;
    private long lastActivity = Environment.TickCount64;
    private bool swallowedDelete;
    private bool disposed;
    private readonly Timer watchdog;
    private readonly DisplayGeometry display;
    public int Width => display.Width;
    public int Height => display.Height;
    public long AcceptedCommands { get; private set; }

    /// <summary>Raised when input needs the user's attention, for example Ctrl+Alt+Del without full control.</summary>
    internal event Action<string>? Notice;

    public InputController(bool dryRun = false, int outputIndex = 0) : this(dryRun, outputIndex, null) { }

    /// <param name="fullControl">When connected, input is injected by the SYSTEM agent so it also reaches UAC
    /// prompts, the secure desktop and elevated windows.</param>
    internal InputController(bool dryRun, int outputIndex, FullControlClient? fullControl)
    {
        this.dryRun = dryRun;
        this.fullControl = dryRun ? null : fullControl;
        display = DisplayGeometry.Read(outputIndex);
        localTouch = new TouchInjector(TouchMouse, error =>
        {
            HostLog.Error($"Local touch injection failed (error {error}).");
            OnTouchFallback();
        });
        if (this.fullControl is not null) this.fullControl.TouchFallback += OnTouchFallback;
        touchRefresh = new Timer(_ => { lock (gate) localTouch.Refresh(); });
        watchdog = new Timer(_ =>
        {
            lock (gate)
                if (Environment.TickCount64 - lastActivity > 3000 && (keys.Count + buttons.Count + touchSlots.Count > 0))
                    ReleaseAll();
        }, null, 1000, 1000);
    }

    public void Handle(JsonElement command, bool pointerChannel)
    {
        lock (gate)
        {
            if (disposed) return;
            var type = command.Text("type");
            if (pointerChannel && type is not ("mouse_move" or "touch_move")) return;
            if (type is "touch_down" or "touch_move" or "touch_up" or "touch_cancel" or "touch_release")
            {
                if (!HandleTouch(command, type)) return;
                lastActivity = Environment.TickCount64;
                AcceptedCommands++;
                return;
            }
            lastActivity = Environment.TickCount64;
            if (type == "mouse_move")
            {
                if (!pointerChannel) return;
                var sequence = (long)command.Number("seq", -1);
                if (sequence <= lastPointer) return;
                lastPointer = sequence;
                Move(command);
            }
            else if (type is "mouse_down" or "mouse_up" or "mouse_click")
            {
                // Reliable click coordinates supersede older motion packets from the other SCTP stream.
                lastPointer = Math.Max(lastPointer, (long)command.Number("seq", lastPointer));
                Move(command);
                var button = command.Text("button", "left");
                if (type != "mouse_up") Button(button, true);
                if (type != "mouse_down") Button(button, false);
            }
            else if (type == "mouse_scroll")
                Inject(new INPUT { type = 0, data = new InputUnion { mouse = new MOUSEINPUT { flags = 0x0800,
                    mouseData = unchecked((uint)(int)(Math.Clamp(command.Number("clicks"), -20, 20) * 120)) } } });
            else if (type is "key_down" or "key_up") Key(command.Text("code"), type == "key_down");
            else if (type == "key_press")
            {
                var key = Alias(command.Text("key"));
                Key(key, true); Key(key, false);
            }
            else if (type == "write")
            {
                var text = command.Text("text");
                if (text.Length > 4096) return;
                var events = new List<INPUT>(text.Length * 2);
                foreach (var code in text)
                {
                    events.Add(Keyboard(code, 0x0004));
                    events.Add(Keyboard(code, 0x0004 | 0x0002));
                }
                Inject(events.ToArray());
            }
            else if (type == "release_all")
            {
                lastPointer = Math.Max(lastPointer, (long)command.Number("seq", lastPointer));
                ReleaseAll();
            }
            else return;
            AcceptedCommands++;
        }
    }

    public void Heartbeat() { lock (gate) lastActivity = Environment.TickCount64; }

    private bool HandleTouch(JsonElement c, string type)
    {
        static bool Integer(JsonElement c, string name, out long value)
        {
            value = 0;
            return c.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value);
        }
        static byte Radius(double value) => (byte)(value > 0 ? Math.Clamp(Math.Round(value), 1, TouchContact.MaxRadius) : 2);

        // The two SCTP streams may overtake each other. A newer move never suppresses a reliable UP.
        if (!Integer(c, "seq", out var seq) || seq < 0 || seq <= lastTouchBoundary
            || (type == "touch_move" && seq <= lastPointer)) return false;
        var starting = touchSlots.Count == 0;
        TouchContact[] changes;
        if (type == "touch_release") changes = touchSlots.CancelAll();
        else
        {
            if (!Integer(c, "pointerId", out var id)) return false;
            var action = type switch
            {
                "touch_down" => TouchAction.Down, "touch_move" => TouchAction.Move,
                "touch_up" => TouchAction.Up, _ => TouchAction.Cancel,
            };
            var x = c.Number("x", double.NaN);
            var y = c.Number("y", double.NaN);
            if (action == TouchAction.Cancel) x = y = 0;
            if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
            long? start = Integer(c, "downSeq", out var downSeq) ? downSeq : null;
            if (!touchSlots.TryMap(id, action, seq, start, out var slot)) return false;
            var pixel = display.ToPixels(x, y);
            var force = c.Number("force", .5);
            var pressure = (ushort)Math.Round(Math.Clamp(force, 0, 1) * 1024);
            var orientation = (ushort)Math.Clamp(Math.Round(c.Number("rotationAngle", 90)), 0, 359);
            changes = [new(slot, action, (int)Math.Round(pixel.X), (int)Math.Round(pixel.Y), pressure, orientation,
                Radius(c.Number("radiusX")), Radius(c.Number("radiusY")))];
        }
        lastPointer = Math.Max(lastPointer, seq);
        if (type != "touch_move") lastTouchBoundary = seq;
        if (dryRun || changes.Length == 0) return true;

        // Keep the entire gesture on one injector, even if the service connects halfway through it.
        if (starting)
        {
            touchRoute = fullControl is not { IsActive: true } ? TouchRoute.Local
                : fullControl.TouchAvailable ? TouchRoute.Agent : TouchRoute.LegacyMouse;
            if (touchRoute == TouchRoute.LegacyMouse) NotifyTouch("Update Full Control to enable Windows touch. Using the left mouse button.");
        }
        if (touchRoute == TouchRoute.Agent)
        {
            if (!fullControl!.TrySendTouch(changes)) ReleaseAll();
        }
        else
        {
            localTouch.Apply(changes, mouseOnly: touchRoute == TouchRoute.LegacyMouse);
            if (starting && localTouch.NeedsRefresh)
                touchRefresh.Change(TouchInjector.RefreshMs, TouchInjector.RefreshMs);
            if (!localTouch.NeedsRefresh) touchRefresh.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return true;
    }

    private void OnTouchFallback() =>
        NotifyTouch("Windows touch is unavailable on this desktop. Using the left mouse button for Direct touch.");

    private void NotifyTouch(string message)
    {
        if (Interlocked.Exchange(ref touchNotice, 1) == 0) Notice?.Invoke(message);
    }

    private void TouchMouse(TouchContact contact)
    {
        var input = contact.AsMouse();
        if (touchRoute == TouchRoute.LegacyMouse)
        {
            fullControl?.TrySendInput([input], reliable: contact.Action != TouchAction.Move);
            return;
        }
        if (SendInput(1, [input], InputSize) != 1)
            HostLog.Error($"Windows blocked touch mouse emulation (error {Marshal.GetLastWin32Error()}).");
    }

    private void Move(JsonElement c)
    {
        if (!c.TryGetProperty("x", out _) || !c.TryGetProperty("y", out _)) return;
        var x = c.Number("x"); var y = c.Number("y");
        if (!c.Bool("normalized", true)) { x /= Math.Max(1, Width - 1); y /= Math.Max(1, Height - 1); }
        var pixel = display.ToPixels(x, y);
        Inject(AbsoluteMouse(pixel.X, pixel.Y));
    }
    private void Button(string button, bool down)
    {
        uint flag = button switch { "left" => down ? 2u : 4u, "right" => down ? 8u : 16u, "middle" => down ? 32u : 64u, _ => 0 };
        if (flag == 0) return;
        if (down) buttons.Add(button); else buttons.Remove(button);
        Inject(new INPUT { data = new InputUnion { mouse = new MOUSEINPUT { flags = flag } } });
    }
    private void Key(string code, bool down)
    {
        if (code == "Pause")
        {
            if (down) Inject(SpecialKeyboard(0x13, 0x0001));
            else Inject(SpecialKeyboard(0x13, 0x0001 | 0x0002));
            return;
        }
        // Ctrl+Alt+Del cannot be injected as keystrokes; only the service may request the Secure Attention Sequence.
        if (code == "Delete" && down && Held("ControlLeft", "ControlRight") && Held("AltLeft", "AltRight") && TrySecureAttention())
        {
            swallowedDelete = true;
            return;
        }
        if (code == "Delete" && !down && swallowedDelete)
        {
            swallowedDelete = false;
            return;
        }
        if (!ScanCodes.TryGetValue(code, out var scan)) return;
        if (down) keys.Add(code); else keys.Remove(code);
        Inject(Keyboard((ushort)(scan & 0xff), 0x0008u | ((scan & 0x100) != 0 ? 1u : 0u) | (down ? 0u : 2u)));
    }

    private bool Held(string left, string right) => keys.Contains(left) || keys.Contains(right);

    /// <summary>Sends Ctrl+Alt+Del to Windows. Requires full control and the software SAS policy.</summary>
    public void SendSecureAttention()
    {
        lock (gate)
        {
            lastActivity = Environment.TickCount64;
            TrySecureAttention();
        }
    }

    private bool TrySecureAttention()
    {
        if (dryRun) return false;
        var link = fullControl;
        if (link is not { IsActive: true })
        {
            Notice?.Invoke("Ctrl+Alt+Del needs full control. Enable it in the host window.");
            return false;
        }
        if (!link.SasAvailable)
        {
            Notice?.Invoke("Windows policy does not allow Ctrl+Alt+Del from the service. Reinstall full control.");
            return false;
        }
        _ = SendSecureAttentionAsync(link);
        return true;
    }

    private async Task SendSecureAttentionAsync(FullControlClient link)
    {
        try
        {
            var error = await link.SendSecureAttentionAsync();
            if (error is not null) Notice?.Invoke(error);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            Notice?.Invoke("Ctrl+Alt+Del could not be sent: " + ex.Message);
        }
    }
    private static INPUT Keyboard(ushort scan, uint flags) => new() { type = 1, data = new InputUnion { keyboard = new KEYBDINPUT { scan = scan, flags = flags } } };
    private static INPUT SpecialKeyboard(ushort virtualKey, uint flags) => new() { type = 1, data = new InputUnion { keyboard = new KEYBDINPUT { vk = virtualKey, flags = flags } } };
    private void Inject(params INPUT[] events)
    {
        if (dryRun || events.Length == 0) return;
        if (fullControl is { IsActive: true } link && link.TrySendInput(events)) return;
        if (SendInput((uint)events.Length, events, Marshal.SizeOf<INPUT>()) != events.Length)
            throw new InvalidOperationException("Windows blocked input (check desktop / application privilege level).");
    }
    public void ReleaseAll()
    {
        lock (gate)
        {
            if (disposed) return;
            touchRefresh.Change(Timeout.Infinite, Timeout.Infinite);
            touchSlots.CancelAll();
            localTouch.ReleaseAll(canceled: true);
            foreach (var key in keys.ToArray()) { try { Key(key, false); } catch { keys.Remove(key); } }
            foreach (var button in buttons.ToArray()) { try { Button(button, false); } catch { buttons.Remove(button); } }
            // The agent tracks its own pressed state; ask it to release anything the host lost track of.
            fullControl?.ReleaseAllInput();
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (fullControl is not null) fullControl.TouchFallback -= OnTouchFallback;
            watchdog.Dispose();
            ReleaseAll();
            touchRefresh.Dispose();
            disposed = true;
        }
    }

    private static string Alias(string key) => key.ToLowerInvariant() switch {
        "enter" or "return" => "Enter", "ctrl" => "ControlLeft", "alt" => "AltLeft", "shift" => "ShiftLeft",
        "win" or "meta" => "MetaLeft", "esc" or "escape" => "Escape", "space" => "Space", "backspace" => "Backspace",
        "tab" => "Tab", "delete" => "Delete", "insert" => "Insert", "home" => "Home", "end" => "End",
        "pageup" => "PageUp", "pagedown" => "PageDown", "up" => "ArrowUp", "down" => "ArrowDown",
        "left" => "ArrowLeft", "right" => "ArrowRight", _ => key.Length == 1 && char.IsLetter(key[0]) ? "Key" + key.ToUpperInvariant()
            : key.Length == 1 && char.IsDigit(key[0]) ? "Digit" + key : key.StartsWith('f') ? key.ToUpperInvariant() : key };

    internal static readonly IReadOnlyDictionary<string, ushort> ScanCodes = new Dictionary<string, ushort> {
        ["Escape"]=0x01,["Digit1"]=0x02,["Digit2"]=0x03,["Digit3"]=0x04,["Digit4"]=0x05,["Digit5"]=0x06,
        ["Digit6"]=0x07,["Digit7"]=0x08,["Digit8"]=0x09,["Digit9"]=0x0a,["Digit0"]=0x0b,["Minus"]=0x0c,["Equal"]=0x0d,
        ["Backspace"]=0x0e,["Tab"]=0x0f,["KeyQ"]=0x10,["KeyW"]=0x11,["KeyE"]=0x12,["KeyR"]=0x13,["KeyT"]=0x14,
        ["KeyY"]=0x15,["KeyU"]=0x16,["KeyI"]=0x17,["KeyO"]=0x18,["KeyP"]=0x19,["BracketLeft"]=0x1a,["BracketRight"]=0x1b,
        ["Enter"]=0x1c,["ControlLeft"]=0x1d,["KeyA"]=0x1e,["KeyS"]=0x1f,["KeyD"]=0x20,["KeyF"]=0x21,["KeyG"]=0x22,
        ["KeyH"]=0x23,["KeyJ"]=0x24,["KeyK"]=0x25,["KeyL"]=0x26,["Semicolon"]=0x27,["Quote"]=0x28,["Backquote"]=0x29,
        ["ShiftLeft"]=0x2a,["Backslash"]=0x2b,["KeyZ"]=0x2c,["KeyX"]=0x2d,["KeyC"]=0x2e,["KeyV"]=0x2f,["KeyB"]=0x30,
        ["KeyN"]=0x31,["KeyM"]=0x32,["Comma"]=0x33,["Period"]=0x34,["Slash"]=0x35,["ShiftRight"]=0x36,
        ["NumpadMultiply"]=0x37,["AltLeft"]=0x38,["Space"]=0x39,["CapsLock"]=0x3a,["F1"]=0x3b,["F2"]=0x3c,
        ["F3"]=0x3d,["F4"]=0x3e,["F5"]=0x3f,["F6"]=0x40,["F7"]=0x41,["F8"]=0x42,["F9"]=0x43,["F10"]=0x44,
        ["NumLock"]=0x145,["ScrollLock"]=0x46,["PrintScreen"]=0x137,["Numpad7"]=0x47,["Numpad8"]=0x48,["Numpad9"]=0x49,["NumpadSubtract"]=0x4a,
        ["Numpad4"]=0x4b,["Numpad5"]=0x4c,["Numpad6"]=0x4d,["NumpadAdd"]=0x4e,["Numpad1"]=0x4f,["Numpad2"]=0x50,
        ["Numpad3"]=0x51,["Numpad0"]=0x52,["NumpadDecimal"]=0x53,["IntlBackslash"]=0x56,["F11"]=0x57,["F12"]=0x58,
        ["NumpadEnter"]=0x11c,["ControlRight"]=0x11d,["NumpadDivide"]=0x135,["AltRight"]=0x138,
        ["Home"]=0x147,["ArrowUp"]=0x148,["PageUp"]=0x149,["ArrowLeft"]=0x14b,["ArrowRight"]=0x14d,
        ["End"]=0x14f,["ArrowDown"]=0x150,["PageDown"]=0x151,["Insert"]=0x152,["Delete"]=0x153,["MetaLeft"]=0x15b,["MetaRight"]=0x15c,["ContextMenu"]=0x15d };

    [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(nint context);
}
