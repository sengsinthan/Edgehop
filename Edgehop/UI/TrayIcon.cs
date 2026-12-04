using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using Edgehop.Config;
using Edgehop.Network;
using Forms = System.Windows.Forms;

namespace Edgehop.UI;

/// <summary>What the tray icon shows.</summary>
public enum TrayState
{
    Idle,      // grey: nothing connected
    Connected, // green: connected, the mouse is here
    Remote,    // blue: the mouse and keyboard are on another computer (server)
    Paused,    // amber: switching paused (server)
}

/// <summary>One entry of the tray's Switch to menu: computer <see cref="Number"/>, greyed out while it can't take control.</summary>
public sealed record TraySwitchItem(int Number, string Text, string? Shortcut, bool Enabled);

/// <summary>
/// The notification-area icon: its colour shows the state, double-click opens the window, the menu
/// has Open, Switch to (server), Pause switching (server), a newer version when one is out, and Exit.
/// Closing the window only hides it; Exit quits.
/// </summary>
public sealed partial class TrayIcon : IDisposable
{
    private const int MaxTooltipLength = 127; // NotifyIcon.Text limit

    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _switchItem;
    private readonly Forms.ToolStripMenuItem _pauseItem;
    private readonly Forms.ToolStripMenuItem _updateItem;
    private readonly Dictionary<TrayState, Icon> _icons;
    private readonly Action<bool> _setPaused;
    private Action? _balloonClicked;

    /// <param name="switchItems">The Switch to entries, read each time the menu opens (empty hides it).</param>
    /// <param name="switchTo">Moves control to the computer with that number, like Ctrl+Alt+Shift+N.</param>
    public TrayIcon(Action open, Action<bool> setPaused, Action exit, Func<IReadOnlyList<TraySwitchItem>> switchItems, Action<int> switchTo)
    {
        _setPaused = setPaused;
        _icons = Enum.GetValues<TrayState>().ToDictionary(s => s, CreateIcon);

        _switchItem = new Forms.ToolStripMenuItem("Switch to") { Visible = false };
        _pauseItem = new Forms.ToolStripMenuItem("Pause switching (Ctrl+Alt+Shift+S)");
        _pauseItem.Click += (_, _) => _setPaused(!_pauseItem.Checked);
        _updateItem = new Forms.ToolStripMenuItem { Visible = false };
        _updateItem.Click += (_, _) => open(); // the window's banner has the actions

        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open Edgehop") { Font = new Font(Forms.Control.DefaultFont, FontStyle.Bold) };
        openItem.Click += (_, _) => open();
        var exitItem = new Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => exit();
        menu.Items.AddRange([openItem, _switchItem, _pauseItem, _updateItem, new Forms.ToolStripSeparator(), exitItem]);

        // Built when the menu opens, so computers coming and going are always current.
        menu.Opening += (_, _) => FillSwitchMenu(switchItems(), switchTo);

        _icon = new Forms.NotifyIcon
        {
            Icon = _icons[TrayState.Idle],
            Text = "Edgehop",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                open();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var clicked = _balloonClicked;
            _balloonClicked = null;
            clicked?.Invoke();
        };
        _icon.BalloonTipClosed += (_, _) => _balloonClicked = null;
    }

    public void Update(TrayState state, string tooltip, bool isServer, bool paused)
    {
        _icon.Icon = _icons[state];
        _icon.Text = Truncate(tooltip);
        _pauseItem.Visible = isServer;
        _pauseItem.Checked = paused;
    }

    /// <summary>A notification; <paramref name="clicked"/> runs if the user clicks it.</summary>
    public void ShowBalloon(string title, string text, Action? clicked = null)
    {
        _balloonClicked = clicked;
        _icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.Info);
    }

    /// <summary>Shows "Edgehop 1.2.0 is available…" in the menu, or hides it (null).</summary>
    public void SetUpdate(string? version)
    {
        _updateItem.Visible = version is not null;
        _updateItem.Text = version is null ? "" : $"Edgehop {version} is available…";
    }

    private void FillSwitchMenu(IReadOnlyList<TraySwitchItem> items, Action<int> switchTo)
    {
        foreach (Forms.ToolStripItem old in _switchItem.DropDownItems)
            old.Dispose();
        _switchItem.DropDownItems.Clear();

        foreach (var item in items)
        {
            var number = item.Number;
            var entry = new Forms.ToolStripMenuItem(item.Text) { Enabled = item.Enabled, ShortcutKeyDisplayString = item.Shortcut };
            entry.Click += (_, _) => switchTo(number);
            _switchItem.DropDownItems.Add(entry);
        }

        _switchItem.Visible = items.Count > 0;
    }

    /// <summary>
    /// Server: one entry per paired computer, numbered like the device list and Ctrl+Alt+Shift+1…8
    /// (<see cref="AppConfig.NumberedClients"/>). A computer that can't take control now is greyed out.
    /// Client: none (it has no hooks, so it can't move control).
    /// </summary>
    internal static IReadOnlyList<TraySwitchItem> BuildSwitchItems(AppConfig config, IReadOnlyCollection<Guid> reachable)
    {
        if (config.Role != DeviceRole.Server)
            return [];

        return config.NumberedClients().Select((device, index) =>
        {
            var number = index + 1;
            var online = reachable.Contains(device.DeviceId);
            var name = device.Name.Replace("&", "&&", StringComparison.Ordinal); // & marks a shortcut letter in menus
            return new TraySwitchItem(
                number,
                string.Create(CultureInfo.InvariantCulture, $"{number}  {name}{(online ? "" : " (offline)")}"),
                number <= AppConfig.MaxHotkeyNumber ? string.Create(CultureInfo.InvariantCulture, $"Ctrl+Alt+Shift+{number}") : null,
                online);
        }).ToList();
    }

    public void Dispose()
    {
        _icon.Visible = false; // otherwise a dead icon stays in the tray until the mouse passes over it
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        foreach (var icon in _icons.Values)
        {
            var handle = icon.Handle;
            icon.Dispose();
            DestroyIcon(handle); // Icon.FromHandle doesn't own the handle
        }
    }

    /// <summary>Paused wins over everything; then where the mouse is; then whether anything is connected.</summary>
    internal static TrayState GetState(ConnectionState state, bool remote, bool paused) =>
        paused ? TrayState.Paused
        : remote ? TrayState.Remote
        : state == ConnectionState.Connected ? TrayState.Connected
        : TrayState.Idle;

    internal static string Truncate(string text) =>
        text.Length <= MaxTooltipLength ? text : string.Concat(text.AsSpan(0, MaxTooltipLength - 1), "…");

    /// <summary>
    /// Two overlapping screens in the state's colour. Assets\make-icon.ps1 draws the same picture for the
    /// app icon (Edgehop.ico): change both, then run it.
    /// </summary>
    private static Icon CreateIcon(TrayState state)
    {
        var color = state switch
        {
            // Material UI palette, as in the window.
            TrayState.Connected => Color.FromArgb(0x2E, 0x7D, 0x32),
            TrayState.Remote => Color.FromArgb(0x19, 0x76, 0xD2),
            TrayState.Paused => Color.FromArgb(0xED, 0x6C, 0x02),
            _ => Color.FromArgb(0x75, 0x75, 0x75),
        };

        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var fill = new SolidBrush(color);
            using var screen = new SolidBrush(Color.White);
            using var outline = new Pen(color, 3);

            // Back screen (top left), front screen (bottom right) with its stand.
            g.FillRectangle(fill, 1, 3, 19, 14);
            g.FillRectangle(screen, 4, 6, 13, 8);
            g.FillRectangle(fill, 10, 12, 21, 15);
            g.FillRectangle(screen, 13, 15, 15, 9);
            g.FillRectangle(fill, 18, 27, 5, 3);
            g.DrawLine(outline, 14, 30.5f, 27, 30.5f);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);
}
