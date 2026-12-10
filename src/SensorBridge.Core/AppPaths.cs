using System.Reflection;

namespace SensorBridge.Core;

public static class AppPaths
{
    private static string? _dataDirectory;

    /// <summary>Settings, state and logs. Defaults to %AppData%\SensorBridge on Windows, ~/.config/SensorBridge on Linux; override with --data-dir.</summary>
    public static string DataDirectory => _dataDirectory ??= Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SensorBridge");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string StateFile => Path.Combine(DataDirectory, "state.json");
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static void Initialize(string? dataDirectoryOverride)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectoryOverride))
            _dataDirectory = Path.GetFullPath(dataDirectoryOverride);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
    }
}

public static class AppInfo
{
    public const string Name = "SensorBridge";

    public static string Version { get; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
        ?? "0.0.0";
}
