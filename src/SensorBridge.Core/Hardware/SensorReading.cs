namespace SensorBridge.Core.Hardware;

/// <summary>One LibreHardwareMonitor sensor value, detached from the library's live objects.</summary>
public sealed record SensorReading(
    string Id,
    string HardwareId,
    string HardwareName,
    string HardwareType,
    string Name,
    string Type,
    float? Value)
{
    public string Unit => SensorUnits.UnitFor(Type);

    public string DisplayValue => Value is { } v ? $"{v:0.##} {Unit}".TrimEnd() : "—";
}

public sealed class HardwareSnapshot
{
    public static readonly HardwareSnapshot Empty = new([], new Dictionary<string, object>(), new Dictionary<string, object>(), null, DateTime.MinValue);

    public HardwareSnapshot(
        IReadOnlyList<SensorReading> sensors,
        IReadOnlyDictionary<string, object> cpu,
        IReadOnlyDictionary<string, object> gpu,
        double? cpuTemperature,
        DateTime timestamp)
    {
        Sensors = sensors;
        Cpu = cpu;
        Gpu = gpu;
        CpuTemperature = cpuTemperature;
        Timestamp = timestamp;
        _byId = sensors.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
    }

    private readonly Dictionary<string, SensorReading> _byId;

    public IReadOnlyList<SensorReading> Sensors { get; }

    /// <summary>Values published on sensors/cpu (same keys as SensorBridge 1.x).</summary>
    public IReadOnlyDictionary<string, object> Cpu { get; }

    /// <summary>Values published on sensors/gpu (same keys as SensorBridge 1.x).</summary>
    public IReadOnlyDictionary<string, object> Gpu { get; }

    /// <summary>CPU package temperature, or the hottest core if the package sensor is missing.</summary>
    public double? CpuTemperature { get; }

    public DateTime Timestamp { get; }

    public SensorReading? Find(string id) => _byId.GetValueOrDefault(id);

    public double? CpuValue(string key) => Cpu.TryGetValue(key, out var v) && v is double d ? d : null;
    public double? GpuValue(string key) => Gpu.TryGetValue(key, out var v) && v is double d ? d : null;
}

public static class SensorUnits
{
    public static string UnitFor(string sensorType) => sensorType switch
    {
        "Temperature" => "°C",
        "Power" => "W",
        "Voltage" => "V",
        "Current" => "A",
        "Clock" => "MHz",
        "Load" or "Control" or "Level" or "Humidity" => "%",
        "Fan" => "RPM",
        "Flow" => "L/h",
        "Data" => "GB",
        "SmallData" => "MB",
        "Throughput" => "B/s",
        "Frequency" => "Hz",
        "Energy" => "mWh",
        "Noise" => "dBA",
        "TimeSpan" => "s",
        _ => "",
    };

    /// <summary>Home Assistant device class for a LibreHardwareMonitor sensor type, if one fits.</summary>
    public static string? DeviceClassFor(string sensorType) => sensorType switch
    {
        "Temperature" => "temperature",
        "Power" => "power",
        "Voltage" => "voltage",
        "Current" => "current",
        "Data" or "SmallData" => "data_size",
        "Throughput" => "data_rate",
        "Frequency" or "Clock" => "frequency",
        "Humidity" => "humidity",
        "TimeSpan" => "duration",
        _ => null,
    };
}
