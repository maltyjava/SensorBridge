using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace SensorBridge.Core.Platform;

/// <summary>Windows suspend/resume and display-change notifications, in one place.</summary>
public sealed class PowerEvents : IDisposable
{
    private readonly ILogger<PowerEvents> _log;

    public PowerEvents(ILogger<PowerEvents> log)
    {
        _log = log;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public event Action? Suspending;
    public event Action? Resumed;
    public event Action? DisplaySettingsChanged;

    public DateTime? LastResume { get; private set; }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                _log.LogInformation("Windows is going to sleep");
                Raise(Suspending, nameof(Suspending));
                break;
            case PowerModes.Resume:
                _log.LogInformation("Windows resumed");
                LastResume = DateTime.UtcNow;
                Raise(Resumed, nameof(Resumed));
                break;
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Raise(DisplaySettingsChanged, nameof(DisplaySettingsChanged));

    private void Raise(Action? handlers, string name)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception ex) { _log.LogError(ex, "{Event} handler failed", name); }
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }
}
