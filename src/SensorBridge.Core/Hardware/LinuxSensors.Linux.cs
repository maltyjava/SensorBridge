using System.Diagnostics;
using System.Globalization;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Reads the kernel's own sensor files (hwmon, RAPL, DRM, cpufreq) and NVML. Sensors get the names
/// LibreHardwareMonitor uses on Windows, so <see cref="LegacySensorMapper"/> works the same for both.
/// </summary>
internal sealed class CoreSource : ISensorSource
{
    private readonly HardwareSettings _cfg;
    private readonly string _root;
    private readonly bool _nvml;
    private bool _nvmlOpen;
    private readonly DgpuPolling _dgpu = new();
    /// <summary>The last NVML readings per GPU, reused between reads (see <see cref="DgpuPolling"/>).</summary>
    private IReadOnlyList<(string Name, IReadOnlyList<(string Name, string Type, double Value)> Values)> _nvidia = [];
    private readonly Dictionary<string, (double Value, long At)> _counters = [];
    private readonly Dictionary<string, (long Idle, long Total)> _cpuTimes = [];
    private readonly Dictionary<string, DrmClients> _drmClients = [];
    private readonly string _cpuName;
    private readonly string _cpuId;

    public CoreSource(HardwareSettings cfg, string root = "/")
    {
        _cfg = cfg;
        _root = root;
        var info = Sys.Lines(Path.Combine(root, "proc/cpuinfo"));
        _cpuName = Field(info, "model name") ?? "CPU";
        _cpuId = (Field(info, "vendor_id") ?? "").Contains("AMD") ? "/amdcpu/0" : "/intelcpu/0";
        // NVML is only opened for each read, and only while the GPU is awake: opening it wakes the GPU, and an open
        // handle stops it from going to sleep.
        _nvml = cfg.Gpu && root == "/" && Nvml.IsInstalled;
    }

    private static string? Field(IEnumerable<string> lines, string name) =>
        lines.FirstOrDefault(l => l.StartsWith(name))?.Split(':', 2).ElementAtOrDefault(1)?.Trim();

    public int DeviceCount { get; private set; }

    public string Describe() => string.Join(", ", new[] { _cpuName }.Concat(_nvidia.Select(n => n.Name)));

    public SensorBatch Read()
    {
        var r = new List<SensorReading>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (_cfg.Cpu) ReadCpu(r, seen);
        if (_cfg.Gpu) ReadGpu(r, seen);
        if (_cfg.Memory) ReadMemory(r, seen);
        if (_cfg.Motherboard) ReadOtherHwmon(r, seen);
        DeviceCount = r.Select(x => x.HardwareId).Distinct().Count();
        return new SensorBatch(r, []);
    }

    private string P(string path) => Path.Combine(_root, path);

    private static void Add(List<SensorReading> r, HashSet<string> seen, string hwId, string hw, string hwType, string name, string type, double? value)
    {
        var baseId = $"{hwId}/{type.ToLowerInvariant()}/{name.ToLowerInvariant().Replace(' ', '-').Replace("#", "")}";
        var id = baseId;
        if (!seen.Add(id))
        {
            var n = 2;
            do id = $"{baseId}-{n++}";
            while (!seen.Add(id));
        }
        r.Add(new SensorReading(id, hwId, hw, hwType, name, type, (float?)value));
    }

    private void ReadCpu(List<SensorReading> r, HashSet<string> seen)
    {
        void Cpu(string name, string type, double? value) => Add(r, seen, _cpuId, _cpuName, "Cpu", name, type, value);

        foreach (var dir in Sys.Dirs(P("sys/class/hwmon")))
        {
            var chip = Sys.Text(Path.Combine(dir, "name"));
            if (chip is not ("coretemp" or "k10temp" or "zenpower")) continue;
            var cores = new List<double>();
            foreach (var (label, value) in Temps(dir))
            {
                var name = label.StartsWith("Package") ? "CPU Package"
                    : label.StartsWith("Core ") ? $"Core #{label[5..]}"
                    : label.StartsWith("Tccd") ? $"CCD #{label[4..]}" : label;
                if (name.StartsWith("Core #") || name.StartsWith("CCD #")) cores.Add(value);
                Cpu(name, "Temperature", value);
            }
            if (cores.Count > 0)
            {
                Cpu("Core Max", "Temperature", cores.Max());
                Cpu("Core Average", "Temperature", cores.Average());
            }
        }

        foreach (var dir in Sys.Dirs(P("sys/class/powercap")).Where(d => Path.GetFileName(d).StartsWith("intel-rapl:")))
        {
            var zone = Sys.Text(Path.Combine(dir, "name"));
            // "psys" is the whole machine, not the CPU.
            var name = zone switch
            {
                "core" => "CPU Cores", "uncore" => "CPU Graphics", "dram" => "Memory", "psys" => "Platform",
                _ when zone.StartsWith("package") => "CPU Package", _ => null,
            };
            if (name is null || Sys.Number(Path.Combine(dir, "energy_uj")) is not { } energy) continue;
            var range = Sys.Number(Path.Combine(dir, "max_energy_range_uj")) ?? 0;
            if (Rate(dir, energy, range) is { } uj) Cpu(name, "Power", uj / 1e6);
        }

        var stat = Sys.Lines(P("proc/stat")).TakeWhile(l => l.StartsWith("cpu"));
        foreach (var line in stat)
        {
            var key = line.Split(' ')[0];
            var now = Platform.Native.ParseCpuTimes(line);
            if (_cpuTimes.TryGetValue(key, out var before) && now.Total > before.Total)
            {
                var load = Math.Clamp(100 * (1.0 - (double)(now.Idle - before.Idle) / (now.Total - before.Total)), 0, 100);
                Cpu(key == "cpu" ? "CPU Total" : $"CPU Thread #{int.Parse(key[3..], CultureInfo.InvariantCulture) + 1}", "Load", load);
            }
            _cpuTimes[key] = now;
        }

        foreach (var dir in Sys.Dirs(P("sys/devices/system/cpu")).Where(d => Path.GetFileName(d) is var n && n.StartsWith("cpu") && n.Length > 3 && n[3..].All(char.IsDigit)))
        {
            if (Sys.Number(Path.Combine(dir, "cpufreq/scaling_cur_freq")) is { } khz)
                Cpu($"CPU Thread #{int.Parse(Path.GetFileName(dir)[3..], CultureInfo.InvariantCulture) + 1}", "Clock", khz / 1000);
        }
    }

    private void ReadGpu(List<SensorReading> r, HashSet<string> seen)
    {
        ReadNvidia(r, seen);

        foreach (var card in Sys.Dirs(P("sys/class/drm")).Where(d => Path.GetFileName(d) is var n && n.StartsWith("card") && !n.Contains('-')))
        {
            var index = Path.GetFileName(card)[4..];
            switch (Sys.Text(Path.Combine(card, "device/vendor")))
            {
                case "0x8086": ReadIntel(r, seen, card, index); break;
                case "0x1002": ReadAmd(r, seen, card, index); break;
            }
        }
    }

    private void ReadIntel(List<SensorReading> r, HashSet<string> seen, string card, string index)
    {
        void Gpu(string name, string type, double? value) => Add(r, seen, $"/gpu-intel/{index}", "Intel Graphics", "GpuIntel", name, type, value);

        // Load is the work programs gave the GPU. Its RC6 sleep counter only says how long it was awake, which is far
        // higher when many programs each wake it briefly, so that's only used when the work can't be read.
        if (PciSlot(card) is { } slot)
        {
            if (!_drmClients.TryGetValue(slot, out var clients)) _drmClients[slot] = clients = new DrmClients(_root);
            if (clients.BusyPercent(slot) is { } busy) Gpu("GPU Core", "Load", busy);
        }
        else if (Sys.Number(Path.Combine(card, "gt/gt0/rc6_residency_ms")) is { } rc6 && Rate(card + "/rc6", rc6, 0) is { } msPerSecond)
            Gpu("GPU Core", "Load", Math.Clamp(100 - msPerSecond / 10, 0, 100));
        if (Sys.Number(Path.Combine(card, "gt_act_freq_mhz")) is { } mhz) Gpu("GPU Core", "Clock", mhz);
        foreach (var hwmon in Sys.Dirs(Path.Combine(card, "device/hwmon")))
        {
            foreach (var (_, value) in Temps(hwmon)) Gpu("GPU Core", "Temperature", value);
            if (Sys.Number(Path.Combine(hwmon, "energy1_input")) is { } uj && Rate(hwmon, uj, 0) is { } watts) Gpu("GPU Power", "Power", watts / 1e6);
        }
    }

    /// <summary>The GPU's PCI address (e.g. 0000:00:02.0), which its clients report as drm-pdev.</summary>
    private string? PciSlot(string card)
    {
        if (_root != "/") return null;
        try { return new DirectoryInfo(Path.Combine(card, "device")).LinkTarget is { } target ? Path.GetFileName(target) : null; }
        catch (IOException) { return null; }
    }

    private void ReadAmd(List<SensorReading> r, HashSet<string> seen, string card, string index)
    {
        void Gpu(string name, string type, double? value) => Add(r, seen, $"/gpu-amd/{index}", "AMD Graphics", "GpuAmd", name, type, value);

        var device = Path.Combine(card, "device");
        if (Sys.Number(Path.Combine(device, "gpu_busy_percent")) is { } busy) Gpu("GPU Core", "Load", busy);
        if (Sys.Number(Path.Combine(device, "mem_info_vram_used")) is { } used) Gpu("GPU Memory Used", "SmallData", used / 1048576);
        if (Sys.Number(Path.Combine(device, "mem_info_vram_total")) is { } total) Gpu("GPU Memory Total", "SmallData", total / 1048576);
        foreach (var hwmon in Sys.Dirs(Path.Combine(device, "hwmon")))
        {
            foreach (var (label, value) in Temps(hwmon)) Gpu(label == "edge" ? "GPU Core" : $"GPU {label}", "Temperature", value);
            if ((Sys.Number(Path.Combine(hwmon, "power1_average")) ?? Sys.Number(Path.Combine(hwmon, "power1_input"))) is { } uw) Gpu("GPU Package", "Power", uw / 1e6);
            if (Sys.Number(Path.Combine(hwmon, "freq1_input")) is { } hz) Gpu("GPU Core", "Clock", hz / 1e6);
            if (Sys.Number(Path.Combine(hwmon, "pwm1")) is { } pwm) Gpu("GPU Fan", "Control", pwm / 2.55);
        }
    }

    private void ReadMemory(List<SensorReading> r, HashSet<string> seen)
    {
        void Memory(string name, string type, double value) => Add(r, seen, "/ram", "Generic Memory", "Memory", name, type, value);
        var (total, available) = Platform.Native.ParseMemInfo(Sys.Lines(P("proc/meminfo")));
        if (total == 0) return;
        const double gib = 1024d * 1024 * 1024;
        Memory("Memory Used", "Data", (total - available) / gib);
        Memory("Memory Available", "Data", available / gib);
        Memory("Memory", "Load", 100.0 * (total - available) / total);
    }

    /// <summary>Everything in hwmon that isn't a CPU, GPU or drive: fans, voltages, battery, memory modules…</summary>
    private void ReadOtherHwmon(List<SensorReading> r, HashSet<string> seen)
    {
        foreach (var dir in Sys.Dirs(P("sys/class/hwmon")))
        {
            var chip = Sys.Text(Path.Combine(dir, "name"));
            if (chip is "coretemp" or "k10temp" or "zenpower" or "nvme" or "drivetemp" or "amdgpu" or "i915" or "xe" or "") continue;
            void Board(string name, string type, double value) =>
                Add(r, seen, $"/motherboard/{chip}", chip, "Motherboard", name, type, value);
            foreach (var (label, value) in Temps(dir)) Board(label, "Temperature", value);
            foreach (var (prefix, type, scale) in new[] { ("fan", "Fan", 1.0), ("in", "Voltage", 1e-3), ("curr", "Current", 1e-3), ("power", "Power", 1e-6) })
                foreach (var (label, value) in Inputs(dir, prefix)) Board(label, type, value * scale);
        }
    }

    private static IEnumerable<(string Label, double Value)> Temps(string dir) => Inputs(dir, "temp").Select(t => (t.Label, t.Value / 1000));

    /// <summary>Lists matching "*_input" files directly instead of probing 0..256 sequentially.</summary>
    internal static IEnumerable<(string Label, double Value)> Inputs(string dir, string prefix)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, $"{prefix}*_input"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var channels = new List<(int Index, string Path)>();
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith("_input", StringComparison.Ordinal)) continue;
            var middle = name[prefix.Length..^6];
            if (int.TryParse(middle, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                channels.Add((index, path));
        }
        channels.Sort(static (a, b) => a.Index.CompareTo(b.Index));

        foreach (var (index, path) in channels)
        {
            if (Sys.Number(path) is not { } value) continue;
            var label = Sys.Text(Path.Combine(dir, $"{prefix}{index}_label"));
            yield return (label.Length > 0 ? label : $"{char.ToUpperInvariant(prefix[0])}{prefix[1..]} #{index}", value);
        }
    }

    /// <summary>Change per second of a counter, allowing for it wrapping at <paramref name="range"/>. Null the first time.</summary>
    private double? Rate(string key, double value, double range)
    {
        var now = Stopwatch.GetTimestamp();
        var known = _counters.TryGetValue(key, out var before);
        _counters[key] = (value, now);
        return known ? RatePerSecond(before.Value, value, range, Stopwatch.GetElapsedTime(before.At, now).TotalSeconds) : null;
    }

    internal static double? RatePerSecond(double before, double now, double range, double seconds)
    {
        if (seconds <= 0) return null;
        var delta = now - before;
        if (delta < 0 && range > 0) delta += range;
        return delta < 0 ? null : delta / seconds;
    }

    /// <summary>
    /// NVIDIA GPUs through NVML, without keeping a laptop's GPU awake: while the kernel has it powered down it isn't
    /// touched and reads as idle, and while it's idle NVML is closed so the driver can put it to sleep. While the GPU
    /// is actively working, NVML stays open across reads to avoid repeated init/shutdown driver overhead.
    /// </summary>
    private void ReadNvidia(List<SensorReading> r, HashSet<string> seen)
    {
        if (!_nvml) return;
        var now = DateTime.UtcNow;
        var asleep = _dgpu.CountsAsAsleep(IsNvidiaAsleep(_root), now);
        if (asleep)
        {
            CloseNvml();
        }
        else if (_dgpu.ShouldRead(asleep: false, now))
        {
            if (_nvmlOpen || (_nvmlOpen = Nvml.Init()))
            {
                try
                {
                    _nvidia = Nvml.Devices().Select(d => (d.Name, (IReadOnlyList<(string, string, double)>)Nvml.Read(d.Device).ToList())).ToList();
                    _dgpu.Read(now, _nvidia.SelectMany(g => g.Values).Where(v => v is ("GPU Core", "Load", _)).Select(v => (double?)v.Value).DefaultIfEmpty().Max());
                }
                catch
                {
                    CloseNvml();
                    throw;
                }
                // Release NVML as soon as the GPU goes idle so the driver can enter runtime suspend.
                if (!_dgpu.IsBusy) CloseNvml();
            }
        }
        if (asleep && _nvidia.Count == 0) _nvidia = SleepingGpus();
        for (var i = 0; i < _nvidia.Count; i++)
            foreach (var (name, type, value) in asleep ? Asleep(_nvidia[i].Values) : _nvidia[i].Values)
                Add(r, seen, $"/gpu-nvidia/{i}", _nvidia[i].Name, "GpuNvidia", name, type, value);
    }

    private void CloseNvml()
    {
        if (!_nvmlOpen) return;
        _nvmlOpen = false;
        try { Nvml.Shutdown(); } catch { /* driver shutting down */ }
    }

    /// <summary>
    /// GPUs that have been asleep since SensorBridge started, named from the driver's own information file (which
    /// doesn't wake them), with the sensors an awake GPU reports.
    /// </summary>
    private IReadOnlyList<(string Name, IReadOnlyList<(string Name, string Type, double Value)> Values)> SleepingGpus() =>
        Sys.Dirs(P("proc/driver/nvidia/gpus"))
            .Select(d => Sys.Lines(Path.Combine(d, "information")).FirstOrDefault(l => l.StartsWith("Model:", StringComparison.Ordinal))?.Split(':', 2)[1].Trim())
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => (name!, (IReadOnlyList<(string, string, double)>)
            [
                ("GPU Core", "Load", 0), ("GPU Memory Controller", "Load", 0), ("GPU Package", "Power", 0),
                ("GPU Core", "Clock", 0), ("GPU Memory", "Clock", 0), ("GPU Memory Used", "SmallData", 0),
            ]))
            .ToList();

    /// <summary>A sleeping GPU does no work and draws no power; its temperature isn't known.</summary>
    internal static IEnumerable<(string Name, string Type, double Value)> Asleep(IReadOnlyList<(string Name, string Type, double Value)> last)
    {
        var total = last.FirstOrDefault(v => v.Name == "GPU Memory Total").Value;
        foreach (var v in last)
            if (DgpuPolling.Asleep(v.Name, v.Type, v.Value, total) is { } value) yield return v with { Value = value };
    }

    /// <summary>True when the kernel has an NVIDIA GPU powered down (runtime suspend). Reading this doesn't wake it.</summary>
    internal static bool IsNvidiaAsleep(string root = "/") => Sys.Dirs(Path.Combine(root, "sys/bus/pci/devices"))
        .Where(d => Sys.Text(Path.Combine(d, "vendor")) == "0x10de" && Sys.Text(Path.Combine(d, "class")).StartsWith("0x03", StringComparison.Ordinal))
        .Any(d => Sys.Text(Path.Combine(d, "power/runtime_status")) is "suspended" or "suspending");

    public void Dispose() => CloseNvml();
}

/// <summary>NVMe/SATA temperatures (hwmon) and free space per drive.</summary>
internal sealed class DriveSource(HardwareSettings cfg, Func<IReadOnlyList<DiskInfo>> disks, string root = "/") : ISensorSource
{
    public int DeviceCount { get; private set; }

    public SensorBatch Read()
    {
        if (!cfg.Storage) return new SensorBatch([], []);
        var readings = new List<SensorReading>();
        var found = new List<string>();
        foreach (var dir in Sys.Dirs(Path.Combine(root, "sys/class/hwmon")))
        {
            if (Sys.Text(Path.Combine(dir, "name")) is not ("nvme" or "drivetemp")) continue;
            // "device" is a link to …/nvme/nvme0 (or the SCSI disk for drivetemp).
            var target = new DirectoryInfo(Path.Combine(dir, "device")).ResolveLinkTarget(true)?.Name ?? Path.GetFileName(dir);
            var id = target.StartsWith("nvme") ? $"/nvme/{target[4..]}" : $"/hdd/{target.Replace(':', '-')}";
            var model = Sys.Text(Path.Combine(dir, "device/model"));
            if (model.Length == 0) model = target;
            found.Add(id);
            for (var i = 1; i <= 16; i++)
            {
                if (Sys.Number(Path.Combine(dir, $"temp{i}_input")) is not { } milli) continue;
                var label = Sys.Text(Path.Combine(dir, $"temp{i}_label"));
                readings.Add(new SensorReading($"{id}/temperature/{i}", id, model, "Storage",
                    label == "Composite" ? "Composite Temperature" : label.Length > 0 ? label : $"Temperature #{i}", "Temperature", (float)(milli / 1000)));
            }
        }
        var spaces = disks().Select(d => new LegacySensorMapper.DriveSpace(d.Key, d.Model, d.FreeGb)).ToList();
        DeviceCount = found.Union(spaces.Select(s => s.Key)).Count();
        return new SensorBatch(readings, spaces);
    }

    public void Dispose() { }
}

/// <summary>Reading small kernel files, which come and go and can refuse access.</summary>
internal static class Sys
{
    public static string Text(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    public static double? Number(string path) =>
        double.TryParse(Text(path), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    public static string[] Lines(string path) => Text(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static IEnumerable<string> Dirs(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path).Order(StringComparer.Ordinal).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
