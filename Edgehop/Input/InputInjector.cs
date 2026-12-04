using Edgehop.Logging;
using Edgehop.Network;
using Edgehop.Screens;
using static Edgehop.Input.NativeMethods;

namespace Edgehop.Input;

/// <summary>
/// Client side: turns input messages from the server into <c>SendInput</c> calls. Tracks held
/// buttons so they can always be released (Leave, disconnect, heartbeat timeout, exit).
/// </summary>
public sealed unsafe class InputInjector
{
    /// <summary>Tag on every injected event ("DSHR"), so it is recognisable as ours.</summary>
    public const nuint ExtraInfoMarker = 0x44534852;

    private readonly Lock _sync = new();
    private readonly HashSet<MouseButton> _heldButtons = [];
    private readonly List<KeyMessage> _heldKeys = []; // key-down messages not yet released, in press order
    private bool _failureLogged;

    public void Handle(Message message)
    {
        lock (_sync)
        {
            switch (message)
            {
                case EnterMessage enter:
                    var taps = LockKeyTracker.TapsNeeded(LockKeyTracker.ReadCurrent(), enter.Locks, enter.Synced);
                    TapLockKeys(taps); // before anything is typed here
                    MoveTo(enter.X, enter.Y);
                    Log.Info(taps == LockKeys.None ? "Remote control started." : $"Remote control started; toggled {taps} to match the server.");
                    break;

                case MouseMoveMessage move:
                    MoveTo(move.X, move.Y);
                    break;

                case MouseButtonMessage button:
                    PressButton(button.Button, button.Down);
                    break;

                case MouseWheelMessage wheel:
                    SendMouse(0, 0, unchecked((uint)wheel.Delta), wheel.Horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL);
                    break;

                case KeyMessage key:
                    PressKey(key);
                    break;

                case LeaveMessage:
                    ReleaseAllCore();
                    Log.Info("Remote control ended.");
                    break;
            }
        }
    }

    /// <summary>Releases every key and button the server pressed and hasn't released.</summary>
    public void ReleaseAll()
    {
        lock (_sync)
            ReleaseAllCore();
    }

    /// <summary>
    /// Builds the keyboard input for a key message: the scan code (so this computer's layout picks
    /// the character), or the virtual key when the scan code is missing or ambiguous.
    /// </summary>
    internal static (ushort Vk, ushort Scan, uint Flags) BuildKeyInput(KeyMessage key)
    {
        // Pause shares scan code 0x45 with NumLock (Pause is really an E1-prefixed sequence),
        // so injecting its scan code would toggle NumLock. Use the virtual key instead.
        var useVirtualKey = key.ScanCode == 0 || key.VirtualKey == VK_PAUSE;

        var flags = useVirtualKey ? 0u : KEYEVENTF_SCANCODE;
        if (key.Extended)
            flags |= KEYEVENTF_EXTENDEDKEY;
        if (key.Up)
            flags |= KEYEVENTF_KEYUP;

        return useVirtualKey ? (key.VirtualKey, (ushort)0, flags) : ((ushort)0, key.ScanCode, flags);
    }

    /// <summary>Taps an unassigned key so releasing held modifiers doesn't trigger the Alt menu or a language switch.</summary>
    internal static void SendMaskKey()
    {
        SendKeyboard(VK_MASK, 0, 0);
        SendKeyboard(VK_MASK, 0, KEYEVENTF_KEYUP);
    }

    /// <summary>Presses and releases each of <paramref name="keys"/> once, which toggles it. Not tracked as held.</summary>
    internal static void TapLockKeys(LockKeys keys)
    {
        if ((keys & LockKeys.CapsLock) != 0)
            TapKey(VK_CAPITAL, 0);
        if ((keys & LockKeys.NumLock) != 0)
            TapKey(VK_NUMLOCK, KEYEVENTF_EXTENDEDKEY);
    }

    private static void TapKey(ushort vk, uint flags)
    {
        SendKeyboard(vk, 0, flags);
        SendKeyboard(vk, 0, flags | KEYEVENTF_KEYUP);
    }

    private void ReleaseAllCore()
    {
        if (_heldKeys.Count > 0)
        {
            Log.Info($"Releasing held keys: {string.Join(", ", _heldKeys.Select(k => $"0x{k.VirtualKey:X2}"))}");
            if (_heldKeys.Any(k => IsModifier(k.VirtualKey)))
                SendMaskKey();

            // Release in reverse press order (modifiers usually go down first, so they come up last).
            for (var i = _heldKeys.Count - 1; i >= 0; i--)
                SendKey(_heldKeys[i] with { Up = true });
            _heldKeys.Clear();
        }

        if (_heldButtons.Count > 0)
        {
            Log.Info($"Releasing held mouse buttons: {string.Join(", ", _heldButtons)}");
            foreach (var button in _heldButtons.ToList())
                PressButton(button, down: false);
        }
    }

    private void PressKey(KeyMessage key)
    {
        var index = _heldKeys.FindIndex(k => k.VirtualKey == key.VirtualKey);
        if (key.Up)
        {
            if (index >= 0)
                _heldKeys.RemoveAt(index);
        }
        else if (index < 0)
        {
            _heldKeys.Add(key); // auto-repeat downs are already tracked
        }

        SendKey(key);
    }

    private void SendKey(KeyMessage key)
    {
        var (vk, scan, flags) = BuildKeyInput(key);
        SendKeyboard(vk, scan, flags);
    }

    private static bool IsModifier(ushort vk) => vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN
        or VK_LSHIFT or VK_RSHIFT or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU;

    private void MoveTo(int x, int y)
    {
        var screen = ScreenManager.GetVirtualScreen();
        SendMouse(
            ScreenManager.ToAbsolute(x, screen.X, screen.Width),
            ScreenManager.ToAbsolute(y, screen.Y, screen.Height),
            0,
            MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    private void PressButton(MouseButton button, bool down)
    {
        var (flags, data) = (button, down) switch
        {
            (MouseButton.Left, true) => (MOUSEEVENTF_LEFTDOWN, 0u),
            (MouseButton.Left, false) => (MOUSEEVENTF_LEFTUP, 0u),
            (MouseButton.Right, true) => (MOUSEEVENTF_RIGHTDOWN, 0u),
            (MouseButton.Right, false) => (MOUSEEVENTF_RIGHTUP, 0u),
            (MouseButton.Middle, true) => (MOUSEEVENTF_MIDDLEDOWN, 0u),
            (MouseButton.Middle, false) => (MOUSEEVENTF_MIDDLEUP, 0u),
            (MouseButton.X1, true) => (MOUSEEVENTF_XDOWN, XBUTTON1),
            (MouseButton.X1, false) => (MOUSEEVENTF_XUP, XBUTTON1),
            (MouseButton.X2, true) => (MOUSEEVENTF_XDOWN, XBUTTON2),
            (MouseButton.X2, false) => (MOUSEEVENTF_XUP, XBUTTON2),
            _ => (0u, 0u),
        };

        if (flags == 0)
            return;

        if (down)
            _heldButtons.Add(button);
        else
            _heldButtons.Remove(button);

        SendMouse(0, 0, data, flags);
    }

    private void SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags, dwExtraInfo = ExtraInfoMarker },
            },
        };

        Send(&input, ref _failureLogged);
    }

    private static bool s_keyboardFailureLogged;

    private static void SendKeyboard(ushort vk, ushort scan, uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags, dwExtraInfo = ExtraInfoMarker },
            },
        };

        Send(&input, ref s_keyboardFailureLogged);
    }

    /// <summary>Blocked injection (UIPI, secure desktop) is often silent; log only the first explicit failure.</summary>
    private static void Send(INPUT* input, ref bool failureLogged)
    {
        if (SendInput(1, input, sizeof(INPUT)) != 0 || failureLogged)
            return;

        failureLogged = true;
        Log.Warn($"SendInput failed (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}). " +
                 "Input can't reach elevated windows or the secure desktop.");
    }
}
