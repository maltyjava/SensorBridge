using LibreHardwareMonitor.Hardware;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Windows: LibreHardwareMonitor, hosted in-process. CPU/GPU/memory and drives each have their own
/// <see cref="Computer"/>, because a drive query can stop responding for hours.
/// </summary>
public sealed partial class HardwareMonitor
{
    /// <summary>Computer.Open and Close replace the library's static state, so they mustn't overlap.</summary>
    private static readonly object LibraryState = new();

    private readonly bool _elevated = Native.IsElevated;
    private Computer? _storageComputer;

    private string StatusNote => _elevated ? "" : " (not elevated: CPU temperature/power unavailable)";

    public bool IsNvidiaAsleep => DgpuPower.NvidiaAsleep();

    /// <summary>A new set of workers opens a new storage computer.</summary>
    private void OnStopped() => _storageComputer = null;

    private ISensorSource OpenCore()
    {
        var cfg = _settings.Current.Hardware;
        var computer = new Computer
        {
            IsCpuEnabled = cfg.Cpu,
            IsGpuEnabled = cfg.Gpu,
            IsMemoryEnabled = cfg.Memory,
            IsMotherboardEnabled = cfg.Motherboard,
            IsControllerEnabled = cfg.Motherboard,
        };
        lock (LibraryState) computer.Open();
        LogOpened(computer);
        return new ComputerSource(computer, _ => [], () =>
        {
            lock (LibraryState) computer.Close();
        }, RequestReopen, _log);
    }

    /// <summary>
    /// Never calls Computer.Close: that would pull the library's static state from under the CPU sensors.
    /// Only the storage group is added and removed, outside the lock because creating it talks to the drives.
    /// </summary>
    private ISensorSource OpenDrives()
    {
        var computer = _storageComputer;
        if (computer is null)
        {
            computer = new Computer();
            lock (LibraryState) computer.Open();
            _storageComputer = computer;
        }
        computer.IsStorageEnabled = _settings.Current.Hardware.Storage;
        LogOpened(computer);
        return new ComputerSource(computer, DriveSpaces, () => computer.IsStorageEnabled = false, () => { }, _log);
    }

    private void LogOpened(Computer computer) =>
        _log.LogInformation("Hardware monitor opened: {Devices}", string.Join(", ", computer.Hardware.Select(h => $"{h.HardwareType} '{h.Name}'")));

    /// <summary>Free space per drive, keyed by the storage hardware LibreHardwareMonitor reports (needs admin), else by disk index.</summary>
    private IReadOnlyList<LegacySensorMapper.DriveSpace> DriveSpaces(IReadOnlyList<(string Id, string Name)> storage)
    {
        var result = new List<LegacySensorMapper.DriveSpace>();
        var unmatched = Disks().ToList();
        foreach (var (id, name) in storage)
        {
            var disk = unmatched.FirstOrDefault(d => d.Model.Equals(name, StringComparison.OrdinalIgnoreCase))
                       ?? unmatched.FirstOrDefault(d => d.Model.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(d.Model, StringComparison.OrdinalIgnoreCase));
            if (disk is null) continue;
            unmatched.Remove(disk);
            result.Add(new(id, name, disk.FreeGb));
        }
        if (storage.Count == 0)
            result.AddRange(unmatched.Select(d => new LegacySensorMapper.DriveSpace(d.Key, d.Model, d.FreeGb)));
        return result;
    }

    private static void Collect(IHardware hw, List<SensorReading> readings, HashSet<string> seenIds, List<(string Id, string Name)> storage, bool nvidiaAsleep = false)
    {
        var type = hw.HardwareType.ToString();
        var hwId = hw.Identifier.ToString();
        if (hw.HardwareType == HardwareType.Storage) storage.Add((hwId, hw.Name));
        var asleep = nvidiaAsleep && hw.HardwareType == HardwareType.GpuNvidia;
        var memoryTotal = asleep ? hw.Sensors.FirstOrDefault(x => x.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase))?.Value : null;

        foreach (var sensor in hw.Sensors)
        {
            // LibreHardwareMonitor occasionally reuses an identifier for two sensors; keep IDs unique.
            var id = sensor.Identifier.ToString();
            if (!seenIds.Add(id))
            {
                id = $"{id}#{sensor.Name}";
                seenIds.Add(id);
            }
            var value = asleep
                ? (float?)DgpuPolling.Asleep(sensor.Name, sensor.SensorType.ToString(), sensor.Value, memoryTotal)
                : sensor.Value;
            if (asleep && value is null && sensor.SensorType is SensorType.Temperature or SensorType.Control or SensorType.Fan) continue;
            readings.Add(new SensorReading(id, hwId, hw.Name, type, sensor.Name, sensor.SensorType.ToString(), value));
        }

        foreach (var sub in hw.SubHardware)
            Collect(sub, readings, seenIds, storage, nvidiaAsleep);
    }

    private sealed class ComputerSource(
        Computer computer,
        Func<IReadOnlyList<(string Id, string Name)>, IReadOnlyList<LegacySensorMapper.DriveSpace>> driveSpaces,
        Action close,
        Action requestReopen,
        ILogger log) : ISensorSource
    {
        private readonly UpdateVisitor _visitor = new();
        private readonly DgpuPolling _dgpu = new();
        private bool _nvidiaWasUnavailable;

        public int DeviceCount => computer.Hardware.Count;

        public SensorBatch Read()
        {
            // Reading an NVIDIA GPU through its driver wakes it, and frequent reads keep an idle one awake
            // (see DgpuPolling), so a laptop's GPU is left alone while Windows has it powered down.
            // If the NVIDIA driver is stopped/updating/resetting (Unavailable), skip it completely and reopen
            // LibreHardwareMonitor once it comes back so we never call into stale NVML handles.
            var hasNvidia = computer.Hardware.Any(h => h.HardwareType == HardwareType.GpuNvidia);
            var now = DateTime.UtcNow;
            var nvidiaState = hasNvidia ? DgpuPower.QueryState() : NvidiaDeviceState.Awake;
            bool asleep;
            bool readNvidia;
            if (hasNvidia && nvidiaState == NvidiaDeviceState.Unavailable)
            {
                if (!_nvidiaWasUnavailable)
                    log.LogWarning("NVIDIA GPU driver is unavailable (e.g. updating or resetting); pausing GPU reads until it returns");
                _nvidiaWasUnavailable = true;
                asleep = true;
                readNvidia = false;
            }
            else
            {
                if (_nvidiaWasUnavailable)
                {
                    _nvidiaWasUnavailable = false;
                    log.LogInformation("NVIDIA GPU driver is back; reopening hardware monitor");
                    requestReopen();
                    asleep = true;
                    readNvidia = false;
                }
                else
                {
                    asleep = hasNvidia && _dgpu.CountsAsAsleep(nvidiaState == NvidiaDeviceState.Asleep, now);
                    readNvidia = _dgpu.ShouldRead(asleep, now);
                }
            }

            _visitor.SkipNvidia = !readNvidia;
            computer.Accept(_visitor);
            if (hasNvidia && readNvidia)
                _dgpu.Read(now, computer.Hardware.Where(h => h.HardwareType == HardwareType.GpuNvidia).SelectMany(h => h.Sensors)
                    .Where(x => x.SensorType == SensorType.Load && x.Name == "GPU Core").Select(x => (double?)x.Value).DefaultIfEmpty().Max());

            var readings = new List<SensorReading>();
            var seenIds = new HashSet<string>();
            var storage = new List<(string Id, string Name)>();
            foreach (var hw in computer.Hardware)
                Collect(hw, readings, seenIds, storage, asleep);
            return new SensorBatch(readings, driveSpaces(storage));
        }

        public void Dispose() => close();
    }

    private sealed class UpdateVisitor : IVisitor
    {
        /// <summary>Leave NVIDIA GPUs alone this time; their sensors keep the last values.</summary>
        public bool SkipNvidia { get; set; }

        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            if (SkipNvidia && hardware.HardwareType == HardwareType.GpuNvidia) return;
            hardware.Update();
            foreach (var sub in hardware.SubHardware) sub.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
