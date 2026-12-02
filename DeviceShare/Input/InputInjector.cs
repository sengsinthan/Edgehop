using DeviceShare.Logging;
using DeviceShare.Network;
using DeviceShare.Screens;
using static DeviceShare.Input.NativeMethods;

namespace DeviceShare.Input;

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
    private bool _failureLogged;

    public void Handle(Message message)
    {
        lock (_sync)
        {
            switch (message)
            {
                case EnterMessage enter:
                    MoveTo(enter.X, enter.Y);
                    Log.Info("Remote control started.");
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

                case LeaveMessage:
                    ReleaseAllCore();
                    Log.Info("Remote control ended.");
                    break;
            }
        }
    }

    /// <summary>Releases every button the server pressed and hasn't released.</summary>
    public void ReleaseAll()
    {
        lock (_sync)
            ReleaseAllCore();
    }

    private void ReleaseAllCore()
    {
        if (_heldButtons.Count == 0)
            return;

        Log.Info($"Releasing held mouse buttons: {string.Join(", ", _heldButtons)}");
        foreach (var button in _heldButtons.ToList())
            PressButton(button, down: false);
    }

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

        // Blocked injection (UIPI, secure desktop) is often silent; log only the first explicit failure.
        if (SendInput(1, &input, sizeof(INPUT)) == 0 && !_failureLogged)
        {
            _failureLogged = true;
            Log.Warn($"SendInput failed (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}). " +
                     "Input can't reach elevated windows or the secure desktop.");
        }
    }
}
