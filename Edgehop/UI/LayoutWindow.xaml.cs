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
/// Drag-and-drop screen arrangement (server only). Each computer is the bounding box of its monitors,
/// all at one scale, with every monitor drawn in place; a dropped computer snaps against the nearest side
/// of another. Computers that touch become layout links (<see cref="ScreenLayout.DeriveLinks"/>) with the
/// position along the side in pixels, so the cursor crosses where the monitors meet, saved on Save. Only this
/// computer and connected clients are shown; offline clients keep their saved links where their
/// sides are still free (<see cref="ScreenLayout.KeepHidden"/>).
/// </summary>
public partial class LayoutWindow : Window
{
    private const double LargestTileWidth = 170; // editor units for the widest screen
    private const double SnapDistance = 30;
    private const double MinOverlap = 16;
    private const double Gap = 30;

    // Material UI palette, as in App.xaml: the light theme's colours, or the dark theme's lighter ones
    // (UI/AppTheme). Picked when the window opens.
    private static bool Dark => AppTheme.IsDark;
    private static Brush SelfFill => Dark ? Frozen("#1E3A5F") : Frozen("#E3F2FD");
    private static Brush SelfBorder => Dark ? Frozen("#90CAF9") : Frozen("#1976D2");
    private static Brush ConnectedFill => AppTheme.Brush("MaterialDesign.Brush.Card.Background");
    private static Brush ConnectedBorder => Dark ? Frozen("#66BB6A") : Frozen("#2E7D32");
    private static Brush MutedText => AppTheme.Brush("MaterialDesign.Brush.ForegroundLight");
    private static Brush ErrorText => Dark ? Frozen("#F44336") : Frozen("#D32F2F");

    private readonly ConfigurationManager _configuration;
    private readonly Guid _selfId;
    private readonly List<LayoutLink> _saved;
    private readonly HashSet<Guid> _shown = [];
    private readonly Dictionary<Guid, string> _names = [];
    private readonly Dictionary<Guid, ScreenRect[]> _monitors = []; // pixels, each computer's own coordinates
    private readonly Dictionary<Guid, LayoutTile> _tiles = []; // editor coordinates
    private readonly Dictionary<Guid, Border> _elements = [];
    private readonly double _scale; // editor units per pixel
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

        // Monitors in pixels: this computer's and each connected client's as reported.
        var status = new Dictionary<Guid, (string Text, Brush Fill, Brush Border)>();

        _monitors[_selfId] = [.. ScreenManager.GetMonitors()];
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

            _monitors[device.DeviceId] = screens;
            status[device.DeviceId] = ("Connected", ConnectedFill, ConnectedBorder);
        }

        _shown.UnionWith(_monitors.Keys);
        if (hidden > 0)
        {
            HiddenText.Text = hidden == 1
                ? "1 offline computer isn't shown. It keeps its place unless a screen here takes its side."
                : $"{hidden} offline computers aren't shown. They keep their places unless a screen here takes their side.";
            HiddenText.Visibility = Visibility.Visible;
        }

        // One scale for every computer, so pixels compare 1:1 and offsets can be measured in the editor.
        _scale = LargestTileWidth / _monitors.Values.Max(m => ScreenManager.GetBounds(m).Width);
        var shapes = _monitors.ToDictionary(m => m.Key, m =>
        {
            var b = ScreenManager.GetBounds(m.Value);
            return new LayoutTile(m.Key, 0, 0, b.Width * _scale, b.Height * _scale, -b.X * _scale, -b.Y * _scale);
        });

        // Placed computers from the saved layout; the rest in a row underneath, apart from each other.
        foreach (var (id, tile) in ScreenLayout.Arrange(config.Layout, _selfId, shapes, _scale))
            _tiles[id] = tile;

        var x = _tiles.Values.Min(t => t.X);
        var y = _tiles.Values.Max(t => t.Bottom) + 2 * Gap;
        foreach (var (id, shape) in shapes.Where(s => !_tiles.ContainsKey(s.Key)).OrderBy(s => _names[s.Key], StringComparer.CurrentCultureIgnoreCase))
        {
            _tiles[id] = shape with { X = x, Y = y };
            x += shape.Width + Gap;
        }

        foreach (var id in _tiles.Keys)
        {
            var (text, fill, border) = status[id];
            AddTile(id, text, fill, border);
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

    /// <summary>
    /// A computer: each of its monitors drawn where it really is, the name and state on the primary one.
    /// The whole bounding box drags as one piece.
    /// </summary>
    private void AddTile(Guid id, string state, Brush fill, Brush border)
    {
        var tile = _tiles[id];
        var monitors = _monitors[id];
        var bounds = ScreenManager.GetBounds(monitors);
        var resolutions = string.Join(" + ", monitors.Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Width} × {m.Height}")));

        var canvas = new Canvas { Width = tile.Width, Height = tile.Height };
        foreach (var m in monitors)
        {
            var primary = m.X == 0 && m.Y == 0;
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            if (primary)
            {
                content.Children.Add(new TextBlock { Text = _names[id], FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                content.Children.Add(new TextBlock { Text = state, FontSize = 11, Foreground = MutedText, TextTrimming = TextTrimming.CharacterEllipsis });
            }

            content.Children.Add(new TextBlock
            {
                Text = string.Create(CultureInfo.InvariantCulture, $"{m.Width} × {m.Height}"),
                FontSize = 10,
                Foreground = MutedText,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var screen = new Border
            {
                Width = Math.Max(1, m.Width * _scale - 2),
                Height = Math.Max(1, m.Height * _scale - 2),
                Background = fill,
                BorderBrush = border,
                BorderThickness = new Thickness(primary ? 2 : 1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 3, 5, 3),
                ClipToBounds = true,
                Child = content,
            };
            Canvas.SetLeft(screen, (m.X - bounds.X) * _scale + 1); // 1 unit apart, so neighbouring monitors read as two
            Canvas.SetTop(screen, (m.Y - bounds.Y) * _scale + 1);
            canvas.Children.Add(screen);
        }

        var element = new Border
        {
            Width = tile.Width,
            Height = tile.Height,
            Background = Brushes.Transparent, // the gaps between offset monitors drag too
            Cursor = Cursors.SizeAll,
            ToolTip = $"{_names[id]} · {resolutions} · {state}",
            Child = canvas,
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
        _links = ScreenLayout.KeepHidden(_saved, ScreenLayout.DeriveLinks(_tiles.Values.ToList(), _scale), _shown);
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
