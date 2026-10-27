using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>Smart Queue Management on an OpenWrt router, switched over SSH.</summary>
public sealed partial class SqmFeature(FeatureContext context) : FeatureBase<SqmSettings>(context)
{
    private int _failures;

    public override string Id => "sqm";
    public override string DisplayName => "Router SQM";
    public override string Description => "Turns Smart Queue Management on the router on and off over SSH.";
    public override string Icon => "Router24";

    /// <summary>Null until the router has answered.</summary>
    [ObservableProperty] public partial bool? IsOn { get; private set; }

    protected override SqmSettings SelectSettings(AppSettings s) => s.Sqm;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        _failures = 0;
        // Back off (up to 10 minutes) while the router is unreachable instead of logging every poll.
        RunEvery(() => TimeSpan.FromSeconds(Math.Min(600, Settings.PollIntervalSeconds * Math.Pow(2, Math.Min(_failures, 5)))),
            RefreshAsync, "SQM status");
        return Task.CompletedTask;
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var s = Settings;
        var (code, output) = await SshAsync(s.StatusCommand, ct);
        if (code != 0)
        {
            if (_failures++ == 0)
                Log.LogWarning("SQM: router {Host} did not answer ({Output}); retrying with back-off", s.SshHost, Shorten(output));
            SetStatus(FeatureState.Warning, $"Router not reachable over SSH ({s.SshHost})");
            return;
        }
        if (_failures > 0) Log.LogInformation("SQM: router reachable again");
        _failures = 0;
        if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
        IsOn = output.Contains(s.EnabledMarker, StringComparison.OrdinalIgnoreCase);
        Publish("control/sqm/state", IsOn.Value);
    }

    public Task SetAsync(bool on) => RunCommandAsync($"SQM → {(on ? "on" : "off")}", async () =>
    {
        foreach (var command in on ? Settings.EnableCommands : Settings.DisableCommands)
        {
            var (code, output) = await SshAsync(command, CancellationToken.None);
            if (code != 0)
            {
                Log.LogError("SQM command failed ({Code}): {Command}: {Output}", code, command, Shorten(output));
                return;
            }
        }
        IsOn = on;
        Publish("control/sqm/state", on, immediate: true);
        Log.LogInformation("SQM {State}", on ? "enabled" : "disabled");
    });

    private async Task<(int Code, string Output)> SshAsync(string command, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("ssh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // BatchMode stops ssh from waiting for a password prompt that nobody will answer.
        foreach (var arg in new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", Settings.SshHost, command })
            psi.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return (-1, "could not start ssh");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Settings.CommandTimeoutSeconds));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                return (-1, "timed out");
            }
            return (process.ExitCode, process.ExitCode == 0 ? await stdout : await stderr);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, $"ssh not found ({ex.Message})");
        }
    }

    private static string Shorten(string s) => s.Length > 200 ? s[..200] + "…" : s.Trim();

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SwitchEntity("sqm", "SQM", "control/sqm/set", "control/sqm/state", SetAsync) { Icon = "mdi:wan" };
    }
}
