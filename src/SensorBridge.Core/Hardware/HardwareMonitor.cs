using CommunityToolkit.Mvvm.ComponentModel;
using LibreHardwareMonitor.Hardware;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Hosts LibreHardwareMonitor in-process and publishes immutable <see cref="HardwareSnapshot"/>s. Runs while anyone
/// holds a lease. CPU/GPU/memory and drives each have their own <see cref="Computer"/> and <see cref="SensorWorker"/>
/// thread, because a drive query can stop responding for hours. This class's own thread only combines their results.
/// </summary>
public sealed partial class HardwareMonitor : ObservableObject, IDisposable
{
    /// <summary>A call into the hardware taking this long means a driver has stopped responding.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(60);

    /// <summary>How long the first snapshot waits for the slower group, so entities are announced with real drive names.</summary>
    private static readonly TimeSpan FirstReadingWait = TimeSpan.FromSeconds(10);

    /// <summary>Computer.Open and Close replace the library's static state, so they mustn't overlap.</summary>
    private static readonly object LibraryState = new();

    private readonly SettingsStore _settings;
    private readonly ILogger<HardwareMonitor> _log;
    private readonly bool _elevated = Native.IsElevated;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly HashSet<string> _stuck = [];
    private volatile SensorWorker[] _workers = [];
    private int _leases;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private Computer? _storageComputer;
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

    /// <summary>What's wrong with the sensors right now, if anything.</summary>
    [ObservableProperty] public partial string? Problem { get; private set; }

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
        foreach (var worker in _workers) worker.RequestReopen();
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_leases == 0) StopThread();
        }
    }

    private TimeSpan UpdateInterval => TimeSpan.FromSeconds(Math.Clamp(_settings.Current.Hardware.UpdateIntervalSeconds, 1, 60));
    private TimeSpan DriveInterval => TimeSpan.FromSeconds(Math.Clamp(_settings.Current.Hardware.DriveIntervalSeconds, 1, 600));
    private bool Paused => DateTime.UtcNow < _pauseUntil;

    private void StartThread()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _storageComputer = null;
        _workers =
        [
            new SensorWorker("CPU and GPU", OpenCore, () => UpdateInterval, () => Paused, _log),
            new SensorWorker("Drive", OpenDrives, () => DriveInterval, () => Paused, _log),
        ];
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
        _workers = [];
        Latest = HardwareSnapshot.Empty;
        Problem = null;
        Status = "Not running";
    }

    private void Run(CancellationToken ct)
    {
        _stuck.Clear();
        var workers = _workers;
        foreach (var worker in workers) worker.Start();

        var started = DateTime.UtcNow;
        var lastTick = started;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            if (now - lastTick > UpdateInterval + TimeSpan.FromSeconds(15))
            {
                foreach (var worker in workers) worker.ExcuseTimeAway(now);
            }
            lastTick = now;

            try
            {
                ReportHealth(workers, now);
                if (now >= _pauseUntil && (workers.All(w => w.HasRead) || now - started > FirstReadingWait))
                {
                    var snapshot = BuildSnapshot(workers, now);
                    Latest = snapshot;
                    Updated?.Invoke(snapshot);
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not publish hardware readings");
            }
            _wake.WaitOne(UpdateInterval);
        }
        foreach (var worker in workers) worker.Stop(TimeSpan.FromSeconds(2));
    }

    private void ReportHealth(IReadOnlyList<SensorWorker> workers, DateTime now)
    {
        foreach (var worker in workers)
        {
            if (worker.IsStuck(now, StuckAfter))
            {
                if (_stuck.Add(worker.Name))
                    _log.LogError("{Sensors} sensors stopped responding: a driver call hasn't returned for {Seconds} seconds. Their values show as unknown until it does.", worker.Name, StuckAfter.TotalSeconds);
            }
            else if (_stuck.Remove(worker.Name))
            {
                _log.LogInformation("{Sensors} sensors are responding again", worker.Name);
            }
        }

        Problem = _stuck.Count > 0
            ? $"{string.Join(" and ", _stuck)} sensors aren't responding, so they show as unknown. Windows usually recovers by itself; if not, restart the PC."
            : workers.Select(w => w.Error).FirstOrDefault(e => e is not null) is { } error ? $"Error: {error}" : null;

        var devices = workers.Sum(w => w.DeviceCount);
        Status = Problem ?? (_elevated
            ? $"Monitoring {devices} devices"
            : $"Monitoring {devices} devices (not elevated: CPU temperature/power unavailable)");
    }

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

    private IReadOnlyList<DiskInfo> _disks = [];
    private DateTime _disksRefreshed = DateTime.MinValue;

    private static HardwareSnapshot BuildSnapshot(IReadOnlyList<SensorWorker> workers, DateTime now)
    {
        var batches = workers.Select(w => w.Current(now)).OfType<SensorBatch>().ToList();
        var readings = batches.SelectMany(b => b.Readings).ToList();
        var drives = batches.SelectMany(b => b.Drives).ToList();
        var (total, available) = Native.PhysicalMemory();
        var mapped = LegacySensorMapper.Map(new LegacySensorMapper.Inputs(readings, drives, total, available, Native.CpuUsagePercent()));
        return new HardwareSnapshot(readings, mapped.Cpu, mapped.Gpu, mapped.CpuTemperature, now);
    }

    /// <summary>Free space per drive, keyed by the storage hardware LibreHardwareMonitor reports (needs admin), else by disk index.</summary>
    private IReadOnlyList<LegacySensorMapper.DriveSpace> DriveSpaces(IReadOnlyList<(string Id, string Name)> storage)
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

    private sealed class Lease(HardwareMonitor owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release();
        }
    }
}
