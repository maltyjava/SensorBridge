using Microsoft.Win32;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Windows 11's power mode (Settings → System → Power), which is a power scheme overlay. Profiles are overlay GUIDs,
/// lower case; a setting can give a GUID prefix, looked up in the registry (the performance overlay differs per PC).
/// </summary>
public static class PowerProfiles
{
    private static readonly Dictionary<string, string> Resolved = new(StringComparer.OrdinalIgnoreCase);

    public const string Unavailable = "Windows didn't report a power mode.";

    public static bool NeedsEcResync => false;

    public static Task<string?> ResyncAsync(string profile) => Task.FromResult<string?>(null);

    public static Task<string?> GetAsync() =>
        Task.FromResult(Native.GetPowerOverlay() is { } overlay ? overlay.ToString("D") : null);

    /// <summary>Returns null on success, else why not.</summary>
    public static Task<string?> SetAsync(string profile) => Task.FromResult<string?>(
        !Guid.TryParse(profile, out var guid) ? $"'{profile}' isn't a power mode GUID."
        : Native.SetPowerOverlay(guid) ? null
        : "Windows refused it.");

    /// <summary>The overlay GUID a setting means; Linux profile names map to Windows' own modes.</summary>
    public static string Resolve(string setting)
    {
        var s = setting.Trim();
        if (Resolved.TryGetValue(s, out var cached)) return cached;
        var result = s.ToLowerInvariant() switch
        {
            "performance" => "ded574b5",
            "balanced" => "00000000-0000-0000-0000-000000000000",
            "power-saver" => "961cc777-2547-4f9d-8174-7d86181b8a7a",
            var other => other,
        };
        result = Guid.TryParse(result, out var full) ? full.ToString("D") : FindByPrefix(result) ?? result;
        Resolved[s] = result;
        return result;
    }

    private static string? FindByPrefix(string prefix)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes");
            var match = key?.GetSubKeyNames().FirstOrDefault(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return match is not null && Guid.TryParse(match, out var g) ? g.ToString("D") : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return null; }
    }
}
