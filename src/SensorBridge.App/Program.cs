using SensorBridge.App.Services;
using SensorBridge.Core;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;
using Velopack;

namespace SensorBridge.App;

/// <summary>Command-line options. Run with --help style flags: --data-dir PATH, --minimized, --no-elevate.</summary>
public sealed record StartupOptions(string? DataDirectory, bool Minimized, bool NoElevate, bool FromTask)
{
    public const string FromTaskFlag = "--from-task";
    public const string NoElevateFlag = "--no-elevate";

    public static StartupOptions Parse(string[] args)
    {
        string? dataDir = null;
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase)) dataDir = args[i + 1];
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return new StartupOptions(dataDir, Has("--minimized"), Has(NoElevateFlag), Has(FromTaskFlag));
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: handles Velopack install/update/uninstall hooks and exits when it does.
        VelopackApp.Build().Run();

        var options = StartupOptions.Parse(args);
        AppPaths.Initialize(options.DataDirectory);

        // A hand-off (elevated relaunch or autostart task) waits for the previous copy to exit;
        // a normal second launch just brings the running copy forward.
        var handOff = options.NoElevate || options.FromTask;
        var instance = SingleInstance.Acquire(handOff ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        if (!instance.IsPrimary)
        {
            // Already running: bring its window forward instead.
            SingleInstance.SignalPrimary();
            return 0;
        }

        if (!Native.IsElevated && !options.NoElevate && !options.FromTask && SettingsStore.Peek().General.RunAsAdministrator)
        {
            instance.Release();
            if (Elevation.TryRelaunchElevated(args)) return 0;
            if (!instance.Reacquire()) return 0;
        }

        try
        {
            var app = new App(options, instance);
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            instance.Dispose();
        }
    }
}
