using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Sets GPU power through OmenMon's command line, which works alongside its tray app. OmenMon exits with
/// code 0 even after an error, so the result of a change is checked by reading the level back.
/// </summary>
public static partial class OmenMon
{
    public const string BasePower = "Base Power";
    public const string ExtraPower = "Extra Power";
    public const string ExtraPowerWithBoost = "Extra Power with Boost";

    public static readonly IReadOnlyList<string> GpuPowerLevels = [BasePower, ExtraPower, ExtraPowerWithBoost];

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The configured path if there is one, else the running copy, else where it was last seen.</summary>
    public static string? FindExecutable(string configured, string remembered)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured.Trim()) ? configured.Trim() : null;
        return RunningExecutable() ?? (File.Exists(remembered) ? remembered : null);
    }

    private static string? RunningExecutable()
    {
        foreach (var process in Process.GetProcessesByName("OmenMon"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } path) return path;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
        }
        return null;
    }

    /// <summary>Sets the level unless it's already set. Returns true if it changed.</summary>
    public static async Task<bool> SetGpuPowerAsync(string exe, string level, CancellationToken ct)
    {
        var value = CommandValue(level) ?? throw new InvalidOperationException($"Unknown GPU power level '{level}'.");
        if (await ReadGpuPowerAsync(exe, ct) == level) return false;

        await RunAsync(exe, $"-Bios Gpu={value}", ct);

        var now = await ReadGpuPowerAsync(exe, ct);
        if (now != level) throw new InvalidOperationException($"OmenMon asked for {level}, but the BIOS reports {now ?? "a different setting"}.");
        return true;
    }

    /// <summary>The current level, or null for a setting that isn't one of the three levels.</summary>
    private static async Task<string?> ReadGpuPowerAsync(string exe, CancellationToken ct)
    {
        var output = await RunAsync(exe, "-Bios Gpu", ct);
        return TryParseGpuPower(output, out var level)
            ? level
            : throw new InvalidOperationException("Could not read the GPU power from OmenMon's output.");
    }

    internal static string? CommandValue(string level) => level switch
    {
        BasePower => "Min",
        ExtraPower => "Med",
        ExtraPowerWithBoost => "Max",
        _ => null,
    };

    internal static bool TryParseGpuPower(string output, out string? level)
    {
        level = null;
        var customTgp = CustomTgpState().Match(output);
        var boost = BoostState().Match(output);
        if (!customTgp.Success || !boost.Success) return false;

        level = (IsOn(customTgp), IsOn(boost)) switch
        {
            (false, false) => BasePower,
            (true, false) => ExtraPower,
            (true, true) => ExtraPowerWithBoost,
            (false, true) => null, // The firmware's own default on some boards; OmenMon has no level for it.
        };
        return true;
    }

    private static bool IsOn(Match state) => state.Groups[1].Value.Equals("On", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\(cTGP\).*\[(On|Off)\]", RegexOptions.IgnoreCase)]
    private static partial Regex CustomTgpState();

    [GeneratedRegex(@"\(PPAB\).*\[(On|Off)\]", RegexOptions.IgnoreCase)]
    private static partial Regex BoostState();

    private static async Task<string> RunAsync(string exe, string arguments, CancellationToken ct)
    {
        // Redirecting the output also stops OmenMon opening a console window.
        var psi = new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("OmenMon did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await errors;
            await process.WaitForExitAsync(timeout.Token);
            return output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill();
            throw new TimeoutException($"OmenMon did not answer within {CommandTimeout.TotalSeconds} seconds.");
        }
    }
}
