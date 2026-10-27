using System.ComponentModel;
using System.Diagnostics;

namespace SensorBridge.App.Services;

public static class Elevation
{
    private const int ErrorCancelled = 1223;

    /// <summary>
    /// Starts an elevated copy of SensorBridge. Prefers the autostart task (no UAC prompt) and falls
    /// back to the normal UAC prompt. Returns false if the user declined.
    /// </summary>
    public static bool TryRelaunchElevated(IEnumerable<string> args)
    {
        if (AutostartService.TaskTargetsThisApp() && AutostartService.RunTask()) return true;
        return RunAsAdministrator(args);
    }

    public static bool RunAsAdministrator(IEnumerable<string> args)
    {
        var arguments = string.Join(' ', args
            .Where(a => !a.Equals(StartupOptions.NoElevateFlag, StringComparison.OrdinalIgnoreCase))
            .Append(StartupOptions.NoElevateFlag)
            .Select(Quote));
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
    }

    private static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
