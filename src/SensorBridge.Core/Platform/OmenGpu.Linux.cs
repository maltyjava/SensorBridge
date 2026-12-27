namespace SensorBridge.Core.Platform;

/// <summary>
/// HP OMEN/Victus GPU power (custom TGP and Dynamic Boost), set through the firmware's WMI method like OmenMon does
/// on Windows. Only root can call firmware methods, so "Grant access" installs a small helper that accepts nothing
/// but the three levels, plus a polkit rule that lets this user run it without a password.
/// </summary>
public static class OmenGpu
{
    public const string HelperPath = "/usr/local/libexec/sensorbridge-gpu-power";
    public const string PolkitRule = "/etc/polkit-1/rules.d/49-sensorbridge.rules";
    public const string ModulesLoad = "/etc/modules-load.d/sensorbridge.conf";
    private const string WmiGuid = "5FB7F034-2C63-45E9-BE91-3D44E2C707E4";

    /// <summary>The helper script. Its second line names its version, so an older copy is replaced.</summary>
    internal static string Helper { get; } = ReadHelper();

    private static string ReadHelper()
    {
        using var stream = typeof(OmenGpu).Assembly.GetManifestResourceStream("sensorbridge-gpu-power.sh")!;
        return new StreamReader(stream).ReadToEnd();
    }

    private static string HelperVersion => Helper.Split('\n')[1];

    /// <summary>An HP laptop with the WMI interface OmenMon uses.</summary>
    public static bool IsSupported(string sys = "/sys") =>
        ReadTrimmed(Path.Combine(sys, "class/dmi/id/board_vendor")) is "HP"
        && Directory.Exists(Path.Combine(sys, "bus/wmi/devices"))
        && Directory.EnumerateDirectories(Path.Combine(sys, "bus/wmi/devices"), WmiGuid + "*").Any();

    /// <summary>The firmware is called directly, so a supported laptop is all it takes.</summary>
    public static bool IsAvailable => IsSupported();

    /// <summary>True when this version of the helper is installed.</summary>
    public static bool IsHelperInstalled
    {
        get
        {
            try { return File.ReadLines(HelperPath).Skip(1).FirstOrDefault() == HelperVersion; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>acpi_call is loaded, or installed for the running kernel so the helper can load it.</summary>
    public static bool IsModuleAvailable => File.Exists("/proc/acpi/call") || Shell.Run("modinfo", "-n", "acpi_call").Ok;

    /// <summary>GPU power works only once the helper, its polkit rule and acpi_call are all in place.</summary>
    public static bool NeedsAccess => IsSupported() && (!IsHelperInstalled || !IsModuleAvailable);

    internal static string? Argument(string level) => level switch
    {
        OmenMon.BasePower => "min",
        OmenMon.ExtraPower => "med",
        OmenMon.ExtraPowerWithBoost => "max",
        _ => null,
    };

    /// <summary>The helper prints "custom-TGP dynamic-boost d-state slowdown-temperature".</summary>
    internal static GpuPowerState? Parse(string output)
    {
        var parts = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || !parts.All(p => int.TryParse(p, out _))) return null;
        var n = parts.Select(int.Parse).ToArray();
        return new GpuPowerState(n[0] != 0, n[1] != 0, n[2], n[3]);
    }

    public static Task<(GpuPowerState? State, string? Error)> GetAsync() => RunAsync("get");

    public static Task<(GpuPowerState? State, string? Error)> SetAsync(string level) =>
        Argument(level) is { } arg ? RunAsync(arg) : Task.FromResult<(GpuPowerState?, string?)>((null, $"Unknown GPU power level '{level}'"));

    /// <summary>Triggers HP WMI CPU PL1/PL2 actualization (query 0x29) so the EC applies full power limits.</summary>
    public static async Task<string?> ActualizeCpuPowerAsync()
    {
        if (!IsHelperInstalled) return null;
        var result = await Shell.RunAsync("pkexec", ["--disable-internal-agent", HelperPath, "actualize"], TimeSpan.FromSeconds(15));
        return result.Ok ? null : result.Message;
    }

    private static async Task<(GpuPowerState? State, string? Error)> RunAsync(string arg)
    {
        if (!IsHelperInstalled) return (null, "GPU power needs access: use Grant access on the dashboard.");
        // The polkit rule installed with the helper lets this user run it without a password.
        var result = await Shell.RunAsync("pkexec", ["--disable-internal-agent", HelperPath, arg], TimeSpan.FromSeconds(20));
        if (result.Ok && Parse(result.Output) is { } state) return (state, null);
        return (null, result.Code switch
        {
            126 or 127 => "GPU power isn't allowed for this user: use Grant access on the dashboard.",
            3 => "GPU power needs the acpi_call kernel module: use Grant access on the dashboard to install it.",
            _ => $"GPU power couldn't be set: {result.Message}",
        });
    }

    private static string? ReadTrimmed(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
