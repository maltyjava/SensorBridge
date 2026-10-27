using CommunityToolkit.Mvvm.ComponentModel;
using LibreHardwareMonitor.Hardware;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Hosts LibreHardwareMonitor in-process on a dedicated thread (the library is not thread-safe)
/// and publishes immutable <see cref="HardwareSnapshot"/>s. Runs while anyone holds a lease.
/// </summary>
public sealed partial class HardwareMonitor : ObservableObject, IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ILogger<HardwareMonitor> _log;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private int _leases;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private volatile bool _reopenRequested;
    private DateTime _pauseUntil;

    public HardwareMonitor(SettingsStore settings, PowerEvents power, ILogger<HardwareMonitor> log)
    {
        _settings = settings;
        _log = log;
        settings.Changed += (_, e) =>
        {
            var o = e.Old.Hardware;
            var n = e.New.Hardware;
            if (o.Cpu != n.Cpu || o.Gpu != n.Gpu || o.Memory != n.Memory || o.Storage != n.Storage || o.Motherboard != n.Motherboard)
                RequestReopen();
        };
        power.Resumed += () =>
        {
            _pauseUntil = DateTime.UtcNow.AddSeconds(3);
            if (_settings.Current.Hardware.ReopenAfterResume) RequestReopen();
        };
    }

    [ObservableProperty] public partial HardwareSnapshot Latest { get; private set; } = HardwareSnapshot.Empty;
    [ObservableProperty] public partial string Status { get; private set; } = "Not running";

    public event Action<HardwareSnapshot>? Updated;

    /// <summary>Keeps the monitor running until the returned lease is disposed.</summary>
    public IDisposable Acquire()
    {
        lock (_gate)
        {
            if (_leases++ == 0) StartThread();
        }
        return new Lease(this);
    }

    public void RequestReopen()
    {
        _reopenRequested = true;
        _wake.Set();
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_leases == 0) StopThread();
        }
    }

    private void StartThread()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _thread = new Thread(() => Run(ct)) { IsBackground = true, Name = "HardwareMonitor" };
        _thread.Start();
    }

    private void StopThread()
    {
        _cts?.Cancel();
        _wake.Set();
        _thread?.Join(TimeSpan.FromSeconds(5));
        _thread = null;
        _cts?.Dispose();
        _cts = null;
        Latest = HardwareSnapshot.Empty;
        Status = "Not running";
    }

    private void Run(CancellationToken ct)
    {
        var visitor = new UpdateVisitor();
        while (!ct.IsCancellationRequested)
        {
            var cfg = _settings.Current.Hardware;
            Computer? computer = null;
            _reopenRequested = false;
            try
            {
                computer = new Computer
                {
                    IsCpuEnabled = cfg.Cpu,
                    IsGpuEnabled = cfg.Gpu,
                    IsMemoryEnabled = cfg.Memory,
                    IsStorageEnabled = cfg.Storage,
                    IsMotherboardEnabled = cfg.Motherboard,
                    IsControllerEnabled = cfg.Motherboard,
                };
                computer.Open();
                var elevated = Native.IsElevated;
                Status = elevated
                    ? $"Monitoring {computer.Hardware.Count} devices"
                    : $"Monitoring {computer.Hardware.Count} devices (not elevated: CPU temperature/power unavailable)";
                _log.LogInformation("Hardware monitor opened: {Devices}", string.Join(", ", computer.Hardware.Select(h => $"{h.HardwareType} '{h.Name}'")));

                while (!ct.IsCancellationRequested && !_reopenRequested)
                {
                    if (DateTime.UtcNow >= _pauseUntil)
                    {
                        computer.Accept(visitor);
                        var snapshot = BuildSnapshot(computer);
                        Latest = snapshot;
                        Updated?.Invoke(snapshot);
                    }
                    _wake.WaitOne(TimeSpan.FromSeconds(Math.Clamp(_settings.Current.Hardware.UpdateIntervalSeconds, 1, 60)));
                }
            }
            catch (Exception ex)
            {
                Status = $"Error: {ex.Message}";
                _log.LogError(ex, "Hardware monitor failed; retrying in 10 seconds");
                _wake.WaitOne(TimeSpan.FromSeconds(10));
            }
            finally
            {
                try { computer?.Close(); }
                catch (Exception ex) { _log.LogDebug(ex, "Computer.Close failed"); }
            }
            if (_reopenRequested) _log.LogInformation("Re-opening hardware monitor");
        }
    }

    private IReadOnlyList<DiskInfo> _disks = [];
    private DateTime _disksRefreshed = DateTime.MinValue;

    private HardwareSnapshot BuildSnapshot(IComputer computer)
    {
        var readings = new List<SensorReading>();
        var seenIds = new HashSet<string>();
        var storage = new List<(string Id, string Name)>();
        foreach (var hw in computer.Hardware)
            Collect(hw, readings, seenIds, storage);

        var (total, available) = Native.PhysicalMemory();
        var mapped = LegacySensorMapper.Map(new LegacySensorMapper.Inputs(readings, DriveSpaces(storage), total, available, Native.CpuUsagePercent()));
        return new HardwareSnapshot(readings, mapped.Cpu, mapped.Gpu, mapped.CpuTemperature, DateTime.UtcNow);
    }

    /// <summary>Free space per drive, keyed by the storage hardware LibreHardwareMonitor reports (needs admin), else by disk index.</summary>
    private IReadOnlyList<LegacySensorMapper.DriveSpace> DriveSpaces(List<(string Id, string Name)> storage)
    {
        if (DateTime.UtcNow - _disksRefreshed > TimeSpan.FromSeconds(60))
        {
            _disksRefreshed = DateTime.UtcNow;
            try { _disks = DiskSpace.Query(); }
            catch (Exception ex) { _log.LogDebug(ex, "Disk space query failed"); }
        }

        var result = new List<LegacySensorMapper.DriveSpace>();
        var unmatched = _disks.ToList();
        foreach (var (id, name) in storage)
        {
            var disk = unmatched.FirstOrDefault(d => d.Model.Equals(name, StringComparison.OrdinalIgnoreCase))
                       ?? unmatched.FirstOrDefault(d => d.Model.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(d.Model, StringComparison.OrdinalIgnoreCase));
            if (disk is null) continue;
            unmatched.Remove(disk);
            result.Add(new(id, name, disk.FreeGb));
        }
        if (storage.Count == 0)
            result.AddRange(unmatched.Select(d => new LegacySensorMapper.DriveSpace($"/disk/{d.Index}", d.Model, d.FreeGb)));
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

    public void Dispose()
    {
        lock (_gate)
        {
            if (_leases > 0) StopThread();
            _leases = 0;
        }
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

    private sealed class Lease(HardwareMonitor owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release();
        }
    }
}
