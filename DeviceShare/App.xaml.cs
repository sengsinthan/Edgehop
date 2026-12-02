using System.Windows;
using System.Windows.Threading;
using DeviceShare.Config;
using DeviceShare.Input;
using Microsoft.Win32;
using DeviceShare.Logging;
using DeviceShare.Network;
using DeviceShare.Security;

namespace DeviceShare;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\DeviceShare-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47";

    private Mutex? _singleInstanceMutex;
    private CertificateStore? _certificate;
    private ConnectionManager? _connections;
    private InputInjector? _injector;
    private DeviceDiscovery? _discovery;
    private InputCapture? _capture;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("DeviceShare is already running.", "DeviceShare", MessageBoxButton.OK, MessageBoxImage.Information);
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        Log.Initialize(AppPaths.LogDirectory);
        Log.Info($"DeviceShare starting (v{typeof(App).Assembly.GetName().Version}, {Environment.OSVersion}, .NET {Environment.Version})");
        RegisterExceptionHandlers();

        var configuration = new ConfigurationManager(AppPaths.DataDirectory);
        configuration.Load();
        var config = configuration.Config;
        Log.Info($"Device {config.DeviceId} \"{config.DisplayName}\", port {config.Port}");

        _certificate = CertificateStore.LoadOrCreate(AppPaths.DataDirectory, config.DisplayName);
        _connections = new ConnectionManager(configuration, _certificate);
        _injector = new InputInjector();
        _discovery = new DeviceDiscovery(configuration);
        _capture = new InputCapture(_connections, configuration);

        // Client: inject what the server sends; never leave buttons held when the link drops.
        // Server: take control back when the link drops or the session locks.
        _connections.InputReceived += _injector.Handle;
        _connections.PeerDisconnected += OnPeerDisconnected;
        _connections.PeerReady += _ => _capture?.Refresh(); // a new client may have been placed in the layout
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        MainWindow = new MainWindow(configuration, _certificate, _connections, _capture, _discovery);
        MainWindow.Show();

        if (config.Role == DeviceRole.Server)
            _capture.Start();
        _connections.Start();
        _discovery.Start(); // server: announce; client: listen for servers
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            Log.Info("DeviceShare exiting");
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _capture?.Stop();
            if (_discovery is not null)
                Task.Run(_discovery.StopAsync).Wait(TimeSpan.FromSeconds(1)); // off the UI thread: no deadlock on its context
            if (_connections is not null && !Task.Run(_connections.StopAsync).Wait(TimeSpan.FromSeconds(3)))
                Log.Warn("Network shutdown timed out.");
            _injector?.ReleaseAll();
            _certificate?.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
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
}
