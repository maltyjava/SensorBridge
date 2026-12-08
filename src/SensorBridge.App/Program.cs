using Avalonia;
using SensorBridge.App.Services;
using SensorBridge.Core;
using Velopack;

namespace SensorBridge.App;

/// <summary>
/// Command-line options: --data-dir PATH, --minimized, --no-elevate (accepted for compatibility; SensorBridge never
/// runs as root on Linux), and --enable-autostart (turn on "Start at sign-in").
/// </summary>
public sealed record StartupOptions(string? DataDirectory, bool Minimized, bool HandOff, bool FromAutostart, bool EnableAutostart = false)
{
    public const string FromAutostartFlag = "--from-task";
    public const string HandOffFlag = "--hand-off";
    public const string EnableAutostartFlag = "--enable-autostart";

    public static StartupOptions Parse(string[] args)
    {
        string? dataDir = null;
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase)) dataDir = args[i + 1];
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return new StartupOptions(dataDir, Has("--minimized"), Has(HandOffFlag), Has(FromAutostartFlag), Has(EnableAutostartFlag));
    }
}

public static class Program
{
    internal static StartupOptions Options { get; private set; } = new(null, false, false, false);
    internal static SingleInstance Instance { get; private set; } = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: handles Velopack install/update hooks and exits when it does.
        VelopackApp.Build().Run();

        if (Environment.UserName == "root")
        {
            Console.Error.WriteLine("SensorBridge runs as your own user, not as root. It asks for access to the hardware it needs.");
            return 1;
        }

        Options = StartupOptions.Parse(args);
        if (DesktopInstall.Run(Options)) return 0;
        AppPaths.Initialize(Options.DataDirectory);

        // A restart waits for the previous copy to exit; a normal second launch just brings the running copy forward.
        Instance = SingleInstance.Acquire(Options.HandOff || Options.FromAutostart ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        if (!Instance.IsPrimary)
        {
            SingleInstance.SignalPrimary();
            return 0;
        }

        using (Instance)
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
