using Avalonia;
using SensorBridge.App.Services;
using SensorBridge.Core;
using Velopack;

namespace SensorBridge.App;

/// <summary>
/// Command-line options: --data-dir PATH, --minimized and --enable-autostart (turn on "Start at sign-in"). --hand-off
/// marks a restart, which waits for the previous copy to exit (and on Windows doesn't ask for elevation again);
/// --no-elevate, from SensorBridge 2.0 on Windows, means the same.
/// </summary>
public sealed record StartupOptions(string? DataDirectory, bool Minimized, bool HandOff, bool FromAutostart, bool EnableAutostart = false)
{
    public const string MinimizedFlag = "--minimized";
    public const string FromAutostartFlag = "--from-task";
    public const string HandOffFlag = "--hand-off";
    public const string EnableAutostartFlag = "--enable-autostart";
    private const string NoElevateFlag = "--no-elevate";

    public static StartupOptions Parse(string[] args)
    {
        string? dataDir = null;
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase)) dataDir = args[i + 1];
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return new StartupOptions(dataDir, Has(MinimizedFlag), Has(HandOffFlag) || Has(NoElevateFlag), Has(FromAutostartFlag), Has(EnableAutostartFlag));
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

#if !WINDOWS
        if (Environment.UserName == "root")
        {
            Console.Error.WriteLine("SensorBridge runs as your own user, not as root. It asks for access to the hardware it needs.");
            return 1;
        }
#endif

        Options = StartupOptions.Parse(args);
#if !WINDOWS
        if (DesktopInstall.Run(Options)) return 0;
#endif
        AppPaths.Initialize(Options.DataDirectory);

        // A restart waits for the previous copy to exit; a normal second launch just brings the running copy forward.
        Instance = SingleInstance.Acquire(Options.HandOff || Options.FromAutostart ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        if (!Instance.IsPrimary)
        {
            // Only a launch someone made shows the window; a restart or sign-in start that finds a copy running just ends.
            if (OpenedByUser(Options)) SingleInstance.SignalPrimary(StartupWait);
            return 0;
        }

#if WINDOWS
        // CPU temperature/power need administrator rights on Windows; the autostart task can elevate without a prompt.
        if (!Core.Platform.Native.IsElevated && !Options.HandOff && !Options.FromAutostart && Core.Settings.SettingsStore.Peek().General.RunAsAdministrator)
        {
            Instance.Release();
            if (Elevation.TryRelaunchElevated(args))
            {
                // The autostart task starts the elevated copy as if at sign-in, in the tray, so ask it for the window.
                if (OpenedByUser(Options)) SingleInstance.SignalPrimary(StartupWait);
                return 0;
            }
            if (!Instance.Reacquire()) return 0;
        }
#endif

        using (Instance)
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Started from a shortcut or the command line, not at sign-in, by a restart or with --minimized: show the window.</summary>
    internal static bool OpenedByUser(StartupOptions o) => !o.Minimized && !o.FromAutostart && !o.HandOff;

    /// <summary>How long a second launch waits for a starting copy to be ready to show its window.</summary>
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(30);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
