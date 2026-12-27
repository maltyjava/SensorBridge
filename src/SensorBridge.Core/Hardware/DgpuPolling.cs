namespace SensorBridge.Core.Hardware;

/// <summary>
/// Decides when the NVIDIA GPU of a laptop may be read without keeping it awake. Talking to the driver wakes a
/// sleeping GPU, and even brief queries every few seconds stop an idle one from going to sleep. So the GPU is never
/// read while asleep, is read every update while it's working, and only now and then while it's awake but idle,
/// which leaves the driver long enough to put it to sleep.
/// </summary>
public sealed class DgpuPolling(TimeSpan idleInterval)
{
    /// <summary>On LAPTOP (RTX 5080) a read every 2 or 5 s kept an idle GPU awake; every 10 s it went to sleep.</summary>
    public static readonly TimeSpan DefaultIdleInterval = TimeSpan.FromSeconds(15);

    /// <summary>Above this load the GPU counts as working and is read on every update.</summary>
    private const double BusyLoad = 0;

    /// <summary>Other programs wake the GPU for a second or so; reading it then would only keep it awake longer.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1.5);

    private DateTime _lastRead = DateTime.MinValue;
    private DateTime? _awakeSince;
    private bool _slept;
    private bool _busy = true;

    public TimeSpan IdleInterval { get; } = idleInterval;

    /// <summary>True when the last read reported active GPU load (so NVML can stay open without blocking D3cold).</summary>
    public bool IsBusy => _busy;

    public DgpuPolling() : this(DefaultIdleInterval) { }

    /// <summary>Whether to read the GPU now. <paramref name="asleep"/>: see <see cref="CountsAsAsleep"/>.</summary>
    public bool ShouldRead(bool asleep, DateTime now)
    {
        if (asleep) return false;
        return _busy || now - _lastRead >= IdleInterval;
    }

    /// <summary>Call after a read with the GPU's load (null if it wasn't reported).</summary>
    public void Read(DateTime now, double? load)
    {
        _lastRead = now;
        _busy = load is > BusyLoad;
    }

    /// <summary>
    /// Whether the GPU counts as asleep: while the system has it powered down, and until it has stayed awake for a moment.
    /// After that it is read straight away.
    /// </summary>
    public bool CountsAsAsleep(bool poweredDown, DateTime now)
    {
        if (poweredDown)
        {
            _slept = _busy = true;
            _awakeSince = null;
            return true;
        }
        if (!_slept) return false;
        _awakeSince ??= now;
        if (now - _awakeSince < SettleTime) return true;
        _slept = false;
        return false;
    }

    /// <summary>
    /// What a sensor of a sleeping GPU reads, from its last value: no load, power, clock or memory in use, and an
    /// unknown temperature and fan. <paramref name="memoryTotal"/> fills in free memory.
    /// </summary>
    public static double? Asleep(string name, string type, double? last, double? memoryTotal) => (name, type) switch
    {
        (_, "Temperature" or "Control" or "Fan") => null,
        (_, "Load" or "Power" or "Clock" or "Throughput") => 0,
        _ when name.Contains("Used", StringComparison.OrdinalIgnoreCase) => 0,
        _ when name.Contains("Free", StringComparison.OrdinalIgnoreCase) => memoryTotal ?? last,
        _ => last,
    };
}
