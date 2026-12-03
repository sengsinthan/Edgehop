using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Edgehop.Config;
using Edgehop.Network;
using Edgehop.Screens;

namespace Edgehop.UI;

/// <summary>
/// Drag-and-drop screen arrangement (server only). Each computer is a rectangle scaled to its
/// screen resolution; a dropped rectangle snaps against the nearest side of another. Rectangles that
/// touch become layout links (<see cref="ScreenLayout.DeriveLinks"/>), saved on Save. Only this
/// computer and connected clients are shown; offline clients keep their saved links where their
/// sides are still free (<see cref="ScreenLayout.KeepHidden"/>).
/// </summary>
public partial class LayoutWindow : Window
{
    private const double LargestTileWidth = 170; // editor units for the widest screen
    private const double SnapDistance = 30;
    private const double MinOverlap = 16;
    private const double Gap = 30;

    // Material UI palette, as in App.xaml.
    private static readonly Brush SelfFill = Frozen("#E3F2FD");
    private static readonly Brush SelfBorder = Frozen("#1976D2");
    private static readonly Brush ConnectedBorder = Frozen("#2E7D32");
    private static readonly Brush MutedText = Frozen("#99000000");
    private static readonly Brush ErrorText = Frozen("#D32F2F");

    private readonly ConfigurationManager _configuration;
    private readonly Guid _selfId;
    private readonly List<LayoutLink> _saved;
    private readonly HashSet<Guid> _shown = [];
    private readonly Dictionary<Guid, string> _names = [];
    private readonly Dictionary<Guid, LayoutTile> _tiles = []; // editor coordinates
    private readonly Dictionary<Guid, Border> _elements = [];
    private List<LayoutLink> _links = [];
    private Vector _offset; // editor coordinates → canvas

    private Guid _dragging;
    private Point _dragStartMouse;
    private LayoutTile _dragStartTile;

    public LayoutWindow(ConfigurationManager configuration, ConnectionManager connections)
    {
        InitializeComponent();
        _configuration = configuration;
        var config = configuration.Config;
        _selfId = config.DeviceId;
        _saved = [.. config.Layout];

        // Screen sizes in pixels: this computer's and each connected client's as reported.
        var pixels = new Dictionary<Guid, (double Width, double Height)>();
        var status = new Dictionary<Guid, (string Text, Brush Fill, Brush Border)>();

        var local = ScreenManager.GetBounds([.. ScreenManager.GetMonitors()]);
        pixels[_selfId] = (local.Width, local.Height);
        _names[_selfId] = config.DisplayName;
        status[_selfId] = ("This computer", SelfFill, SelfBorder);

        var hidden = 0;
        foreach (var device in config.PairedDevices)
        {
            _names[device.DeviceId] = connections.GetClientName(device.DeviceId) ?? device.Name; // also names hidden ones in messages
            if (connections.GetClientScreens(device.DeviceId) is not { Length: > 0 } screens)
            {
                hidden++;
                continue;
            }

            var bounds = ScreenManager.GetBounds(screens);
            pixels[device.DeviceId] = (bounds.Width, bounds.Height);
            status[device.DeviceId] = ("Connected", Brushes.White, ConnectedBorder);
        }

        _shown.UnionWith(pixels.Keys);
        if (hidden > 0)
        {
            HiddenText.Text = hidden == 1
                ? "1 offline computer isn't shown. It keeps its place unless a screen here takes its side."
                : $"{hidden} offline computers aren't shown. They keep their places unless a screen here takes their side.";
            HiddenText.Visibility = Visibility.Visible;
        }

        var scale = LargestTileWidth / pixels.Values.Max(p => p.Width);
        var sizes = pixels.ToDictionary(p => p.Key, p => (p.Value.Width * scale, p.Value.Height * scale));

        // Placed computers from the saved layout; the rest in a row underneath, apart from each other.
        foreach (var (id, tile) in ScreenLayout.Arrange(config.Layout, _selfId, sizes))
            _tiles[id] = tile;

        var x = _tiles.Values.Min(t => t.X);
        var y = _tiles.Values.Max(t => t.Bottom) + 2 * Gap;
        foreach (var (id, (w, h)) in sizes.Where(s => !_tiles.ContainsKey(s.Key)).OrderBy(s => _names[s.Key], StringComparer.CurrentCultureIgnoreCase))
        {
            _tiles[id] = new LayoutTile(id, x, y, w, h);
            x += w + Gap;
        }

        foreach (var id in _tiles.Keys)
        {
            var (text, fill, border) = status[id];
            var (w, h) = pixels[id];
            AddTile(id, string.Create(CultureInfo.InvariantCulture, $"{w:0} × {h:0}"), text, fill, border);
        }

        UpdateLinks();
    }

    /// <summary>One line per pair of neighbours, e.g. "B is right of this computer · C is below B".</summary>
    public static string Describe(IReadOnlyList<LayoutLink> links, Guid selfId, Func<Guid, string> name)
    {
        var seen = new HashSet<(Guid, Guid)>();
        var parts = new List<string>();
        foreach (var link in links.OrderBy(l => l.From == selfId ? 0 : 1))
        {
            if (!seen.Add((link.From, link.To)) || !seen.Add((link.To, link.From)))
                continue;

            var relation = link.Edge switch
            {
                ScreenEdge.Right => "right of",
                ScreenEdge.Left => "left of",
                ScreenEdge.Top => "above",
                _ => "below",
            };
            parts.Add($"{name(link.To)} is {relation} {name(link.From)}");
        }

        return parts.Count == 0 ? "No screens are next to each other yet: only the hotkeys switch." : string.Join(" · ", parts);
    }

    private string NameForMessages(Guid id) => id == _selfId ? "this computer" : _names.GetValueOrDefault(id, "Unknown");

    private void AddTile(Guid id, string resolution, string state, Brush fill, Brush border)
    {
        var tile = _tiles[id];
        var element = new Border
        {
            Width = tile.Width,
            Height = tile.Height,
            Background = fill,
            BorderBrush = border,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 4, 6, 4),
            Cursor = Cursors.SizeAll,
            ToolTip = $"{_names[id]} · {resolution} · {state}",
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = _names[id], FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = resolution, FontSize = 11, Foreground = MutedText },
                    new TextBlock { Text = state, FontSize = 11, Foreground = MutedText },
                },
            },
        };

        element.MouseLeftButtonDown += (_, e) =>
        {
            _dragging = id;
            _dragStartMouse = e.GetPosition(Board);
            _dragStartTile = _tiles[id];
            Panel.SetZIndex(element, 1);
            element.CaptureMouse();
            e.Handled = true;
        };
        element.MouseMove += (_, e) =>
        {
            if (_dragging != id)
                return;

            var delta = e.GetPosition(Board) - _dragStartMouse;
            _tiles[id] = _dragStartTile with { X = _dragStartTile.X + delta.X, Y = _dragStartTile.Y + delta.Y };
            Position(id);
        };
        element.MouseLeftButtonUp += (_, _) => element.ReleaseMouseCapture();
        element.LostMouseCapture += (_, _) =>
        {
            if (_dragging != id)
                return;

            _dragging = Guid.Empty;
            Panel.SetZIndex(element, 0);
            DropTile(id);
        };

        _elements[id] = element;
        Board.Children.Add(element);
    }

    /// <summary>Snaps against the nearest side; a drop onto another screen goes back where it came from.</summary>
    private void DropTile(Guid id)
    {
        var others = _tiles.Values.Where(t => t.Id != id).ToList();
        var snapped = ScreenLayout.Snap(_tiles[id], others, SnapDistance, MinOverlap);
        if (ScreenLayout.Overlaps(snapped, others))
            snapped = _dragStartTile;

        _tiles[id] = snapped;
        Position(id);
        UpdateLinks();
    }

    private void UpdateLinks()
    {
        _links = ScreenLayout.KeepHidden(_saved, ScreenLayout.DeriveLinks(_tiles.Values.ToList()), _shown);
        var error = ScreenLayout.Validate(_links, NameForMessages);
        MessageText.Text = error ?? Describe(_links, _selfId, NameForMessages);
        MessageText.Foreground = error is null ? MutedText : ErrorText;
        SaveButton.IsEnabled = error is null;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration.SetLayout(_links, NameForMessages) is { } error)
        {
            MessageText.Text = error;
            MessageText.Foreground = ErrorText;
            return;
        }

        DialogResult = true;
    }

    /// <summary>Keeps the arrangement centred in the board.</summary>
    private void Board_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_dragging != Guid.Empty || _tiles.Count == 0)
            return;

        var left = _tiles.Values.Min(t => t.X);
        var top = _tiles.Values.Min(t => t.Y);
        var right = _tiles.Values.Max(t => t.Right);
        var bottom = _tiles.Values.Max(t => t.Bottom);
        _offset = new Vector(Board.ActualWidth / 2 - (left + right) / 2, Board.ActualHeight / 2 - (top + bottom) / 2);

        foreach (var id in _tiles.Keys)
            Position(id);
    }

    private void Position(Guid id)
    {
        var tile = _tiles[id];
        Canvas.SetLeft(_elements[id], tile.X + _offset.X);
        Canvas.SetTop(_elements[id], tile.Y + _offset.Y);
    }

    private static SolidColorBrush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
