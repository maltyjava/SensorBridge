namespace SensorBridge.Core.Displays;

/// <summary>
/// Desktops remember a layout for every combination of connected monitors and apply it when one is plugged in or
/// switched on, which can turn displays on or off that weren't asked for. Notices that and says which to show instead.
/// </summary>
public sealed class PlugInGuard
{
    /// <summary>How long after a display is plugged in the desktop may still be applying its layout.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(12);

    /// <summary>A display that is back this soon only lost its connection for a moment (e.g. the PC woke); nobody switched it on.</summary>
    public static readonly TimeSpan Blip = TimeSpan.FromSeconds(10);

    private HashSet<string>? _connected;
    private List<string> _on = [];
    private readonly HashSet<string> _newcomers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime At, bool WasOn)> _gone = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _onBefore = [];
    private DateTime _until;

    /// <summary>Forgets a plug-in in progress: the layout was just chosen on purpose.</summary>
    public void Accept(IEnumerable<string> connected, IEnumerable<string> on)
    {
        _connected = new(connected, StringComparer.OrdinalIgnoreCase);
        _on = [.. on];
        _until = default;
    }

    /// <summary>Whether this display was on before the last one was plugged in.</summary>
    public bool WasInUse(string name) => _onBefore.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Call with the configured displays that are connected and on, in settings order. Returns the displays to show, or
    /// null to leave things alone. In Multiple mode nothing that was on is lost and the new display may join. Otherwise
    /// one display stays on: the highest in the settings of the ones in use and the ones just switched on. The fallback
    /// display (e.g. a virtual display dongle) and the laptop screen only count when there is nothing else.
    /// </summary>
    /// <param name="chosen">A display picked on purpose moments ago, which wins over the order.</param>
    public IReadOnlyList<string>? Check(IReadOnlyCollection<string> connected, IReadOnlyCollection<string> on, bool multiple,
        string? chosen, string fallback, string laptop, DateTime now)
    {
        var known = _connected;
        var previouslyOn = _on;
        _connected = new(connected, StringComparer.OrdinalIgnoreCase);
        _on = [.. on];
        if (known is null) return null;

        foreach (var name in known.Where(k => !_connected.Contains(k)))
            _gone[name] = (now, previouslyOn.Contains(name, StringComparer.OrdinalIgnoreCase));
        var added = connected.Where(c => !known.Contains(c)).ToList();
        if (added.Count > 0)
        {
            if (now >= _until)
            {
                _newcomers.Clear();
                _onBefore = previouslyOn;
            }
            foreach (var name in added)
                if (!_gone.Remove(name, out var gone) || gone.WasOn || now - gone.At >= Blip) _newcomers.Add(name);
            _until = now + Window;
        }
        if (now >= _until) return null;

        var before = _onBefore.Where(_connected.Contains).ToList();
        if (multiple)
        {
            if (before.All(k => on.Contains(k, StringComparer.OrdinalIgnoreCase))) return null;
            return before.Union(on, StringComparer.OrdinalIgnoreCase).ToList();
        }

        bool Is(string name, string? other) => name.Equals(other?.Trim(), StringComparison.OrdinalIgnoreCase);
        var candidates = connected
            .Where(c => !Is(c, laptop) && (_newcomers.Contains(c) || before.Contains(c, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        var keep = connected.FirstOrDefault(c => Is(c, chosen))
            ?? candidates.FirstOrDefault(c => !Is(c, fallback))
            ?? candidates.FirstOrDefault();
        return keep is null || (on.Count == 1 && Is(on.First(), keep)) ? null : [keep];
    }
}
