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
        });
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
        return new ComputerSource(computer, DriveSpaces, () => computer.IsStorageEnabled = false);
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

    private static void Collect(IHardware hw, List<SensorReading> readings, HashSet<string> seenIds, List<(string Id, string Name)> storage)
    {
        var type = hw.HardwareType.ToString();
        var hwId = hw.Identifier.ToString();
        if (hw.HardwareType == HardwareType.Storage) storage.Add((hwId, hw.Name));

        foreach (var sensor in hw.Sensors)
        {
            // LibreHardwareMonitor occasionally reuses an identifier for two sensors; keep IDs unique.
            var id = sensor.Identifier.ToString();
            if (!seenIds.Add(id))
            {
                id = $"{id}#{sensor.Name}";
                seenIds.Add(id);
            }
            readings.Add(new SensorReading(id, hwId, hw.Name, type, sensor.Name, sensor.SensorType.ToString(), sensor.Value));
        }

        foreach (var sub in hw.SubHardware)
            Collect(sub, readings, seenIds, storage);
    }

    private sealed class ComputerSource(
        Computer computer,
        Func<IReadOnlyList<(string Id, string Name)>, IReadOnlyList<LegacySensorMapper.DriveSpace>> driveSpaces,
        Action close) : ISensorSource
    {
        private readonly UpdateVisitor _visitor = new();

        public int DeviceCount => computer.Hardware.Count;

        public SensorBatch Read()
        {
            computer.Accept(_visitor);
            var readings = new List<SensorReading>();
            var seenIds = new HashSet<string>();
            var storage = new List<(string Id, string Name)>();
            foreach (var hw in computer.Hardware)
                Collect(hw, readings, seenIds, storage);
            return new SensorBatch(readings, driveSpaces(storage));
        }

        public void Dispose() => close();
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware) sub.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
