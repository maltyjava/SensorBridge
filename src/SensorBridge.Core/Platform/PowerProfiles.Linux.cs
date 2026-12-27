namespace SensorBridge.Core.Platform;

/// <summary>power-profiles-daemon (or tuned, which speaks the same interface) over D-Bus.</summary>
public static class PowerProfiles
{
    private const string Service = "net.hadess.PowerProfiles";
    private static readonly string[] Target = [Service, "/net/hadess/PowerProfiles", Service, "ActiveProfile"];

    public const string Unavailable = "power-profiles-daemon isn't running.";

    /// <summary>
    /// HP's hp-wmi driver caches the platform profile on boards without EC readback (e.g. OMEN MAX 16 / 8D41).
    /// After boot or sleep the EC silently falls back to Balanced (~50 W CPU cap) while the kernel still reports
    /// performance, so re-applying performance requires bouncing through another profile first.
    /// </summary>
    public static bool NeedsEcResync => Directory.Exists("/sys/devices/platform/hp-wmi");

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

    /// <summary>
    /// Forces the kernel driver to re-send <paramref name="profile"/> to the EC by briefly switching away and back.
    /// </summary>
    public static async Task<string?> ResyncAsync(string profile)
    {
        var bounce = profile == "power-saver" ? "balanced" : "power-saver";
        var err = await SetAsync(bounce);
        if (err is not null) return err;
        await Task.Delay(350);
        return await SetAsync(profile);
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
