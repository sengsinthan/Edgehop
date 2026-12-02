using System.Runtime.InteropServices;
using DeviceShare.Input;
using static DeviceShare.Input.NativeMethods;

namespace DeviceShare.Screens;

/// <summary>
/// Screen geometry: monitor queries (physical pixels) and the pure math for clamping and
/// absolute-coordinate normalization. Layout and edge detection join in Phase 4.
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
    public static (int X, int Y) Clamp(IReadOnlyList<ScreenRect> monitors, int x, int y)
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
