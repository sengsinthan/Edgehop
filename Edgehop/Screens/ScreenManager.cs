using System.Runtime.InteropServices;
using Edgehop.Input;
using static Edgehop.Input.NativeMethods;

namespace Edgehop.Screens;

/// <summary>A side of a screen. Also says where the client sits relative to the server.</summary>
public enum ScreenEdge : byte
{
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4,
}

/// <summary>How a cursor position relates to a switch edge.</summary>
public enum EdgeContact : byte
{
    /// <summary>Not on a switch edge (or in a corner dead zone).</summary>
    None,

    /// <summary>On the edge pixel, but not pushing past it (e.g. moving along the edge).</summary>
    OnEdge,

    /// <summary>The requested position is past the edge: the user is pushing against it.</summary>
    Pushing,
}

/// <summary>
/// Screen geometry: monitor queries (physical pixels) and the pure math for clamping, edge
/// detection, mapping between computers and absolute-coordinate normalization.
/// Methods taking spans are allocation-free so the hook callbacks can use them.
/// </summary>
public static unsafe class ScreenManager
{
    /// <summary>This computer's monitors, primary first.</summary>
    public static IReadOnlyList<ScreenRect> GetMonitors()
    {
        var monitors = new List<(ScreenRect Rect, bool Primary)>();
        var handle = GCHandle.Alloc(monitors);
        try
        {
            EnumDisplayMonitors(0, 0, &CollectMonitor, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        if (monitors.Count == 0)
            return [GetPrimaryScreen()];

        return monitors.OrderByDescending(m => m.Primary).Select(m => m.Rect).ToList();
    }

    /// <summary>Bounding box of all monitors.</summary>
    public static ScreenRect GetVirtualScreen() => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));

    /// <summary>The primary monitor; its top-left is always (0,0).</summary>
    public static ScreenRect GetPrimaryScreen() =>
        new(0, 0, Math.Max(1, GetSystemMetrics(SM_CXSCREEN)), Math.Max(1, GetSystemMetrics(SM_CYSCREEN)));

    /// <summary>
    /// Returns (x, y) if it's on a monitor, otherwise the nearest point on any monitor.
    /// Handles non-rectangular layouts (gaps between offset monitors).
    /// </summary>
    public static (int X, int Y) Clamp(ReadOnlySpan<ScreenRect> monitors, int x, int y)
    {
        var best = (X: x, Y: y);
        var bestDistance = long.MaxValue;

        foreach (var m in monitors)
        {
            if (m.Contains(x, y))
                return (x, y);

            var cx = Math.Clamp(x, m.X, m.Right - 1);
            var cy = Math.Clamp(y, m.Y, m.Bottom - 1);
            var distance = (long)(cx - x) * (cx - x) + (long)(cy - y) * (cy - y);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = (cx, cy);
            }
        }

        return best;
    }

    /// <summary>Bounding box of the monitors.</summary>
    public static ScreenRect GetBounds(ReadOnlySpan<ScreenRect> monitors)
    {
        if (monitors.IsEmpty)
            throw new ArgumentException("At least one monitor is required.", nameof(monitors));

        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        foreach (var m in monitors)
        {
            left = Math.Min(left, m.X);
            top = Math.Min(top, m.Y);
            right = Math.Max(right, m.Right);
            bottom = Math.Max(bottom, m.Bottom);
        }

        return new ScreenRect(left, top, right - left, bottom - top);
    }

    public static ScreenEdge Opposite(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        _ => ScreenEdge.Top,
    };

    /// <summary>
    /// Classifies a requested cursor position (which may lie past the screen, as the low-level
    /// mouse hook reports it) against the switch edges on one side of these monitors.
    /// A monitor's side is a switch edge only where no other monitor lies beyond it, and the
    /// <paramref name="cornerSize"/> pixels at each end of a monitor's side are dead zones.
    /// </summary>
    public static EdgeContact GetEdgeContact(ReadOnlySpan<ScreenRect> monitors, ScreenEdge edge, int x, int y, int cornerSize)
    {
        var (cx, cy) = Clamp(monitors, x, y);
        var m = MonitorAt(monitors, cx, cy);

        var (onEdge, along, start, length, beyond) = edge switch
        {
            ScreenEdge.Left => (cx == m.X, cy, m.Y, m.Height, x < cx),
            ScreenEdge.Right => (cx == m.Right - 1, cy, m.Y, m.Height, x > cx),
            ScreenEdge.Top => (cy == m.Y, cx, m.X, m.Width, y < cy),
            _ => (cy == m.Bottom - 1, cx, m.X, m.Width, y > cy),
        };

        if (!onEdge || along < start + cornerSize || along >= start + length - cornerSize)
            return EdgeContact.None;

        foreach (var o in monitors)
        {
            var isBeyond = edge switch
            {
                ScreenEdge.Left => o.Right <= m.X && o.Y <= cy && cy < o.Bottom,
                ScreenEdge.Right => o.X >= m.Right && o.Y <= cy && cy < o.Bottom,
                ScreenEdge.Top => o.Bottom <= m.Y && o.X <= cx && cx < o.Right,
                _ => o.Y >= m.Bottom && o.X <= cx && cx < o.Right,
            };
            if (isBeyond)
                return EdgeContact.None; // another monitor of the same computer continues this way
        }

        return beyond ? EdgeContact.Pushing : EdgeContact.OnEdge;
    }

    /// <summary>
    /// Maps a cursor leaving <paramref name="from"/> through its <paramref name="edge"/> onto
    /// <paramref name="to"/> (the computer beyond that edge), one to one like Windows does between its own
    /// monitors: <paramref name="offset"/> is where <paramref name="to"/>'s origin (the top-left of its
    /// primary monitor) lies along that side, in <paramref name="from"/>'s pixels (<see cref="LayoutLink.Offset"/>).
    /// The result lies <paramref name="inset"/> pixels inside the facing monitor of <paramref name="to"/>.
    /// Where no monitor faces that spot (edge routing never switches there), the nearest point on one is used.
    /// </summary>
    public static (int X, int Y) MapAcrossEdge(
        ReadOnlySpan<ScreenRect> from, ReadOnlySpan<ScreenRect> to, ScreenEdge edge, int x, int y, int offset, int inset)
    {
        var (cx, cy) = Clamp(from, x, y);
        var along = (edge is ScreenEdge.Left or ScreenEdge.Right ? cy : cx) - offset;
        if (TryEnter(to, edge, along, inset, out var tx, out var ty))
            return (tx, ty);

        var b = GetBounds(to);
        (tx, ty) = edge switch
        {
            ScreenEdge.Left => (b.Right - 1, along),
            ScreenEdge.Right => (b.X, along),
            ScreenEdge.Top => (along, b.Bottom - 1),
            _ => (along, b.Y),
        };
        return Clamp(to, tx, ty);
    }

    /// <summary>
    /// Where the cursor enters <paramref name="to"/> after crossing the <paramref name="edge"/> of the computer
    /// before it, at <paramref name="along"/> (y for Left/Right, x for Top/Bottom) in <paramref name="to"/>'s
    /// pixels: on the outermost monitor on the entry side that spans that position, <paramref name="inset"/>
    /// pixels in. False if no monitor spans it: the screens don't touch there. Allocation-free (hook thread).
    /// </summary>
    public static bool TryEnter(ReadOnlySpan<ScreenRect> to, ScreenEdge edge, int along, int inset, out int x, out int y)
    {
        (x, y) = (0, 0);
        var found = false;
        foreach (var m in to)
        {
            var spans = edge is ScreenEdge.Left or ScreenEdge.Right
                ? m.Y <= along && along < m.Bottom
                : m.X <= along && along < m.Right;
            if (!spans)
                continue;

            // Entering through the side facing the computer we came from: Right of it means our left side.
            var (ex, ey) = edge switch
            {
                ScreenEdge.Right => (m.X + Math.Min(inset, m.Width - 1), along),
                ScreenEdge.Left => (m.Right - 1 - Math.Min(inset, m.Width - 1), along),
                ScreenEdge.Bottom => (along, m.Y + Math.Min(inset, m.Height - 1)),
                _ => (along, m.Bottom - 1 - Math.Min(inset, m.Height - 1)),
            };

            var outer = !found || edge switch
            {
                ScreenEdge.Right => ex < x,
                ScreenEdge.Left => ex > x,
                ScreenEdge.Bottom => ey < y,
                _ => ey > y,
            };
            if (outer)
                (x, y, found) = (ex, ey, true);
        }

        return found;
    }

    /// <summary>
    /// Pixel → normalized 0..65535 for <c>MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK</c>.
    /// <c>ceil(p * 65536 / size)</c> lands on pixel p whether Windows maps back by truncating
    /// (<c>n * size / 65536</c>) or rounding, so the cursor can reach every pixel including the edges.
    /// </summary>
    public static int ToAbsolute(int pixel, int origin, int size)
    {
        var p = Math.Clamp(pixel - origin, 0, size - 1);
        var n = ((long)p * 65536 + size - 1) / size;
        return (int)Math.Min(n, 65535);
    }

    private static ScreenRect MonitorAt(ReadOnlySpan<ScreenRect> monitors, int x, int y)
    {
        foreach (var m in monitors)
        {
            if (m.Contains(x, y))
                return m;
        }

        return monitors[0];
    }

    [UnmanagedCallersOnly]
    private static int CollectMonitor(nint monitor, nint hdc, RECT* rect, nint data)
    {
        var monitors = (List<(ScreenRect, bool)>)GCHandle.FromIntPtr(data).Target!;
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(monitor, ref info))
        {
            var r = info.rcMonitor;
            monitors.Add((new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
        }

        return 1; // continue enumeration
    }
}

/// <summary>
/// The server's idea of where the cursor is on the client, in the client's pixels. Fed with
/// relative deltas, clamped to the client's monitors. See dev-plan.md §2.4.
/// </summary>
public sealed class VirtualCursor
{
    private readonly ScreenRect[] _monitors;

    public VirtualCursor(IReadOnlyList<ScreenRect> monitors, int x, int y)
    {
        if (monitors.Count == 0)
            throw new ArgumentException("At least one monitor is required.", nameof(monitors));

        _monitors = [.. monitors];
        (X, Y) = ScreenManager.Clamp(_monitors, x, y);
    }

    public int X { get; private set; }

    public int Y { get; private set; }

    /// <summary>
    /// Moves by a delta; returns whether the position changed. A target on any monitor is taken
    /// as is; otherwise the cursor stops at the edge of the monitor it is on, like Windows does
    /// (it never jumps across a gap to some other monitor). Allocation-free: runs per mouse event.
    /// </summary>
    public bool Move(int dx, int dy)
    {
        var x = X + dx;
        var y = Y + dy;

        if (!IsOnAnyMonitor(x, y))
        {
            var current = CurrentMonitor();
            x = Math.Clamp(x, current.X, current.Right - 1);
            y = Math.Clamp(y, current.Y, current.Bottom - 1);
        }

        if (x == X && y == Y)
            return false;

        X = x;
        Y = y;
        return true;
    }

    private bool IsOnAnyMonitor(int x, int y)
    {
        foreach (var m in _monitors)
        {
            if (m.Contains(x, y))
                return true;
        }

        return false;
    }

    /// <summary>The monitor under the current position (always exists: positions are kept on a monitor).</summary>
    private ScreenRect CurrentMonitor()
    {
        foreach (var m in _monitors)
        {
            if (m.Contains(X, Y))
                return m;
        }

        return _monitors[0];
    }
}

/// <summary>
/// The anti-accidental-switch timer: the user must keep pushing against a switch edge for
/// <see cref="DelayMs"/>. Pushes must be continuous (no gap over <see cref="MaxPushGapMs"/>), so
/// resting on the edge and nudging later doesn't count. Times are event timestamps in ms
/// (wrapping tick counts). Hook-thread only; allocation-free.
/// </summary>
public sealed class EdgeDwell(int delayMs)
{
    public const uint MaxPushGapMs = 100;

    private bool _active;
    private uint _since;
    private uint _lastPush;

    public int DelayMs { get; set; } = delayMs;

    /// <summary>Feeds one mouse event; returns true when the switch should happen.</summary>
    public bool Update(EdgeContact contact, uint timeMs)
    {
        switch (contact)
        {
            case EdgeContact.None:
                _active = false;
                return false;

            case EdgeContact.OnEdge:
                return false; // e.g. moving along the edge: neither starts nor cancels a push

            default:
                if (!_active || timeMs - _lastPush > MaxPushGapMs)
                {
                    _active = true;
                    _since = timeMs;
                }

                _lastPush = timeMs;
                if (timeMs - _since < (uint)Math.Max(0, DelayMs))
                    return false;

                _active = false;
                return true;
        }
    }

    public void Reset() => _active = false;
}

/// <summary>When a push against a switch edge moves control (server setting, dev-plan.md Phase 14).</summary>
public enum EdgeSwitchCondition : byte
{
    /// <summary>A push as long as the switch delay (as before 1.7.0).</summary>
    Push,
    PushWithCtrl,
    PushWithAlt,
    PushWithShift,

    /// <summary>Two pushes on the same edge, the second starting soon after the first.</summary>
    DoublePush,
}

/// <summary>
/// Applies <see cref="EdgeSwitchCondition"/> on top of <see cref="EdgeDwell"/>. With a key: the push counts
/// only while the key is held (the caller resets the dwell otherwise). Double push: the first completed dwell
/// arms the gate instead of switching; a second push on the same edge that starts within
/// <see cref="DoublePushWindowMs"/> of the first one's end switches when its dwell completes. Another edge,
/// a reset (drag, mode change) or a slow second push disarms it. Hook-thread only; allocation-free.
/// </summary>
public sealed class EdgeSwitchGate
{
    public const uint DoublePushWindowMs = 600;

    private bool _armed;
    private uint _armedAt;      // when the first push last completed a dwell
    private ScreenEdge _edge;
    private bool _released;     // the first push ended (not pushing any more)
    private bool _secondStarted;
    private uint _secondStart;

    public EdgeSwitchCondition Condition { get; set; }

    /// <summary>The key the condition needs, if any, is held (always true for Push and DoublePush).</summary>
    public bool KeyAllows(bool ctrl, bool alt, bool shift) => Condition switch
    {
        EdgeSwitchCondition.PushWithCtrl => ctrl,
        EdgeSwitchCondition.PushWithAlt => alt,
        EdgeSwitchCondition.PushWithShift => shift,
        _ => true,
    };

    /// <summary>Feeds one mouse event after the dwell; <paramref name="dwellDone"/> is what <see cref="EdgeDwell.Update"/> returned.</summary>
    public bool Pass(bool dwellDone, EdgeContact contact, ScreenEdge edge, uint timeMs)
    {
        if (Condition != EdgeSwitchCondition.DoublePush)
            return dwellDone;

        if (contact != EdgeContact.Pushing)
        {
            if (_armed)
                _released = true;
            return false;
        }

        if (_armed && _released && !_secondStarted)
        {
            _secondStarted = true;
            _secondStart = timeMs;
        }

        if (!dwellDone)
            return false;

        if (_armed && _secondStarted && edge == _edge && _secondStart - _armedAt <= DoublePushWindowMs)
        {
            Reset();
            return true;
        }

        _armed = true;
        _armedAt = timeMs;
        _edge = edge;
        _released = false;
        _secondStarted = false;
        return false;
    }

    public void Reset()
    {
        _armed = false;
        _released = false;
        _secondStarted = false;
    }
}

/// <summary>
/// Scales mouse or wheel deltas by a per-client factor (dev-plan.md, Phase 10). The fraction left over is carried
/// to the next event, so slow movements aren't lost at speeds below 1 and add up exactly at any speed; a change of
/// direction drops the leftover from the other way. Hook-thread only; allocation-free.
/// </summary>
public sealed class MotionScaler
{
    private double _factor = 1;
    private double _restX;
    private double _restY;

    /// <summary>1 = unchanged. Setting it drops any leftover fraction.</summary>
    public double Factor
    {
        get => _factor;
        set
        {
            _factor = double.IsFinite(value) && value > 0 ? value : 1;
            Reset();
        }
    }

    public (int X, int Y) Scale(int dx, int dy) =>
        _factor == 1 ? (dx, dy) : (Step(dx, ref _restX), Step(dy, ref _restY));

    public void Reset() => _restX = _restY = 0;

    /// <summary>
    /// The delta to test for an edge push: the scaled one, or one pixel in the raw direction when slowing down
    /// rounded a movement to nothing. Otherwise a slow push against a switch edge at speed below 1 would
    /// alternate between pushing and not, and never complete the dwell.
    /// </summary>
    public static int PushDelta(int raw, int scaled) => scaled != 0 ? scaled : Math.Sign(raw);

    private int Step(int delta, ref double rest)
    {
        if (delta == 0)
            return 0;

        if (rest != 0 && Math.Sign(rest) != Math.Sign(delta))
            rest = 0;

        var exact = delta * _factor + rest;
        var whole = (int)Math.Truncate(exact);
        rest = exact - whole;
        return whole;
    }
}
