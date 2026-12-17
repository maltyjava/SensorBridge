using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>Suspend/resume and shutdown (from systemd-logind) and display-change notifications, in one place.</summary>
public sealed class PowerEvents : IDisposable
{
    private readonly ILogger<PowerEvents> _log;
    private readonly object _gate = new();
    private LineWatcher? _sleepSignals;
    private Process? _inhibitor;
    private Timer? _displayTimer;
    private string? _connectors;
    private bool _disposed;
    private int _shuttingDown;

    public PowerEvents(ILogger<PowerEvents> log) => _log = log;

    public event Action? Suspending;
    public event Action? Resumed;

    /// <summary>The PC is about to shut down or restart, or the desktop session is ending. Raised once.</summary>
    public event Action? ShuttingDown;
    public event Action? DisplaySettingsChanged;

    public DateTime? LastResume { get; private set; }

    /// <summary>Only Windows has Modern Standby to tell apart; here every sleep raises <see cref="Suspending"/>.</summary>
    public DateTime? StandbySince => null;
    public event Action<DateTime>? StandbyBegan { add { } remove { } }
    public event Action? StandbyEnded { add { } remove { } }
    public void KeepRunningInStandby(bool on) { }

    public void Start()
    {
        _sleepSignals = new LineWatcher("gdbus",
            ["monitor", "--system", "--dest", "org.freedesktop.login1", "--object-path", "/org/freedesktop/login1"], OnLoginSignal);
        HoldSleep();
        _displayTimer = new Timer(_ => CheckDisplays(), null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    private void OnLoginSignal(string line)
    {
        if (PreparingForShutdown(line) == true)
        {
            _log.LogInformation("The PC is shutting down");
            NotifyShuttingDown();
            ReleaseSleep();
            return;
        }
        if (PreparingForSleep(line) is not { } sleeping) return;
        if (sleeping)
        {
            _log.LogInformation("The PC is going to sleep");
            Raise(Suspending, nameof(Suspending));
            ReleaseSleep();
        }
        else
        {
            _log.LogInformation("The PC resumed");
            HoldSleep();
            LastResume = DateTime.UtcNow;
            Raise(Resumed, nameof(Resumed));
        }
    }

    /// <summary>
    /// For the desktop session ending too: signing out or shutting down from the desktop closes SensorBridge before
    /// logind is asked to power off, so logind's signal would come too late.
    /// </summary>
    public void NotifyShuttingDown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 0) Raise(ShuttingDown, nameof(ShuttingDown));
    }

    /// <summary>True when about to shut down or restart, false when that was cancelled, null for any other signal.</summary>
    internal static bool? PreparingForShutdown(string line) =>
        !line.Contains("Manager.PrepareForShutdown ") ? null : line.Contains("(true");

    /// <summary>True when going to sleep, false when waking, null for any other signal.</summary>
    internal static bool? PreparingForSleep(string line) =>
        !line.Contains("Manager.PrepareForSleep ") ? null : line.Contains("(true");

    /// <summary>
    /// A "delay" lock makes logind wait (a few seconds at most) until the handlers above have run, for sleep and shutdown. systemd-inhibit
    /// holds it for as long as cat's input is open, so it is also let go if SensorBridge crashes.
    /// </summary>
    private void HoldSleep()
    {
        lock (_gate)
        {
            if (_inhibitor is not null || _disposed || _shuttingDown != 0) return;
            try
            {
                var psi = Shell.StartInfo("systemd-inhibit",
                    ["--what=sleep:shutdown", "--mode=delay", "--who=SensorBridge", "--why=Publish the PC's state and turn off the cooler first", "cat"]);
                psi.RedirectStandardInput = true;
                _inhibitor = Process.Start(psi);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Could not delay sleep: {Message}", ex.Message);
            }
        }
    }

    private void ReleaseSleep()
    {
        lock (_gate)
        {
            try { _inhibitor?.StandardInput.Close(); }
            catch (Exception ex) { _log.LogDebug(ex, "Releasing the sleep lock failed"); }
            _inhibitor?.Dispose();
            _inhibitor = null;
        }
    }

    /// <summary>The kernel's connector states are cached, so reading them is cheap and works on any desktop.</summary>
    private void CheckDisplays()
    {
        try
        {
            var now = string.Join(';', Directory.GetDirectories("/sys/class/drm", "card*-*").Order()
                .Select(d => $"{d}={Read(d, "status")},{Read(d, "enabled")}"));
            var before = Interlocked.Exchange(ref _connectors, now);
            if (before is not null && before != now) Raise(DisplaySettingsChanged, nameof(DisplaySettingsChanged));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        static string Read(string dir, string file)
        {
            var path = Path.Combine(dir, file);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
    }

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
        _disposed = true;
        _sleepSignals?.Dispose();
        _displayTimer?.Dispose();
        ReleaseSleep();
    }
}
