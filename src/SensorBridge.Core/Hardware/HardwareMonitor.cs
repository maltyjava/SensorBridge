using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// Reads the PC's sensors and publishes immutable <see cref="HardwareSnapshot"/>s. Runs while anyone holds a lease.
/// CPU/GPU/memory and drives each have their own <see cref="SensorWorker"/> thread, because a drive query can stop
/// responding for a long time. This class's own thread only combines their results.
/// </summary>
public sealed partial class HardwareMonitor : ObservableObject, IDisposable
{
    /// <summary>A call into the hardware taking this long means a driver has stopped responding.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(60);

    /// <summary>How long the first snapshot waits for the slower group, so entities are announced with real drive names.</summary>
    private static readonly TimeSpan FirstReadingWait = TimeSpan.FromSeconds(10);


    private readonly SettingsStore _settings;
    private readonly ILogger<HardwareMonitor> _log;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly HashSet<string> _stuck = [];
    private volatile SensorWorker[] _workers = [];
    private int _leases;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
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
            ? $"{string.Join(" and ", _stuck)} sensors aren't responding, so they show as unknown. The PC usually recovers by itself; if not, restart the PC."
            : workers.Select(w => w.Error).FirstOrDefault(e => e is not null) is { } error ? $"Error: {error}" : null;

        var devices = workers.Sum(w => w.DeviceCount);
        Status = Problem ?? $"Monitoring {devices} devices";
    }

    private ISensorSource OpenCore()
    {
        var source = new CoreSource(_settings.Current.Hardware);
        _log.LogInformation("Hardware monitor opened: {Devices}", source.Describe());
        return source;
    }

    private ISensorSource OpenDrives() => new DriveSource(_settings.Current.Hardware, Disks);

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

    private IReadOnlyList<DiskInfo> Disks()
    {
        if (DateTime.UtcNow - _disksRefreshed <= TimeSpan.FromSeconds(60)) return _disks;
        _disksRefreshed = DateTime.UtcNow;
        try { _disks = DiskSpace.Query(); }
        catch (Exception ex) { _log.LogDebug(ex, "Disk space query failed"); }
        return _disks;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_leases > 0) StopThread();
            _leases = 0;
        }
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
