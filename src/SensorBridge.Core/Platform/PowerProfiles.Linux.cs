namespace SensorBridge.Core.Platform;

/// <summary>power-profiles-daemon (or tuned, which speaks the same interface) over D-Bus.</summary>
public static class PowerProfiles
{
    private const string Service = "net.hadess.PowerProfiles";
    private static readonly string[] Target = [Service, "/net/hadess/PowerProfiles", Service, "ActiveProfile"];

    public const string Unavailable = "power-profiles-daemon isn't running.";

    public static async Task<string?> GetAsync()
    {
        var result = await Shell.RunAsync("busctl", ["get-property", .. Target]);
        return result.Ok ? Parse(result.Output) : null;
    }

    /// <summary>Returns null on success, else why not.</summary>
    public static async Task<string?> SetAsync(string profile)
    {
        var result = await Shell.RunAsync("busctl", ["set-property", .. Target, "s", profile]);
        return result.Ok ? null : result.Message;
    }

    /// <summary>s "balanced" → balanced</summary>
    internal static string? Parse(string output) => output.Split('"') is { Length: >= 2 } parts ? parts[1] : null;

    /// <summary>The profile a setting means; Windows 11's power mode GUIDs map to the matching profile.</summary>
    public static string Resolve(string setting) => setting.Trim().ToLowerInvariant() switch
    {
        var s when s.StartsWith("ded574b5") => "performance",
        var s when s.StartsWith("00000000") => "balanced",
        var s when s.StartsWith("961cc777") => "power-saver",
        var s => s,
    };
}
