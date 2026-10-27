using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed class PcPowerFeature(FeatureContext context) : FeatureBase<PcPowerSettings>(context)
{
    public override string Id => "pcpower";
    public override string DisplayName => "PC power";
    public override string Description => "Sleep, hibernate, restart, shut down and lock the PC from Home Assistant or the tray.";
    public override string Icon => "Power24";

    protected override PcPowerSettings SelectSettings(AppSettings s) => s.PcPower;

    public Task SleepAsync() => RunCommandAsync("Sleep", async () =>
    {
        Bridge.BeginPowerTransition("sleep", TimeSpan.FromSeconds(Settings.SleepRecoverySeconds));
        await Task.Delay(1000); // let the offline message reach the broker first
        Suspend(hibernate: false);
    });

    public Task HibernateAsync() => RunCommandAsync("Hibernate", async () =>
    {
        Bridge.BeginPowerTransition("hibernate", TimeSpan.FromSeconds(Settings.HibernateRecoverySeconds));
        await Task.Delay(1000);
        Suspend(hibernate: true);
    });

    public Task RestartAsync() => RunCommandAsync("Restart", () =>
    {
        var delay = Settings.RestartDelaySeconds;
        Bridge.BeginPowerTransition("restart", TimeSpan.FromSeconds(delay + 120));
        Shutdown($"/r /t {delay} /c \"SensorBridge: restarting in {delay} seconds\"");
        return Task.CompletedTask;
    });

    public Task ShutdownAsync() => RunCommandAsync("Shutdown", () =>
    {
        var delay = Settings.ShutdownDelaySeconds;
        Bridge.BeginPowerTransition("shutdown", TimeSpan.FromSeconds(delay + 120));
        Shutdown($"/s /t {delay} /c \"SensorBridge: shutting down in {delay} seconds\"");
        return Task.CompletedTask;
    });

    public Task CancelShutdownAsync() => RunCommandAsync("Cancel shutdown", () =>
    {
        Shutdown("/a");
        Bridge.EndPowerTransition("shutdown cancelled");
        return Task.CompletedTask;
    });

    public Task LockAsync() => RunCommandAsync("Lock", () =>
    {
        if (!Native.LockWorkStation()) Log.LogWarning("LockWorkStation failed");
        return Task.CompletedTask;
    });

    private void Suspend(bool hibernate)
    {
        Log.LogInformation(hibernate ? "Hibernating" : "Sleeping");
        if (Settings.SleepMethod == SleepMethod.LegacyRundll32)
        {
            Run("rundll32.exe", hibernate ? "powrprof.dll,SetSuspendState 1,1,0" : "powrprof.dll,SetSuspendState 0,1,0");
            return;
        }
        try
        {
            Native.Suspend(hibernate);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "SetSuspendState failed");
            Bridge.EndPowerTransition("suspend failed");
        }
    }

    private void Shutdown(string arguments)
    {
        Log.LogInformation("shutdown {Args}", arguments);
        Run("shutdown.exe", arguments);
    }

    private static void Run(string file, string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(file, arguments) { CreateNoWindow = true, UseShellExecute = false });
        p?.WaitForExit(5000);
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new ButtonEntity("pc_sleep", "Sleep PC", "control/pc_sleep/cmd", SleepAsync) { Icon = "mdi:sleep" };
        yield return new ButtonEntity("pc_hibernate", "Hibernate PC", "control/pc_hibernate/cmd", HibernateAsync) { Icon = "mdi:power-sleep" };
        yield return new ButtonEntity("pc_restart", "Restart PC", "control/pc_restart/cmd", RestartAsync) { Icon = "mdi:restart" };
        yield return new ButtonEntity("pc_shutdown", "Shutdown PC", "control/pc_shutdown/cmd", ShutdownAsync) { Icon = "mdi:power-off" };
        yield return new ButtonEntity("pc_cancel_shutdown", "Cancel Shutdown", "control/pc_cancel_shutdown/cmd", CancelShutdownAsync) { Icon = "mdi:cancel" };
        yield return new ButtonEntity("pc_lock", "Lock PC", "control/pc_lock/cmd", LockAsync) { Icon = "mdi:lock" };
    }
}
