using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Edgehop.Logging;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

namespace Edgehop.UI;

/// <summary>
/// Light or dark, as Windows' app mode says (Settings › Personalization › Colors › "Choose your app mode"), and
/// again whenever it changes. Applies the MaterialDesign base theme, the few app colours that need a dark variant
/// (<see cref="WarningBrushKey"/>), and a dark title bar on every window. UI thread only.
/// </summary>
public static partial class AppTheme
{
    /// <summary>Application resource: the orange used for warnings, readable on the current background.</summary>
    public const string WarningBrushKey = "Edgehop.Brush.Warning";

    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int DwmUseImmersiveDarkMode = 20; // DWMWA_USE_IMMERSIVE_DARK_MODE, Windows 10 20H1 and later

    // Material UI's palette: the light theme's colours, and the dark theme's lighter ones.
    private static readonly Color WarningLight = Color.FromRgb(0xE6, 0x51, 0x00);
    private static readonly Color WarningDark = Color.FromRgb(0xFF, 0xB7, 0x4D);
    private static readonly Color PrimaryLight = Color.FromRgb(0x19, 0x76, 0xD2);
    private static readonly Color PrimaryDark = Color.FromRgb(0x90, 0xCA, 0xF9);

    private static bool s_started;

    /// <summary>The theme in use.</summary>
    public static bool IsDark { get; private set; }

    /// <summary>Raised after the theme changed (not on the first apply).</summary>
    public static event Action? Changed;

    /// <summary>Applies the Windows app mode now and follows it from then on. Call once, before the first window.</summary>
    public static void Start()
    {
        if (s_started)
            return;

        s_started = true;
        Apply(ReadWindowsIsDark(), force: true);

        // Every window gets the matching title bar as soon as it has a handle.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window window)
                SetTitleBar(window, IsDark);
        }));
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public static void Stop()
    {
        if (s_started)
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        s_started = false;
    }

    /// <summary>A brush from the current theme (MaterialDesign or <see cref="WarningBrushKey"/>), for colours set in code.</summary>
    public static Brush Brush(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    /// <summary>Windows' app mode: AppsUseLightTheme = 0 means dark. Missing (older Windows) means light.</summary>
    internal static bool IsDarkValue(object? appsUseLightTheme) => appsUseLightTheme is int value && value == 0;

    private static bool ReadWindowsIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return IsDarkValue(key?.GetValue("AppsUseLightTheme"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    // Raised on the SystemEvents thread; the theme belongs to the UI thread.
    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Application.Current?.Dispatcher.InvokeAsync(() => Apply(ReadWindowsIsDark(), force: false));
    }

    private static void Apply(bool dark, bool force)
    {
        if (!force && dark == IsDark)
            return;

        IsDark = dark;
        var palette = new PaletteHelper();
        var theme = palette.GetTheme();
        theme.SetBaseTheme(dark ? BaseTheme.Dark : BaseTheme.Light);
        theme.SetPrimaryColor(dark ? PrimaryDark : PrimaryLight); // a lighter blue keeps icons and links readable on dark cards
        palette.SetTheme(theme);

        var warning = new SolidColorBrush(dark ? WarningDark : WarningLight);
        warning.Freeze();
        Application.Current.Resources[WarningBrushKey] = warning;

        foreach (Window window in Application.Current.Windows)
            SetTitleBar(window, dark);

        if (!force)
        {
            Log.Info($"Windows switched to {(dark ? "dark" : "light")} mode.");
            Changed?.Invoke();
        }
    }

    private static void SetTitleBar(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0)
            return;

        var value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int)); // fails harmlessly on older Windows
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
