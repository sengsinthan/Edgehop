using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DeviceShare.Config;
using DeviceShare.Input;
using DeviceShare.Network;
using DeviceShare.Screens;
using DeviceShare.Security;

namespace DeviceShare;

public partial class MainWindow : Window
{
    private static readonly Brush Green = Frozen("#1A7F37");
    private static readonly Brush Amber = Frozen("#BF8700");
    private static readonly Brush Blue = Frozen("#0969DA");
    private static readonly Brush Red = Frozen("#CF222E");
    private static readonly Brush Grey = Frozen("#8C959F");

    private static readonly EdgeChoice[] EdgeChoices =
    [
        new(ScreenEdge.Right, "to the right"),
        new(ScreenEdge.Left, "to the left"),
        new(ScreenEdge.Top, "above"),
        new(ScreenEdge.Bottom, "below"),
    ];

    private readonly ConfigurationManager _configuration;
    private readonly ConnectionManager _connections;
    private readonly InputCapture _capture;
    private readonly DispatcherTimer _clock;
    private readonly bool _initializing;
    private ConnectionStatus _status;
    private DateTime _noticeUntilUtc;

    public MainWindow(ConfigurationManager configuration, CertificateStore certificate, ConnectionManager connections, InputCapture capture)
    {
        _initializing = true;
        InitializeComponent();

        _configuration = configuration;
        _connections = connections;
        _capture = capture;
        var config = configuration.Config;

        NameText.Text = config.DisplayName;
        DeviceIdText.Text = config.DeviceId.ToString();
        FingerprintText.Text = certificate.ShortFingerprint;
        FingerprintText.ToolTip = certificate.Fingerprint;
        ServerRoleRadio.IsChecked = config.Role == DeviceRole.Server;
        ClientRoleRadio.IsChecked = config.Role == DeviceRole.Client;
        ServerAddressBox.Text = config.LastServerAddress ?? "";
        ClientEdgeCombo.ItemsSource = EdgeChoices;
        ClientEdgeCombo.DisplayMemberPath = nameof(EdgeChoice.Text);
        ClientEdgeCombo.SelectedItem = EdgeChoices.FirstOrDefault(c => c.Edge == config.ClientEdge);
        RenderEdgeHint(config.ClientEdge);

        // Copy what the client should type: the bare IP on the default port, otherwise IP:port.
        var portSuffix = config.Port == AppConfig.DefaultPort ? "" : string.Create(CultureInfo.InvariantCulture, $":{config.Port}");
        var addresses = ConnectionManager.GetLocalIPv4Addresses();
        AddressList.ItemsSource = addresses.Select(a => new AddressRow(a.Address + portSuffix, a.InterfaceName)).ToList();
        ListeningText.Text = addresses.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Port {config.Port}. Enter one of these addresses on the other computer:")
            : string.Create(CultureInfo.InvariantCulture, $"Port {config.Port}. No network address found. Check the network connection.");

        _status = connections.Status;
        connections.StatusChanged += status => Dispatcher.InvokeAsync(() => Render(status));
        capture.ModeChanged += _ => Dispatcher.InvokeAsync(() => Render(_status));
        capture.Notice += message => Dispatcher.InvokeAsync(() => ShowNotice(message));

        // Refreshes countdowns (reconnect, pairing window).
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Render(_status), Dispatcher);
        Closed += (_, _) => _clock.Stop();

        Render(_status);
        _initializing = false;
    }

    private void Render(ConnectionStatus status)
    {
        _status = status;
        var now = DateTime.UtcNow;
        var isServer = _configuration.Config.Role == DeviceRole.Server;

        ServerPanel.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;
        ClientPanel.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;

        var (text, color) = status.State switch
        {
            ConnectionState.Connected => ($"Connected to {status.PeerName}{FormatLatency(status.LatencyMs)}", Green),
            ConnectionState.Pairing => ($"Pairing with {status.PeerName}", Blue),
            ConnectionState.Listening => ("Waiting for a client to connect", Amber),
            ConnectionState.Connecting => ("Connecting…", Amber),
            ConnectionState.Reconnecting => ($"Reconnecting in {SecondsUntil(status.RetryAtUtc, now)} s", Amber),
            _ => ("Not connected", status.Message is null ? Grey : Red),
        };
        StatusText.Text = text;
        StatusDot.Fill = color;
        StatusDetailText.Text = status.Message ?? "";
        StatusDetailText.Visibility = string.IsNullOrEmpty(status.Message) ? Visibility.Collapsed : Visibility.Visible;

        // Server: pairing window countdown.
        if (status.PairingWindowUntilUtc is { } until && until > now)
        {
            PairButton.IsEnabled = false;
            PairingWindowText.Text = $"Connect from the other computer now ({until - now:m\\:ss} left)";
        }
        else
        {
            PairButton.IsEnabled = true;
            PairingWindowText.Text = "";
        }

        // Server: where the mouse is, and short-lived notices.
        RemoteModeText.Visibility = _capture.IsRemote ? Visibility.Visible : Visibility.Collapsed;
        RemoteModeText.Text = $"The mouse and keyboard are on {status.PeerName ?? "the other computer"}.";
        NoticeText.Visibility = now < _noticeUntilUtc ? Visibility.Visible : Visibility.Collapsed;

        // Client.
        DisconnectButton.IsEnabled = status.State != ConnectionState.Disconnected;

        // Pairing panel.
        var pairing = status is { State: ConnectionState.Pairing, PairingCode: not null };
        PairingPanel.Visibility = pairing ? Visibility.Visible : Visibility.Collapsed;
        if (pairing)
        {
            PairingTitle.Text = $"Pair with {status.PeerName}";
            PairingCodeText.Text = PairingCode.Format(status.PairingCode!);
            ConfirmPairingButton.IsEnabled = !status.PairingConfirmedLocally;
            PairingWaitingText.Visibility = status.PairingConfirmedLocally ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void Role_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var role = ServerRoleRadio.IsChecked == true ? DeviceRole.Server : DeviceRole.Client;
        if (role == _configuration.Config.Role)
            return;

        ServerRoleRadio.IsEnabled = ClientRoleRadio.IsEnabled = false;
        try
        {
            _capture.Stop();
            await _connections.StopAsync();
            _configuration.Update(c => c.Role = role);
            if (role == DeviceRole.Server)
                _capture.Start(); // clients never install hooks
            _connections.Start();
        }
        finally
        {
            ServerRoleRadio.IsEnabled = ClientRoleRadio.IsEnabled = true;
            Render(_connections.Status);
        }
    }

    private void ClientEdge_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ClientEdgeCombo.SelectedItem is not EdgeChoice choice || choice.Edge == _configuration.Config.ClientEdge)
            return;

        _configuration.Update(c => c.ClientEdge = choice.Edge);
        _capture.Refresh();
        RenderEdgeHint(choice.Edge);
    }

    private void RenderEdgeHint(ScreenEdge edge)
    {
        var (side, back) = edge switch
        {
            ScreenEdge.Left => ("left", "right"),
            ScreenEdge.Right => ("right", "left"),
            ScreenEdge.Top => ("top", "bottom"),
            _ => ("bottom", "top"),
        };
        var config = _configuration.Config;
        EdgeHintText.Text = string.Create(CultureInfo.InvariantCulture,
            $"Push the mouse against the {side} edge of this screen for {config.SwitchDelayMs} ms to move to the other computer, " +
            $"and against its {back} edge to come back. Corners and dragging never switch.");
    }

    private void ShowNotice(string message)
    {
        NoticeText.Text = message;
        _noticeUntilUtc = DateTime.UtcNow.AddSeconds(5);
        Render(_status);
    }

    private void PairButton_Click(object sender, RoutedEventArgs e) => _connections.OpenPairingWindow();

    private async void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AddressRow row } button)
            return;

        try
        {
            Clipboard.SetText(row.Text);
            button.Content = "Copied";
        }
        catch (ExternalException)
        {
            button.Content = "Failed"; // clipboard held open by another app
        }

        button.IsEnabled = false;
        await Task.Delay(1500);
        button.Content = "Copy";
        button.IsEnabled = true;
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        try
        {
            await _connections.ConnectAsync(ServerAddressBox.Text);
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await _connections.StopAsync();

    private void ConfirmPairing_Click(object sender, RoutedEventArgs e) => _connections.ConfirmPairing();

    private void CancelPairing_Click(object sender, RoutedEventArgs e) => _connections.CancelPairing();

    private static string FormatLatency(double? ms) =>
        ms is { } value ? string.Create(CultureInfo.InvariantCulture, $" · {value:0.0} ms") : "";

    private static int SecondsUntil(DateTime? utc, DateTime now) =>
        utc is { } t ? Math.Max(0, (int)Math.Ceiling((t - now).TotalSeconds)) : 0;

    private static SolidColorBrush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>A row in the server's address list. Public so WPF data binding can read it.</summary>
public sealed record AddressRow(string Text, string InterfaceName);

/// <summary>A choice in the "The other computer is" list.</summary>
public sealed record EdgeChoice(ScreenEdge Edge, string Text);
