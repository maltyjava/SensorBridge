using System.Globalization;

namespace SensorBridge.Core.Platform;

/// <summary>Small system calls used by several features (Linux).</summary>
public static class Native
{
    private static readonly string[] Login1 = ["org.freedesktop.login1", "/org/freedesktop/login1", "org.freedesktop.login1.Manager"];

    public static (ulong Total, ulong Available) PhysicalMemory()
    {
        try { return ParseMemInfo(File.ReadLines("/proc/meminfo")); }
        catch (IOException) { return (0, 0); }
    }

    internal static (ulong Total, ulong Available) ParseMemInfo(IEnumerable<string> lines)
    {
        ulong total = 0, available = 0;
        foreach (var line in lines)
        {
            var parts = line.Split([' ', ':'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !ulong.TryParse(parts[1], out var kib)) continue;
            if (parts[0] == "MemTotal") total = kib * 1024;
            else if (parts[0] == "MemAvailable") available = kib * 1024;
        }
        return (total, available);
    }

    private static readonly Lock CpuTimesLock = new();
    private static (long Idle, long Total)? _lastCpuTimes;

    /// <summary>Overall CPU utilisation since the previous call (first call returns 0).</summary>
    public static double CpuUsagePercent()
    {
        string line;
        try { line = File.ReadLines("/proc/stat").First(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return 0; }
        var now = ParseCpuTimes(line);
        (long Idle, long Total)? previous;
        lock (CpuTimesLock)
        {
            previous = _lastCpuTimes;
            _lastCpuTimes = now;
        }
        if (previous is not { } p || now.Total <= p.Total) return 0;
        return Math.Clamp(100 * (1.0 - (double)(now.Idle - p.Idle) / (now.Total - p.Total)), 0, 100);
    }

    /// <summary>The first eight columns; guest time is already counted in user time.</summary>
    internal static (long Idle, long Total) ParseCpuTimes(string line)
    {
        var v = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        return (v[3] + v[4], v.Sum()); // idle + iowait
    }

    /// <summary>What this PC can do now, e.g. hibernating needs enough swap. Both, if logind can't be asked.</summary>
    public static async Task<(bool Sleep, bool Hibernate)> SuspendOptionsAsync() => (await CanAsync("CanSuspend"), await CanAsync("CanHibernate"));

    private static async Task<bool> CanAsync(string method)
    {
        var can = await Shell.RunAsync("busctl", ["call", .. Login1, method]);
        return !can.Ok || can.Output.Contains("\"yes\"");
    }

    /// <summary>Sleeps or hibernates through systemd-logind. <paramref name="legacy"/> is a Windows setting.</summary>
    public static async Task SuspendAsync(bool hibernate, bool legacy = false)
    {
        if (!await CanAsync(hibernate ? "CanHibernate" : "CanSuspend"))
            throw new InvalidOperationException(hibernate
                ? "This PC can't hibernate (it needs a swap partition or file at least as big as its memory, not zram)."
                : "This PC can't sleep, or sleeping isn't allowed.");
        Check(await Shell.RunAsync("busctl", ["call", .. Login1, hibernate ? "Hibernate" : "Suspend", "b", "false"], TimeSpan.FromSeconds(60)));
    }

    /// <summary>Like shutdown.exe /t: carried out by the system, so it happens even if SensorBridge quits.</summary>
    public static async Task ScheduleShutdownAsync(bool restart, int delaySeconds)
    {
        var at = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delaySeconds * 1000L) * 1000;
        Check(await Shell.RunAsync("busctl", ["call", .. Login1, "ScheduleShutdown", "st", restart ? "reboot" : "poweroff", at.ToString(CultureInfo.InvariantCulture)]));
    }

    public static async Task CancelShutdownAsync() =>
        Check(await Shell.RunAsync("busctl", ["call", .. Login1, "CancelScheduledShutdown"]));

    /// <summary>"auto" is the caller's own session, or the user's graphical one when started by a user service.</summary>
    public static async Task LockAsync() =>
        Check(await Shell.RunAsync("busctl", "call", "org.freedesktop.login1", "/org/freedesktop/login1/session/auto", "org.freedesktop.login1.Session", "Lock"));

    private static void Check(ShellResult result)
    {
        if (!result.Ok) throw new InvalidOperationException(result.Message);
    }

    /// <summary>Desktop notification (silently does nothing without notify-send).</summary>
    public static void Notify(string title, string text) =>
        _ = Shell.RunAsync("notify-send", ["-a", "SensorBridge", "-i", "sensorbridge", "--", title, text]);

    /// <summary>Opens a file, folder or link with the desktop's default app.</summary>
    public static void Open(string target) => _ = Shell.RunAsync("xdg-open", [target]);
}
