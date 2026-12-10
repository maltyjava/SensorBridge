using SensorBridge.Core.Platform;

namespace SensorBridge.App.Services;

/// <summary>"Start at sign-in" via a systemd user service that belongs to the graphical session.</summary>
public sealed class AutostartService
{
    private const string Unit = "sensorbridge.service";

    public const string Label = "Start at sign-in";
    public const string Explanation = "Installs a systemd user service that starts SensorBridge with your desktop session.";
    public const string ElsewhereText = "The startup service starts a different copy of SensorBridge. Turn on 'Start at sign-in' to replace it.";

    private static string UnitFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "systemd/user", Unit);

    /// <summary>The AppImage itself when running from one: its contents are mounted somewhere else every time.</summary>
    public static string Executable => Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image ? image : Environment.ProcessPath!;

    public bool IsEnabled => IsLinked && !PointsElsewhere;

    /// <summary>The service exists but starts another copy of SensorBridge.</summary>
    public bool TaskPointsElsewhere => IsLinked && PointsElsewhere;

    private static bool IsLinked => Path.Exists(Path.Combine(Path.GetDirectoryName(UnitFile)!, "graphical-session.target.wants", Unit));

    private static bool PointsElsewhere => !File.Exists(UnitFile) || !File.ReadAllText(UnitFile).Contains(ExecStart(Executable));

    /// <param name="exe">What the service starts: this copy unless the installer names the installed one.</param>
    public bool Enable(string? exe = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        File.WriteAllText(UnitFile, UnitText(exe ?? Executable));
        return Shell.Run("systemctl", "--user", "daemon-reload").Ok && Shell.Run("systemctl", "--user", "enable", Unit).Ok;
    }

    public bool Disable()
    {
        var ok = Shell.Run("systemctl", "--user", "disable", Unit).Ok;
        if (ok && File.Exists(UnitFile)) File.Delete(UnitFile);
        return ok;
    }

    /// <summary>systemd expands % and $, and understands \ and " inside quotes.</summary>
    private static string ExecStart(string exe) =>
        $"ExecStart=\"{exe.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$")}\" {StartupOptions.FromAutostartFlag}";

    private static string UnitText(string exe) => $"""
        [Unit]
        Description=SensorBridge
        PartOf=graphical-session.target
        After=graphical-session.target
        StartLimitIntervalSec=10min
        StartLimitBurst=4

        [Service]
        ExecStartPre=/bin/sleep 5
        {ExecStart(exe)}
        # An update starts the new version from the old one, so the service lasts as long as either runs.
        ExitType=cgroup
        Restart=on-failure
        RestartSec=60

        [Install]
        WantedBy=graphical-session.target

        """;
}
