using System.Globalization;
using System.Text.RegularExpressions;

namespace SensorBridge.Core.Platform;

public enum LaptopFanControlMode { Max = 0, Manual = 1, Auto = 2 }

public sealed record LaptopFanState(LaptopFanControlMode Mode, int Percent, IReadOnlyList<int> Rpm);

/// <summary>
/// Built-in laptop fan control through Linux hwmon PWM (such as hp-wmi on HP OMEN/Victus laptops).
/// hp-wmi exposes pwm1_enable (0 = Max, 1 = Manual, 2 = BIOS Auto), pwm1/pwm2 (0-255) and fan1_input/fan2_input (RPM),
/// with a built-in kernel keep-alive timer while in Manual or Max mode.
/// </summary>
public static partial class LaptopFan
{
    public const string HwmonRoot = "/sys/class/hwmon";

    /// <summary>Finds the hwmon directory for the laptop's built-in PWM fans, preferring hp-wmi ("hp").</summary>
    public static string? FindDirectory(string root = HwmonRoot)
    {
        if (!Directory.Exists(root)) return null;
        string? fallback = null;
        foreach (var dir in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var name = ReadTrimmed(Path.Combine(dir, "name"));
            if (!File.Exists(Path.Combine(dir, "pwm1_enable")) || !File.Exists(Path.Combine(dir, "pwm1"))) continue;
            if (name == "hp") return dir;
            if (name is "thinkpad" or "asus-nb-wmi" or "dell_smm" or "nbfc" or "acer" or "msi-ec") fallback ??= dir;
        }
        return fallback;
    }

    public static bool IsSupported(string root = HwmonRoot) => FindDirectory(root) is not null;

    /// <summary>False when built-in fans exist but this user cannot write to pwm1_enable / pwm*.</summary>
    public static bool CanWrite(string root = HwmonRoot)
    {
        if (FindDirectory(root) is not { } dir) return true;
        foreach (var path in WritableFiles(dir))
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.Write)) { } }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
        }
        return true;
    }

    public static LaptopFanState? Read(string dir)
    {
        try
        {
            var modeRaw = ReadInt(Path.Combine(dir, "pwm1_enable"));
            if (modeRaw is null) return null;
            var mode = modeRaw.Value switch
            {
                0 => LaptopFanControlMode.Max,
                1 => LaptopFanControlMode.Manual,
                _ => LaptopFanControlMode.Auto,
            };

            var pwms = PwmFiles(dir).Select(ReadInt).OfType<int>().ToList();
            var percent = mode == LaptopFanControlMode.Max
                ? 100
                : pwms.Count > 0 ? PwmToPercent((int)Math.Round(pwms.Average())) : 0;

            var rpms = FanInputFiles(dir).Select(ReadInt).OfType<int>().ToList();
            return new LaptopFanState(mode, percent, rpms);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void SetAuto(string dir) => File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "2");

    public static void SetMax(string dir) => File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "0");

    public static void SetManualPercent(string dir, int percent)
    {
        var enablePath = Path.Combine(dir, "pwm1_enable");
        if (ReadInt(enablePath) != 1) File.WriteAllText(enablePath, "1");
        var pwm = PercentToPwm(percent).ToString(CultureInfo.InvariantCulture);
        foreach (var file in PwmFiles(dir)) File.WriteAllText(file, pwm);
    }

    internal static int PercentToPwm(int percent) => (int)Math.Round(Math.Clamp(percent, 0, 100) * 255.0 / 100.0);

    internal static int PwmToPercent(int pwm) => (int)Math.Round(Math.Clamp(pwm, 0, 255) * 100.0 / 255.0);

    internal static IReadOnlyList<string> PwmFiles(string dir) => Directory.EnumerateFiles(dir, "pwm*")
        .Where(f => PwmFile().IsMatch(Path.GetFileName(f)))
        .OrderBy(f => int.Parse(Path.GetFileName(f)[3..], CultureInfo.InvariantCulture))
        .ToList();

    internal static IReadOnlyList<string> FanInputFiles(string dir) => Directory.EnumerateFiles(dir, "fan*_input")
        .Where(f => FanInputFile().IsMatch(Path.GetFileName(f)))
        .OrderBy(f => int.Parse(Path.GetFileName(f)[3..^6], CultureInfo.InvariantCulture))
        .ToList();

    private static IEnumerable<string> WritableFiles(string dir) =>
        new[] { Path.Combine(dir, "pwm1_enable") }.Concat(PwmFiles(dir)).Where(File.Exists);

    private static string ReadTrimmed(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static int? ReadInt(string path) =>
        int.TryParse(ReadTrimmed(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    [GeneratedRegex(@"^pwm\d+$")]
    private static partial Regex PwmFile();

    [GeneratedRegex(@"^fan\d+_input$")]
    private static partial Regex FanInputFile();
}
