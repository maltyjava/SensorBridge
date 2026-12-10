using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace SensorBridge.Core.Platform;

/// <summary>Windows suspend/resume, shutdown and display-change notifications, in one place.</summary>
public sealed class PowerEvents : IDisposable
{
    private readonly ILogger<PowerEvents> _log;
    private int _shuttingDown;

    /// <summary>Create it on the UI thread: SystemEvents only delivers power notifications to a thread with a message loop.</summary>
    public PowerEvents(ILogger<PowerEvents> log)
    {
        _log = log;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
    }

    public event Action? Suspending;
    public event Action? Resumed;
    public event Action? DisplaySettingsChanged;

    /// <summary>The PC is about to shut down or restart, or the user is signing out. Raised once.</summary>
    public event Action? ShuttingDown;

    /// <summary>The notifications start with the constructor; this matches the Linux version.</summary>
    public void Start() { }

    public void NotifyShuttingDown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0) return;
        _log.LogInformation("Windows is shutting down or signing out");
        Raise(ShuttingDown, nameof(ShuttingDown));
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e) => NotifyShuttingDown();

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
        SystemEvents.SessionEnding -= OnSessionEnding;
    }
}
