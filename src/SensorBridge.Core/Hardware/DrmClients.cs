using System.Diagnostics;

namespace SensorBridge.Core.Hardware;

/// <summary>
/// How busy a GPU really is, from the time each program's GPU work took (the DRM "fdinfo" counters in
/// /proc/&lt;pid&gt;/fdinfo). The GPU's own sleep counter (RC6) says how long it was awake, which is far more than how
/// long it worked when many programs each wake it briefly. Only this user's programs can be read, which covers the
/// desktop and its apps.
/// </summary>
internal sealed class DrmClients(string root = "/")
{
    /// <summary>Every process is searched this often; in between only those already known to use a GPU.</summary>
    private static readonly TimeSpan FullScanEvery = TimeSpan.FromSeconds(10);

    private readonly Dictionary<int, List<string>> _gpuFds = [];
    private long _lastFullScan;
    private Dictionary<string, Counter>? _previous;
    private long _previousAt;

    /// <summary>One counter of one client: i915 gives busy nanoseconds, xe gives busy cycles out of total cycles.</summary>
    internal readonly record struct Counter(long Busy, long Total);

    /// <summary>The busiest engine's load in percent for the GPU at <paramref name="pciSlot"/>, or null on the first call.</summary>
    public double? BusyPercent(string pciSlot)
    {
        var now = Stopwatch.GetTimestamp();
        var counters = Read(pciSlot, now);
        var previous = _previous;
        var seconds = Stopwatch.GetElapsedTime(_previousAt, now).TotalSeconds;
        _previous = counters;
        _previousAt = now;
        return previous is null ? null : Load(previous, counters, seconds);
    }

    /// <summary>
    /// Per engine, the work done by the clients seen both times, as a share of the time (i915) or of the cycles that
    /// went by (xe); the busiest engine is the GPU's load.
    /// </summary>
    internal static double Load(IReadOnlyDictionary<string, Counter> before, IReadOnlyDictionary<string, Counter> after, double seconds)
    {
        var perEngine = new Dictionary<string, double>();
        foreach (var (key, now) in after)
        {
            if (!before.TryGetValue(key, out var then) || now.Busy < then.Busy) continue;
            var engine = key[(key.IndexOf('|') + 1)..];
            double share = now.Total > 0
                ? (now.Total > then.Total ? (double)(now.Busy - then.Busy) / (now.Total - then.Total) : 0)
                : seconds > 0 ? (now.Busy - then.Busy) / (seconds * 1e9) : 0;
            perEngine[engine] = perEngine.GetValueOrDefault(engine) + share;
        }
        return perEngine.Count == 0 ? 0 : Math.Clamp(perEngine.Values.Max() * 100, 0, 100);
    }

    /// <summary>Counters keyed "client-id|engine". A client open in several processes (after a fork) is counted once.</summary>
    private Dictionary<string, Counter> Read(string pciSlot, long now)
    {
        if (Stopwatch.GetElapsedTime(_lastFullScan, now) >= FullScanEvery || _lastFullScan == 0)
        {
            _lastFullScan = now;
            FindGpuFds();
        }

        var counters = new Dictionary<string, Counter>();
        foreach (var (pid, fds) in _gpuFds.ToList())
        {
            var alive = false;
            foreach (var fd in fds)
            {
                string text;
                try { text = File.ReadAllText(Path.Combine(root, "proc", pid.ToString(), "fdinfo", fd)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                alive = true;
                foreach (var (key, counter) in Parse(text, pciSlot))
                    if (!counters.TryGetValue(key, out var seen) || counter.Busy > seen.Busy) counters[key] = counter;
            }
            if (!alive) _gpuFds.Remove(pid);
        }
        return counters;
    }

    /// <summary>The open /dev/dri files of every process this user can see.</summary>
    private void FindGpuFds()
    {
        _gpuFds.Clear();
        foreach (var dir in Sys.Dirs(Path.Combine(root, "proc")))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            List<string>? found = null;
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
                {
                    var target = new FileInfo(fd).LinkTarget;
                    if (target is not null && target.StartsWith("/dev/dri/", StringComparison.Ordinal)) (found ??= []).Add(Path.GetFileName(fd));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (found is not null) _gpuFds[pid] = found;
        }
    }

    /// <summary>Reads one fdinfo file: its client's counters, if it's a client of the GPU at <paramref name="pciSlot"/>.</summary>
    internal static IEnumerable<(string Key, Counter Counter)> Parse(string fdinfo, string pciSlot)
    {
        string? pdev = null, client = null;
        var busy = new Dictionary<string, long>();
        var cycles = new Dictionary<string, long>();
        var total = new Dictionary<string, long>();
        foreach (var line in fdinfo.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            var number = long.TryParse(value.Split(' ')[0], out var n) ? n : (long?)null;
            if (name == "drm-pdev") pdev = value;
            else if (name == "drm-client-id") client = value;
            else if (number is null) continue;
            else if (name.StartsWith("drm-engine-capacity-")) continue;
            else if (name.StartsWith("drm-engine-")) busy[name["drm-engine-".Length..]] = number.Value;
            else if (name.StartsWith("drm-total-cycles-")) total[name["drm-total-cycles-".Length..]] = number.Value;
            else if (name.StartsWith("drm-cycles-")) cycles[name["drm-cycles-".Length..]] = number.Value;
        }
        if (client is null || pdev != pciSlot) yield break;
        foreach (var (engine, ns) in busy) yield return ($"{client}|{engine}", new Counter(ns, 0));
        foreach (var (engine, c) in cycles)
            if (total.TryGetValue(engine, out var t)) yield return ($"{client}|{engine}", new Counter(c, t));
    }
}
