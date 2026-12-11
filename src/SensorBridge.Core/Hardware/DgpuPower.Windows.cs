using System.Runtime.InteropServices;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Whether Windows has an NVIDIA GPU powered down (D3), from the device's power data, which Windows keeps itself:
/// asking doesn't wake the GPU, unlike any query through NVIDIA's driver.
/// </summary>
internal static class DgpuPower
{
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly DevPropKey PowerData = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 32);
    private const uint DigcfPresent = 0x2;
    private const int PowerDeviceD3 = 4;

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

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SpDevInfoData data, in DevPropKey key, out uint type, byte[] buffer, uint size, out uint required, uint flags);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    /// <summary>True when an NVIDIA display device is in D3. False if it can't be told.</summary>
    public static bool NvidiaAsleep()
    {
        var set = SetupDiGetClassDevsW(DisplayClass, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
        try
        {
            var data = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            var id = new char[512];
            var power = new byte[64];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref data, id, (uint)id.Length, out _)) continue;
                if (!new string(id).TrimEnd('\0').Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) continue;
                // CM_POWER_DATA: PD_Size, then PD_MostRecentPowerState (1 = D0 … 4 = D3).
                if (SetupDiGetDevicePropertyW(set, ref data, PowerData, out _, power, (uint)power.Length, out var size, 0) && size >= 8
                    && BitConverter.ToInt32(power, 4) >= PowerDeviceD3)
                    return true;
            }
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }
}
