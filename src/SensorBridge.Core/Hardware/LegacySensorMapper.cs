namespace SensorBridge.Core.Hardware;

/// <summary>
/// Turns raw LibreHardwareMonitor readings into the sensors/cpu and sensors/gpu JSON objects that
/// SensorBridge 1.x published, so existing Home Assistant entities and templates keep working.
/// </summary>
public static class LegacySensorMapper
{
    /// <summary>Free space for a drive; Key matches the storage hardware ID when LibreHardwareMonitor sees the drive.</summary>
    public sealed record DriveSpace(string Key, string Name, double? FreeGb);

    public sealed record Inputs(
        IReadOnlyList<SensorReading> Sensors,
        IReadOnlyList<DriveSpace> Drives,
        ulong MemoryTotalBytes,
        ulong MemoryAvailableBytes,
        double FallbackCpuLoad);

    public sealed record Result(Dictionary<string, object> Cpu, Dictionary<string, object> Gpu, double? CpuTemperature);

    public static Result Map(Inputs input)
    {
        var cpu = new Dictionary<string, object>();
        var gpu = new Dictionary<string, object>();
        var sensors = input.Sensors.Where(s => s.Value is { } v && !float.IsNaN(v)).ToList();

        MapCpu(sensors.Where(s => s.HardwareType == "Cpu").ToList(), cpu);
        MapStorage(input.Sensors.Where(s => s.HardwareType == "Storage").ToList(), input.Drives, cpu);
        MapMemory(input, cpu);
        if (!cpu.ContainsKey("cpu_load")) cpu["cpu_load"] = Round(input.FallbackCpuLoad);

        var dgpu = FirstHardware(sensors.Where(s => s.HardwareType is "GpuNvidia" or "GpuAmd"));
        MapDiscreteGpu(dgpu, gpu);
        var igpu = FirstHardware(sensors.Where(s => s.HardwareType == "GpuIntel"));
        MapIntegratedGpu(igpu, sensors.Where(s => s.HardwareType == "Cpu").ToList(), gpu);

        double? cpuTemp = cpu.TryGetValue("package_temp", out var p) ? (double)p
            : cpu.TryGetValue("core_temp_max", out var m) ? (double)m : null;
        return new Result(cpu, gpu, cpuTemp);
    }

    private static void MapCpu(List<SensorReading> s, Dictionary<string, object> cpu)
    {
        var temps = s.Where(x => x.Type == "Temperature").ToList();
        var package = temps.Where(x => Has(x, "package", "tctl", "tdie")).ToList();
        if (package.Count > 0) cpu["package_temp"] = Round(package.Max(V));

        var coreMax = temps.FirstOrDefault(x => Has(x, "core max", "ccd max"));
        var coreAvg = temps.FirstOrDefault(x => Has(x, "core average", "ccd average"));
        var cores = temps.Where(x => Has(x, "core #", "p-core", "e-core", "ccd #") && !Has(x, "distance to tjmax")).ToList();
        if (coreMax is not null) cpu["core_temp_max"] = Round(V(coreMax));
        else if (cores.Count > 0) cpu["core_temp_max"] = Round(cores.Max(V));
        if (coreAvg is not null) cpu["core_temp_avg"] = Round(V(coreAvg));
        else if (cores.Count > 0) cpu["core_temp_avg"] = Round(cores.Average(V));

        var power = s.Where(x => x.Type == "Power" && Has(x, "package", "cpu", "cores", "total")).ToList();
        if (power.Count > 0) cpu["cpu_power"] = Round(power.Max(V));

        var load = s.FirstOrDefault(x => x.Type == "Load" && Has(x, "cpu total", "total"));
        if (load is not null) cpu["cpu_load"] = Round(V(load));
    }

    private static void MapStorage(List<SensorReading> s, IReadOnlyList<DriveSpace> drives, Dictionary<string, object> cpu)
    {
        var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var temps = new Dictionary<string, double>();
        var free = new Dictionary<string, double>();

        foreach (var x in s)
        {
            var key = DriveKey(x.HardwareId);
            names.TryAdd(key, x.HardwareName);
            if (x.Value is not { } v || float.IsNaN(v)) continue;
            if (x.Type == "Temperature" && (Has(x, "composite", "temperature #1") || !temps.ContainsKey(key)))
                temps[key] = Round(V(x));
            else if (x.Type == "Data" && Has(x, "free space"))
                free[key] = Round(V(x));
        }
        foreach (var drive in drives)
        {
            var k = DriveKey(drive.Key);
            names.TryAdd(k, drive.Name);
            if (drive.FreeGb is { } gb) free.TryAdd(k, Round(gb));
        }
        if (names.Count == 0) return;

        if (temps.Count > 0) cpu["nvme_temp"] = temps.Values.Max();
        var index = 1;
        foreach (var key in names.Keys.Take(2))
        {
            cpu[$"nvme_{index}_name"] = ShortDriveName(names[key], index);
            if (temps.TryGetValue(key, out var t)) cpu[$"nvme_{index}_temp"] = t;
            if (free.TryGetValue(key, out var f)) cpu[$"nvme_{index}_free_gb"] = f;
            index++;
        }
    }

    private static void MapMemory(Inputs input, Dictionary<string, object> cpu)
    {
        if (input.MemoryTotalBytes == 0) return;
        const double gib = 1024d * 1024 * 1024;
        var used = input.MemoryTotalBytes - input.MemoryAvailableBytes;
        cpu["ram_used_gb"] = Round(used / gib);
        cpu["ram_used_pct"] = Round(100.0 * used / input.MemoryTotalBytes);
        cpu["ram_total_gb"] = Round(input.MemoryTotalBytes / gib);
    }

    private static void MapDiscreteGpu(List<SensorReading> s, Dictionary<string, object> gpu)
    {
        if (s.Count == 0) return;
        // Prefer the "GPU Core" sensor; fall back to the hottest/busiest match like 1.x did.
        SetPreferred(gpu, "gpu_temp", s.Where(x => x.Type == "Temperature"), "gpu core", x => Has(x, "gpu", "core"));
        SetPreferred(gpu, "gpu_load", s.Where(x => x.Type == "Load"), "gpu core", x => Has(x, "gpu core", "d3d 3d", "3d"));
        SetPreferred(gpu, "gpu_power_w", s.Where(x => x.Type == "Power"), "gpu package", x => Has(x, "gpu", "package"));
        SetPreferred(gpu, "gpu_clock_mhz", s.Where(x => x.Type == "Clock"), "gpu core", x => Has(x, "gpu core", "graphics", "core"));

        var memory = s.Where(x => x.Type is "SmallData" or "Data").ToList();
        var used = memory.FirstOrDefault(x => Has(x, "gpu memory used")) ?? memory.FirstOrDefault(x => Has(x, "memory used"));
        var total = memory.FirstOrDefault(x => Has(x, "gpu memory total")) ?? memory.FirstOrDefault(x => Has(x, "memory total"));
        if (used is not null) gpu["gpu_mem_used_mb"] = Math.Round(V(used));
        if (total is not null) gpu["gpu_mem_total_mb"] = Math.Round(V(total));
        if (used is not null && total is not null && V(total) > 0)
            gpu["gpu_mem_used_pct"] = Round(100 * V(used) / V(total));

        var fans = s.Where(x => x.Type == "Control" && Has(x, "fan")).ToList();
        if (fans.Count > 0) gpu["gpu_fan_pct"] = Round(fans.Max(V));
    }

    private static void MapIntegratedGpu(List<SensorReading> s, List<SensorReading> cpuSensors, Dictionary<string, object> gpu)
    {
        var temps = s.Where(x => x.Type == "Temperature").ToList();
        if (temps.Count > 0) gpu["igpu_temp"] = Round(temps.Max(V));

        var power = s.Where(x => x.Type == "Power").ToList();
        var preferredPower = power.FirstOrDefault(x => Has(x, "gpu power")) ;
        if (preferredPower is not null) gpu["igpu_power_w"] = Round(V(preferredPower));
        else if (power.Count > 0) gpu["igpu_power_w"] = Round(power.Max(V));
        else if (cpuSensors.FirstOrDefault(x => x.Type == "Power" && Has(x, "graphics")) is { } cpuGraphics)
            gpu["igpu_power_w"] = Round(V(cpuGraphics)); // Intel reports iGPU power under the CPU

        var load = s.Where(x => x.Type == "Load" && Has(x, "gpu", "d3d", "3d", "render")).ToList();
        if (load.Count > 0) gpu["igpu_load"] = Round(load.Max(V));
    }

    private static void SetPreferred(Dictionary<string, object> target, string key, IEnumerable<SensorReading> candidates, string preferredName, Func<SensorReading, bool> fallback)
    {
        var list = candidates.ToList();
        var preferred = list.FirstOrDefault(x => x.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase));
        if (preferred is not null)
        {
            target[key] = Round(V(preferred));
            return;
        }
        var matches = list.Where(fallback).ToList();
        if (matches.Count > 0) target[key] = Round(matches.Max(V));
    }

    private static List<SensorReading> FirstHardware(IEnumerable<SensorReading> sensors)
    {
        var groups = sensors.GroupBy(x => x.HardwareId).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        return groups.Count == 0 ? [] : groups[0].ToList();
    }

    /// <summary>"/nvme/0/temperature/0" → "/nvme/0".</summary>
    internal static string DriveKey(string id)
    {
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"/{parts[0]}/{parts[1]}" : id;
    }

    /// <summary>"Samsung SSD 990 PRO 2TB" → "Samsung" (first word that isn't generic), as in 1.x.</summary>
    internal static string ShortDriveName(string? name, int index)
    {
        if (string.IsNullOrWhiteSpace(name)) return $"NVMe {index}";
        var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ssd", "nvme", "drive", "disk", "harddisk" };
        var parts = name.Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return $"NVMe {index}";
        return parts.FirstOrDefault(p => !generic.Contains(p)) ?? parts[0];
    }

    private static bool Has(SensorReading x, params string[] needles) =>
        needles.Any(n => x.Name.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static double V(SensorReading x) => x.Value ?? 0;

    private static double Round(double v) => Math.Round(v, 1);
}
