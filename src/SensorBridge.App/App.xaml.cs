using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SensorBridge.App.Services;
using Serilog;
using SensorBridge.App.ViewModels;
using SensorBridge.App.Views;
using SensorBridge.Core;
using SensorBridge.Core.Audio;
using SensorBridge.Core.Displays;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;
using Wpf.Ui.Appearance;

namespace SensorBridge.App;

public partial class App : Application
{
    private readonly StartupOptions _options;
    private readonly SingleInstance _instance;
    private ServiceProvider? _services;
    private ILogger<App>? _log;
    private MainWindow? _window;
    private bool _quitting;

    public App(StartupOptions options, SingleInstance instance)
    {
        _options = options;
        _instance = instance;
    }

    public static IServiceProvider Services => ((App)Current)._services!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var firstRun = !File.Exists(AppPaths.SettingsFile);
        AppLogging.Configure(SettingsStore.Peek().General.LogLevel);

        _services = ConfigureServices();
        _log = _services.GetRequiredService<ILogger<App>>();
        _log.LogInformation("SensorBridge {Version} starting (elevated: {Elevated}, data: {Data})", AppInfo.Version, Native.IsElevated, AppPaths.DataDirectory);
        // Read before the hardware monitor opens: LibreHardwareMonitor only picks up PawnIO at startup.
        if (PawnIo.Status != PawnIoStatus.Ready)
            _log.LogWarning("PawnIO driver {Status} (installed version: {Version}); CPU temperature and power are unavailable", PawnIo.Status, PawnIo.InstalledVersion?.ToString() ?? "none");
        if (Elevation.LastError is { } elevationError) _log.LogWarning("{Error}", elevationError);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => _log.LogCritical(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        var settings = _services.GetRequiredService<SettingsStore>();
        settings.Load();
        _services.GetRequiredService<RuntimeStateStore>().Load();
        ApplyTheme(settings.Current.General.Theme);
        settings.Changed += (_, args) =>
        {
            AppLogging.Apply(args.New.General.LogLevel);
            if (args.Old.General.Theme != args.New.General.Theme) Dispatcher.Invoke(() => ApplyTheme(args.New.General.Theme));
        };

        // SystemEvents must be subscribed from this (UI) thread so suspend/resume notifications arrive.
        _services.GetRequiredService<PowerEvents>();

        if (settings.Current.Mqtt.Enabled && SingleInstance.LegacyVersionRunning() && !await ConfirmLegacyStoppedAsync())
        {
            Shutdown();
            return;
        }

        var tray = _services.GetRequiredService<TrayIcon>();
        tray.Show();
        _instance.ListenForShowRequests(() => Dispatcher.BeginInvoke(ShowMainWindow));

        var updates = _services.GetRequiredService<UpdateService>();
        updates.RestartRequested += StopServicesAsync;
        updates.Start();

        var host = _services.GetRequiredService<FeatureHost>();
        _ = Task.Run(host.StartAsync);

        if (_options.EnableAutostart) _ = Task.Run(EnableAutostartFromInstaller);

        if (firstRun || (!settings.Current.General.StartMinimized && !_options.Minimized && !_options.FromTask))
            ShowMainWindow();

        var pawnIo = _services.GetRequiredService<PawnIoViewModel>();
        if (pawnIo.ShowBanner && pawnIo.CanInstall && !_options.FromTask)
        {
            ShowMainWindow();
            await pawnIo.PromptAtStartupAsync();
        }
        else if (pawnIo.ShowBanner && pawnIo.CanInstall)
        {
            tray.Notify(pawnIo.Title, "CPU temperature is unavailable. Open SensorBridge to install the PawnIO driver.");
        }
    }

    /// <summary>The installer's "Start with Windows" option. Asks for administrator rights only if not already elevated.</summary>
    private void EnableAutostartFromInstaller()
    {
        var autostart = _services!.GetRequiredService<AutostartService>();
        if (autostart.IsEnabled) return;
        if (autostart.Enable()) _log?.LogInformation("Start with Windows turned on by the installer");
        else _log?.LogWarning("The installer asked to start with Windows, but the startup task couldn't be created");
    }

    /// <summary>Starts a fresh copy (elevated, if that's how SensorBridge normally runs) and quits this one.</summary>
    public async Task RestartAsync()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var started = !Native.IsElevated && SettingsStore.Peek().General.RunAsAdministrator
            ? Elevation.TryRelaunchElevated(args)
            : Elevation.Relaunch(args);
        if (started) await QuitAsync();
        else _log?.LogWarning("Restart failed: {Error}", Elevation.LastError);
    }

    private ServiceProvider ConfigureServices()
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.AddSerilog(dispose: true).SetMinimumLevel(LogLevel.Trace));

        s.AddSingleton<SettingsStore>();
        s.AddSingleton<RuntimeStateStore>();
        s.AddSingleton<PowerEvents>();
        s.AddSingleton<MqttConnection>();
        s.AddSingleton<HomeAssistantBridge>();
        s.AddSingleton<FeatureContext>();
        s.AddSingleton<HardwareMonitor>();
        s.AddSingleton<AudioService>();
        s.AddSingleton<DisplayService>();
        s.AddSingleton<PowerShellDisplayConfig>();
        s.AddSingleton<AwayLock>();

        // Features start in this order; later ones may use earlier ones.
        AddFeature<HardwareFeature>(s);
        AddFeature<AudioFeature>(s);
        AddFeature<DisplayFeature>(s);
        AddFeature<AwayModeFeature>(s);
        AddFeature<PowerProfileFeature>(s);
        AddFeature<CoolerFeature>(s);
        AddFeature<MediaFeature>(s);
        AddFeature<IdleFeature>(s);
        AddFeature<StreamingFeature>(s);
        AddFeature<PcPowerFeature>(s);
        AddFeature<SqmFeature>(s);
        s.AddSingleton<FeatureHost>();

        s.AddSingleton<AutostartService>();
        s.AddSingleton<PawnIoInstaller>();
        s.AddSingleton<PawnIoViewModel>();
        s.AddSingleton<UpdateService>();
        s.AddSingleton<TrayIcon>();
        s.AddSingleton<MainViewModel>();
        s.AddSingleton<DashboardViewModel>();
        s.AddSingleton<FeaturesViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<SensorsViewModel>();
        s.AddSingleton<LogsViewModel>();
        s.AddSingleton<AboutViewModel>();
        return s.BuildServiceProvider();
    }

    private static void AddFeature<T>(IServiceCollection s) where T : class, IFeature
    {
        s.AddSingleton<T>();
        s.AddSingleton<IFeature>(sp => sp.GetRequiredService<T>());
    }

    public void ShowMainWindow()
    {
        if (_quitting) return;
        _window ??= CreateWindow();
        _services!.GetRequiredService<PawnIoViewModel>().Recheck();
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Opens the window on a specific page (e.g. "Settings").</summary>
    public void ShowPage(string page)
    {
        ShowMainWindow();
        _services!.GetRequiredService<MainViewModel>().Navigate(page);
    }

    private MainWindow CreateWindow()
    {
        var window = new MainWindow(_services!.GetRequiredService<MainViewModel>());
        window.Closing += (_, args) =>
        {
            if (_quitting || !_services!.GetRequiredService<SettingsStore>().Current.General.CloseToTray) return;
            args.Cancel = true;
            window.Hide();
        };
        window.Closed += (_, _) =>
        {
            _window = null;
            if (!_quitting) _ = QuitAsync();
        };
        SystemThemeWatcher.Watch(window);
        return window;
    }

    public async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _log?.LogInformation("Quitting");
        await StopServicesAsync();
        _window?.Close();
        Shutdown();
    }

    private async Task StopServicesAsync()
    {
        if (_services is null) return;
        _services.GetRequiredService<TrayIcon>().Hide();
        try
        {
            await _services.GetRequiredService<FeatureHost>().StopAsync().WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Shutdown did not finish cleanly");
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows is signing out or shutting down: tell Home Assistant we're going offline.
        _quitting = true;
        StopServicesAsync().Wait(TimeSpan.FromSeconds(4));
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        Serilog.Log.CloseAndFlush();
        base.OnExit(e);
    }

    private async Task<bool> ConfirmLegacyStoppedAsync()
    {
        while (SingleInstance.LegacyVersionRunning())
        {
            var box = new Wpf.Ui.Controls.MessageBox
            {
                Title = "SensorBridge 1.x is still running",
                Content = "The old Python version of SensorBridge is running. Both would use the same MQTT connection and keep disconnecting each other.\n\nQuit the old version from its tray icon, then click Retry.",
                PrimaryButtonText = "Retry",
                SecondaryButtonText = "Start anyway",
                CloseButtonText = "Exit",
            };
            var result = await box.ShowDialogAsync();
            if (result == Wpf.Ui.Controls.MessageBoxResult.Primary) continue;
            return result == Wpf.Ui.Controls.MessageBoxResult.Secondary;
        }
        return true;
    }

    private static void ApplyTheme(AppTheme theme)
    {
        switch (theme)
        {
            case AppTheme.Light: ApplicationThemeManager.Apply(ApplicationTheme.Light); break;
            case AppTheme.Dark: ApplicationThemeManager.Apply(ApplicationTheme.Dark); break;
            default: ApplicationThemeManager.ApplySystemTheme(); break;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.LogError(e.Exception, "Unhandled UI exception");
        e.Handled = true;
    }
}
