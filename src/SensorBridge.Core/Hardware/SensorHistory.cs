namespace SensorBridge.Core.Hardware;

public readonly record struct SensorSample(DateTime Time, double? Value);

/// <summary>
/// Recent values of one sensor (for graphs) and its minimum, maximum and average since the last reset. Not
/// thread-safe: the app updates and reads it on the UI thread.
/// </summary>
public sealed class SensorHistory(TimeSpan keep)
{
    private readonly List<SensorSample> _samples = [];
    private int _start; // samples before this index have expired
    private double _sum;
    private int _count;

    public TimeSpan Keep { get; } = keep;
    public double? Latest { get; private set; }
    public double? Min { get; private set; }
    public double? Max { get; private set; }
    public double? Average => _count == 0 ? null : _sum / _count;
    /// <summary>Changes on every sample, so a graph knows to redraw.</summary>
    public int Revision { get; private set; }

    public void Add(DateTime time, double? value)
    {
        _samples.Add(new SensorSample(time, value));
        var cutoff = time - Keep;
        while (_start < _samples.Count && _samples[_start].Time < cutoff) _start++;
        if (_start > 256 && _start > _samples.Count / 2)
        {
            _samples.RemoveRange(0, _start);
            _start = 0;
        }

        Latest = value;
        if (value is { } v && double.IsFinite(v))
        {
            Min = Min is { } min ? Math.Min(min, v) : v;
            Max = Max is { } max ? Math.Max(max, v) : v;
            _sum += v;
            _count++;
        }
        Revision++;
    }

    /// <summary>Starts min, max and average again from the next sample. The graph keeps its history.</summary>
    public void ResetStats()
    {
        Min = Max = null;
        _sum = 0;
        _count = 0;
        Revision++;
    }

    /// <summary>The kept samples from <paramref name="from"/> on, oldest first.</summary>
    public IReadOnlyList<SensorSample> Since(DateTime from)
    {
        var list = new List<SensorSample>();
        for (var i = _start; i < _samples.Count; i++)
            if (_samples[i].Time >= from) list.Add(_samples[i]);
        return list;
    }

    public bool HasValues => Min is not null || Since(DateTime.MinValue).Any(s => s.Value is not null);
}
