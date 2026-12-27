using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>
/// Detects an active Sunshine stream: it only listens on its video port while a client is connected (and on Windows
/// runs sunshine_wgc_capture only then).
/// Home Assistant can force the state with control/game_streaming/set ON/OFF; a remote ON is cleared
/// automatically once local detection has failed for the watchdog period.
/// </summary>
public sealed partial class StreamingFeature(FeatureContext context) : FeatureBase<StreamingSettings>(context)
{
    private bool? _remote;
    private DateTime _remoteOnAt;
    private DateTime? _localFailSince;

    public override string Id => "streaming";
    public override string DisplayName => "Game streaming";
    public override string Description => "Detects an active Sunshine/Moonlight stream.";
    public override string Icon => "Games24";

    [ObservableProperty] public partial bool IsStreaming { get; private set; }

    protected override StreamingSettings SelectSettings(AppSettings s) => s.Streaming;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => Task.Run(() => Evaluate(false))), "Streaming check");
        return Task.CompletedTask;
    }

    private void Evaluate(bool immediate)
    {
        IsStreaming = Decide();
        Publish("sensors/game_streaming", IsStreaming ? "Active" : "Not Streaming", immediate);
    }

    private bool Decide()
    {
        if (_remote == false) return false;
        if (_remote != true) return LocalStreaming();

        var s = Settings;
        if (DateTime.UtcNow - _remoteOnAt < TimeSpan.FromSeconds(s.GraceSeconds)) return true;
        if (LocalStreaming())
        {
            _localFailSince = null;
            return true;
        }
        _localFailSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _localFailSince.Value < TimeSpan.FromSeconds(s.WatchdogSeconds)) return true;

        Log.LogInformation("Game streaming auto-cleared: no local stream for {Seconds}s", s.WatchdogSeconds);
        _remote = null;
        _localFailSince = null;
        return false;
    }

    private bool LocalStreaming() => Listening(Settings.VideoPort) || Settings.ProcessNames
        .Select(n => Path.GetFileNameWithoutExtension(n.Trim()))
        .Where(n => n.Length > 0)
        .Any(n =>
        {
            var processes = Process.GetProcessesByName(n);
            foreach (var p in processes) p.Dispose();
            return processes.Length > 0;
        });

    private static bool Listening(int port) => port > 0 && (OperatingSystem.IsWindows()
        ? System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(e => e.Port == port)
        : new[] { "/proc/net/udp", "/proc/net/udp6" }.Where(File.Exists).Any(f => HasUdpPort(File.ReadLines(f), port)));

    /// <summary>The second column is "address:port" in hex.</summary>
    internal static bool HasUdpPort(IEnumerable<string> lines, int port) => lines.Skip(1)
        .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "")
        .Any(local => local.EndsWith($":{port:X4}", StringComparison.OrdinalIgnoreCase));

    private Task OnRemoteAsync(string payload) => RunCommandAsync("Game streaming override", () =>
    {
        var value = payload.Trim().ToUpperInvariant();
        if (value is not ("ON" or "OFF"))
        {
            Log.LogWarning("Unknown game_streaming command {Payload}", payload);
            return Task.CompletedTask;
        }
        _remote = value == "ON";
        _remoteOnAt = DateTime.UtcNow;
        _localFailSince = null;
        Evaluate(immediate: true);
        return Task.CompletedTask;
    });

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("game_streaming", "Game Streaming", "sensors/game_streaming") { Icon = "mdi:gamepad-variant", StateClass = null };
    }

    protected override IEnumerable<CommandBinding> BuildExtraCommands() => [new("control/game_streaming/set", OnRemoteAsync)];
}
