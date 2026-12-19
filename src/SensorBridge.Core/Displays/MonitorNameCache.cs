namespace SensorBridge.Core.Displays;

/// <summary>
/// Remembers what each display connector said about its monitor. Asking again wakes a sleeping GPU for most of a second if the
/// monitor is plugged into that GPU, so it's only done when the connector changed (listing the connectors wakes nothing).
/// </summary>
public sealed class MonitorNameCache<T>(Func<T?, bool> found)
{
    /// <summary>A monitor that was only just plugged in or switched on may not answer yet, so it's asked this often.</summary>
    public const int Attempts = 6;

    private sealed record Entry(bool Available, bool Active, T? Name, int Asked);

    private readonly Dictionary<string, Entry> _entries = [];

    public T? Get(string connector, bool available, bool active, Func<T?> ask)
    {
        var known = _entries.GetValueOrDefault(connector);
        if (known is not null && (known.Available != available || known.Active != active)) known = null;
        if (known is not null && (!available || found(known.Name) || known.Asked >= Attempts)) return known.Name;
        var name = ask();
        _entries[connector] = new(available, active, name, (known?.Asked ?? 0) + 1);
        return name;
    }

    /// <summary>Forgets the connectors that are gone.</summary>
    public void Keep(IReadOnlySet<string> connectors)
    {
        foreach (var gone in _entries.Keys.Where(k => !connectors.Contains(k)).ToList()) _entries.Remove(gone);
    }

    public void Clear() => _entries.Clear();
}
