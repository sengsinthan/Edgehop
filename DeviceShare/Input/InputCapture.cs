using System.Runtime.InteropServices;
using DeviceShare.Config;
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
    Edge = 6,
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
    private const uint WM_APP_REFRESH = WM_APP + 5;

    private const nuint EnterByHotkey = 0;
    private const nuint EnterByEdge = 1;

    private const int ModLeftCtrl = 1 << 0;
    private const int ModRightCtrl = 1 << 1;
    private const int ModLeftAlt = 1 << 2;
    private const int ModRightAlt = 1 << 3;
    private const int ModLeftShift = 1 << 4;
    private const int ModRightShift = 1 << 5;

    // Hook callbacks are static (UnmanagedCallersOnly); there is one capture per process.
    private static InputCapture? s_current;

    private readonly ConnectionManager _connections;
    private readonly ConfigurationManager _configuration;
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
    private int _localButtons;
    private uint _suppressKeyUp;
    private int _modifiers;
    private readonly KeyRouter _router = new();
    private Exception? _fault;

    // Edge switching (hook thread). Settings and monitors are copied in by LoadSettings.
    private ScreenRect[] _localMonitors = [];
    private ScreenRect[] _clientMonitors = [];
    private ScreenEdge _clientEdge = ScreenEdge.Right;
    private ScreenEdge _returnEdge = ScreenEdge.Left;
    private int _cornerSize;
    private readonly EdgeDwell _dwell = new(AppConfig.DefaultSwitchDelayMs);
    private POINT _edgePoint;

    // After a switch moves the cursor, the next move event may have been computed from the old
    // cursor position (it was waiting for this thread); it's dropped if it predates the switch.
    private bool _staleGuard;
    private uint _switchTime;

    public InputCapture(ConnectionManager connections, ConfigurationManager configuration)
    {
        _connections = connections;
        _configuration = configuration;
    }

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

    /// <summary>Re-reads the edge settings and this computer's monitors. Safe from any thread.</summary>
    public void Refresh()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_REFRESH, 0, 0);
    }

    private void Run(ManualResetEventSlim ready, ref bool installed)
    {
        _threadId = GetCurrentThreadId();
        PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE); // create the message queue before anyone posts to it

        _router.Reset();
        InitializeModifiers();
        LoadSettings();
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
                        EnterRemote(fromEdge: msg.wParam == EnterByEdge);
                        continue;
                    case WM_APP_REFRESH:
                        LoadSettings();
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

    private void LoadSettings()
    {
        var config = _configuration.Config;
        _clientEdge = config.ClientEdge;
        _returnEdge = ScreenManager.Opposite(config.ClientEdge);
        _cornerSize = config.CornerSize;
        _dwell.DelayMs = config.SwitchDelayMs;
        _dwell.Reset();
        _localMonitors = [.. ScreenManager.GetMonitors()];
        Log.Info($"Edge switching: client on the {_clientEdge}, delay {config.SwitchDelayMs} ms, corners {_cornerSize} px, " +
                 $"monitors {string.Join(", ", _localMonitors)}.");
    }

    private void EnterRemote(bool fromEdge)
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

        // From an edge: the matching spot on the client's facing edge. By hotkey: the centre of its primary monitor.
        ScreenRect[] client = [.. screens];
        var (x, y) = fromEdge
            ? ScreenManager.MapAcrossEdge(_localMonitors, client, _clientEdge, _edgePoint.X, _edgePoint.Y, inset: 0)
            : client[0].Center;
        var cursor = new VirtualCursor(client, x, y);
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
        _clientMonitors = client;
        _remoteButtons = 0;
        _remote = true;
        StartStaleGuard();

        Log.Info($"Control moved to {_connections.ActivePeerName} at {cursor.X},{cursor.Y} ({(fromEdge ? "edge" : "hotkey")}).");
        ModeChanged?.Invoke(true);
    }

    private void StartStaleGuard()
    {
        _dwell.Reset();
        _switchTime = GetTickCount();
        _staleGuard = true;
    }

    private void LeaveRemote(LeaveReason reason)
    {
        if (!_remote)
            return;

        if (reason is LeaveReason.Hotkey or LeaveReason.Edge && _remoteButtons != 0)
        {
            if (reason == LeaveReason.Hotkey)
                Notify("Release the mouse buttons first.");
            return;
        }

        // Through the edge: the matching spot on this computer's edge (one pixel inside, so it
        // isn't already pushing back). Otherwise: where the cursor was before control left.
        var (x, y) = reason == LeaveReason.Edge
            ? ScreenManager.MapAcrossEdge(_clientMonitors, _localMonitors, _returnEdge, _cursor!.X, _cursor.Y, inset: 1)
            : (_savedLocal.X, _savedLocal.Y);

        _remote = false;
        _router.OnLeave(); // the client releases everything on Leave/disconnect; drop those keys' releases here
        if (reason != LeaveReason.Disconnected)
            _connections.TrySendInput(new LeaveMessage());

        SetCursorPos(x, y);
        _cursor = null;
        _remoteButtons = 0;
        _localButtons = 0;
        StartStaleGuard();

        Log.Info($"Control returned to this computer ({reason}).");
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

        if (message == WM_MOUSEMOVE && _staleGuard)
        {
            _staleGuard = false; // at most one event can have been waiting
            if ((int)(info->time - _switchTime) <= 0)
                return true;
        }

        if (TryGetButton(message, info->mouseData, out var button, out var down))
        {
            var bit = 1 << (int)button;
            if (!_remote)
            {
                _localButtons = down ? _localButtons | bit : _localButtons & ~bit;
                return false;
            }

            _remoteButtons = down ? _remoteButtons | bit : _remoteButtons & ~bit;
            _connections.TrySendInput(new MouseButtonMessage(button, down));
            return true;
        }

        if (!_remote)
            return message == WM_MOUSEMOVE && OnLocalMove(info);

        switch (message)
        {
            case WM_MOUSEMOVE:
                OnRemoteMove(info);
                return true;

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

    /// <summary>
    /// Local mode: watches for a push against the client's edge. pt is the requested position,
    /// which lies past the screen while the user pushes against its edge (the cursor itself stays
    /// on the last pixel). Returns true to suppress the event (the one that triggers the switch).
    /// </summary>
    private bool OnLocalMove(MSLLHOOKSTRUCT* info)
    {
        if (_localButtons != 0 || _connections.ActivePeerScreens is null)
        {
            _dwell.Reset(); // no switching while dragging, or with no client to switch to
            return false;
        }

        var contact = ScreenManager.GetEdgeContact(_localMonitors, _clientEdge, info->pt.X, info->pt.Y, _cornerSize);
        if (!_dwell.Update(contact, info->time))
            return false;

        var (x, y) = ScreenManager.Clamp(_localMonitors, info->pt.X, info->pt.Y);
        _edgePoint = new POINT { X = x, Y = y };
        PostThreadMessageW(_threadId, WM_APP_ENTER, EnterByEdge, 0);
        return true;
    }

    /// <summary>
    /// Remote mode: the cursor stays parked; pt is where it would have gone (after pointer
    /// acceleration). The delta drives the virtual cursor, which also detects the return edge.
    /// </summary>
    private void OnRemoteMove(MSLLHOOKSTRUCT* info)
    {
        var dx = info->pt.X - _park.X;
        var dy = info->pt.Y - _park.Y;
        if ((dx | dy) == 0)
            return;

        var cursor = _cursor!;
        var (requestedX, requestedY) = (cursor.X + dx, cursor.Y + dy);
        if (cursor.Move(dx, dy))
            _connections.TrySendInput(new MouseMoveMessage(cursor.X, cursor.Y));

        var contact = _remoteButtons != 0
            ? EdgeContact.None
            : ScreenManager.GetEdgeContact(_clientMonitors, _returnEdge, requestedX, requestedY, _cornerSize);
        if (_dwell.Update(contact, info->time))
            PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)LeaveReason.Edge, 0);
    }

    private static bool TryGetButton(uint message, uint mouseData, out MouseButton button, out bool down)
    {
        (button, down) = message switch
        {
            WM_LBUTTONDOWN => (MouseButton.Left, true),
            WM_LBUTTONUP => (MouseButton.Left, false),
            WM_RBUTTONDOWN => (MouseButton.Right, true),
            WM_RBUTTONUP => (MouseButton.Right, false),
            WM_MBUTTONDOWN => (MouseButton.Middle, true),
            WM_MBUTTONUP => (MouseButton.Middle, false),
            WM_XBUTTONDOWN => (XButton(mouseData), true),
            WM_XBUTTONUP => (XButton(mouseData), false),
            _ => (default(MouseButton), false),
        };
        return button != default;
    }

    private static MouseButton XButton(uint mouseData) => (mouseData >> 16) == XBUTTON2 ? MouseButton.X2 : MouseButton.X1;

    private static short WheelDelta(uint mouseData) => unchecked((short)(mouseData >> 16));

    private void ReportFault(Exception ex)
    {
        Interlocked.Exchange(ref _fault, ex);
        PostThreadMessageW(_threadId, WM_APP_FAULT, 0, 0);
    }
}
