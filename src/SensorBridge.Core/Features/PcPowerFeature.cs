using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class PcPowerFeature(FeatureContext context) : FeatureBase<PcPowerSettings>(context)
{
    public override string Id => "pcpower";
    public override string DisplayName => "PC power";
    public override string Description => "Sleep, hibernate, restart, shut down and lock the PC from Home Assistant or the tray.";
    public override string Icon => "Power24";

    protected override PcPowerSettings SelectSettings(AppSettings s) => s.PcPower;

    /// <summary>Whether this PC can sleep or hibernate at all; what it can't do isn't offered.</summary>
    [ObservableProperty] public partial bool CanSleep { get; private set; } = true;
    [ObservableProperty] public partial bool CanHibernate { get; private set; } = true;

    protected override async Task OnStartAsync(CancellationToken ct)
    {
        await CheckOptionsAsync();
        // Hibernation can be turned on or off while SensorBridge runs.
        RunEvery(() => TimeSpan.FromMinutes(1), async _ => { if (await CheckOptionsAsync()) RegisterEntities(); }, "Sleep and hibernate check", runImmediately: false);
    }

    private async Task<bool> CheckOptionsAsync()
    {
        var (sleep, hibernate) = await Native.SuspendOptionsAsync();
        if (sleep == CanSleep && hibernate == CanHibernate) return false;
        (CanSleep, CanHibernate) = (sleep, hibernate);
        Log.LogInformation("This PC {Sleep} sleep and {Hibernate} hibernate", sleep ? "can" : "can't", hibernate ? "can" : "can't");
        return true;
    }

    public Task SleepAsync() => RunCommandAsync("Sleep", async () =>
    {
        Bridge.BeginPowerTransition("sleep", TimeSpan.FromSeconds(Settings.SleepRecoverySeconds));
        await Task.Delay(1000); // let the offline message reach the broker first
        await SuspendAsync(hibernate: false);
    });

    public Task HibernateAsync() => RunCommandAsync("Hibernate", async () =>
    {
        Bridge.BeginPowerTransition("hibernate", TimeSpan.FromSeconds(Settings.HibernateRecoverySeconds));
        await Task.Delay(1000);
        await SuspendAsync(hibernate: true);
    });

    public Task RestartAsync() => RunCommandAsync("Restart", () =>
    {
        var delay = Settings.RestartDelaySeconds;
        Bridge.BeginPowerTransition("restart", TimeSpan.FromSeconds(delay + 120));
        return ShutdownAsync(restart: true, delay);
    });

    public Task ShutdownAsync() => RunCommandAsync("Shutdown", () =>
    {
        var delay = Settings.ShutdownDelaySeconds;
        Bridge.BeginPowerTransition("shutdown", TimeSpan.FromSeconds(delay + 120));
        return ShutdownAsync(restart: false, delay);
    });

    public Task CancelShutdownAsync() => RunCommandAsync("Cancel shutdown", async () =>
    {
        await Native.CancelShutdownAsync();
        Bridge.EndPowerTransition("shutdown cancelled");
    });

    public Task LockAsync() => RunCommandAsync("Lock", Native.LockAsync);

    private async Task SuspendAsync(bool hibernate)
    {
        Log.LogInformation(hibernate ? "Hibernating" : "Sleeping");
        try
        {
            await Native.SuspendAsync(hibernate, Settings.SleepMethod == SleepMethod.LegacyRundll32);
        }
        catch (Exception ex)
        {
            Log.LogError("{Action} failed: {Message}", hibernate ? "Hibernate" : "Sleep", ex.Message);
            Bridge.EndPowerTransition("suspend failed");
        }
    }

    private async Task ShutdownAsync(bool restart, int delay)
    {
        try
        {
            await Native.ScheduleShutdownAsync(restart, delay);
            // Windows' shutdown.exe shows its own warning.
            if (!OperatingSystem.IsWindows()) Native.Notify("SensorBridge", $"{(restart ? "Restarting" : "Shutting down")} in {delay} seconds");
        }
        catch
        {
            Bridge.EndPowerTransition("shutdown failed");
            throw;
        }
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        if (CanSleep) yield return new ButtonEntity("pc_sleep", "Sleep PC", "control/pc_sleep/cmd", SleepAsync) { Icon = "mdi:sleep" };
        if (CanHibernate) yield return new ButtonEntity("pc_hibernate", "Hibernate PC", "control/pc_hibernate/cmd", HibernateAsync) { Icon = "mdi:power-sleep" };
        yield return new ButtonEntity("pc_restart", "Restart PC", "control/pc_restart/cmd", RestartAsync) { Icon = "mdi:restart" };
        yield return new ButtonEntity("pc_shutdown", "Shutdown PC", "control/pc_shutdown/cmd", ShutdownAsync) { Icon = "mdi:power-off" };
        yield return new ButtonEntity("pc_cancel_shutdown", "Cancel Shutdown", "control/pc_cancel_shutdown/cmd", CancelShutdownAsync) { Icon = "mdi:cancel" };
        yield return new ButtonEntity("pc_lock", "Lock PC", "control/pc_lock/cmd", LockAsync) { Icon = "mdi:lock" };
    }
}
