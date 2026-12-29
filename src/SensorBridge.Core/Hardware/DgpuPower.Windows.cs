using System.Runtime.InteropServices;

namespace SensorBridge.Core.Hardware;

internal enum NvidiaDeviceState { Awake, Asleep, Unavailable }

/// <summary>
/// Whether Windows has an NVIDIA GPU powered down (D3) or unavailable (driver stopping/updating/resetting),
/// from the PnP device properties Windows keeps itself: asking doesn't wake the GPU or call into nvml.dll.
/// </summary>
internal static class DgpuPower
{
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly DevPropKey PowerData = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 32);
    private static readonly DevPropKey DevNodeStatus = new(new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), 2);
    private const uint DigcfPresent = 0x2;
    private const int PowerDeviceD3 = 4;
    private const uint DnStarted = 0x00000008;
    private const uint DnHasProblem = 0x00000400;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DevPropKey(Guid FmtId, uint Pid);

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(in Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevInfoData data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SpDevInfoData data, char[] id, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SpDevInfoData data, in DevPropKey key, out uint type, byte[] buffer, uint size, out uint required, uint flags);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    /// <summary>True when an NVIDIA display device is in D3 or its driver is currently stopped/unavailable.</summary>
    public static bool NvidiaAsleep() => QueryState() != NvidiaDeviceState.Awake;

    /// <summary>
    /// Checks the NVIDIA display adapter's PnP state without touching NVIDIA's driver.
    /// Returns <see cref="NvidiaDeviceState.Unavailable"/> while the driver is being updated, disabled or reset,
    /// so SensorBridge won't call into a tearing-down nvml.dll (which can trigger an uncatchable 0xc0000005 crash).
    /// </summary>
    public static NvidiaDeviceState QueryState()
    {
        var set = SetupDiGetClassDevsW(DisplayClass, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return NvidiaDeviceState.Awake;
        try
        {
            var data = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            var id = new char[512];
            var buf = new byte[64];
            var foundAny = false;
            var anyAsleep = false;
            var anyStarted = false;
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref data, id, (uint)id.Length, out _)) continue;
                if (!new string(id).TrimEnd('\0').Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) continue;
                foundAny = true;

                if (SetupDiGetDevicePropertyW(set, ref data, DevNodeStatus, out _, buf, (uint)buf.Length, out var statusSize, 0) && statusSize >= 4)
                {
                    var status = BitConverter.ToUInt32(buf, 0);
                    if ((status & DnStarted) == 0 || (status & DnHasProblem) != 0) continue;
                }
                anyStarted = true;

                // CM_POWER_DATA: PD_Size, then PD_MostRecentPowerState (1 = D0 … 4 = D3).
                if (SetupDiGetDevicePropertyW(set, ref data, PowerData, out _, buf, (uint)buf.Length, out var size, 0) && size >= 8
                    && BitConverter.ToInt32(buf, 4) >= PowerDeviceD3)
                    anyAsleep = true;
            }
            if (!foundAny || !anyStarted) return NvidiaDeviceState.Unavailable;
            return anyAsleep ? NvidiaDeviceState.Asleep : NvidiaDeviceState.Awake;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }
}
