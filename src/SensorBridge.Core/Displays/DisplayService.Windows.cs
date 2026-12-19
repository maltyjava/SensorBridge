using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Settings;
using static SensorBridge.Core.Displays.Ccd;

namespace SensorBridge.Core.Displays;

/// <summary>
/// Reads and changes which monitors are part of the desktop using the CCD API directly, falling back to the
/// DisplayConfig PowerShell module (if installed) when Windows refuses a change.
/// </summary>
public sealed partial class DisplayService(ILogger<DisplayService> log)
{
    private readonly object _gate = new();
    private readonly PowerShellDisplayConfig _powerShell = new(log);
    private readonly MonitorNameCache<DISPLAYCONFIG_TARGET_DEVICE_NAME?> _names = new(name => !string.IsNullOrEmpty(name?.monitorDevicePath));

    public DisplayBackend Backend { get; set; } = DisplayBackend.Auto;

    [GeneratedRegex(@"DISPLAY#(?<id>[^#]+)#", RegexOptions.IgnoreCase)]
    private static partial Regex MonitorIdPattern();

    /// <summary>The display layout changed, so look at every monitor again.</summary>
    public void ForgetNames()
    {
        lock (_gate) _names.Clear();
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        lock (_gate)
        {
            var (all, _) = Query(QDC_ALL_PATHS);
            var (active, _) = Query(QDC_ONLY_ACTIVE_PATHS);
            var activeKeys = active.Select(p => TargetKey(p.targetInfo)).ToHashSet();

            var monitors = new List<MonitorInfo>();
            foreach (var group in all.GroupBy(p => TargetKey(p.targetInfo)))
            {
                var path = group.First();
                var isActive = activeKeys.Contains(group.Key);
                var isAvailable = group.Any(p => p.targetInfo.targetAvailable != 0);
                var name = _names.Get(group.Key, isAvailable, isActive, () => TargetName(path.targetInfo.adapterId, path.targetInfo.id));
                var devicePath = name?.monitorDevicePath ?? "";
                if (devicePath.Length == 0 && !isActive) continue; // an empty connector

                var match = MonitorIdPattern().Match(devicePath);
                monitors.Add(new MonitorInfo(
                    group.Key,
                    match.Success ? match.Groups["id"].Value.ToUpperInvariant() : "",
                    string.IsNullOrWhiteSpace(name?.monitorFriendlyDeviceName) ? "(unnamed display)" : name.Value.monitorFriendlyDeviceName,
                    devicePath,
                    isActive,
                    isAvailable));
            }
            _names.Keep(all.Select(p => TargetKey(p.targetInfo)).ToHashSet());
            return monitors;
        }
    }

    /// <summary>Makes exactly <paramref name="targets"/> active; everything else is removed from the desktop.</summary>
    public void SetActive(IReadOnlyCollection<MonitorInfo> targets)
    {
        if (targets.Count == 0) throw new DisplayException("At least one display must stay on.");
        if (Backend != DisplayBackend.PowerShellModule)
        {
            try
            {
                SetActiveNative(targets);
                return;
            }
            catch (DisplayException) when (Backend == DisplayBackend.Auto && _powerShell.IsInstalledAsync().GetAwaiter().GetResult())
            {
                // Falls through to the module.
            }
        }
        if (!_powerShell.IsInstalledAsync().GetAwaiter().GetResult())
            throw new DisplayException("The DisplayConfig PowerShell module isn't installed (Install-Module DisplayConfig).");
        var on = targets.Select(t => t.MonitorId).Where(id => id.Length > 0).ToList();
        var off = GetMonitors().Where(m => m.MonitorId.Length > 0 && !on.Contains(m.MonitorId)).Select(m => m.MonitorId).ToList();
        _powerShell.SetActiveAsync(on, off).GetAwaiter().GetResult();
    }

    private void SetActiveNative(IReadOnlyCollection<MonitorInfo> targets)
    {
        lock (_gate)
        {
            var (paths, modes) = Query(QDC_ALL_PATHS);
            var desired = targets.Select(t => t.Key).ToHashSet();
            var result = new List<DISPLAYCONFIG_PATH_INFO>();
            var keptTargets = new HashSet<string>();
            var usedSources = new HashSet<(long, uint)>();

            // Keep monitors that are already on exactly as they are.
            foreach (var p in paths.Where(p => (p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0))
            {
                var key = TargetKey(p.targetInfo);
                if (!desired.Contains(key) || !keptTargets.Add(key)) continue;
                result.Add(p);
                usedSources.Add((p.sourceInfo.adapterId.Value, p.sourceInfo.id));
            }

            // Turn on the others, each with a source output that isn't already driving a monitor.
            foreach (var target in targets.Where(t => !keptTargets.Contains(t.Key)))
            {
                var candidates = paths
                    .Where(p => TargetKey(p.targetInfo) == target.Key)
                    .OrderByDescending(p => p.targetInfo.targetAvailable)
                    .ToList();
                var index = candidates.FindIndex(p => !usedSources.Contains((p.sourceInfo.adapterId.Value, p.sourceInfo.id)));
                if (index < 0) throw new DisplayException($"No free display output for {target.FriendlyName}.");

                var chosen = candidates[index];
                chosen.flags |= DISPLAYCONFIG_PATH_ACTIVE;
                chosen.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                chosen.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                result.Add(chosen);
                usedSources.Add((chosen.sourceInfo.adapterId.Value, chosen.sourceInfo.id));
            }

            var pathArray = result.ToArray();
            var modeArray = CompactModes(pathArray, modes);
            NormalisePositions(modeArray);

            var rc = SetDisplayConfig((uint)pathArray.Length, pathArray, (uint)modeArray.Length, modeArray,
                SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
            if (rc == ERROR_SUCCESS) return;

            log.LogDebug("SetDisplayConfig with modes failed ({Code}); retrying and letting Windows choose modes", rc);
            for (var i = 0; i < pathArray.Length; i++)
            {
                pathArray[i].sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                pathArray[i].targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            }
            rc = SetDisplayConfig((uint)pathArray.Length, pathArray, 0, null,
                SDC_APPLY | SDC_TOPOLOGY_SUPPLIED | SDC_ALLOW_PATH_ORDER_CHANGES);
            if (rc != ERROR_SUCCESS) throw new DisplayException($"Windows rejected the display change (error {rc}).");
        }
    }

    /// <summary>Last resort: extend the desktop to every connected display.</summary>
    public bool ExtendAll()
    {
        lock (_gate) return SetDisplayConfig(0, null, 0, null, SDC_TOPOLOGY_EXTEND | SDC_APPLY) == ERROR_SUCCESS;
    }

    /// <summary>Keeps only the modes referenced by the new paths and rewrites the indexes to match.</summary>
    private static DISPLAYCONFIG_MODE_INFO[] CompactModes(DISPLAYCONFIG_PATH_INFO[] paths, DISPLAYCONFIG_MODE_INFO[] modes)
    {
        var compact = new List<DISPLAYCONFIG_MODE_INFO>();
        var remap = new Dictionary<uint, uint>();
        uint Map(uint index)
        {
            if (index == DISPLAYCONFIG_PATH_MODE_IDX_INVALID || index >= modes.Length) return DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            if (!remap.TryGetValue(index, out var mapped))
            {
                mapped = (uint)compact.Count;
                compact.Add(modes[index]);
                remap[index] = mapped;
            }
            return mapped;
        }
        for (var i = 0; i < paths.Length; i++)
        {
            paths[i].sourceInfo.modeInfoIdx = Map(paths[i].sourceInfo.modeInfoIdx);
            paths[i].targetInfo.modeInfoIdx = Map(paths[i].targetInfo.modeInfoIdx);
        }
        return compact.ToArray();
    }

    /// <summary>The remaining desktop must start at (0,0), otherwise Windows rejects it after removing a monitor.</summary>
    private static void NormalisePositions(DISPLAYCONFIG_MODE_INFO[] modes)
    {
        var sources = Enumerable.Range(0, modes.Length).Where(i => modes[i].infoType == DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE).ToList();
        if (sources.Count == 0) return;
        var minX = sources.Min(i => modes[i].mode.sourceMode.position.x);
        var minY = sources.Min(i => modes[i].mode.sourceMode.position.y);
        foreach (var i in sources)
        {
            modes[i].mode.sourceMode.position.x -= minX;
            modes[i].mode.sourceMode.position.y -= minY;
        }
    }

    private static string TargetKey(DISPLAYCONFIG_PATH_TARGET_INFO t) => $"{t.adapterId.Value:X}:{t.id}";
}
