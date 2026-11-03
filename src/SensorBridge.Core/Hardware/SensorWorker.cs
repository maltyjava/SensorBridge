using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Hardware;

/// <summary>What one read of a group of sensors produced.</summary>
internal sealed record SensorBatch(IReadOnlyList<SensorReading> Readings, IReadOnlyList<LegacySensorMapper.DriveSpace> Drives)
{
    /// <summary>The same sensors and drives with unknown values, so names stay put while the values are out of date.</summary>
    public SensorBatch WithoutValues() => new(
        Readings.Select(r => r with { Value = null }).ToList(),
        Drives.Select(d => d with { FreeGb = null }).ToList());
}

/// <summary>An open group of sensors. Only used on its worker's thread.</summary>
internal interface ISensorSource : IDisposable
{
    int DeviceCount { get; }
    SensorBatch Read();
}

/// <summary>
/// Reads one group of sensors on its own thread, so a driver call that stops responding (seen with NVMe
/// SMART queries) only holds up that group. Such a call can't be aborted; the worker carries on when it
/// returns, and until then <see cref="Current"/> reports the group's values as unknown.
/// </summary>
internal sealed class SensorWorker(string name, Func<ISensorSource> open, Func<TimeSpan> interval, Func<bool> paused, ILogger log)
{
    private static readonly TimeSpan MinimumStaleAfter = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private volatile bool _reopenRequested;
    private SensorBatch? _latest;
    private DateTime _lastRead;
    private DateTime? _busySince;
    private int _deviceCount;
    private string? _error;

    public string Name => name;

    public bool HasRead { get { lock (_gate) return _latest is not null; } }
    public int DeviceCount { get { lock (_gate) return _deviceCount; } }
    public string? Error { get { lock (_gate) return _error; } }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"{name} sensors" };
        _thread.Start();
    }

    /// <summary>Asks the worker to finish. A thread stuck in a driver call is left to exit once the call returns.</summary>
    public void Stop(TimeSpan wait)
    {
        _cts.Cancel();
        _wake.Set();
        if (_thread?.Join(wait) == false) log.LogWarning("{Sensors} sensors did not stop in time (waiting for a driver)", name);
    }

    public void RequestReopen()
    {
        _reopenRequested = true;
        _wake.Set();
    }

    /// <summary>The latest values, or the same sensors with unknown values once those are too old to report.</summary>
    public SensorBatch? Current(DateTime now)
    {
        var staleAfter = TimeSpan.FromTicks(Math.Max(MinimumStaleAfter.Ticks, 3 * interval().Ticks));
        lock (_gate)
        {
            if (_latest is null) return null;
            return now - _lastRead > staleAfter ? _latest.WithoutValues() : _latest;
        }
    }

    /// <summary>True when a call into the hardware has been running for longer than <paramref name="limit"/>.</summary>
    public bool IsStuck(DateTime now, TimeSpan limit)
    {
        lock (_gate) return _busySince is { } since && now - since > limit;
    }

    /// <summary>Time passing while the PC slept says nothing about these sensors.</summary>
    public void ExcuseTimeAway(DateTime now)
    {
        lock (_gate)
        {
            _lastRead = now;
            if (_busySince is not null) _busySince = now;
        }
    }

    private void Run()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            ISensorSource? source = null;
            _reopenRequested = false;
            try
            {
                SetBusy(true);
                source = open();
                lock (_gate) _deviceCount = source.DeviceCount;
                SetBusy(false);

                while (!ct.IsCancellationRequested && !_reopenRequested)
                {
                    if (!paused())
                    {
                        SetBusy(true);
                        var batch = source.Read();
                        lock (_gate)
                        {
                            _latest = batch;
                            _lastRead = DateTime.UtcNow;
                            _busySince = null;
                            _error = null;
                        }
                    }
                    _wake.WaitOne(interval());
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _busySince = null;
                    _error = ex.Message;
                }
                log.LogError(ex, "{Sensors} sensors failed; retrying in 10 seconds", name);
                _wake.WaitOne(TimeSpan.FromSeconds(10));
            }
            finally
            {
                SetBusy(true);
                try { source?.Dispose(); }
                catch (Exception ex) { log.LogDebug(ex, "Closing {Sensors} sensors failed", name); }
                SetBusy(false);
            }
            if (_reopenRequested) log.LogInformation("Re-opening {Sensors} sensors", name);
        }
    }

    private void SetBusy(bool busy)
    {
        lock (_gate) _busySince = busy ? DateTime.UtcNow : null;
    }
}

/// <summary>
/// Home Assistant keeps showing the last value when a key is missing from a sensor's data, but shows "unknown"
/// for null. This adds null for keys that have stayed away for a while, so a lost sensor never looks frozen.
/// </summary>
internal sealed class MissingValues(TimeSpan grace)
{
    private readonly Dictionary<string, DateTime> _lastSeen = [];

    public Dictionary<string, object?> Fill(IReadOnlyDictionary<string, object> values, DateTime now)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, value) in values)
        {
            result[key] = value;
            _lastSeen[key] = now;
        }
        foreach (var (key, seen) in _lastSeen)
        {
            if (!values.ContainsKey(key) && now - seen > grace) result[key] = null;
        }
        return result;
    }
}
