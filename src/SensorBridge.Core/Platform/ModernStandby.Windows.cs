using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Modern Standby (S0 low power idle). PCs that have it don't send the usual suspend notification when they go to
/// sleep; they enter standby when the screen goes off, so that is what this watches. Elsewhere it does nothing:
/// the screen going off doesn't mean sleep there.
/// </summary>
internal sealed class ModernStandby : IDisposable
{
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private readonly ILogger _log;
    private readonly object _gate = new();
    // Windows keeps calling this, so it must not be garbage collected while registered.
    private readonly DeviceNotifyCallback _callback;
    private IntPtr _registration;
    private IntPtr _request;
    private bool _keepRunning;
    private bool _requestFailed;
    private bool _disposed;
    private long _since;

    public ModernStandby(ILogger log)
    {
        _log = log;
        _callback = OnPowerSetting;
    }

    /// <summary>When the PC went into standby, or null while it's awake.</summary>
    public DateTime? Since => Interlocked.Read(ref _since) is var ticks and not 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;

    public static bool IsSupported
    {
        get
        {
            var capabilities = new byte[PowerCapabilitiesSize];
            return GetPwrCapabilities(capabilities) && capabilities[AoAcOffset] != 0;
        }
    }

    /// <summary>The screen went off, with the time. Windows may freeze SensorBridge within a second after this.</summary>
    public event Action<DateTime>? Began;

    /// <summary>The screen came back on after standby.</summary>
    public event Action? Ended;

    /// <summary>
    /// Goes into standby by turning the screen off, which is what starts it. SetSuspendState can't: without hibernation
    /// it reports success and does nothing, and with it the PC hibernates.
    /// </summary>
    public static void Enter()
    {
        // Our own hidden window, so the request doesn't depend on another program answering it.
        var window = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try { SendMessage(window, WM_SYSCOMMAND, SC_MONITORPOWER, MonitorOff); }
        finally { DestroyWindow(window); }
    }

    public void Start()
    {
        if (!IsSupported || _registration != IntPtr.Zero) return;
        var subscription = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = _callback };
        var error = PowerSettingRegisterNotification(ConsoleDisplayState, DEVICE_NOTIFY_CALLBACK, ref subscription, out _registration);
        if (error != 0) _log.LogWarning("Can't tell when the PC goes into Modern Standby: {Message}", new Win32Exception((int)error).Message);
    }

    private uint OnPowerSetting(IntPtr context, uint type, IntPtr setting)
    {
        // POWERBROADCAST_SETTING: a GUID, the data length, then the data (0 = off, 1 = on, 2 = dimmed).
        if (type == PBT_POWERSETTINGCHANGE && setting != IntPtr.Zero && Marshal.ReadInt32(setting, 16) >= 4)
            SetDisplay(on: Marshal.ReadInt32(setting, 20) != 0);
        return 0;
    }

    internal void SetDisplay(bool on)
    {
        var now = DateTime.UtcNow;
        var before = Interlocked.Exchange(ref _since, on ? 0 : now.Ticks);
        if (on == (before == 0)) return;
        _log.LogInformation(on ? "The screen came on: Windows left Modern Standby" : "The screen went off: Windows is going into Modern Standby");
        if (on) Ended?.Invoke();
        else Began?.Invoke(now);
    }

    /// <summary>
    /// Windows freezes desktop programs soon after standby begins. While this is on it lets SensorBridge carry on
    /// (for a few minutes at most on battery). It doesn't keep the screen on or the PC awake.
    /// </summary>
    public void KeepRunning(bool on)
    {
        lock (_gate)
        {
            if (on == _keepRunning || _disposed || _requestFailed) return;
            if (_request == IntPtr.Zero)
            {
                if (!IsSupported) return;
                var reason = new REASON_CONTEXT { Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING, Reason = "Turning off the laptop cooler once the PC has cooled down" };
                _request = PowerCreateRequest(ref reason);
            }
            if (_request is 0 or -1 || !(on ? PowerSetRequest(_request, PowerRequestExecutionRequired) : PowerClearRequest(_request, PowerRequestExecutionRequired)))
            {
                _requestFailed = true;
                _log.LogWarning("Windows may freeze SensorBridge in standby before it can turn the cooler off: {Message}", new Win32Exception(Marshal.GetLastWin32Error()).Message);
                return;
            }
            _keepRunning = on;
        }
    }

    public void Dispose()
    {
        if (_registration != IntPtr.Zero) _ = PowerSettingUnregisterNotification(_registration);
        _registration = IntPtr.Zero;
        lock (_gate)
        {
            _disposed = true;
            // Closing the handle also ends the request.
            if (_request is not (0 or -1)) CloseHandle(_request);
            _request = IntPtr.Zero;
        }
    }

    // ── Windows API ───────────────────────────────────────────────────────────

    /// <summary>SYSTEM_POWER_CAPABILITIES; only its AoAc (Modern Standby) byte is needed.</summary>
    private const int PowerCapabilitiesSize = 76;
    private const int AoAcOffset = 20;

    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_POWERSETTINGCHANGE = 0x8013;
    private const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 1;
    private const int PowerRequestExecutionRequired = 3;
    private const uint WM_SYSCOMMAND = 0x112;
    private const nint SC_MONITORPOWER = 0xF170;
    private const nint MonitorOff = 2;

    private delegate uint DeviceNotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public DeviceNotifyCallback Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("powrprof.dll")]
    private static extern bool GetPwrCapabilities([Out] byte[] capabilities);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registration);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string? name, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(IntPtr window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);
}
