using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>Holds a Windows power request so the PC doesn't sleep automatically while Keep awake is on.</summary>
internal sealed class KeepAwakeLock(ILogger log) : IDisposable
{
    private readonly object _gate = new();
    private IntPtr _request;
    private bool _systemSet;
    private bool _displaySet;
    private bool _executionSet;

    public bool IsActive { get { lock (_gate) return _systemSet || _displaySet || _executionSet; } }

    public void Set(bool active, bool keepScreenOn)
    {
        lock (_gate)
        {
            if (!active)
            {
                ClearAllLocked();
                return;
            }

            if (_request is 0 or -1)
            {
                var reason = new REASON_CONTEXT { Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING, Reason = "Keep awake is enabled in SensorBridge" };
                _request = PowerCreateRequest(ref reason);
                if (_request is 0 or -1)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                SetFlag(PowerRequestSystemRequired, true, ref _systemSet);
                SetFlag(PowerRequestDisplayRequired, keepScreenOn, ref _displaySet);
                if (ModernStandby.IsSupported)
                    SetFlag(PowerRequestExecutionRequired, true, ref _executionSet);
            }
            catch
            {
                ClearAllLocked();
                throw;
            }
        }
    }

    private void SetFlag(int type, bool wanted, ref bool current)
    {
        if (wanted == current) return;
        var ok = wanted ? PowerSetRequest(_request, type) : PowerClearRequest(_request, type);
        if (!ok)
        {
            var err = new Win32Exception(Marshal.GetLastWin32Error());
            if (wanted) throw err;
            log.LogWarning("Could not clear power request {Type}: {Message}", type, err.Message);
        }
        current = wanted;
    }

    private void ClearAllLocked()
    {
        if (_request is 0 or -1) return;
        SetFlag(PowerRequestDisplayRequired, false, ref _displaySet);
        SetFlag(PowerRequestExecutionRequired, false, ref _executionSet);
        SetFlag(PowerRequestSystemRequired, false, ref _systemSet);
        CloseHandle(_request);
        _request = IntPtr.Zero;
    }

    public void Dispose()
    {
        lock (_gate) ClearAllLocked();
    }

    private const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 1;
    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired = 1;
    private const int PowerRequestExecutionRequired = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
