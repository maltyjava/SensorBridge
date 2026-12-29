using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Toolkit.Uwp.Notifications;

namespace SensorBridge.Core.Platform;

/// <summary>Small system calls used by several features (Windows).</summary>
public static class Native
{
    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // ── Input idle time ───────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>Time since the last keyboard or mouse input in this session.</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        var elapsed = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsed);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    public static Task LockAsync()
    {
        if (!LockWorkStation()) throw new Win32Exception(Marshal.GetLastWin32Error());
        return Task.CompletedTask;
    }

    // ── Shutdown, notifications, opening files ────────────────────────────────

    /// <summary>shutdown.exe carries it out (and shows its own warning), so it happens even if SensorBridge quits.</summary>
    public static Task ScheduleShutdownAsync(bool restart, int delaySeconds) =>
        ShutdownExeAsync(restart ? "/r" : "/s", "/t", delaySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", $"SensorBridge: {(restart ? "restarting" : "shutting down")} in {delaySeconds} seconds");

    public static Task CancelShutdownAsync() => ShutdownExeAsync("/a");

    private static async Task ShutdownExeAsync(params string[] args)
    {
        var result = await Shell.RunAsync("shutdown.exe", args);
        if (!result.Ok) throw new InvalidOperationException(result.Message);
    }

    /// <summary>A Windows notification (toast). Nothing happens if Windows refuses it.</summary>
    public static void Notify(string title, string text)
    {
        try { new ToastContentBuilder().AddText(title).AddText(text).Show(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
    }

    /// <summary>Removes what showing notifications registered with Windows (on uninstall).</summary>
    public static void ForgetNotifications()
    {
        try { ToastNotificationManagerCompat.Uninstall(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
    }

    /// <summary>Opens a file, folder or link with its default app.</summary>
    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { }
    }

    // ── Memory and CPU ────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    public static (ulong Total, ulong Available) PhysicalMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? (status.ullTotalPhys, status.ullAvailPhys) : (0, 0);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static (long Idle, long Total)? _lastCpuTimes;

    /// <summary>Overall CPU utilisation since the previous call (first call returns 0).</summary>
    public static double CpuUsagePercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var total = kernel + user; // kernel time includes idle time
        var previous = _lastCpuTimes;
        _lastCpuTimes = (idle, total);
        if (previous is not { } p || total == p.Total) return 0;
        var busy = 1.0 - (double)(idle - p.Idle) / (total - p.Total);
        return Math.Clamp(busy * 100, 0, 100);
    }

    // ── Sleep / hibernate ─────────────────────────────────────────────────────

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("powrprof.dll")]
    private static extern bool IsPwrSuspendAllowed();

    [DllImport("powrprof.dll")]
    private static extern bool IsPwrHibernateAllowed();

    /// <summary>What this PC can do now; hibernation can be turned on and off (powercfg /hibernate).</summary>
    public static Task<(bool Sleep, bool Hibernate)> SuspendOptionsAsync() =>
        Task.FromResult((IsPwrSuspendAllowed() || ModernStandby.IsSupported, IsPwrHibernateAllowed()));

    /// <summary>
    /// <paramref name="legacy"/> is SensorBridge 1.x's way (rundll32), which hibernates instead when hibernation is on.
    /// </summary>
    public static async Task SuspendAsync(bool hibernate, bool legacy = false)
    {
        if (legacy)
        {
            await Shell.RunAsync("rundll32.exe", "powrprof.dll,SetSuspendState", hibernate ? "1,1,0" : "0,1,0");
            return;
        }
        await Task.Run(() =>
        {
            if (!hibernate && ModernStandby.IsSupported)
            {
                ModernStandby.Enter();
                return;
            }
            EnableShutdownPrivilege();
            if (!SetSuspendState(hibernate, false, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        });
    }

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20;
    private const uint TOKEN_QUERY = 0x8;
    private const uint SE_PRIVILEGE_ENABLED = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>SetSuspendState needs SeShutdownPrivilege, which every user has but which is disabled by default.</summary>
    private static void EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return;
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid)) return;
            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // ── Windows 11 power mode overlay ─────────────────────────────────────────

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlay);

    public static Guid? GetPowerOverlay() => PowerGetEffectiveOverlayScheme(out var g) == 0 ? g : null;

    public static bool SetPowerOverlay(Guid overlay) => PowerSetActiveOverlayScheme(ref overlay) == 0;

    // ── Crash recovery (Windows Error Reporting) ──────────────────────────────

    private const uint RestartNoReboot = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string commandLine, uint flags);

    /// <summary>Asks Windows to relaunch SensorBridge minimized if an uncatchable native driver crash kills it.</summary>
    public static void RegisterForCrashRestart(string args)
    {
        try { _ = RegisterApplicationRestart(args, RestartNoReboot); }
        catch { /* best effort */ }
    }
}
