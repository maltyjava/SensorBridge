using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Settings;

/// <summary>Things SensorBridge remembers between runs that are not user settings.</summary>
public sealed class RuntimeState
{
    public CoolerMemory Cooler { get; set; } = new();
    public LaptopFanMemory LaptopFans { get; set; } = new();

    /// <summary>Discovery topics published last run, so removed entities can be cleaned up in Home Assistant.</summary>
    public List<string> PublishedDiscoveryTopics { get; set; } = [];

    /// <summary>Windows: where OmenMon was last seen running, for when it isn't running yet.</summary>
    public string OmenMonPath { get; set; } = "";

    /// <summary>The user chose "Don't ask again" on the startup prompt for hardware access.</summary>
    public bool HardwareAccessPromptDismissed { get; set; }

    /// <summary>Whether Keep awake was on last time it was toggled (restored when KeepAwake.RestoreOnStartup is enabled).</summary>
    public bool KeepAwake { get; set; }

    /// <summary>The main window's size and place when it was last closed or hidden.</summary>
    public WindowPlacement? Window { get; set; }
}

/// <summary>Size in device-independent pixels, position in screen pixels (null where the desktop doesn't say, e.g. Wayland).</summary>
public sealed class WindowPlacement
{
    public double Width { get; set; }
    public double Height { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool Maximized { get; set; }
}

public sealed class CoolerMemory
{
    public bool HasValue { get; set; }
    public bool IsOn { get; set; }
    public string Preset { get; set; } = "Manual";
    public int ManualSpeed { get; set; } = 30;
}

public sealed class LaptopFanMemory
{
    public bool HasValue { get; set; }
    public string Preset { get; set; } = "Balanced";
    public int ManualSpeed { get; set; } = 60;
}

public sealed class RuntimeStateStore(ILogger<RuntimeStateStore> log)
{
    private readonly object _gate = new();
    private RuntimeState _state = new();

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.StateFile))
                _state = JsonSerializer.Deserialize<RuntimeState>(File.ReadAllText(AppPaths.StateFile), Json.Options) ?? new();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "state.json could not be read; starting fresh");
            _state = new();
        }
    }

    public T Read<T>(Func<RuntimeState, T> read)
    {
        lock (_gate) return read(_state);
    }

    public void Update(Action<RuntimeState> mutate)
    {
        lock (_gate)
        {
            mutate(_state);
            try { Json.WriteAtomic(AppPaths.StateFile, _state); }
            catch (Exception ex) { log.LogWarning(ex, "Could not write state.json"); }
        }
    }
}
