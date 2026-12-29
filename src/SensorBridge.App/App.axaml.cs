using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SensorBridge.App.Services;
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
using Serilog;

namespace SensorBridge.App;

public partial class App : Application
{
    private readonly List<IDisposable> _signals = [];
    private ServiceProvider? _services;
    private ILogger<App>? _log;
    private MainWindow? _window;
    private bool _quitting;
    private bool _creatingWindow;
    private WindowMemory? _windowMemory;

    public static new App Current => (App)Application.Current!;
    public static IServiceProvider Services => Current._services!;
    public MainWindow? Window => _window;

    private static IClassicDesktopStyleApplicationLifetime Desktop => Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime
        ?? throw new InvalidOperationException("SensorBridge needs a desktop session.");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        Dispatcher.UIThread.Post(Start);
    }

    private async void Start()
    {
        var options = Program.Options;
        var firstRun = !File.Exists(AppPaths.SettingsFile);
        AppLogging.Configure(SettingsStore.Peek().General.LogLevel);

        _services = ConfigureServices();
        _log = _services.GetRequiredService<ILogger<App>>();
#if WINDOWS
        Native.RegisterForCrashRestart(StartupOptions.MinimizedFlag);
        _log.LogInformation("SensorBridge {Version} starting (elevated: {Elevated}, data: {Data})", AppInfo.Version, Native.IsElevated, AppPaths.DataDirectory);
        // Read before the hardware monitor opens: LibreHardwareMonitor only picks up PawnIO at startup.
        if (PawnIo.Status != PawnIoStatus.Ready)
            _log.LogWarning("PawnIO driver {Status} (installed version: {Version}); CPU temperature and power are unavailable", PawnIo.Status, PawnIo.InstalledVersion?.ToString() ?? "none");
        if (Elevation.LastError is { } elevationError) _log.LogWarning("{Error}", elevationError);
#else
        _log.LogInformation("SensorBridge {Version} starting (data: {Data})", AppInfo.Version, AppPaths.DataDirectory);
#endif

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            _log.LogError(e.Exception, "Unhandled UI exception");
            e.Handled = true;
        };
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
            if (args.Old.General.Theme != args.New.General.Theme) Dispatcher.UIThread.Post(() => ApplyTheme(args.New.General.Theme));
        };

        _services.GetRequiredService<PowerEvents>().Start();

#if WINDOWS
        if (settings.Current.Mqtt.Enabled && SingleInstance.LegacyVersionRunning() && !await ConfirmLegacyStoppedAsync())
        {
            await QuitAsync();
            return;
        }
#endif

        // Signing out or shutting down ends with one of these: tell Home Assistant we're going offline.
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            _signals.Add(PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                Dispatcher.UIThread.Post(() => _ = QuitAsync());
            }));
        // The desktop session is ending (sign-out, restart or shutdown). Cancelling this would tell the desktop that
        // SensorBridge refused, and it would call off the shutdown, so finish here (briefly) and let it go on.
        Desktop.ShutdownRequested += (_, _) =>
        {
            if (_quitting) return;
            _quitting = true;
            _log?.LogInformation("The desktop session is ending");
            _windowMemory?.Save();
            _services!.GetRequiredService<PowerEvents>().NotifyShuttingDown();
            _services.GetRequiredService<TrayMenu>().Hide();
            try { Task.Run(_services.GetRequiredService<FeatureHost>().StopAsync).Wait(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { _log?.LogWarning(ex, "Shutdown did not finish cleanly"); }
            Log.CloseAndFlush();
        };

        var tray = _services.GetRequiredService<TrayMenu>();
        tray.Show();
        Program.Instance.ListenForShowRequests(() => Dispatcher.UIThread.Post(ShowMainWindow));

        var updates = _services.GetRequiredService<UpdateService>();
        updates.RestartRequested += StopServicesAsync;
        updates.Start();

        // The pages keep sensor graphs and min/avg/max, so create them now: they then cover the whole time
        // SensorBridge runs, not just from when the window is first opened.
        _services.GetRequiredService<MainViewModel>();

        var host = _services.GetRequiredService<FeatureHost>();
        _ = Task.Run(host.StartAsync);

        if (options.EnableAutostart) _ = Task.Run(() => _services.GetRequiredService<AutostartService>().Enable());

        if (firstRun || Program.OpenedByUser(options) || (options.HandOff && !options.Minimized && !settings.Current.General.StartMinimized))
            ShowMainWindow();

        var access = _services.GetRequiredService<HardwareAccessViewModel>();
        await access.RecheckAsync();
        if (!access.ShowBanner || access.PromptDismissed) return;
        if (options.FromAutostart || options.Minimized)
        {
            tray.Notify(access.Title, "Open SensorBridge to grant access.");
            return;
        }
        ShowMainWindow();
        await access.PromptAtStartupAsync();
    }

#if WINDOWS
    /// <summary>The Python SensorBridge 1.x would share the MQTT connection and keep knocking this one off.</summary>
    private static async Task<bool> ConfirmLegacyStoppedAsync()
    {
        const string retry = "Retry", anyway = "Start anyway";
        while (SingleInstance.LegacyVersionRunning())
        {
            var answer = await Ui.AskAsync("SensorBridge 1.x is still running",
                "The old Python version of SensorBridge is running. Both would use the same MQTT connection and keep disconnecting each other.\n\nQuit the old version from its tray icon, then click Retry.",
                retry, anyway, "Exit");
            if (answer == retry) continue;
            return answer == anyway;
        }
        return true;
    }

    /// <summary>Starts a fresh copy (elevated if the settings say so, through the autostart task when possible) and quits this one.</summary>
    public async Task RestartAsync()
    {
        var args = Environment.GetCommandLineArgs().Skip(1);
        var started = !Native.IsElevated && SettingsStore.Peek().General.RunAsAdministrator
            ? Elevation.TryRelaunchElevated(args)
            : Elevation.Relaunch(args);
        if (started) await QuitAsync();
        else _log?.LogWarning("Restart failed: {Error}", Elevation.LastError);
    }
#else
    /// <summary>Starts a fresh copy and quits this one.</summary>
    public async Task RestartAsync()
    {
        var psi = new System.Diagnostics.ProcessStartInfo(AutostartService.Executable) { UseShellExecute = false };
        foreach (var arg in Environment.GetCommandLineArgs().Skip(1).Where(a => a is not (StartupOptions.HandOffFlag or StartupOptions.FromAutostartFlag)))
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(StartupOptions.HandOffFlag);
        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex)
        {
            _log?.LogWarning("Restart failed: {Error}", ex.Message);
            return;
        }
        await QuitAsync();
    }
#endif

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
        s.AddSingleton<AwayLock>();

        // Features start in this order; later ones may use earlier ones.
        AddFeature<HardwareFeature>(s);
        AddFeature<AudioFeature>(s);
        AddFeature<DisplayFeature>(s);
        AddFeature<AwayModeFeature>(s);
        AddFeature<PowerProfileFeature>(s);
        AddFeature<LaptopFansFeature>(s);
        AddFeature<CoolerFeature>(s);
        AddFeature<MediaFeature>(s);
        AddFeature<IdleFeature>(s);
        AddFeature<StreamingFeature>(s);
        AddFeature<PcPowerFeature>(s);
        AddFeature<KeepAwakeFeature>(s);
        AddFeature<SqmFeature>(s);
        s.AddSingleton<FeatureHost>();

        s.AddSingleton<AutostartService>();
        s.AddSingleton<HardwareAccessViewModel>();
        s.AddSingleton<UpdateService>();
        s.AddSingleton<TrayMenu>();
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
        if (_creatingWindow)
        {
            // Windows can deliver another tray click while the window is still being created; that would make a second one.
            _log?.LogInformation("The window is already being opened");
            return;
        }
        if (_window is null)
        {
            _creatingWindow = true;
            try { _window = CreateWindow(); }
            finally { _creatingWindow = false; }
        }
        _ = _services!.GetRequiredService<HardwareAccessViewModel>().RecheckAsync();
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
        var window = new MainWindow { DataContext = _services!.GetRequiredService<MainViewModel>() };
        var placement = _windowMemory = new WindowMemory(window, _services!.GetRequiredService<RuntimeStateStore>());
        window.Closing += (_, args) =>
        {
            placement.Save();
            if (_quitting || !_services!.GetRequiredService<SettingsStore>().Current.General.CloseToTray) return;
            args.Cancel = true;
            window.Hide();
        };
        window.Closed += (_, _) =>
        {
            _window = null;
            if (!_quitting) _ = QuitAsync();
        };
        return window;
    }

    public async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _log?.LogInformation("Quitting");
        await StopServicesAsync();
        _window?.Close();
        if (_services is not null) await _services.DisposeAsync();
        await Log.CloseAndFlushAsync();
        Desktop.Shutdown();
    }

    private async Task StopServicesAsync()
    {
        if (_services is null) return;
        _services.GetRequiredService<TrayMenu>().Hide();
        try
        {
            await Task.Run(_services.GetRequiredService<FeatureHost>().StopAsync).WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Shutdown did not finish cleanly");
        }
    }

    private void ApplyTheme(AppTheme theme) => RequestedThemeVariant = theme switch
    {
        AppTheme.Light => ThemeVariant.Light,
        AppTheme.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };
}
