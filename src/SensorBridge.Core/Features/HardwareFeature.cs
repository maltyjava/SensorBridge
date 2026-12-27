using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>CPU, GPU, iGPU, RAM and NVMe sensors, plus any extra sensors chosen on the Sensors page.</summary>
public sealed partial class HardwareFeature(FeatureContext context, HardwareMonitor monitor) : FeatureBase<HardwareSettings>(context)
{
    /// <summary>Home Assistant's sensors show "unknown" for this payload.</summary>
    private const string UnknownState = "None";

    private static readonly string NoCpuPower = OperatingSystem.IsWindows()
        ? "CPU temperature and power can't be read yet: install PawnIO from the Dashboard."
        : "CPU power can't be read yet: use Grant access on the Dashboard.";

    /// <summary>Long enough to ride out the sensor library re-opening after sleep.</summary>
    private static readonly TimeSpan MissingGrace = TimeSpan.FromSeconds(15);

    private IDisposable? _lease;
    private bool _canReadCpuPower;
    private MissingValues _missingCpu = new(MissingGrace);
    private MissingValues _missingGpu = new(MissingGrace);
    private MissingValues _missingPlain = new(MissingGrace);
    private (string, string) _registeredLabels;
    private DateTime _lastNvidiaSmi = DateTime.MinValue;
    private volatile Dictionary<string, object>? _nvidiaSmiCache;
    private int _nvidiaSmiRunning;

    public override string Id => "hardware";
    public override string DisplayName => "Hardware sensors";
    public override string Description => OperatingSystem.IsWindows()
        ? "CPU, GPU, iGPU, memory and NVMe sensors through LibreHardwareMonitor."
        : "CPU, GPU, iGPU, memory and NVMe sensors from the kernel and the NVIDIA driver.";
    public override string Icon => "DeveloperBoard24";

    public HardwareMonitor Monitor => monitor;

    /// <summary>What the dashboard shows: the latest values as published to Home Assistant.</summary>
    [ObservableProperty] public partial HardwareSnapshot Snapshot { get; private set; } = HardwareSnapshot.Empty;

    protected override HardwareSettings SelectSettings(AppSettings s) => s.Hardware;

    /// <summary>Choosing extra sensors only changes the entity list, so there's no need to re-open the hardware monitor.</summary>
    public override bool TryApplyLive(AppSettings old, AppSettings now)
    {
        var a = Json.Clone(old.Hardware);
        var b = Json.Clone(now.Hardware);
        a.CustomSensors = b.CustomSensors = [];
        if (!Json.SameContent(a, b) || !IsRunning) return false;
        RegisterEntities();
        return true;
    }

    protected override async Task OnStartAsync(CancellationToken ct)
    {
        _canReadCpuPower = Platform.HardwareAccess.CanReadCpuPower;
        _missingCpu = new(MissingGrace);
        _missingGpu = new(MissingGrace);
        _missingPlain = new(MissingGrace);

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFirst(HardwareSnapshot _) => first.TrySetResult();
        monitor.Updated += OnFirst;
        monitor.Updated += OnUpdated;
        _lease = monitor.Acquire();

        // Wait briefly for real drive names so NVMe entities are announced with the right labels.
        await Task.WhenAny(first.Task, Task.Delay(TimeSpan.FromSeconds(10), ct));
        monitor.Updated -= OnFirst;
        ShowHealth();
    }

    protected override Task OnStopAsync()
    {
        monitor.Updated -= OnUpdated;
        _lease?.Dispose();
        _lease = null;
        return Task.CompletedTask;
    }

    private void OnUpdated(HardwareSnapshot snapshot)
    {
        var cpu = snapshot.Cpu;
        var gpu = new Dictionary<string, object>(snapshot.Gpu);
        if (Settings.NvidiaSmiFallback && !gpu.ContainsKey("gpu_temp") && !gpu.ContainsKey("gpu_load"))
            MergeNvidiaSmi(gpu);

        Bridge.PublishJson("sensors/cpu", _missingCpu.Fill(cpu, snapshot.Timestamp));
        Bridge.PublishJson("sensors/gpu", _missingGpu.Fill(gpu, snapshot.Timestamp));

        var plain = new Dictionary<string, object>();
        var cpuW = cpu.TryGetValue("cpu_power", out var c) ? (double?)c : null;
        var gpuW = gpu.TryGetValue("gpu_power_w", out var g) ? (double?)g : null;
        if (cpuW is not null || gpuW is not null)
            plain["sensors/system_power"] = Math.Round((cpuW ?? 0) + (gpuW ?? 0), 1);

        foreach (var custom in Settings.CustomSensors)
        {
            if (snapshot.Find(custom.SensorId)?.Value is { } value)
                plain[CustomTopic(custom)] = Math.Round(value, 2);
        }

        foreach (var (topic, value) in _missingPlain.Fill(plain, snapshot.Timestamp))
            Bridge.PublishState(topic, value is double d ? d.ToString(CultureInfo.InvariantCulture) : UnknownState);

        Snapshot = new HardwareSnapshot(snapshot.Sensors, cpu, gpu, snapshot.CpuTemperature, snapshot.Timestamp);
        if (DriveLabels(cpu) != _registeredLabels) RegisterEntities();
        ShowHealth();
    }

    private void ShowHealth()
    {
        if (!_canReadCpuPower) _canReadCpuPower = Platform.HardwareAccess.CanReadCpuPower;
        if ((monitor.Problem ?? (_canReadCpuPower ? null : NoCpuPower)) is { } problem) SetStatus(FeatureState.Warning, problem);
        else if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
    }

    private void MergeNvidiaSmi(Dictionary<string, object> gpu)
    {
        if (monitor.IsNvidiaAsleep) return;
        if (DateTime.UtcNow - _lastNvidiaSmi > TimeSpan.FromSeconds(5) && Interlocked.Exchange(ref _nvidiaSmiRunning, 1) == 0)
        {
            _lastNvidiaSmi = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try { _nvidiaSmiCache = await NvidiaSmi.QueryAsync(Stopping); }
                finally { Interlocked.Exchange(ref _nvidiaSmiRunning, 0); }
            });
        }
        if (_nvidiaSmiCache is { } cached)
            foreach (var (k, v) in cached) gpu.TryAdd(k, v);
    }

    private static (string, string) DriveLabels(IReadOnlyDictionary<string, object> cpu) =>
        (cpu.GetValueOrDefault("nvme_1_name") as string ?? "NVMe 1", cpu.GetValueOrDefault("nvme_2_name") as string ?? "NVMe 2");

    internal static string CustomObjectId(CustomSensor s) => "lhm_" + Regex.Replace(s.SensorId.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');

    private static string CustomTopic(CustomSensor s) => "sensors/lhm/" + CustomObjectId(s)[4..];

    protected override IEnumerable<Entity> BuildEntities()
    {
        _registeredLabels = DriveLabels(Snapshot.Cpu);
        var (nvme1, nvme2) = _registeredLabels;
        const string cpu = "sensors/cpu";
        const string gpu = "sensors/gpu";

        static SensorEntity Temp(string id, string name, string topic, string key) =>
            new(id, name, topic) { Unit = "°C", DeviceClass = "temperature", ValueTemplate = $"{{{{ value_json.{key} }}}}" };
        static SensorEntity Power(string id, string name, string topic, string key) =>
            new(id, name, topic) { Unit = "W", DeviceClass = "power", ValueTemplate = $"{{{{ value_json.{key} }}}}" };
        static SensorEntity Value(string id, string name, string topic, string key, string unit, string icon) =>
            new(id, name, topic) { Unit = unit, Icon = icon, ValueTemplate = $"{{{{ value_json.{key} }}}}" };

        yield return Temp("cpu_temp", "CPU Package Temp", cpu, "package_temp");
        yield return Temp("cpu_core_max_temp", "CPU Core Max Temp", cpu, "core_temp_max");
        yield return Value("cpu_load", "CPU Load", cpu, "cpu_load", "%", "mdi:cpu-64-bit");
        yield return Value("ram_used_pct", "RAM Used", cpu, "ram_used_pct", "%", "mdi:memory");
        yield return Value("ram_used_gb", "RAM Used GB", cpu, "ram_used_gb", "GiB", "mdi:memory");
        yield return Power("cpu_power", "CPU Power", cpu, "cpu_power");
        yield return Temp("nvme_1_temp", $"{nvme1} NVMe Temp", cpu, "nvme_1_temp");
        yield return Temp("nvme_2_temp", $"{nvme2} NVMe Temp", cpu, "nvme_2_temp");
        yield return new SensorEntity("nvme_1_free", $"{nvme1} Remaining Space", cpu) { Unit = "GB", DeviceClass = "data_size", ValueTemplate = "{{ value_json.nvme_1_free_gb }}" };
        yield return new SensorEntity("nvme_2_free", $"{nvme2} Remaining Space", cpu) { Unit = "GB", DeviceClass = "data_size", ValueTemplate = "{{ value_json.nvme_2_free_gb }}" };

        yield return Temp("gpu_temp", "GPU Temp", gpu, "gpu_temp");
        yield return Value("gpu_load", "GPU Load", gpu, "gpu_load", "%", "mdi:expansion-card");
        yield return Value("gpu_mem_used", "VRAM Used", gpu, "gpu_mem_used_mb", "MiB", "mdi:expansion-card");
        yield return Value("gpu_mem_pct", "VRAM Used %", gpu, "gpu_mem_used_pct", "%", "mdi:expansion-card");
        yield return Power("gpu_power", "GPU Power Draw", gpu, "gpu_power_w");
        yield return Value("gpu_clock", "GPU Clock", gpu, "gpu_clock_mhz", "MHz", "mdi:clock-fast");
        yield return Power("igpu_power", "iGPU Power Draw", gpu, "igpu_power_w");
        yield return Value("igpu_load", "iGPU Load", gpu, "igpu_load", "%", "mdi:expansion-card");

        yield return new SensorEntity("system_power", "System Power", "sensors/system_power") { Unit = "W", DeviceClass = "power", Icon = "mdi:flash" };

        foreach (var custom in Settings.CustomSensors)
        {
            yield return new SensorEntity(CustomObjectId(custom), string.IsNullOrWhiteSpace(custom.Name) ? custom.SensorId : custom.Name, CustomTopic(custom))
            {
                Unit = NullIfEmpty(SensorUnits.UnitFor(custom.Type)),
                DeviceClass = SensorUnits.DeviceClassFor(custom.Type),
            };
        }
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
