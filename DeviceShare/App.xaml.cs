using System.Windows;
using System.Windows.Threading;
using DeviceShare.Config;
using DeviceShare.Logging;
using DeviceShare.Security;

namespace DeviceShare;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\DeviceShare-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47";

    private Mutex? _singleInstanceMutex;
    private CertificateStore? _certificate;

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

        MainWindow = new MainWindow(config, _certificate);
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            Log.Info("DeviceShare exiting");
            _certificate?.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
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
