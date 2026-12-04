namespace SensorBridge.Core.Displays;

/// <summary>
/// Desktops remember a layout for every combination of connected monitors and apply it when one is plugged in,
/// which can turn off the displays in use. Notices that and says which displays to show instead.
/// </summary>
public sealed class PlugInGuard
{
    /// <summary>How long after a display is plugged in the desktop may still be applying its layout.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(12);

    private HashSet<string>? _connected;
    private List<string> _on = [];
    private HashSet<string> _added = [];
    private List<string> _onBefore = [];
    private DateTime _until;

    /// <summary>Forgets a plug-in in progress: the layout was just chosen on purpose.</summary>
    public void Accept(IEnumerable<string> connected, IEnumerable<string> on)
    {
        _connected = new(connected, StringComparer.OrdinalIgnoreCase);
        _on = [.. on];
        _until = default;
    }

    /// <summary>
    /// Call with the configured displays that are connected and on. Returns the displays to show, or null to leave things alone.
    /// In Multiple mode nothing that was on is lost and the new display may join. Otherwise only the fallback display
    /// (e.g. a virtual display dongle) is kept from taking over, so a monitor that is switched back on still can.
    /// </summary>
    public IReadOnlyList<string>? Check(IReadOnlyCollection<string> connected, IReadOnlyCollection<string> on, bool multiple, string fallback, string laptop, DateTime now)
    {
        var known = _connected;
        var previouslyOn = _on;
        _connected = new(connected, StringComparer.OrdinalIgnoreCase);
        _on = [.. on];
        if (known is null) return null;

        var added = connected.Where(c => !known.Contains(c)).ToList();
        if (added.Count > 0)
        {
            if (now >= _until) (_added, _onBefore) = (new(StringComparer.OrdinalIgnoreCase), previouslyOn);
            _added.UnionWith(added);
            _until = now + Window;
        }
        if (now >= _until) return null;

        if (!multiple && !_added.All(a => a.Equals(fallback.Trim(), StringComparison.OrdinalIgnoreCase))) return null;
        var keep = _onBefore.Where(_connected.Contains).ToList();
        // The laptop screen on its own gives way to any other display, as usual.
        if (!multiple && keep.All(k => k.Equals(laptop.Trim(), StringComparison.OrdinalIgnoreCase))) return null;
        if (keep.Count == 0 || keep.All(k => on.Contains(k, StringComparer.OrdinalIgnoreCase)))
            return null;
        return multiple ? keep.Union(on, StringComparer.OrdinalIgnoreCase).ToList() : keep;
    }
}
