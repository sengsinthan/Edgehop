using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Logging;
using Edgehop.Network;
using Edgehop.Security;
using Edgehop.UI;
using Edgehop.Update;
using Microsoft.Win32;

namespace Edgehop;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Edgehop-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47";
    private const string ShowWindowEventName = @"Local\Edgehop-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47-show";
    private const string FormerInstanceMutexName = @"Local\DeviceShare-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47"; // the app under its former name
    private const int ASFW_ANY = -1;

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWait;
    private CertificateStore? _certificate;
    private ConfigurationManager? _configuration;
    private ConnectionManager? _connections;
    private InputInjector? _injector;
    private DeviceDiscovery? _discovery;
    private InputCapture? _capture;
    private ForegroundWatch? _watch;
    private ClipboardSync? _clipboard;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private Updater? _updater;
    private Version? _announcedUpdate; // the tray balloon appears once per version per session
    private string? _pendingSetup;     // a verified setup to start as the very last step of OnExit
    private readonly SwitchOverlay _overlay = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Started elevated by the firewall warning's Fix button: change the firewall rules for this exe and
        // quit. Before the single-instance check, since the normal copy is running and waiting for it.
        if (FirewallCheck.TryParseFixArguments(e.Args, out var fixProtocol, out var fixPort))
        {
            Shutdown(FirewallCheck.ApplyFix(fixProtocol, fixPort));
            return;
        }

        _singleInstanceMutex =new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            ShowRunningInstance();
            Shutdown();
            return;
        }

        // The former version takes a different lock. Running both would fight over the port, and over the
        // settings folder that is about to move.
        if (Mutex.TryOpenExisting(FormerInstanceMutexName, out var former))
        {
            former.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            MessageBox.Show($"{AppPaths.FormerName}, the previous version of Edgehop, is still running. Exit it from its icon in the notification area, then start Edgehop again.",
                "Edgehop", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var migration = AppPaths.MigrateFromFormerName(); // before anything touches the folders, logging included
        Log.Initialize(AppPaths.LogDirectory);
        Log.Info($"Edgehop starting (v{typeof(App).Assembly.GetName().Version}, {Environment.OSVersion}, .NET {Environment.Version})");
        foreach (var message in migration)
            Log.Info(message);
        RegisterExceptionHandlers();
        ShutdownMode = ShutdownMode.OnExplicitShutdown; // the window hides to the tray; Exit quits

        var configuration = _configuration = new ConfigurationManager(AppPaths.DataDirectory);
        configuration.Load();
        var config = configuration.Config;
        Log.Info($"Device {config.DeviceId} \"{config.DisplayName}\", port {config.Port}");
        Autostart.MigrateFromFormerName();
        Autostart.RepairPath();

        _certificate = CertificateStore.LoadOrCreate(AppPaths.DataDirectory, config.DisplayName);
        _connections = new ConnectionManager(configuration, _certificate);
        _injector = new InputInjector();
        _discovery = new DeviceDiscovery(configuration);
        // Client: follow the paired server when discovery hears it at a new address (Phase 14).
        var discovery = _discovery;
        _connections.DiscoveredServers = () => discovery.Servers;
        discovery.ServersChanged += _connections.OnServersHeard;
        _capture = new InputCapture(_connections, configuration);
        _watch = new ForegroundWatch(configuration, _capture, Dispatcher);
        _clipboard = new ClipboardSync(configuration, _connections, Dispatcher);
        _updater = new Updater(configuration);

        // Client: inject what the server sends; never leave buttons held when the link drops.
        // Server: take control back when the link drops or the session locks.
        _connections.InputReceived += _injector.Handle;
        _connections.PeerDisconnected += OnPeerDisconnected;
        _connections.SessionLockReceived += OnServerLocked;
        _connections.PeerReady += _ => _capture?.Refresh(); // a new client may have been placed in the layout
        _connections.ScreensReceived += _ => _capture?.Refresh(); // the client in control may have new monitors
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        UI.AppTheme.Start(); // light or dark as Windows says, before the first window
        _window = new MainWindow(configuration, _certificate, _connections, _capture, _discovery, _updater, _watch);
        MainWindow = _window;
        _clipboard.Notice += _window.ShowNotice;

        _tray = new TrayIcon(ShowWindow, paused => _capture?.SetPaused(paused), ExitApplication,
            () => TrayIcon.BuildSwitchItems(configuration.Config, _connections.GetReachableClients()),
            number => _capture?.JumpTo(number));
        _window.HiddenToTray += () => _tray?.ShowBalloon("Edgehop is still running",
            "It keeps sharing the mouse and keyboard from here. Right-click the icon to exit.");
        _connections.StatusChanged += _ => Dispatcher.InvokeAsync(UpdateTray);
        _capture.ModeChanged += _ => Dispatcher.InvokeAsync(UpdateTray);

        // Where the mouse and keyboard just arrived: on the client when the server enters it, on the
        // server when control comes back (the cursor is already where it returned to).
        _connections.InputReceived += message =>
        {
            if (message is EnterMessage enter)
                Dispatcher.InvokeAsync(() => ShowArrival(enter.X, enter.Y));
        };
        _capture.ModeChanged += remote =>
        {
            if (!remote)
                Dispatcher.InvokeAsync(() => ShowArrival(null, null));
        };
        _capture.PausedChanged += _ => Dispatcher.InvokeAsync(UpdateTray);
        _updater.OfferChanged += () => Dispatcher.InvokeAsync(OnUpdateOfferChanged);
        _window.InstallUpdateRequested += InstallUpdate;
        _connections.VersionMismatch += () => Dispatcher.InvokeAsync(OnVersionMismatchAsync);
        AnnounceUpgrade();

        // A second start (double-clicking the exe again) brings this window up.
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _showWindowWait = ThreadPool.RegisterWaitForSingleObject(_showWindowEvent,
            (_, _) => Dispatcher.InvokeAsync(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        if (!e.Args.Contains(Autostart.TrayArgument, StringComparer.OrdinalIgnoreCase))
            _window.Show();

        if (config.Role == DeviceRole.Server)
            _capture.Start();
        _connections.Start();
        _discovery.Start(); // server: announce; client: listen for servers
        _clipboard.Start();
        _watch.Start(); // server: no edge switching with a game in front (it idles on a client)
        _updater.Start();
        UpdateTray();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (_window is not null)
            _window.AllowClose = true; // Windows is signing out or shutting down
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            Log.Info("Edgehop exiting");
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            UI.AppTheme.Stop();
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _showWindowWait?.Unregister(null);
            _showWindowEvent?.Dispose();
            _updater?.Dispose();
            _tray?.Dispose();
            _overlay.Close();
            _watch?.Dispose();
            _clipboard?.Dispose();
            _capture?.Stop();
            if (_discovery is not null)
                Task.Run(_discovery.StopAsync).Wait(TimeSpan.FromSeconds(1)); // off the UI thread: no deadlock on its context
            if (_connections is not null && !Task.Run(_connections.StopAsync).Wait(TimeSpan.FromSeconds(3)))
                Log.Warn("Network shutdown timed out.");
            _injector?.ReleaseAll();
            _certificate?.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();

            // After the mutex is gone: setup checks it on start and, when silent, cancels if Edgehop still runs.
            if (_pendingSetup is not null)
                StartSetup(_pendingSetup);
        }

        base.OnExit(e);
    }

    /// <summary>The user confirmed installing a verified setup: exit normally (releasing all input), then start it.</summary>
    private void InstallUpdate(string setupPath)
    {
        Log.Info($"Installing the update {setupPath}; exiting first.");
        _pendingSetup = setupPath;
        ExitApplication();
    }

    /// <summary>Starts the silent setup. It installs over this copy and starts Edgehop again in the tray (installer\Edgehop.iss).</summary>
    private static void StartSetup(string setupPath)
    {
        var log = Path.Combine(AppPaths.LogDirectory, Path.GetFileNameWithoutExtension(setupPath) + ".log");
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setupPath, UpdateChecker.SetupArguments(log))
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(setupPath)!,
            })?.Dispose();
            Log.Info($"Setup started; its log: {log}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Log.Error("Couldn't start the setup. Start Edgehop again and update from the download page.", ex);
        }
    }

    /// <summary>
    /// Client: the server speaks another protocol version. If update checks are on, find out which side
    /// is older: a newer release means this computer should update (the banner offers it), none means the server should.
    /// </summary>
    private async Task OnVersionMismatchAsync()
    {
        if (_updater is null || _window is null || _updater.CurrentVersion is null || _configuration?.Config.CheckForUpdates != true)
            return;

        try
        {
            var release = await _updater.CheckNowAsync();
            _window.ShowNotice(release is not null
                ? $"The server may run a newer Edgehop. Install {release.DisplayVersion} at the top of this window, then connect again."
                : "This computer has the latest Edgehop. Update Edgehop on the server, then connect again.");
        }
        catch (UpdateCheckException ex)
        {
            Log.Info($"Update check after a version mismatch failed: {ex.Message}");
        }
    }

    /// <summary>Another copy is running (maybe only in the tray): ask it to show its window.</summary>
    private static void ShowRunningInstance()
    {
        if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var show))
        {
            using (show)
            {
                AllowSetForegroundWindow(ASFW_ANY); // let it come to the front
                show.Set();
            }

            return;
        }

        MessageBox.Show("Edgehop is already running.", "Edgehop", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowWindow() => _window?.ShowFromTray();

    /// <summary>The switch label and cursor ring, if turned on. (x, y) is where the cursor arrived; null: where it is now.</summary>
    private void ShowArrival(int? x, int? y)
    {
        if (_configuration?.Config is not { } config || !(config.ShowSwitchLabel || config.HighlightCursor))
            return;

        if (x is null || y is null)
        {
            if (!NativeMethods.GetCursorPos(out var cursor))
                return;
            (x, y) = (cursor.X, cursor.Y);
        }

        try
        {
            _overlay.Show(config.DisplayName, x.Value, y.Value, config.ShowSwitchLabel, config.HighlightCursor);
        }
        catch (Exception ex)
        {
            Log.Warn("Couldn't show the switch label.", ex); // cosmetic: an exception escaping here would end the app
        }
    }

    /// <summary>Tray menu Exit: really quit (everything is released in <see cref="OnExit"/>).</summary>
    private void ExitApplication()
    {
        if (_window is not null)
            _window.AllowClose = true;
        Shutdown();
    }

    private void UpdateTray()
    {
        if (_tray is null || _connections is null || _capture is null || _configuration is null)
            return;

        var status = _connections.Status;
        var isServer = _configuration.Config.Role == DeviceRole.Server;
        var remote = isServer && _capture.IsRemote;
        var paused = isServer && _capture.IsPaused;

        var text = paused ? "switching paused"
            : remote ? $"controlling {_capture.RemoteName}"
            : status.State switch
            {
                ConnectionState.Connected => $"connected to {status.PeerName}",
                ConnectionState.Pairing => $"pairing with {status.PeerName}",
                ConnectionState.Listening => "waiting for clients",
                ConnectionState.Connecting or ConnectionState.Reconnecting => "connecting…",
                _ => "not connected",
            };

        _tray.Update(TrayIcon.GetState(status.State, remote, paused), $"Edgehop: {text}", isServer, paused);
    }

    /// <summary>A newer version was found, skipped, or checks were turned off: banner, tray menu, and a balloon once per version.</summary>
    private void OnUpdateOfferChanged()
    {
        var offered = _updater?.Offered;
        _window?.ShowUpdate(offered);
        _tray?.SetUpdate(offered?.DisplayVersion);

        if (offered is not null && offered.Version != _announcedUpdate)
        {
            _announcedUpdate = offered.Version;
            _tray?.ShowBalloon($"Edgehop {offered.DisplayVersion} is available", "Click to see what's new.", ShowWindow);
        }
    }

    /// <summary>Once after an upgrade (by the updater or by hand): "Edgehop was updated to 1.2.0". Remembers this version.</summary>
    private void AnnounceUpgrade()
    {
        if (_updater?.CurrentVersion is not { } current || _configuration is null)
            return;

        var version = current.ToString(3);
        var last = _configuration.Config.LastRunVersion;
        if (last == version)
            return;

        if (UpdateChecker.IsUpgrade(last, current))
        {
            Log.Info($"Updated from {last} to {version}.");
            _tray?.ShowBalloon($"Edgehop was updated to {version}", "Everything is set up as before.");
        }

        _configuration.Update(c => c.LastRunVersion = version);
    }

    private void OnPeerDisconnected(Guid deviceId)
    {
        _injector?.ReleaseAll();
        _capture?.OnClientDisconnected(); // returns control here if that client had it
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _connections?.SendScreenInfo(); // client: the server maps onto the new monitors
        _capture?.Refresh();            // server: new switch edges
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _capture?.ForceLocal(LeaveReason.SessionLocked);

        // Clients whose user turned on "Lock with the server" lock too. Unlocking never travels.
        if (e.Reason == SessionSwitchReason.SessionLock)
            _connections?.SendSessionLock();
    }

    /// <summary>Client, on a network thread: the server locked. Lock here too if this computer's user opted in.</summary>
    private void OnServerLocked()
    {
        if (_configuration?.Config is not { Role: DeviceRole.Client } config)
            return;

        if (!config.LockWithServer)
        {
            Log.Info("The server locked; this computer stays unlocked (\"Lock with the server\" is off).");
            return;
        }

        _injector?.ReleaseAll(); // nothing may stay held behind the lock screen
        if (NativeMethods.LockWorkStation())
            Log.Info("The server locked: locked this computer too.");
        else
            Log.Warn($"Locking this computer failed (error {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>
    /// Before sleep: return control here and release anything injected, since the link won't survive
    /// it. After waking: reconnect right away instead of waiting out the backoff.
    /// </summary>
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                Log.Info("Going to sleep.");
                _capture?.ForceLocal(LeaveReason.Suspended);
                _injector?.ReleaseAll();
                break;
            case PowerModes.Resume:
                Log.Info("Woke up.");
                _connections?.RetryNow();
                _capture?.Refresh(); // monitors may have changed while asleep
                break;
        }
    }

    /// <summary>An address appeared or went away (Wi-Fi joined, cable plugged in, VPN): retry now, list the new addresses.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        _connections?.RetryNow();
        Dispatcher.InvokeAsync(() => _window?.RefreshAddresses());
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        Log.Info($"Network {(e.IsAvailable ? "available" : "unavailable")}.");
        if (e.IsAvailable)
            _connections?.RetryNow();
    }

    private void RegisterExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) => Log.Error("Unhandled UI exception", args.Exception);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error($"Unhandled exception (terminating: {args.IsTerminating})", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
