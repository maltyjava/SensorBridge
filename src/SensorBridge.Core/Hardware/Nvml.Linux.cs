using System.Runtime.InteropServices;
using System.Text;

namespace SensorBridge.Core.Hardware;

/// <summary>NVIDIA's management library, which comes with the driver.</summary>
internal static class Nvml
{
    private const string Lib = "libnvidia-ml.so.1";

    [StructLayout(LayoutKind.Sequential)] public struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] public struct MemoryInfo { public ulong Total, Free, Used; }

    /// <summary>Whether the driver's library is installed. Unlike <see cref="Init"/>, this doesn't wake the GPU.</summary>
    public static bool IsInstalled { get; } = NativeLibrary.TryLoad(Lib, out _);

    [DllImport(Lib)] private static extern int nvmlInit_v2();
    [DllImport(Lib)] private static extern int nvmlShutdown();
    [DllImport(Lib)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Lib)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Lib)] private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);
    [DllImport(Lib)] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint value);
    [DllImport(Lib)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization value);
    [DllImport(Lib)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo value);
    [DllImport(Lib)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Lib)] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);

    public static bool Init()
    {
        try { return nvmlInit_v2() == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public static void Shutdown() => nvmlShutdown();

    public static IReadOnlyList<(IntPtr Device, string Name)> Devices()
    {
        var result = new List<(IntPtr, string)>();
        if (nvmlDeviceGetCount_v2(out var count) != 0) return result;
        for (uint i = 0; i < count; i++)
        {
            if (nvmlDeviceGetHandleByIndex_v2(i, out var device) != 0) continue;
            var name = new byte[96];
            var ok = nvmlDeviceGetName(device, name, (uint)name.Length) == 0;
            result.Add((device, ok ? Encoding.UTF8.GetString(name).TrimEnd('\0') : "NVIDIA GPU"));
        }
        return result;
    }

    public static IEnumerable<(string Name, string Type, double Value)> Read(IntPtr d)
    {
        if (nvmlDeviceGetTemperature(d, 0, out var temp) == 0) yield return ("GPU Core", "Temperature", temp);
        if (nvmlDeviceGetUtilizationRates(d, out var load) == 0)
        {
            yield return ("GPU Core", "Load", load.Gpu);
            yield return ("GPU Memory Controller", "Load", load.Memory);
        }
        if (nvmlDeviceGetPowerUsage(d, out var mw) == 0) yield return ("GPU Package", "Power", mw / 1000.0);
        if (nvmlDeviceGetClockInfo(d, 0, out var core) == 0) yield return ("GPU Core", "Clock", core);
        if (nvmlDeviceGetClockInfo(d, 2, out var memClock) == 0) yield return ("GPU Memory", "Clock", memClock);
        if (nvmlDeviceGetMemoryInfo(d, out var mem) == 0)
        {
            const double mib = 1024 * 1024;
            yield return ("GPU Memory Used", "SmallData", mem.Used / mib);
            yield return ("GPU Memory Total", "SmallData", mem.Total / mib);
            yield return ("GPU Memory Free", "SmallData", mem.Free / mib);
        }
        if (nvmlDeviceGetFanSpeed(d, out var fan) == 0) yield return ("GPU Fan", "Control", fan);
    }
}
