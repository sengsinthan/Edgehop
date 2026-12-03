using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Edgehop.Config;
using Edgehop.Logging;
using Edgehop.Screens;
using static Edgehop.Input.NativeMethods;

namespace Edgehop.Input;

/// <summary>What <see cref="ForegroundWatch"/> sees of the program in front.</summary>
/// <param name="ExeName">"game.exe", or null if it can't be read.</param>
/// <param name="Window">The foreground window's rectangle; null if there is none.</param>
/// <param name="Monitor">The monitor that window is on.</param>
/// <param name="Clip">Where the cursor is confined (ClipCursor); the whole virtual screen when it isn't.</param>
/// <param name="OwnProcess">The window is Edgehop's own.</param>
public sealed record ForegroundInfo(
    string? ExeName, string? ClassName, ScreenRect? Window, ScreenRect? Monitor, ScreenRect Clip, ScreenRect VirtualScreen, bool OwnProcess);

/// <summary>
/// Server: pauses switching at the screen edges while a game or full-screen program is in front (dev-plan.md,
/// Phase 10), so a game that confines the cursor doesn't switch by accident. Watches on the UI thread, never in
/// the hook: a foreground-change WinEvent for an immediate answer, plus a 1 s timer, since a program can go full
/// screen or confine the cursor without a focus change. The result goes to the hook thread through
/// <see cref="InputCapture.SetEdgeGuard"/>, which only sets a flag there. Hotkeys always still switch.
/// </summary>
public sealed unsafe class ForegroundWatch : IDisposable
{
    private static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];
    private static ForegroundWatch? s_current; // the WinEvent callback is static (UnmanagedCallersOnly)

    private readonly ConfigurationManager _configuration;
    private readonly InputCapture _capture;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private nint _hook;
    private uint _cachedPid;
    private string? _cachedExe;

    public ForegroundWatch(ConfigurationManager configuration, InputCapture capture, Dispatcher dispatcher)
    {
        _configuration = configuration;
        _capture = capture;
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Evaluate(), dispatcher) { IsEnabled = false };
    }

    /// <summary>Raised on the UI thread when the reason changes (null: edges switch again).</summary>
    public event Action<string?>? Changed;

    /// <summary>Why the edges don't switch right now ("game.exe confines the cursor"), or null.</summary>
    public string? Reason { get; private set; }

    /// <summary>Starts watching. UI thread.</summary>
    public void Start()
    {
        s_current = this;
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, &ForegroundChanged, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (_hook == 0)
            Log.Warn("Could not watch for foreground window changes; checking once a second only.");
        _timer.Start();
        Evaluate();
    }

    /// <summary>Checks again now, e.g. after the settings changed. UI thread.</summary>
    public void Refresh() => Evaluate();

    public void Dispose()
    {
        _timer.Stop();
        if (_hook != 0)
            UnhookWinEvent(_hook);
        _hook = 0;
        if (s_current == this)
            s_current = null;
    }

    /// <summary>Out-of-context, so it runs on the UI thread's message loop. Defers the work; must never throw.</summary>
    [UnmanagedCallersOnly]
    private static void ForegroundChanged(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        try
        {
            if (s_current is { } self)
                self._dispatcher.BeginInvoke(DispatcherPriority.Background, self.Evaluate);
        }
        catch (Exception)
        {
            // an exception escaping here would crash the process; the timer catches up
        }
    }

    private void Evaluate()
    {
        string? reason = null;
        try
        {
            var config = _configuration.Config;
            if (config.Role == DeviceRole.Server)
                reason = Decide(Read(), config.PauseWhenCursorConfined, config.PauseInFullScreen, config.NoSwitchApps);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException)
        {
            Log.Warn("Couldn't check the program in front.", ex);
        }

        if (reason == Reason)
            return;

        Reason = reason;
        _capture.SetEdgeGuard(reason is not null);
        Log.Info(reason is null ? "Switching at the screen edges resumed." : $"Switching at the screen edges paused: {reason}.");
        Changed?.Invoke(reason);
    }

    private ForegroundInfo Read()
    {
        var virtualScreen = ScreenManager.GetVirtualScreen();
        var clip = GetClipCursor(out var c) ? ToRect(c) : virtualScreen;
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
            return new ForegroundInfo(null, null, null, null, clip, virtualScreen, false);

        GetWindowThreadProcessId(hwnd, out var pid);
        var window = GetWindowRect(hwnd, out var w) ? ToRect(w) : (ScreenRect?)null;
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        var monitorHandle = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var monitor = monitorHandle != 0 && GetMonitorInfoW(monitorHandle, ref info) ? ToRect(info.rcMonitor) : (ScreenRect?)null;

        var className = stackalloc char[256];
        var length = GetClassName(hwnd, className, 256);
        return new ForegroundInfo(ExeName(pid), length > 0 ? new string(className, 0, length) : null, window, monitor, clip, virtualScreen,
            pid == (uint)Environment.ProcessId);
    }

    /// <summary>The exe name for a process ID, cached for the last one (the foreground rarely changes).</summary>
    private string? ExeName(uint pid)
    {
        if (pid == _cachedPid)
            return _cachedExe;

        string? name = null;
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid); // works for elevated programs too
        if (process != 0)
        {
            try
            {
                var buffer = stackalloc char[1024];
                var size = 1024u;
                if (QueryFullProcessImageName(process, 0, buffer, ref size))
                    name = Path.GetFileName(new string(buffer, 0, (int)size));
            }
            finally
            {
                CloseHandle(process);
            }
        }

        (_cachedPid, _cachedExe) = (pid, name);
        return name;
    }

    private static ScreenRect ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    // ---- Pure decision (unit tested) ----

    /// <summary>Why the screen edges shouldn't switch with this program in front, or null if they should.</summary>
    public static string? Decide(ForegroundInfo f, bool pauseWhenConfined, bool pauseInFullScreen, IReadOnlyCollection<string> noSwitchApps)
    {
        if (f.OwnProcess)
            return null;

        var name = f.ExeName ?? "The program in front";
        if (pauseWhenConfined && IsConfined(f.Clip, f.VirtualScreen))
            return $"{name} confines the cursor";

        if (f.ExeName is { } exe && noSwitchApps.Any(app => SameExe(app, exe)))
            return $"{exe} is in front";

        if (pauseInFullScreen && f.Window is { } window && f.Monitor is { } monitor && !IsShell(f.ClassName) && Covers(window, monitor))
            return $"{name} is full screen";

        return null;
    }

    /// <summary>The cursor is held inside a smaller area than the whole screen.</summary>
    internal static bool IsConfined(ScreenRect clip, ScreenRect virtualScreen) =>
        clip.X > virtualScreen.X || clip.Y > virtualScreen.Y || clip.Right < virtualScreen.Right || clip.Bottom < virtualScreen.Bottom;

    /// <summary>The window fills its whole monitor (taskbar included), as full-screen programs do.</summary>
    internal static bool Covers(ScreenRect window, ScreenRect monitor) =>
        window.X <= monitor.X && window.Y <= monitor.Y && window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;

    internal static bool IsShell(string? className) =>
        className is not null && ShellClasses.Contains(className, StringComparer.OrdinalIgnoreCase);

    /// <summary>"game", "game.exe" and "GAME.EXE" are the same program.</summary>
    internal static bool SameExe(string listed, string exe) =>
        string.Equals(WithoutExe(listed.Trim()), WithoutExe(exe), StringComparison.OrdinalIgnoreCase);

    private static string WithoutExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    /// <summary>Parses the settings box: names separated by commas, semicolons or new lines (names may contain spaces).</summary>
    public static List<string> ParseAppList(string text) =>
        [.. text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
}
