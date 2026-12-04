using System.Runtime.InteropServices;
using Edgehop.Config;
using Edgehop.Logging;
using Edgehop.Network;
using Edgehop.Screens;
using static Edgehop.Input.NativeMethods;

namespace Edgehop.Input;

/// <summary>Why control returned to this computer.</summary>
public enum LeaveReason : uint
{
    Hotkey = 1,
    Emergency = 2,
    Disconnected = 3,
    SessionLocked = 4,
    Stopped = 5,
    Edge = 6,
    Paused = 7,
    Suspended = 8,
    SecureDesktop = 9,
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
    private const uint WM_APP_NEXT = WM_APP + 1;    // hotkey: to the next client
    private const uint WM_APP_LEAVE = WM_APP + 2;   // back to this computer (wParam: LeaveReason)
    private const uint WM_APP_FAULT = WM_APP + 3;
    private const uint WM_APP_MASK = WM_APP + 4;
    private const uint WM_APP_REFRESH = WM_APP + 5; // reload layout, settings, monitors
    private const uint WM_APP_EDGE = WM_APP + 6;    // cross the edge found by the hook (_switchEdge → _switchTarget)
    private const uint WM_APP_CHECK = WM_APP + 7;   // a client disconnected: leave it if it was the target
    private const uint WM_APP_PAUSE = WM_APP + 8;   // wParam: 0 resume, 1 pause, 2 toggle (hotkey)
    private const uint WM_APP_DESKTOP = WM_APP + 9; // the input desktop changed (secure screen shown or closed)
    private const uint WM_APP_JUMP = WM_APP + 10;   // hotkey: to client number wParam (1–8)
    private const uint WM_APP_GUARD = WM_APP + 11;  // ForegroundWatch changed _requestedGuard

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
    private nint _desktopHook;
    private volatile bool _remote;
    private volatile bool _paused;      // switching paused (this session; survives role changes)
    private Guid _target;               // the client in control while _remote
    private volatile string? _targetName;
    private VirtualCursor? _cursor;     // on _target, in its pixels
    private POINT _savedLocal;
    private int _remoteButtons;
    private int _localButtons;
    private uint _suppressKeyUp;
    private int _modifiers;
    private readonly KeyRouter _router = new();
    private readonly LockKeyTracker _locks = new(); // Caps/Num Lock as the user last set them, here or on a client
    private LockKeys _syncedLocks;                   // the lock keys that follow control (settings)
    private Exception? _fault;

    // Edge switching (hook thread). Layout, settings and monitors are copied in by LoadSettings.
    private Guid _selfId;
    private LayoutLink[] _links = [];
    private ScreenRect[] _localMonitors = [];
    private ScreenRect[] _targetMonitors = [];
    private int _cornerSize;
    private readonly EdgeDwell _dwell = new(AppConfig.DefaultSwitchDelayMs);
    private readonly EdgeSwitchGate _gate = new();       // a key held or a double push, if the settings ask for one
    private bool _mediaKeysHere;                         // volume and media keys stay on this computer while remote
    private readonly Func<Guid, ScreenRect[]?> _screensOf; // cached: no allocation per mouse event
    private ScreenEdge _pushEdge;
    private ScreenEdge _switchEdge;
    private readonly MotionScaler _pointerScale = new(); // the target client's pointer speed
    private readonly MotionScaler _wheelScale = new();   // and scroll speed (X horizontal, Y vertical)
    private bool _guardBlocked;                          // a game or full-screen program is in front: edges don't switch
    private volatile bool _requestedGuard;               // what ForegroundWatch asked for; copied in on the hook thread
    private Guid _switchTarget;
    private int _switchOffset;                           // the crossed link's LayoutLink.Offset
    private POINT _edgePoint;

    // After a switch moves the cursor, the next move event may have been computed from the old
    // cursor position (it was waiting for this thread); it's dropped if it predates the switch.
    private bool _staleGuard;
    private uint _switchTime;

    public InputCapture(ConnectionManager connections, ConfigurationManager configuration)
    {
        _connections = connections;
        _configuration = configuration;
        _screensOf = id => id == _selfId ? _localMonitors : _connections.GetClientScreens(id);
    }

    /// <summary>Raised on the hook thread (outside callbacks) when control moves to a client (true) or back (false).</summary>
    public event Action<bool>? ModeChanged;

    /// <summary>Raised on the hook thread with a short message for the user (refused switch, emergency, ...).</summary>
    public event Action<string>? Notice;

    /// <summary>Raised on the hook thread when switching is paused (true) or resumed (false).</summary>
    public event Action<bool>? PausedChanged;

    public bool IsRunning => _thread is not null;

    public bool IsRemote => _remote;

    /// <summary>Switching is paused: the mouse and keyboard stay on this computer (Ctrl+Alt+Shift+S toggles).</summary>
    public bool IsPaused => _paused;

    /// <summary>The name of the client in control, while <see cref="IsRemote"/>.</summary>
    public string? RemoteName => _targetName;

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
                Name = "Edgehop input hooks",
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

    /// <summary>Re-reads the layout, the edge settings and this computer's monitors. Safe from any thread.</summary>
    public void Refresh()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_REFRESH, 0, 0);
    }

    /// <summary>Pauses or resumes switching; pausing returns control here. Safe from any thread.</summary>
    public void SetPaused(bool paused)
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_PAUSE, paused ? 1u : 0u, 0);
    }

    /// <summary>
    /// Pauses (true) or resumes switching at the screen edges, for a game or full-screen program in front
    /// (<see cref="ForegroundWatch"/>). Hotkeys still switch. Safe from any thread; kept across a restart of the hooks.
    /// </summary>
    public void SetEdgeGuard(bool blocked)
    {
        _requestedGuard = blocked;
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_GUARD, 0, 0);
    }

    /// <summary>
    /// Moves control to computer <paramref name="number"/> in the device list, exactly like Ctrl+Alt+Shift+N
    /// (the tray's Switch to menu). Safe from any thread.
    /// </summary>
    public void JumpTo(int number)
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_JUMP, (nuint)number, 0);
    }

    /// <summary>A client disconnected: if it had control, control returns here. Safe from any thread.</summary>
    public void OnClientDisconnected()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_APP_CHECK, 0, 0);
    }

    private void Run(ManualResetEventSlim ready, ref bool installed)
    {
        _threadId = GetCurrentThreadId();
        PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE); // create the message queue before anyone posts to it

        _router.Reset();
        InitializeModifiers();
        _locks.Seed(LockKeyTracker.ReadCurrent());
        LoadSettings();
        _guardBlocked = _requestedGuard;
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

        // Key and button releases made on a secure screen (Ctrl+Alt+Del, UAC, lock screen) never
        // reach the hooks; this notices the switch so stale state can be dropped.
        _desktopHook = SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH, EVENT_SYSTEM_DESKTOPSWITCH, 0, &DesktopSwitchProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (_desktopHook == 0)
            Log.Warn("Could not watch for desktop switches (secure screens).");

        Log.Info("Input hooks installed.");
        ready.Set();

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.hwnd == 0)
            {
                switch (msg.message)
                {
                    case WM_APP_NEXT:
                        SwitchToNextClient();
                        continue;
                    case WM_APP_JUMP:
                        JumpToClient((int)msg.wParam);
                        continue;
                    case WM_APP_GUARD:
                        _guardBlocked = _requestedGuard;
                        ResetPush();
                        continue;
                    case WM_APP_EDGE:
                        CrossEdge();
                        continue;
                    case WM_APP_CHECK:
                        LeaveIfTargetGone();
                        continue;
                    case WM_APP_REFRESH:
                        LoadSettings();
                        LeaveIfTargetGone();
                        UpdateTargetScreens();
                        continue;
                    case WM_APP_DESKTOP:
                        OnDesktopSwitched();
                        continue;
                    case WM_APP_LEAVE:
                        LeaveRemote((LeaveReason)msg.wParam);
                        continue;
                    case WM_APP_PAUSE:
                        ApplyPause(msg.wParam == 2 ? !_paused : msg.wParam == 1);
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
        if (_desktopHook != 0)
            UnhookWinEvent(_desktopHook);
        _mouseHook = _keyboardHook = _desktopHook = 0;
        s_current = null;
    }

    // ---- Mode switching (hook thread, message loop: may log and raise events) ----

    private void LoadSettings()
    {
        var config = _configuration.Config;
        _selfId = config.DeviceId;
        _links = [.. config.Layout];
        _cornerSize = config.CornerSize;
        _dwell.DelayMs = config.SwitchDelayMs;
        _gate.Condition = config.EdgeSwitchCondition;
        _mediaKeysHere = config.MediaKeysStayHere;
        ResetPush();
        _syncedLocks = (config.SyncCapsLock ? LockKeys.CapsLock : LockKeys.None) | (config.SyncNumLock ? LockKeys.NumLock : LockKeys.None);
        _localMonitors = [.. ScreenManager.GetMonitors()];
        if (_remote)
            ApplySpeeds(_target); // the speeds may have changed while this client has control
        Log.Info($"Edge switching: {_links.Length / 2} layout connections, delay {config.SwitchDelayMs} ms, corners {_cornerSize} px, " +
                 $"monitors {string.Join(", ", _localMonitors)}.");
    }

    /// <summary>Uses the client's pointer and scroll speed from now on.</summary>
    private void ApplySpeeds(Guid client)
    {
        var device = _configuration.Config.PairedDevices.Find(d => d.DeviceId == client);
        _pointerScale.Factor = device?.PointerSpeed ?? 1;
        _wheelScale.Factor = device?.WheelSpeed ?? 1;
    }

    /// <summary>Crosses the edge the hook detected: to the next client, or back to this computer.</summary>
    private void CrossEdge()
    {
        if (_paused)
            return; // paused after the hook found the edge

        if (_switchTarget == _selfId)
        {
            LeaveRemote(LeaveReason.Edge);
            return;
        }

        if (_connections.GetClientScreens(_switchTarget) is not { } screens || (_remote && _switchTarget == _target))
            return;

        // The matching spot on the facing edge of the next computer.
        var (x, y) = _remote
            ? ScreenManager.MapAcrossEdge(_targetMonitors, screens, _switchEdge, _cursor!.X, _cursor.Y, _switchOffset, inset: 0)
            : ScreenManager.MapAcrossEdge(_localMonitors, screens, _switchEdge, _edgePoint.X, _edgePoint.Y, _switchOffset, inset: 0);
        MoveControlTo(_switchTarget, screens, x, y, "edge");
    }

    private void ApplyPause(bool paused)
    {
        if (paused == _paused)
            return;

        _paused = paused;
        ResetPush();
        if (paused)
            LeaveRemote(LeaveReason.Paused);

        Log.Info(paused ? "Switching paused." : "Switching resumed.");
        PausedChanged?.Invoke(paused);
        Notice?.Invoke(paused
            ? "Switching paused: the mouse and keyboard stay here. Ctrl+Alt+Shift+S resumes."
            : "Switching resumed.");
    }

    /// <summary>Hotkey: control goes to the next reachable client (by name), entering at the centre of its primary monitor.</summary>
    private void SwitchToNextClient()
    {
        if (_paused)
        {
            Notify("Switching is paused. Press Ctrl+Alt+Shift+S to resume.");
            return;
        }

        var clients = _connections.GetReachableClients();
        if (clients.Count == 0)
        {
            Notify("No client connected.");
            return;
        }

        var current = _remote ? clients.ToList().IndexOf(_target) : -1;
        var next = clients[(current + 1) % clients.Count];
        if (_remote && next == _target)
            return;

        if (_connections.GetClientScreens(next) is { } screens)
            MoveControlTo(next, screens, screens[0].Center.X, screens[0].Center.Y, "hotkey");
    }

    /// <summary>
    /// Hotkey Ctrl+Alt+Shift+N: control goes to computer N in the device list (<see cref="AppConfig.NumberedClients"/>),
    /// entering at the centre of its primary monitor.
    /// </summary>
    private void JumpToClient(int number)
    {
        if (_paused)
        {
            Notify("Switching is paused. Press Ctrl+Alt+Shift+S to resume.");
            return;
        }

        var clients = _configuration.Config.NumberedClients();
        if (number < 1 || number > clients.Count)
        {
            Notify($"There is no computer {number}. The numbers are in the list of paired computers.");
            return;
        }

        var client = clients[number - 1];
        if (_remote && client.DeviceId == _target)
            return;

        if (_connections.GetClientScreens(client.DeviceId) is not { Length: > 0 } screens)
        {
            Notify($"{client.Name} (computer {number}) is not connected.");
            return;
        }

        MoveControlTo(client.DeviceId, screens, screens[0].Center.X, screens[0].Center.Y, $"hotkey {number}");
    }

    /// <summary>The client number (1–8) for a top-row digit key, or 0 for any other key.</summary>
    internal static int HotkeyNumber(uint vk) =>
        vk is >= VK_1 and < VK_1 + AppConfig.MaxHotkeyNumber ? (int)(vk - VK_1 + 1) : 0;

    /// <summary>Moves control to a client, from this computer or from another client.</summary>
    private void MoveControlTo(Guid target, ScreenRect[] screens, int x, int y, string how)
    {
        var buttonsHeld = _remote
            ? _remoteButtons != 0
            : IsKeyDown(VK_LBUTTON) || IsKeyDown(VK_RBUTTON) || IsKeyDown(VK_MBUTTON) || IsKeyDown(VK_XBUTTON1) || IsKeyDown(VK_XBUTTON2);
        if (buttonsHeld)
        {
            Notify("Release the mouse buttons first.");
            return;
        }

        var cursor = new VirtualCursor(screens, x, y);
        if (!_connections.TrySendInput(target, new EnterMessage(cursor.X, cursor.Y, _locks.State, _syncedLocks)))
        {
            Notify($"{_connections.GetClientName(target) ?? "The client"} is not ready.");
            return;
        }

        if (_remote)
        {
            // From another client: it releases everything on Leave; drop those keys' releases here.
            _connections.TrySendInput(_target, new LeaveMessage());
            _router.OnLeave();
        }
        else
        {
            GetCursorPos(out _savedLocal);
            var (parkX, parkY) = ScreenManager.GetPrimaryScreen().Center;
            SetCursorPos(parkX, parkY);
            StartStaleGuard();
        }

        _target = target;
        _targetName = _connections.GetClientName(target);
        _targetMonitors = screens;
        _cursor = cursor;
        ApplySpeeds(target);
        _remoteButtons = 0;
        _remote = true;
        ResetPush();

        Log.Info($"Control moved to {_targetName} at {cursor.X},{cursor.Y} ({how}).");
        ModeChanged?.Invoke(true);
    }

    private void LeaveIfTargetGone()
    {
        if (_remote && !_connections.IsClientReachable(_target))
            LeaveRemote(LeaveReason.Disconnected);
    }

    /// <summary>The client in control reported new monitors (its displays changed): map onto those from now on.</summary>
    private void UpdateTargetScreens()
    {
        if (!_remote || _connections.GetClientScreens(_target) is not { Length: > 0 } screens || ReferenceEquals(screens, _targetMonitors))
            return;

        _targetMonitors = screens;
        _cursor = new VirtualCursor(screens, _cursor!.X, _cursor.Y);
        _connections.TrySendInput(_target, new MouseMoveMessage(_cursor.X, _cursor.Y));
        Log.Info($"{_targetName} changed its screens; cursor at {_cursor.X},{_cursor.Y}.");
    }

    /// <summary>
    /// A secure screen (Ctrl+Alt+Del, UAC prompt, lock screen) came or went. The hooks don't see
    /// input there, so releases made on it never reached them: return control here (the client
    /// releases everything on Leave) and start over from the real key and button state.
    /// </summary>
    private void OnDesktopSwitched()
    {
        LeaveRemote(LeaveReason.SecureDesktop);
        _router.Reset();
        InitializeModifiers();
        _locks.Seed(LockKeyTracker.ReadCurrent()); // lock keys pressed on the secure screen weren't seen
        _localButtons = 0;
        _suppressKeyUp = 0;
        ResetPush();
    }

    private void StartStaleGuard()
    {
        ResetPush();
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
            ? ScreenManager.MapAcrossEdge(_targetMonitors, _localMonitors, _switchEdge, _cursor!.X, _cursor.Y, _switchOffset, inset: 1)
            : (_savedLocal.X, _savedLocal.Y);

        _remote = false;
        _router.OnLeave(); // the client releases everything on Leave/disconnect; drop those keys' releases here
        if (reason != LeaveReason.Disconnected)
            _connections.TrySendInput(_target, new LeaveMessage());

        SetCursorPos(x, y);
        _target = Guid.Empty;
        _targetName = null;
        _cursor = null;
        _remoteButtons = 0;
        _localButtons = 0;
        StartStaleGuard();
        var toggled = CatchUpLockKeys(reason);

        Log.Info($"Control returned to this computer ({reason}){(toggled == LockKeys.None ? "" : $"; toggled {toggled} to match")}.");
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
            case LeaveReason.Suspended:
                Notify("Going to sleep: control returned to this computer.");
                break;
            case LeaveReason.SecureDesktop:
                Notify("Windows showed a secure screen (Ctrl+Alt+Del, UAC or lock): control returned to this computer.");
                break;
        }
    }

    /// <summary>
    /// Lock keys pressed on a client went there, not here: tap them here so this computer matches.
    /// Not when the session locked, the computer is going to sleep or a secure screen is up (nothing can
    /// be injected then); the tracker takes this computer's state instead, and the next Enter syncs the client.
    /// </summary>
    private LockKeys CatchUpLockKeys(LeaveReason reason)
    {
        var actual = LockKeyTracker.ReadCurrent();
        var synced = reason is LeaveReason.SessionLocked or LeaveReason.Suspended or LeaveReason.SecureDesktop or LeaveReason.Stopped
            ? LockKeys.None
            : _syncedLocks;

        var taps = LockKeyTracker.TapsNeeded(actual, _locks.State, synced);
        InputInjector.TapLockKeys(taps); // injected, so our own hook ignores it
        _locks.Adopt(actual, LockKeys.All & ~synced);
        return taps;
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

    /// <summary>Out-of-context WinEvent, so it runs on the hook thread's message loop. Defers the work to it.</summary>
    [UnmanagedCallersOnly]
    private static void DesktopSwitchProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (s_current is { } self)
            PostThreadMessageW(self._threadId, WM_APP_DESKTOP, 0, 0);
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
            _connections.TrySendInput(_target, new MouseButtonMessage(button, down));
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
                SendWheel(_wheelScale.Scale(0, WheelDelta(info->mouseData)).Y, horizontal: false);
                return true;

            case WM_MOUSEHWHEEL:
                SendWheel(_wheelScale.Scale(WheelDelta(info->mouseData), 0).X, horizontal: true);
                return true;

            default:
                return true;
        }
    }

    /// <summary>
    /// Hotkeys first (Ctrl+Alt+Shift+→ to the next client, +1…8 to that client, +← back, +S pause, +Esc emergency
    /// return; always suppressed), then every other key goes where <see cref="KeyRouter"/> says.
    /// </summary>
    private bool OnKey(uint message, KBDLLHOOKSTRUCT* info)
    {
        if ((info->flags & LLKHF_INJECTED) != 0)
            return false;

        var down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
        var vk = info->vkCode;
        _locks.OnKey(vk, down); // a bit flip: here or on the client, the lock key toggles

        // Track modifiers ourselves: while remote they're suppressed, so Windows' own key state
        // (GetAsyncKeyState) never sees them and the hotkeys, including the emergency one, would stop working.
        // AltGr's fake LCtrl (scan code | 0x200) isn't Ctrl: AltGr+Shift+S must type, not pause.
        if ((info->scanCode & 0x200) == 0)
            TrackModifier(vk, down);

        if (vk == _suppressKeyUp)
        {
            // The auto-repeat and release of a hotkey key whose press ran the hotkey: swallow them,
            // or holding the hotkey would toggle pause or cycle clients on every repeat.
            if (!down)
                _suppressKeyUp = 0;
            return true;
        }

        if (down && (vk is VK_ESCAPE or VK_LEFT or VK_RIGHT or VK_S || HotkeyNumber(vk) != 0) && HotkeyModifiersHeld())
        {
            HandleHotkey(vk);
            return true;
        }

        // Volume and media keys can stay here (the speakers are on this computer); their release still follows their press.
        var remote = _remote && !(_mediaKeysHere && KeyRouter.IsMediaKey(vk));
        var target = down ? _router.Down(vk, remote) : _router.Up(vk, remote);
        if (target == KeyTarget.Local)
            return false;

        // AltGr arrives as a fake LCtrl (scan code | 0x200) plus RAlt. Only RAlt is forwarded:
        // the client's own layout adds its fake LCtrl if it has AltGr.
        if (target == KeyTarget.Remote && (info->scanCode & 0x200) == 0)
        {
            _connections.TrySendInput(_target, new KeyMessage(
                (ushort)vk, (ushort)(info->scanCode & 0xFF), Up: !down, Extended: (info->flags & LLKHF_EXTENDED) != 0));
        }

        return true;
    }

    private void HandleHotkey(uint vk)
    {
        _ = vk switch
        {
            VK_RIGHT => PostThreadMessageW(_threadId, WM_APP_NEXT, 0, 0),
            VK_LEFT => PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)LeaveReason.Hotkey, 0),
            VK_S => PostThreadMessageW(_threadId, WM_APP_PAUSE, 2, 0),
            VK_ESCAPE => PostThreadMessageW(_threadId, WM_APP_LEAVE, (nuint)LeaveReason.Emergency, 0),
            _ => PostThreadMessageW(_threadId, WM_APP_JUMP, (nuint)HotkeyNumber(vk), 0),
        };
        _suppressKeyUp = vk;

        // The hotkey's arrow/Esc is swallowed, so wherever the modifiers went, they'd look as if they
        // were pressed alone, which opens the Alt menu or switches the input language when released.
        // Tap the mask key there: on the client via the connection, or here via the message loop.
        if (_remote)
        {
            _connections.TrySendInput(_target, new KeyMessage(VK_MASK, 0, Up: false, Extended: false));
            _connections.TrySendInput(_target, new KeyMessage(VK_MASK, 0, Up: true, Extended: false));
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
    /// Local mode: watches for a push against an edge that leads to a reachable client. pt is the
    /// requested position, which lies past the screen while the user pushes against its edge (the
    /// cursor itself stays on the last pixel). Returns true to suppress the triggering event.
    /// </summary>
    private bool OnLocalMove(MSLLHOOKSTRUCT* info)
    {
        if (_localButtons != 0 || _paused || _guardBlocked)
        {
            ResetPush(); // no switching while dragging, paused, or with a game in front
            return false;
        }

        var contact = ScreenLayout.FindEdge(_links, _selfId, _localMonitors, info->pt.X, info->pt.Y, _cornerSize, _screensOf, out var link);
        if (!DwellOn(contact, link.Edge, info->time))
            return false;

        var (x, y) = ScreenManager.Clamp(_localMonitors, info->pt.X, info->pt.Y);
        _edgePoint = new POINT { X = x, Y = y };
        RequestEdgeCrossing(link);
        return true;
    }

    /// <summary>
    /// Remote mode: the cursor stays parked; pt is where it would have gone (after pointer
    /// acceleration). The delta drives the virtual cursor, whose requested position is routed
    /// through the layout: to another client or back to this computer.
    /// </summary>
    private void OnRemoteMove(MSLLHOOKSTRUCT* info)
    {
        // Relative to where the parked cursor really is. Usually the park point, but a display
        // change or an app calling SetCursorPos can move it, and a delta from the old park point
        // would then push the virtual cursor further on every event.
        GetCursorPos(out var parked);
        var dx = info->pt.X - parked.X;
        var dy = info->pt.Y - parked.Y;
        if ((dx | dy) == 0)
            return;

        // The client's pointer speed. The edge test uses the scaled delta too, or at least one pixel of push.
        var (sx, sy) = _pointerScale.Scale(dx, dy);
        var cursor = _cursor!;
        var (requestedX, requestedY) = (cursor.X + MotionScaler.PushDelta(dx, sx), cursor.Y + MotionScaler.PushDelta(dy, sy));
        if ((sx | sy) != 0 && cursor.Move(sx, sy))
            _connections.TrySendInput(_target, new MouseMoveMessage(cursor.X, cursor.Y));

        if (_remoteButtons != 0)
        {
            ResetPush();
            return;
        }

        var contact = ScreenLayout.FindEdge(_links, _target, _targetMonitors, requestedX, requestedY, _cornerSize, _screensOf, out var link);
        if (DwellOn(contact, link.Edge, info->time))
            RequestEdgeCrossing(link);
    }

    /// <summary>
    /// The dwell timer, restarted when the push moves to a different edge, then the switch condition: a push
    /// counts only while its key is held (tracked here, so it works while keys are suppressed too), or the
    /// gate waits for a second push.
    /// </summary>
    private bool DwellOn(EdgeContact contact, ScreenEdge edge, uint time)
    {
        if (contact != EdgeContact.None && edge != _pushEdge)
        {
            ResetPush();
            _pushEdge = edge;
        }

        if (contact == EdgeContact.Pushing && !_gate.KeyAllows(
                (_modifiers & (ModLeftCtrl | ModRightCtrl)) != 0,
                (_modifiers & (ModLeftAlt | ModRightAlt)) != 0,
                (_modifiers & (ModLeftShift | ModRightShift)) != 0))
        {
            _dwell.Reset();
            return false;
        }

        return _gate.Pass(_dwell.Update(contact, time), contact, edge, time);
    }

    /// <summary>Forgets a push in progress, and a first push of a double push.</summary>
    private void ResetPush()
    {
        _dwell.Reset();
        _gate.Reset();
    }

    private void RequestEdgeCrossing(LayoutLink link)
    {
        _switchEdge = link.Edge;
        _switchTarget = link.To;
        _switchOffset = link.Offset;
        PostThreadMessageW(_threadId, WM_APP_EDGE, 0, 0);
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

    /// <summary>A scaled wheel turn; nothing while slowing down hasn't added up to a step yet.</summary>
    private void SendWheel(int delta, bool horizontal)
    {
        if (delta != 0)
            _connections.TrySendInput(_target, new MouseWheelMessage((short)Math.Clamp(delta, short.MinValue, short.MaxValue), horizontal));
    }

    private void ReportFault(Exception ex)
    {
        Interlocked.Exchange(ref _fault, ex);
        PostThreadMessageW(_threadId, WM_APP_FAULT, 0, 0);
    }
}
