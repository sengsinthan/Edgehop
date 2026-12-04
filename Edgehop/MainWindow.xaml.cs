using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Network;
using Edgehop.Screens;
using Edgehop.Security;
using Edgehop.UI;
using Edgehop.Update;

namespace Edgehop;

public partial class MainWindow : Window
{
    // Material UI palette (success, warning, primary, error, grey), as in App.xaml.
    private static readonly Brush Green = Frozen("#2E7D32");
    private static readonly Brush Amber = Frozen("#ED6C02");
    private static readonly Brush Blue = Frozen("#1976D2");
    private static readonly Brush Red = Frozen("#D32F2F");
    private static readonly Brush Grey = Frozen("#9E9E9E");

    private readonly ConfigurationManager _configuration;
    private readonly ConnectionManager _connections;
    private readonly InputCapture _capture;
    private readonly DeviceDiscovery _discovery;
    private readonly Updater _updater;
    private readonly ForegroundWatch _watch;
    private readonly DispatcherTimer _clock;
    private bool _initializing;
    private ConnectionStatus _status;

    public MainWindow(ConfigurationManager configuration, CertificateStore certificate, ConnectionManager connections, InputCapture capture,
        DeviceDiscovery discovery, Updater updater, ForegroundWatch watch)
    {
        _initializing = true;
        InitializeComponent();

        _configuration = configuration;
        _connections = connections;
        _capture = capture;
        _discovery = discovery;
        _updater = updater;
        _watch = watch;
        var config = configuration.Config;

        NameText.Text = config.DisplayName;
        DeviceIdText.Text = config.DeviceId.ToString();
        FingerprintText.Text = certificate.ShortFingerprint;
        FingerprintText.ToolTip = certificate.Fingerprint;
        ServerRoleRadio.IsChecked = config.Role == DeviceRole.Server;
        ClientRoleRadio.IsChecked = config.Role == DeviceRole.Client;
        ServerAddressBox.Text = config.LastServerAddress ?? "";
        EdgeHintText.Text = EdgeHint(config);
        EdgeConditionBox.SelectedIndex = (int)config.EdgeSwitchCondition;
        MediaKeysHereCheck.IsChecked = config.MediaKeysStayHere;

        ShareClipboardCheck.IsChecked = config.ShareClipboard;
        ShareClipboardImagesCheck.IsChecked = config.ShareClipboardImages;
        ShareClipboardImagesCheck.IsEnabled = config.ShareClipboard;
        SyncCapsLockCheck.IsChecked = config.SyncCapsLock;
        SyncNumLockCheck.IsChecked = config.SyncNumLock;
        LockWithServerCheck.IsChecked = config.LockWithServer;
        ShowSwitchLabelCheck.IsChecked = config.ShowSwitchLabel;
        HighlightCursorCheck.IsChecked = config.HighlightCursor;
        PauseWhenConfinedCheck.IsChecked = config.PauseWhenCursorConfined;
        PauseInFullScreenCheck.IsChecked = config.PauseInFullScreen;
        NoSwitchAppsBox.Text = string.Join(", ", config.NoSwitchApps);
        AutostartCheck.IsChecked = Autostart.IsEnabled();
        CheckForUpdatesCheck.IsChecked = config.CheckForUpdates;
        VersionText.Text = updater.CurrentVersion is { } version ? $"Version {version.ToString(3)}" : "Development build";
        CheckNowButton.IsEnabled = updater.CurrentVersion is not null;
        ShowUpdate(updater.Offered);
        RefreshAddresses();

        _status = connections.Status;
        connections.StatusChanged += status => Dispatcher.InvokeAsync(() => Render(status));
        capture.ModeChanged += _ => Dispatcher.InvokeAsync(() => Render(_status));
        capture.PausedChanged += _ => Dispatcher.InvokeAsync(() => Render(_status));
        watch.Changed += _ => Render(_status); // raised on the UI thread
        capture.Notice += message => Dispatcher.InvokeAsync(() => ShowNotice(message));
        discovery.ServersChanged += () => Dispatcher.InvokeAsync(() => Render(_status));

        // Refreshes countdowns (reconnect, pairing window).
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Render(_status), Dispatcher);
        _firewallDelay = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => CheckFirewall(), Dispatcher) { IsEnabled = false };
        Closed += (_, _) =>
        {
            _clock.Stop();
            _firewallDelay.Stop();
        };
        CheckFirewall();

        Render(_status);
        _initializing = false;
    }

    /// <summary>When false (the default), closing the window only hides it to the tray.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Raised the first time the window is hidden to the tray instead of closing.</summary>
    public event Action? HiddenToTray;

    /// <summary>Lists this computer's LAN addresses (again after a network change). UI thread.</summary>
    public void RefreshAddresses()
    {
        // Copy what the client should type: the bare IP on the default port, otherwise IP:port.
        var port = _configuration.Config.Port;
        var portSuffix = port == AppConfig.DefaultPort ? "" : string.Create(CultureInfo.InvariantCulture, $":{port}");
        var addresses = ConnectionManager.GetLocalIPv4Addresses();
        AddressList.ItemsSource = addresses.Select(a => new AddressRow(a.Address + portSuffix, a.InterfaceName)).ToList();
        ListeningText.Text = addresses.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Port {port}. Enter one of these addresses on the other computer:")
            : string.Create(CultureInfo.InvariantCulture, $"Port {port}. No network address found. Check the network connection.");

        // The network type (domain, private, public) may have changed with the network. The timer is null while
        // the constructor runs; it checks once itself.
        _firewallDelay?.Stop();
        _firewallDelay?.Start(); // networks change in bursts: check once things settle
    }

    // ---- Firewall warning ----

    private readonly DispatcherTimer _firewallDelay;
    private FirewallResult? _firewall;       // the latest result
    private FirewallResult? _firewallHidden; // the result the user hid: shown again only when it changes
    private int _firewallCheck;              // a newer check's result wins over an older one still running
    private bool _fixingFirewall;

    /// <summary>Checks whether Windows Firewall lets this role's port in (off the UI thread), then shows or hides the warning.</summary>
    private async void CheckFirewall()
    {
        _firewallDelay.Stop();
        var config = _configuration.Config;
        var (protocol, port) = config.Role == DeviceRole.Server
            ? (FirewallProtocol.Tcp, config.Port)
            : (FirewallProtocol.Udp, DeviceDiscovery.DefaultPort); // the client only listens for discovery
        var check = ++_firewallCheck;
        var result = await Task.Run(() => FirewallCheck.Check(protocol, port));
        if (check == _firewallCheck)
            ShowFirewall(result);
    }

    private void ShowFirewall(FirewallResult result)
    {
        _firewall = result;
        var show = result.IsProblem && result != _firewallHidden;
        FirewallPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;

        (FirewallTitle.Text, FirewallDetailText.Text) = FirewallCheck.Describe(result);
        FixFirewallButton.Visibility = result.CanFix ? Visibility.Visible : Visibility.Collapsed;
        FixFirewallButton.IsEnabled = !_fixingFirewall;
        NetworkSettingsButton.Visibility = result.OnPublicNetwork ? Visibility.Visible : Visibility.Collapsed;
        NetworkSettingsButton.Style = (Style)FindResource(result.CanFix ? "MaterialDesignOutlinedButton" : "MaterialDesignRaisedButton");
    }

    /// <summary>Runs this exe again with admin rights (one UAC prompt) to add the rule, then checks again.</summary>
    private async void FixFirewall_Click(object sender, RoutedEventArgs e)
    {
        if (_firewall is not { CanFix: true } result || _fixingFirewall || Environment.ProcessPath is not { } exe)
            return;

        _fixingFirewall = true;
        FixFirewallButton.IsEnabled = false;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, FirewallCheck.FixArguments(result.Protocol, result.Port))
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            if (process is not null)
            {
                await process.WaitForExitAsync();
                Logging.Log.Info($"Firewall fix for {FirewallCheck.RuleName(result.Protocol, result.Port)} ended with exit code {process.ExitCode}.");
                if (process.ExitCode != 0)
                    ShowNotice("The firewall fix didn't work. Allow Edgehop in Windows Security, under Firewall & network protection, \"Allow an app through firewall\".");
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            Logging.Log.Info("Firewall fix cancelled at the Windows permission prompt.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Logging.Log.Warn("Couldn't start the firewall fix.", ex);
            ShowNotice("Couldn't start the firewall fix. See the log for details.");
        }
        finally
        {
            _fixingFirewall = false;
            FixFirewallButton.IsEnabled = true;
        }

        CheckFirewall(); // shows whether it worked
    }

    private const int ErrorCancelled = 1223; // ERROR_CANCELLED: the user said No at the UAC prompt

    private void NetworkSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:network") { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Logging.Log.Warn("Couldn't open the network settings.", ex);
        }
    }

    /// <summary>
    /// Back in this window while the warning shows: look again. Making a network private (or allowing Edgehop in
    /// Windows Security) changes no address, so no network change event says so.
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (FirewallPanel.Visibility == Visibility.Visible && !_fixingFirewall)
        {
            _firewallDelay.Stop();
            _firewallDelay.Start();
        }
    }

    private void HideFirewall_Click(object sender, RoutedEventArgs e)
    {
        _firewallHidden = _firewall;
        FirewallPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Shows a short message in the snackbar for 5 seconds (longer ones queue up). UI thread.</summary>
    public void ShowNotice(string message) =>
        NoticeSnackbar.MessageQueue?.Enqueue(message, null, null, null, promote: false, neverConsiderToBeDuplicate: false, TimeSpan.FromSeconds(5));

    /// <summary>Brings the window back from the tray (or from behind other windows).</summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true; // keep running in the tray; Exit is in the tray menu
            Hide();
            if (!_hiddenOnce)
            {
                _hiddenOnce = true;
                HiddenToTray?.Invoke();
            }
        }

        base.OnClosing(e);
    }

    private bool _hiddenOnce;

    private void Render(ConnectionStatus status)
    {
        _status = status;
        var now = DateTime.UtcNow;
        var isServer = _configuration.Config.Role == DeviceRole.Server;

        ServerPanel.Visibility = AddComputerPanel.Visibility = ShortcutsPanel.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;
        ClientPanel.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;

        // Client: show where it connected, also after following the server to a new address.
        if (!isServer && status.State == ConnectionState.Connected && !ServerAddressBox.IsKeyboardFocusWithin
            && _configuration.Config.LastServerAddress is { } connectedTo)
            ServerAddressBox.Text = connectedTo;

        var (text, color) = status.State switch
        {
            ConnectionState.Connected => ($"Connected to {status.PeerName}{FormatLatency(status.LatencyMs)}", QualityBrush(status.LatencyMs)),
            ConnectionState.Pairing => ($"Pairing with {status.PeerName}", Blue),
            ConnectionState.Listening => ("Waiting for clients to connect", Amber),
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
        RemoteModeText.Text = $"The mouse and keyboard are on {_capture.RemoteName ?? "another computer"}.";
        PausedText.Visibility = _capture.IsPaused ? Visibility.Visible : Visibility.Collapsed;
        GuardText.Visibility = _watch.Reason is not null && !_capture.IsPaused ? Visibility.Visible : Visibility.Collapsed;
        GuardText.Text = $"Switching at the screen edges is paused: {_watch.Reason}. The hotkeys still work.";
        GuardSettingsPanel.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;
        LockKeySettingsPanel.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;
        LockWithServerRow.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.Content = _capture.IsPaused ? "Resume switching" : "Pause switching";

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

        RenderDevices(status, isServer);
    }

    /// <summary>
    /// Server: each paired client (connected / disconnected by you / offline) with Disconnect or
    /// Reconnect and Unpair. Client: servers heard on the network plus paired ones, with Connect and Unpair.
    /// </summary>
    private void RenderDevices(ConnectionStatus status, bool isServer)
    {
        var config = _configuration.Config;
        // Tolerates the same device twice (a paired device claiming another's ID): a throw here would end the app.
        var connected = status.ConnectedPeers.DistinctBy(p => p.DeviceId).ToDictionary(p => p.DeviceId);
        List<DeviceRow> rows;

        if (isServer)
        {
            DevicesHeading.Text = "Paired computers";
            DevicesEmptyText.Text = "No paired computers yet. Click \"Pair new device\", then connect from the other computer.";
            // Numbered as Ctrl+Alt+Shift+1…8 counts them (AppConfig.NumberedClients).
            rows = config.NumberedClients()
                .Select((d, index) =>
                {
                    var number = index < AppConfig.MaxHotkeyNumber ? (index + 1).ToString(CultureInfo.InvariantCulture) : "";
                    var speeds = SpeedText(d);
                    if (connected.TryGetValue(d.DeviceId, out var peer))
                        return new DeviceRow(d.DeviceId, peer.Name, $"Connected · {peer.Address}{FormatLatency(peer.LatencyMs)}{speeds}", QualityBrush(peer.LatencyMs), "Disconnect", true, true, null, number, CanTune: true);
                    if (_connections.IsBlocked(d.DeviceId))
                        return new DeviceRow(d.DeviceId, d.Name, "Disconnected by you. It reconnects when you allow it.", Red, "Reconnect", true, true, null, number, CanTune: true);
                    return new DeviceRow(d.DeviceId, d.Name, (d.LastAddress is null ? "Offline" : $"Offline · last seen at {d.LastAddress}") + speeds,
                        Grey, "", false, true, null, number, CanTune: true, CanWake: d.MacAddress is not null);
                })
                .ToList();
            LayoutSummaryText.Text = UI.LayoutWindow.Describe(config.Layout, config.DeviceId, NameOf);
        }
        else
        {
            DevicesHeading.Text = "Servers";
            DevicesEmptyText.Text = "Looking for servers on this network… Make sure Edgehop runs as server on the other computer.";
            var discovered = _discovery.Servers.ToDictionary(s => s.DeviceId);
            var ids = discovered.Keys.Union(config.PairedDevices.Select(d => d.DeviceId)).ToList();
            rows = ids
                .Select(id =>
                {
                    var paired = config.PairedDevices.Find(d => d.DeviceId == id);
                    discovered.TryGetValue(id, out var heard);
                    var name = heard?.Name ?? paired?.Name ?? "Unknown";
                    var address = heard is not null
                        ? heard.Port == AppConfig.DefaultPort ? heard.Address : string.Create(CultureInfo.InvariantCulture, $"{heard.Address}:{heard.Port}")
                        : paired?.LastAddress;
                    var pairedText = paired is null ? "not paired yet" : "paired";

                    if (connected.ContainsKey(id))
                        return new DeviceRow(id, name, $"Connected · {address}{FormatLatency(connected[id].LatencyMs)}", QualityBrush(connected[id].LatencyMs), "Connected", false, true, address);
                    if (heard is not null)
                        return new DeviceRow(id, name, $"On this network · {address} · {pairedText}", Blue, "Connect", true, paired is not null, address);
                    return new DeviceRow(id, name, address is null ? "Not found on this network" : $"Not found on this network · last at {address}",
                        Grey, "Connect", address is not null, true, address, CanWake: paired?.MacAddress is not null);
                })
                .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        DevicesEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Rebuild only on change: recreating the buttons every second would swallow clicks.
        if (DeviceList.ItemsSource is not IEnumerable<DeviceRow> old || !old.SequenceEqual(rows))
            DeviceList.ItemsSource = rows;
    }

    /// <summary>" · pointer 1.5×, scroll 2.0×" for speeds other than 1, else "".</summary>
    private static string SpeedText(PairedDevice device)
    {
        var parts = new List<string>(2);
        if (device.PointerSpeed != 1)
            parts.Add($"pointer {UI.SpeedWindow.Format(device.PointerSpeed)}");
        if (device.WheelSpeed != 1)
            parts.Add($"scroll {UI.SpeedWindow.Format(device.WheelSpeed)}");
        return parts.Count == 0 ? "" : " · " + string.Join(", ", parts);
    }

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row })
            return;

        new UI.SpeedWindow(_configuration, _capture, row.DeviceId) { Owner = this }.ShowDialog();
        Render(_status);
    }

    private async void Wake_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row } button)
            return;

        var device = _configuration.Config.PairedDevices.Find(d => d.DeviceId == row.DeviceId);
        button.IsEnabled = false;
        var error = await WakeOnLan.SendAsync(device?.MacAddress, device?.WakeBroadcast);
        ShowNotice(error ?? $"Wake-up signal sent to {row.Name}. It connects once it's on and Edgehop runs there (after sign-in, if it was shut down).");
        await Task.Delay(3000); // don't flood it with repeated clicks
        button.IsEnabled = true;
    }

    /// <summary>How switching at the edges works, with the delay and the condition from the settings.</summary>
    internal static string EdgeHint(AppConfig config)
    {
        var how = config.EdgeSwitchCondition switch
        {
            EdgeSwitchCondition.PushWithCtrl => "Hold Ctrl and push",
            EdgeSwitchCondition.PushWithAlt => "Hold Alt and push",
            EdgeSwitchCondition.PushWithShift => "Hold Shift and push",
            EdgeSwitchCondition.DoublePush => "Push twice",
            _ => "Push",
        };
        return string.Create(CultureInfo.InvariantCulture,
            $"{how} the mouse for {config.SwitchDelayMs} ms against a screen edge where another computer sits in the arrangement to move there; do the same across the edge to return. Corners and dragging never switch.");
    }

    private void EdgeCondition_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || EdgeConditionBox.SelectedIndex < 0)
            return;

        var condition = (EdgeSwitchCondition)EdgeConditionBox.SelectedIndex;
        _configuration.Update(c => c.EdgeSwitchCondition = condition);
        EdgeHintText.Text = EdgeHint(_configuration.Config);
        _capture.Refresh(); // the hook thread reads the settings in
    }

    private void MediaKeys_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var here = MediaKeysHereCheck.IsChecked == true;
        _configuration.Update(c => c.MediaKeysStayHere = here);
        _capture.Refresh();
    }

    private void Guard_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var confined = PauseWhenConfinedCheck.IsChecked == true;
        var fullScreen = PauseInFullScreenCheck.IsChecked == true;
        _configuration.Update(c =>
        {
            c.PauseWhenCursorConfined = confined;
            c.PauseInFullScreen = fullScreen;
        });
        _watch.Refresh();
    }

    private void NoSwitchApps_LostFocus(object sender, RoutedEventArgs e)
    {
        var apps = ForegroundWatch.ParseAppList(NoSwitchAppsBox.Text);
        NoSwitchAppsBox.Text = string.Join(", ", apps);
        if (apps.SequenceEqual(_configuration.Config.NoSwitchApps, StringComparer.OrdinalIgnoreCase))
            return;

        _configuration.Update(c => c.NoSwitchApps = apps);
        Logging.Log.Info(apps.Count == 0 ? "No programs block edge switching." : $"Programs that block edge switching: {string.Join(", ", apps)}.");
        _watch.Refresh();
    }

    private string NameOf(Guid id) =>
        id == _configuration.Config.DeviceId ? "this computer" : _configuration.Config.PairedDevices.Find(d => d.DeviceId == id)?.Name ?? "Unknown";

    private void ArrangeScreens_Click(object sender, RoutedEventArgs e)
    {
        var editor = new UI.LayoutWindow(_configuration, _connections) { Owner = this };
        if (editor.ShowDialog() == true)
        {
            _capture.Refresh();
            Render(_status);
        }
    }

    private async void DeviceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row })
            return;

        if (_configuration.Config.Role == DeviceRole.Server)
        {
            if (_connections.IsBlocked(row.DeviceId))
                _connections.ReconnectClient(row.DeviceId);
            else
                _connections.DisconnectClient(row.DeviceId);
        }
        else if (row.Address is not null)
        {
            ServerAddressBox.Text = row.Address;
            await _connections.ConnectAsync(row.Address);
        }

        Render(_connections.Status);
    }

    private async void Unpair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row })
            return;

        var answer = MessageBox.Show(this,
            $"Unpair {row.Name}? It can't connect again until you pair it again (with a new code on both computers).",
            "Unpair", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        await _connections.UnpairAsync(row.DeviceId);
        _capture.Refresh();
        Render(_connections.Status);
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
            await _discovery.StopAsync();
            await _connections.StopAsync();
            _configuration.Update(c => c.Role = role);
            if (role == DeviceRole.Server)
                _capture.Start(); // clients never install hooks
            _connections.Start();
            _discovery.Start();
        }
        finally
        {
            ServerRoleRadio.IsEnabled = ClientRoleRadio.IsEnabled = true;
            Render(_connections.Status);
            CheckFirewall(); // the other role needs another port
        }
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

    private void PauseButton_Click(object sender, RoutedEventArgs e) => _capture.SetPaused(!_capture.IsPaused);

    private void ShareClipboard_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var share = ShareClipboardCheck.IsChecked == true;
        var images = ShareClipboardImagesCheck.IsChecked == true;
        ShareClipboardImagesCheck.IsEnabled = share;
        _configuration.Update(c =>
        {
            c.ShareClipboard = share;
            c.ShareClipboardImages = images;
        });
        Logging.Log.Info($"Clipboard sharing {(share ? "on" : "off")}, images {(images ? "included" : "not included")}.");
    }

    private void LockKeys_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var caps = SyncCapsLockCheck.IsChecked == true;
        var num = SyncNumLockCheck.IsChecked == true;
        _configuration.Update(c =>
        {
            c.SyncCapsLock = caps;
            c.SyncNumLock = num;
        });
        _capture.Refresh(); // the hook thread reads the settings in
    }

    private void LockWithServer_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var lockWithServer = LockWithServerCheck.IsChecked == true;
        _configuration.Update(c => c.LockWithServer = lockWithServer);
        Logging.Log.Info($"Lock with the server {(lockWithServer ? "on" : "off")}.");
    }

    private void SwitchLabel_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        var label = ShowSwitchLabelCheck.IsChecked == true;
        var ring = HighlightCursorCheck.IsChecked == true;
        _configuration.Update(c =>
        {
            c.ShowSwitchLabel = label;
            c.HighlightCursor = ring;
        });
    }

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;

        if (Autostart.SetEnabled(AutostartCheck.IsChecked == true) is { } error)
            ShowNotice(error);

        _initializing = true; // show what the registry really says, without re-entering
        AutostartCheck.IsChecked = Autostart.IsEnabled();
        _initializing = false;
    }

    /// <summary>Raised with a verified setup's path once the user confirms installing it.</summary>
    public event Action<string>? InstallUpdateRequested;

    /// <summary>Shows the update banner for a newer release, or hides it (null). UI thread.</summary>
    public void ShowUpdate(ReleaseInfo? release)
    {
        if (_downloading is not null)
            return; // keep the banner as it is while a download runs; it ends with its own result

        _offered = release;
        UpdatePanel.Visibility = release is null ? Visibility.Collapsed : Visibility.Visible;
        if (release is null)
            return;

        var whyNot = _updater.WhyNotInstallable(release);
        UpdateTitle.Text = $"Edgehop {release.DisplayVersion} is available";
        UpdateDetailText.Text = whyNot is null
            ? $"You have {_updater.CurrentVersion?.ToString(3)}. Install downloads and checks the update, then Edgehop restarts in the notification area. The download page has what's new."
            : $"You have {_updater.CurrentVersion?.ToString(3)}. {whyNot} The download page has what's new and the setup: close Edgehop from its tray icon before you run it.";
        InstallUpdateButton.Visibility = whyNot is null ? Visibility.Visible : Visibility.Collapsed;
        OpenUpdatePageButton.Content = whyNot is null ? "What's new" : "Open download page";
        OpenUpdatePageButton.Style = (Style)FindResource(whyNot is null ? "MaterialDesignOutlinedButton" : "MaterialDesignRaisedButton");
        UpdateErrorText.Visibility = Visibility.Collapsed;
    }

    private ReleaseInfo? _offered;
    private CancellationTokenSource? _downloading;

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_offered is not { } release || _downloading is not null)
            return;

        using var cancel = _downloading = new CancellationTokenSource();
        SetDownloading(true);
        UpdateErrorText.Text = "";
        UpdateErrorText.Visibility = Visibility.Collapsed;
        var progress = new Progress<double>(p =>
        {
            UpdateProgress.Value = p;
            UpdateProgressText.Text = string.Create(CultureInfo.CurrentCulture, $"Downloading… {p:P0}");
        });

        string? setup = null;
        try
        {
            setup = await _updater.DownloadAsync(release, progress, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // cancelled: back to the offer
        }
        catch (UpdateCheckException ex)
        {
            UpdateErrorText.Text = ex.Message;
        }
        finally
        {
            _downloading = null;
            SetDownloading(false);
            ShowUpdate(_updater.Offered ?? release); // hides the error text; show it again if there is one
            UpdateErrorText.Visibility = UpdateErrorText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (setup is null)
            return;

        var server = _configuration.Config.Role == DeviceRole.Server
            ? "\n\nThe other computers lose the mouse and keyboard until Edgehop is back, usually in under a minute."
            : "";
        var answer = MessageBox.Show(this,
            $"Install Edgehop {release.DisplayVersion} now? Edgehop closes, installs the update and starts again in the notification area.{server}",
            "Install update", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes)
            InstallUpdateRequested?.Invoke(setup);
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => _downloading?.Cancel();

    private void SetDownloading(bool downloading)
    {
        UpdateProgressPanel.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Value = 0;
        UpdateProgressText.Text = "Checking the update's signature…";
        CancelUpdateButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.IsEnabled = SkipUpdateButton.IsEnabled = !downloading;
    }

    private void OpenUpdatePage_Click(object sender, RoutedEventArgs e)
    {
        if (_offered is null)
            return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_offered.Page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Logging.Log.Warn("Couldn't open the download page.", ex);
            ShowNotice($"Couldn't open the browser. The download page is {_offered.Page.AbsoluteUri}");
        }
    }

    private void SkipUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_offered is not null)
            _updater.Skip(_offered);
    }

    private void CheckForUpdates_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initializing)
            _updater.SetEnabled(CheckForUpdatesCheck.IsChecked == true);
    }

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        CheckNowButton.IsEnabled = false;
        CheckResultText.Visibility = Visibility.Visible;
        CheckResultText.Text = "Checking…";
        try
        {
            var release = await _updater.CheckNowAsync();
            CheckResultText.Text = release is null
                ? "Edgehop is up to date."
                : $"Edgehop {release.DisplayVersion} is available. See the top of this window.";
        }
        catch (UpdateCheckException ex)
        {
            CheckResultText.Text = ex.Message;
        }
        finally
        {
            CheckNowButton.IsEnabled = true;
        }
    }

    /// <summary>Collects the support report (the firewall and the log off the UI thread) and copies it.</summary>
    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        CopyDiagnosticsButton.IsEnabled = false;
        try
        {
            var config = _configuration.Config;
            var status = _connections.Status;
            var isServer = config.Role == DeviceRole.Server;
            var peers = new DiagnosticsPeers(
                status,
                isServer ? _connections.GetReachableClients() : [],
                config.PairedDevices.Where(d => _connections.IsBlocked(d.DeviceId)).Select(d => d.DeviceId).ToList(),
                isServer
                    ? config.PairedDevices.Select(d => (d.DeviceId, Screens: _connections.GetClientScreens(d.DeviceId)))
                        .Where(x => x.Screens is not null).ToDictionary(x => x.DeviceId, x => x.Screens!)
                    : new Dictionary<Guid, ScreenRect[]>());
            var remote = isServer && _capture.IsRemote;
            var paused = isServer && _capture.IsPaused;
            var guard = isServer ? _watch.Reason : null;
            var version = _updater.CurrentVersion;

            // The firewall check reads every rule through COM, and the log can be long: both off the UI thread.
            var (firewall, active, log) = await Task.Run(() =>
            {
                var snapshot = FirewallCheck.Read();
                var protocol = isServer ? FirewallProtocol.Tcp : FirewallProtocol.Udp;
                var port = isServer ? config.Port : DeviceDiscovery.DefaultPort;
                var result = snapshot is not null && Environment.ProcessPath is { } exe ? FirewallCheck.Evaluate(snapshot, exe, protocol, port) : null;
                return (result, snapshot?.Active ?? FirewallProfiles.None, UI.Diagnostics.Section("Log (end of today's)", () => UI.Diagnostics.LogLinesOf(Logging.Log.CurrentFile)));
            });

            DiagnosticsSection[] sections =
            [
                UI.Diagnostics.Section("Edgehop", () => UI.Diagnostics.EdgehopLines(version, Environment.ProcessPath, Environment.IsPrivilegedProcess, Autostart.IsEnabled())),
                UI.Diagnostics.Section("Windows", () => UI.Diagnostics.WindowsLines(Environment.OSVersion.Version, Environment.Version, NativeMethods.IsPerMonitorV2Aware())),
                UI.Diagnostics.Section("Network", () => UI.Diagnostics.NetworkLines(config, status, firewall, active, ConnectionManager.GetLocalIPv4Addresses())),
                UI.Diagnostics.Section("Computers", () => UI.Diagnostics.ComputerLines(config, peers)),
                UI.Diagnostics.Section("Screens", () => UI.Diagnostics.ScreenLines(config, ScreenManager.GetMonitors(), peers)),
                UI.Diagnostics.Section("Settings", () => UI.Diagnostics.SettingsLines(config, remote, paused, guard)),
                log,
            ];

            Clipboard.SetDataObject(UI.Diagnostics.Format(DateTime.Now, sections), copy: true);
            Logging.Log.Info("Diagnostics copied to the clipboard.");
            ShowNotice("Diagnostics copied. They include computer names and local network addresses, but no keys or clipboard contents.");
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            Logging.Log.Warn("Copying the diagnostics failed", ex);
            ShowNotice("Couldn't copy the diagnostics: another program is using the clipboard. Try again.");
        }
        finally
        {
            CopyDiagnosticsButton.IsEnabled = true;
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            Logging.Log.Warn("Opening the log folder failed", ex);
            ShowNotice($"Couldn't open the log folder. It's at {AppPaths.LogDirectory}.");
        }
    }

    /// <summary>" · 1.2 ms, good", or "" until the first round trip.</summary>
    private static string FormatLatency(double? ms) =>
        Latency.Describe(ms) is { Length: > 0 } text ? " · " + text : "";

    private static Brush QualityBrush(double? ms) => Latency.Classify(ms) switch
    {
        LatencyQuality.Fair => Amber,
        LatencyQuality.Poor => Red,
        _ => Green,
    };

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

/// <summary>A row in the device list. Public so WPF data binding can read it.</summary>
public sealed record DeviceRow(
    Guid DeviceId, string Name, string Detail, Brush StatusBrush, string ActionText, bool ActionEnabled, bool CanUnpair, string? Address, string Number = "",
    bool CanTune = false, bool CanWake = false)
{
    public Visibility SpeedVisibility => CanTune ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WakeVisibility => CanWake ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NumberVisibility => Number.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Without a hotkey number (servers, or a ninth client), a monitor icon takes its place.</summary>
    public Visibility NoNumberVisibility => Number.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

    public string? NumberToolTip => Number.Length > 0 ? $"Ctrl+Alt+Shift+{Number} moves the mouse and keyboard here" : null;

    public Visibility ActionVisibility => ActionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnpairVisibility => CanUnpair ? Visibility.Visible : Visibility.Collapsed;
}
