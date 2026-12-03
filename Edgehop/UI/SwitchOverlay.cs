using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Edgehop.Screens;
using static Edgehop.Input.NativeMethods;

namespace Edgehop.UI;

/// <summary>
/// Shows where the mouse and keyboard just arrived (dev-plan.md, Phase 9): this computer's name near the
/// cursor for about a second, and optionally a shrinking ring around the cursor. The computer that gets
/// control draws it (the client on Enter, the server when control comes back), so the server's hook never
/// does UI work.
///
/// The windows are click-through (WS_EX_TRANSPARENT), never activated (WS_EX_NOACTIVATE) and not in Alt+Tab
/// (WS_EX_TOOLWINDOW), so typing goes on in the window underneath. They're placed in physical pixels with
/// SetWindowPos, like everything else in this per-monitor DPI aware app. They are the one exception to
/// "every window uses MaterialDesignWindow": a transparent, borderless overlay has no window chrome to style.
/// UI thread only.
/// </summary>
internal sealed class SwitchOverlay
{
    private const double LabelGapDip = 28;      // between the cursor and the label
    private const double RingSizeDip = 160;     // the ring window; the ring itself starts at 2.5 × 56
    private static readonly Color Primary = Color.FromRgb(0x19, 0x76, 0xD2); // Material UI primary, as in App.xaml

    private Window? _label;
    private TextBlock? _labelText;
    private Window? _ring;
    private int _labelShow; // which Show the running animation belongs to: an older one's end mustn't hide a newer label
    private int _ringShow;

    /// <summary>Shows <paramref name="name"/> near (x, y) and/or the ring around it. (x, y) in physical screen pixels.</summary>
    public void Show(string name, int x, int y, bool label, bool ring)
    {
        if (!label && !ring)
            return;

        var monitors = ScreenManager.GetMonitors().ToArray();
        var monitor = MonitorAt(monitors, x, y);
        if (label)
            ShowLabel(name, monitor, x, y);
        if (ring)
            ShowRing(monitor, x, y);
    }

    public void Close()
    {
        _label?.Close();
        _ring?.Close();
        _label = _ring = null;
    }

    private void ShowLabel(string name, ScreenRect monitor, int x, int y)
    {
        if (_label is null)
        {
            _labelText = new TextBlock { Foreground = Brushes.White, FontSize = 22, FontWeight = FontWeights.Medium };
            _label = CreateWindow(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF0, Primary.R, Primary.G, Primary.B)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(20, 10, 20, 10),
                Child = _labelText,
            });
        }

        _labelText!.Text = name;
        var hwnd = PrepareOn(_label, monitor);
        GetWindowRect(hwnd, out var rect);
        var (width, height) = (rect.Right - rect.Left, rect.Bottom - rect.Top);
        var scale = _label.ActualWidth > 0 ? width / _label.ActualWidth : 1; // pixels per DIP on that monitor
        var (left, top) = PlaceLabel(monitor, x, y, width, height, (int)Math.Round(LabelGapDip * scale));
        SetWindowPos(hwnd, HWND_TOPMOST, left, top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        // Fade in, stay, fade out, then hide.
        var show = ++_labelShow;
        var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1300) };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(950))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
        fade.Completed += (_, _) =>
        {
            if (show == _labelShow)
                _label?.Hide();
        };
        _label.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void ShowRing(ScreenRect monitor, int x, int y)
    {
        var scaleTransform = new ScaleTransform(1, 1);
        if (_ring is null)
        {
            var ellipse = new Ellipse
            {
                Width = 56,
                Height = 56,
                Stroke = new SolidColorBrush(Primary),
                StrokeThickness = 3,
                RenderTransformOrigin = new Point(0.5, 0.5),
            };
            _ring = CreateWindow(new Grid { Width = RingSizeDip, Height = RingSizeDip, Children = { ellipse } });
        }

        var ring = (Ellipse)((Grid)_ring.Content).Children[0];
        ring.RenderTransform = scaleTransform;
        var hwnd = PrepareOn(_ring, monitor);
        GetWindowRect(hwnd, out var rect);
        var (width, height) = (rect.Right - rect.Left, rect.Bottom - rect.Top);
        SetWindowPos(hwnd, HWND_TOPMOST, x - width / 2, y - height / 2, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        var show = ++_ringShow;
        var duration = TimeSpan.FromMilliseconds(600);
        var shrink = new DoubleAnimation(2.5, 0.6, duration) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (show == _ringShow)
                _ring?.Hide();
        };
        _ring.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>
    /// Shows the window invisibly on the target monitor and lays it out there, so its size is in that monitor's
    /// DPI before it's measured. Moving a visible window to another monitor is what makes WPF pick up the new DPI.
    /// </summary>
    private static nint PrepareOn(Window window, ScreenRect monitor)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        window.BeginAnimation(UIElement.OpacityProperty, null);
        window.Opacity = 0;
        if (!window.IsVisible)
            window.Show();
        SetWindowPos(hwnd, HWND_TOPMOST, monitor.X, monitor.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        window.UpdateLayout();
        return hwnd;
    }

    private static Window CreateWindow(UIElement content)
    {
        var window = new Window
        {
            Title = "Edgehop",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Focusable = false,
            IsHitTestVisible = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            Content = content,
        };
        if (Application.Current?.TryFindResource("MaterialDesignFont") is FontFamily font)
            window.FontFamily = font;

        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, GetWindowLongPtr(hwnd, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        };
        return window;
    }

    // ---- Pure placement (unit tested) ----

    /// <summary>The monitor containing (x, y), else the one nearest to it.</summary>
    internal static ScreenRect MonitorAt(ScreenRect[] monitors, int x, int y)
    {
        if (monitors.Length == 0)
            return new ScreenRect(0, 0, 1, 1);

        var (cx, cy) = ScreenManager.Clamp(monitors, x, y);
        foreach (var monitor in monitors)
        {
            if (monitor.Contains(cx, cy))
                return monitor;
        }

        return monitors[0];
    }

    /// <summary>
    /// Where the label goes: centred below the cursor, or above it if there's no room below, and always
    /// entirely on the cursor's monitor (as far as it fits).
    /// </summary>
    internal static (int Left, int Top) PlaceLabel(ScreenRect monitor, int x, int y, int width, int height, int gap)
    {
        var left = x - width / 2;
        var top = y + gap;
        if (top + height > monitor.Bottom)
            top = y - gap - height;

        left = Math.Clamp(left, monitor.X, Math.Max(monitor.X, monitor.Right - width));
        top = Math.Clamp(top, monitor.Y, Math.Max(monitor.Y, monitor.Bottom - height));
        return (left, top);
    }
}
