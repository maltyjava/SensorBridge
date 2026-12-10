using System.ComponentModel;
using System.Diagnostics;

namespace SensorBridge.App.Services;

public static class Elevation
{
    private const int ErrorCancelled = 1223;

    /// <summary>Why the last elevation attempt failed (logged once the app has started), or null.</summary>
    public static string? LastError { get; private set; }

    /// <summary>
    /// Starts an elevated copy of SensorBridge. Prefers the autostart task (no UAC prompt) and falls
    /// back to the normal UAC prompt. Returns false if elevation was declined or failed; the caller
    /// then carries on without administrator rights.
    /// </summary>
    public static bool TryRelaunchElevated(IEnumerable<string> args)
    {
        try
        {
            if (AutostartService.TaskTargetsThisApp() && AutostartService.RunTask()) return true;
        }
        catch (Exception ex)
        {
            LastError = $"Starting the autostart task failed: {ex.Message}";
        }
        return RunAsAdministrator(args);
    }

    /// <summary>
    /// Starts a new copy with the same rights as this one (it waits for this copy to exit). Pass the
    /// original arguments; the hand-off flag is added here.
    /// </summary>
    public static bool Relaunch(IEnumerable<string> args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, HandOffArguments(args)) { UseShellExecute = false });
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"Could not restart: {ex.Message}";
            return false;
        }
    }

    private static string HandOffArguments(IEnumerable<string> args) => string.Join(' ', args
        .Where(a => !a.Equals(StartupOptions.HandOffFlag, StringComparison.OrdinalIgnoreCase)
                    && !a.Equals(StartupOptions.FromAutostartFlag, StringComparison.OrdinalIgnoreCase))
        .Append(StartupOptions.HandOffFlag)
        .Select(Quote));

    public static bool RunAsAdministrator(IEnumerable<string> args)
    {
        var arguments = HandOffArguments(args);
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            LastError = "Administrator rights were declined.";
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"Could not restart as administrator: {ex.Message}";
            return false;
        }
    }

    private static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
