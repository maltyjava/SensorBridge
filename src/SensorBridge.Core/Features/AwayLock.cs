using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Features;

/// <summary>While away mode is on, display and audio changes are refused (except by away mode itself).</summary>
public sealed partial class AwayLock : ObservableObject
{
    [ObservableProperty] public partial bool IsActive { get; set; }

    /// <summary>The display away mode keeps on; switched back to whenever the desktop turns on another one.</summary>
    public string? Display { get; set; }

    /// <summary>The audio output away mode keeps as the default; switched back to whenever the desktop changes it.</summary>
    public string? Sink { get; set; }

    public bool Blocks(string action, ILogger log)
    {
        if (!IsActive) return false;
        log.LogWarning("Away mode is on; ignoring {Action}", action);
        return true;
    }
}
