namespace SensorBridge.Core.Platform;

/// <summary>
/// Intel package power limits through powercap (RAPL). Intel CPUs have two copies, the MSR one (intel-rapl) and the
/// MMIO one (intel-rapl-mmio), and the lower of each wins, so both are set. "Grant access" makes the limit files
/// writable by this user.
/// </summary>
public static class CpuPowerLimit
{
    /// <summary>Why the limits can't be set here, when that is worth telling; a PC without them just has no domains.</summary>
    public static string? Unavailable => null;

    /// <summary>Nothing else keeps setting PL1 on Linux.</summary>
    public static bool Pl1IsManaged => false;

    public const string PowercapRoot = "/sys/class/powercap";

    /// <summary>The package domains, e.g. intel-rapl:0 and intel-rapl-mmio:0 (not their core/uncore subdomains).</summary>
    public static IReadOnlyList<string> Domains(string root = PowercapRoot)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.GetDirectories(root)
            .Where(d => Path.GetFileName(d) is var n && (n.StartsWith("intel-rapl:") || n.StartsWith("intel-rapl-mmio:")) && n.Count(c => c == ':') == 1)
            .Where(d => File.Exists(Path.Combine(d, "constraint_1_power_limit_uw")))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public static CpuLimits? Read(string domain)
    {
        try
        {
            return new CpuLimits(Watts(File.ReadAllText(Path.Combine(domain, "constraint_0_power_limit_uw"))),
                                 Watts(File.ReadAllText(Path.Combine(domain, "constraint_1_power_limit_uw"))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    private static int Watts(string microwatts) => (int)Math.Round(long.Parse(microwatts.Trim()) / 1_000_000.0);

    /// <summary>Throws <see cref="UnauthorizedAccessException"/> without access, <see cref="IOException"/> when the firmware locked the limit.</summary>
    public static void Write(string domain, CpuLimits limits)
    {
        File.WriteAllText(Path.Combine(domain, "constraint_0_power_limit_uw"), $"{limits.Pl1 * 1_000_000L}");
        File.WriteAllText(Path.Combine(domain, "constraint_1_power_limit_uw"), $"{limits.Pl2 * 1_000_000L}");
    }

    /// <summary>False when there are limits this user can't change. Opening for writing changes nothing.</summary>
    public static bool CanWrite(string root = PowercapRoot) => Domains(root).All(d =>
    {
        try
        {
            foreach (var c in new[] { "constraint_0_power_limit_uw", "constraint_1_power_limit_uw" })
                using (new FileStream(Path.Combine(d, c), FileMode.Open, FileAccess.Write)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    });
}
