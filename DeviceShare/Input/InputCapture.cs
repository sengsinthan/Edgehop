using System.Runtime.InteropServices;
using DeviceShare.Logging;
using DeviceShare.Network;
using DeviceShare.Screens;
using static DeviceShare.Input.NativeMethods;

namespace DeviceShare.Input;

/// <summary>Why control returned to this computer.</summary>
public enum LeaveReason : uint
{
    Hotkey = 1,
    Emergency = 2,
    Disconnected = 3,
    SessionLocked = 4,
    Stopped = 5,
}

/// <summary>
/// Server side: low-level mouse/keyboard hooks on a dedicated thread. While control is on the
/// client, local mouse and keyboard input is suppressed and forwarded as messages (dev-plan.md §2.4–2.5).
///
/// Threading: all mode state is owned by the hook thread. Hook callbacks only do cheap work
/// (math, a non-blocking enqueue) and must never block, log or touch the UI, or Windows silently
/// removes the hook. Anything heavier (switching, logging) is posted to the hook thread's own
/// message loop and runs between callbacks. Other threads request changes the same way.
/// </summary>
public sealed unsafe class InputCapture : IDisposable
{
    private const uint WM_APP_ENTER = WM_APP + 1;
    private const uint WM_APP_LEAVE = WM_APP + 2;
    private const uint WM_APP_FAULT = WM_APP + 3;
    private const uint WM_APP_MASK = WM_APP + 4;

    private const int ModLeftCtrl = 1 << 0;
    private const int ModRightCtrl = 1 << 1;
    private const int ModLeftAlt = 1 << 2;
    private const int ModRightAlt = 1 << 3;
    private const int ModLeftShift = 1 << 4;
    private const int ModRightShift = 1 << 5;

    // Hook callbacks are static (UnmanagedCallersOnly); there is one capture per process.
    private static InputCapture? s_current;

    private readonly ConnectionManager _connections;
    private readonly Lock _lifecycle = new();

    private Thread? _thread;
    private volatile uint _threadId;

    // Owned by the hook thread.
    private nint _mouseHook;
    private nint _keyboardHook;
    private volatile bool _remote;
    private VirtualCursor? _cursor;
    private POINT _park;
    private POINT _savedLocal;
    private int _remoteButtons;
    private uint _suppressKeyUp;
    private int _modifiers;
    private readonly KeyRouter _router = new();
    private Exception? _fault;

    public InputCapture(ConnectionManager connections) => _connections = connections;

    /// <summary>Raised on the hook thread (outside callbacks) when control moves to the client (true) or back (false).</summary>
    public event Action<bool>? ModeChanged;

    /// <summary>Raised on the hook thread with a short message for the user (refused switch, emergency, ...).</summary>
    public event Action<string>? Notice;

    public bool IsRunning => _thread is not null;

    public bool IsRemote => _remote;

    /// <summary>Installs the hooks on a new thread. Idempotent.</summary>
    public void Start()
    {
        lock (_lifecycle)
        {
            if (_thread is not null)
                return;

            using var ready = new ManualResetEventSlim();
            var installed = false;
            var thread = new Thread(() => Run(ready, ref installed))
            {
                IsBackground = true,
                Name = "DeviceShare input hooks",
                Priority = ThreadPriority.Highest,
            };
            thread.Start();
            ready.Wait();

            if (installed)
                _thread = thread;
            else
                Notice?.Invoke("Could not install input hooks. See the log for details.");
        }
    }

    /// <summary>Returns control to this computer if needed and removes the hooks.</summary>
    public void Stop()
    {
        lock (_lifecycle)
        {
            if (_thread is null)
                return;

            PostThreadMessageW(_threadId, WM_QUIT, 0, 0);
            if (!_thread.Join(TimeSpan.FromSeconds(2)))
                Log.Warn("Input hook thread did not stop in time.");
            _thread = null;
        }
    }

    public void Dispose() => Stop();

    /// <summary>Returns control to this computer. Safe from any thread.</summary>
    public void ForceLocal(LeaveReason reason)
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)reason, 0);
    }

    private void Run(ManualResetEventSlim ready, ref bool installed)
    {
        _threadId = GetCurrentThreadId();
        PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE); // create the message queue before anyone posts to it

        _router.Reset();
        InitializeModifiers();
        s_current = this;
        var module = GetModuleHandleW(null);
        _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, &MouseProc, module, 0);
        var mouseError = Marshal.GetLastPInvokeError();
        _keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, &KeyboardProc, module, 0);
        var keyboardError = Marshal.GetLastPInvokeError();

        installed = _mouseHook != 0 && _keyboardHook != 0;
        if (!installed)
        {
            Log.Error($"Installing input hooks failed (mouse error {mouseError}, keyboard error {keyboardError}).");
            Unhook();
            _threadId = 0;
            ready.Set();
            return;
        }

        Log.Info("Input hooks installed.");
        ready.Set();

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.hwnd == 0)
            {
                switch (msg.message)
                {
                    case WM_APP_ENTER:
                        EnterRemote();
                        continue;
                    case WM_APP_LEAVE:
                        LeaveRemote((LeaveReason)msg.wParam);
                        continue;
                    case WM_APP_FAULT:
                        Log.Error("Error in input hook callback", Interlocked.Exchange(ref _fault, null));
                        continue;
                    case WM_APP_MASK:
                        InputInjector.SendMaskKey(); // injected, so our own hook ignores it
                        continue;
                }
            }

            DispatchMessageW(in msg);
        }

        LeaveRemote(LeaveReason.Stopped);
        Unhook();
        _threadId = 0;
        Log.Info("Input hooks removed.");
    }

    private void Unhook()
    {
        if (_mouseHook != 0)
            UnhookWindowsHookEx(_mouseHook);
        if (_keyboardHook != 0)
            UnhookWindowsHookEx(_keyboardHook);
        _mouseHook = _keyboardHook = 0;
        s_current = null;
    }

    // ---- Mode switching (hook thread, message loop: may log and raise events) ----

    private void EnterRemote()
    {
        if (_remote)
            return;

        var screens = _connections.ActivePeerScreens;
        if (screens is null || screens.Count == 0)
        {
            Notify("No client connected.");
            return;
        }

        if (IsKeyDown(VK_LBUTTON) || IsKeyDown(VK_RBUTTON) || IsKeyDown(VK_MBUTTON) || IsKeyDown(VK_XBUTTON1) || IsKeyDown(VK_XBUTTON2))
        {
            Notify("Release the mouse buttons first.");
            return;
        }

        // Phase 2 (hotkey switch): enter at the centre of the client's primary monitor.
        var (x, y) = screens[0].Center;
        var cursor = new VirtualCursor(screens, x, y);
        if (!_connections.TrySendInput(new EnterMessage(cursor.X, cursor.Y)))
        {
            Notify("The client is not ready.");
            return;
        }

        GetCursorPos(out _savedLocal);
        var (parkX, parkY) = ScreenManager.GetPrimaryScreen().Center;
        _park = new POINT { X = parkX, Y = parkY };
        SetCursorPos(parkX, parkY);

        _cursor = cursor;
        _remoteButtons = 0;
        _remote = true;

        Log.Info($"Mouse control moved to {_connections.ActivePeerName} at {cursor.X},{cursor.Y}.");
        ModeChanged?.Invoke(true);
    }

    private void LeaveRemote(LeaveReason reason)
    {
        if (!_remote)
            return;

        if (reason == LeaveReason.Hotkey && _remoteButtons != 0)
        {
            Notify("Release the mouse buttons first.");
            return;
        }

        _remote = false;
        _router.OnLeave(); // the client releases everything on Leave/disconnect; drop those keys' releases here
        if (reason != LeaveReason.Disconnected)
            _connections.TrySendInput(new LeaveMessage());

        SetCursorPos(_savedLocal.X, _savedLocal.Y);
        _cursor = null;
        _remoteButtons = 0;

        Log.Info($"Mouse control returned to this computer ({reason}).");
        ModeChanged?.Invoke(false);

        switch (reason)
        {
            case LeaveReason.Emergency:
                Notify("Emergency hotkey: control returned to this computer.");
                break;
            case LeaveReason.Disconnected:
                Notify("Connection lost: control returned to this computer.");
                break;
            case LeaveReason.SessionLocked:
                Notify("Session locked: control returned to this computer.");
                break;
        }
    }

    private void Notify(string message)
    {
        Log.Info(message);
        Notice?.Invoke(message);
    }

    // ---- Hook callbacks (must return fast; never block, log or throw) ----

    [UnmanagedCallersOnly]
    private static nint MouseProc(int nCode, nint wParam, nint lParam)
    {
        var self = s_current;
        if (nCode >= 0 && self is not null)
        {
            try
            {
                if (self.OnMouse((uint)wParam, (MSLLHOOKSTRUCT*)lParam))
                    return 1;
            }
            catch (Exception ex)
            {
                self.ReportFault(ex); // an exception escaping here would crash the process
            }
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static nint KeyboardProc(int nCode, nint wParam, nint lParam)
    {
        var self = s_current;
        if (nCode >= 0 && self is not null)
        {
            try
            {
                if (self.OnKey((uint)wParam, (KBDLLHOOKSTRUCT*)lParam))
                    return 1;
            }
            catch (Exception ex)
            {
                self.ReportFault(ex);
            }
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    /// <summary>Returns true to suppress the event locally.</summary>
    private bool OnMouse(uint message, MSLLHOOKSTRUCT* info)
    {
        if ((info->flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0)
            return false; // never capture injected input (no feedback loops)

        if (!_remote)
            return false; // Phase 4: edge detection goes here

        switch (message)
        {
            case WM_MOUSEMOVE:
                // The cursor stays parked; pt is where it would have gone (after pointer acceleration).
                var dx = info->pt.X - _park.X;
                var dy = info->pt.Y - _park.Y;
                if ((dx | dy) != 0 && _cursor!.Move(dx, dy))
                    _connections.TrySendInput(new MouseMoveMessage(_cursor.X, _cursor.Y));
                return true;

            case WM_LBUTTONDOWN: return SendButton(MouseButton.Left, true);
            case WM_LBUTTONUP: return SendButton(MouseButton.Left, false);
            case WM_RBUTTONDOWN: return SendButton(MouseButton.Right, true);
            case WM_RBUTTONUP: return SendButton(MouseButton.Right, false);
            case WM_MBUTTONDOWN: return SendButton(MouseButton.Middle, true);
            case WM_MBUTTONUP: return SendButton(MouseButton.Middle, false);
            case WM_XBUTTONDOWN: return SendButton(XButton(info->mouseData), true);
            case WM_XBUTTONUP: return SendButton(XButton(info->mouseData), false);

            case WM_MOUSEWHEEL:
                _connections.TrySendInput(new MouseWheelMessage(WheelDelta(info->mouseData), false));
                return true;

            case WM_MOUSEHWHEEL:
                _connections.TrySendInput(new MouseWheelMessage(WheelDelta(info->mouseData), true));
                return true;

            default:
                return true;
        }
    }

    /// <summary>
    /// Hotkeys first (Ctrl+Alt+Shift+→ to the client, +← back, +Esc emergency return; always
    /// suppressed), then every other key goes where <see cref="KeyRouter"/> says.
    /// </summary>
    private bool OnKey(uint message, KBDLLHOOKSTRUCT* info)
    {
        if ((info->flags & LLKHF_INJECTED) != 0)
            return false;

        var down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
        var vk = info->vkCode;

        // Track modifiers ourselves: while remote they're suppressed, so Windows' own key state
        // (GetAsyncKeyState) never sees them and the hotkeys, including the emergency one, would stop working.
        TrackModifier(vk, down);

        if (!down && vk == _suppressKeyUp)
        {
            _suppressKeyUp = 0; // the release of a hotkey key whose press we swallowed
            return true;
        }

        if (down && vk is VK_ESCAPE or VK_LEFT or VK_RIGHT && HotkeyModifiersHeld())
        {
            HandleHotkey(vk);
            return true;
        }

        var target = down ? _router.Down(vk, _remote) : _router.Up(vk, _remote);
        if (target == KeyTarget.Local)
            return false;

        // AltGr arrives as a fake LCtrl (scan code | 0x200) plus RAlt. Only RAlt is forwarded:
        // the client's own layout adds its fake LCtrl if it has AltGr.
        if (target == KeyTarget.Remote && (info->scanCode & 0x200) == 0)
        {
            _connections.TrySendInput(new KeyMessage(
                (ushort)vk, (ushort)(info->scanCode & 0xFF), Up: !down, Extended: (info->flags & LLKHF_EXTENDED) != 0));
        }

        return true;
    }

    private void HandleHotkey(uint vk)
    {
        _ = vk switch
        {
            VK_RIGHT => PostThreadMessageW(_threadId, WM_APP_ENTER, 0, 0),
            VK_LEFT => PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)LeaveReason.Hotkey, 0),
            _ => PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)LeaveReason.Emergency, 0),
        };
        _suppressKeyUp = vk;

        // The hotkey's arrow/Esc is swallowed, so wherever the modifiers went, they'd look as if they
        // were pressed alone, which opens the Alt menu or switches the input language when released.
        // Tap the mask key there: on the client via the connection, or here via the message loop.
        if (_remote)
        {
            _connections.TrySendInput(new KeyMessage(VK_MASK, 0, Up: false, Extended: false));
            _connections.TrySendInput(new KeyMessage(VK_MASK, 0, Up: true, Extended: false));
        }
        else
        {
            PostThreadMessageW(_threadId, WM_APP_MASK, 0, 0);
        }
    }

    private void TrackModifier(uint vk, bool down)
    {
        var bit = vk switch
        {
            VK_LCONTROL or VK_CONTROL => ModLeftCtrl,
            VK_RCONTROL => ModRightCtrl,
            VK_LMENU or VK_MENU => ModLeftAlt,
            VK_RMENU => ModRightAlt,
            VK_LSHIFT or VK_SHIFT => ModLeftShift,
            VK_RSHIFT => ModRightShift,
            _ => 0,
        };

        if (bit != 0)
            _modifiers = down ? _modifiers | bit : _modifiers & ~bit;
    }

    private bool HotkeyModifiersHeld() =>
        (_modifiers & (ModLeftCtrl | ModRightCtrl)) != 0
        && (_modifiers & (ModLeftAlt | ModRightAlt)) != 0
        && (_modifiers & (ModLeftShift | ModRightShift)) != 0;

    private void InitializeModifiers()
    {
        _modifiers = 0;
        foreach (var vk in (ReadOnlySpan<uint>)[VK_LCONTROL, VK_RCONTROL, VK_LMENU, VK_RMENU, VK_LSHIFT, VK_RSHIFT])
            TrackModifier(vk, IsKeyDown((int)vk));
    }

    private bool SendButton(MouseButton button, bool down)
    {
        var bit = 1 << (int)button;
        _remoteButtons = down ? _remoteButtons | bit : _remoteButtons & ~bit;
        _connections.TrySendInput(new MouseButtonMessage(button, down));
        return true;
    }

    private static MouseButton XButton(uint mouseData) => (mouseData >> 16) == XBUTTON2 ? MouseButton.X2 : MouseButton.X1;

    private static short WheelDelta(uint mouseData) => unchecked((short)(mouseData >> 16));

    private void ReportFault(Exception ex)
    {
        Interlocked.Exchange(ref _fault, ex);
        PostThreadMessageW(_threadId, WM_APP_FAULT, 0, 0);
    }
}
