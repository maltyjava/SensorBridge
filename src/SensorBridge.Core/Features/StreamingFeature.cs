using System.Diagnostics;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>
/// Detects an active Sunshine / Apollo / Butterpollo stream.
/// Queries the local HTTP /serverinfo endpoint first (which works even on forks like Butterpollo that keep
/// their UDP video port bound while idle) and falls back to the UDP video port when /serverinfo is unreachable,
/// plus any configured process names.
/// Home Assistant can force the state with control/game_streaming/set ON/OFF; a remote ON is cleared
/// automatically once local detection has failed for the watchdog period.
/// </summary>
public sealed partial class StreamingFeature(FeatureContext context) : FeatureBase<StreamingSettings>(context)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(2),
    };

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
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds),
            token => RunSilentlyAsync(() => EvaluateAsync(false, token)), "Streaming check");
        return Task.CompletedTask;
    }

    private async Task EvaluateAsync(bool immediate, CancellationToken ct)
    {
        IsStreaming = await DecideAsync(ct);
        Publish("sensors/game_streaming", IsStreaming ? "Active" : "Not Streaming", immediate);
    }

    private async Task<bool> DecideAsync(CancellationToken ct)
    {
        if (_remote == false) return false;
        if (_remote != true) return await LocalStreamingAsync(ct);

        var s = Settings;
        if (DateTime.UtcNow - _remoteOnAt < TimeSpan.FromSeconds(s.GraceSeconds)) return true;
        if (await LocalStreamingAsync(ct))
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

    private async Task<bool> LocalStreamingAsync(CancellationToken ct)
    {
        if (HasMatchingProcess()) return true;

        if (Settings.HttpPort > 0)
        {
            var fromServerInfo = await QueryServerInfoAsync(Settings.HttpPort, ct);
            if (fromServerInfo is { } active) return active;
        }

        return Listening(Settings.VideoPort);
    }

    private bool HasMatchingProcess() => Settings.ProcessNames
        .Select(n => Path.GetFileNameWithoutExtension(n.Trim()))
        .Where(n => n.Length > 0)
        .Any(n =>
        {
            var processes = Process.GetProcessesByName(n);
            foreach (var p in processes) p.Dispose();
            return processes.Length > 0;
        });

    private static async Task<bool?> QueryServerInfoAsync(int port, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{port}/serverinfo", ct);
            if (!response.IsSuccessStatusCode) return null;
            var xml = await response.Content.ReadAsStringAsync(ct);
            return ParseServerInfo(xml);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a Sunshine / Apollo / Butterpollo /serverinfo XML payload.
    /// Returns true if a stream is active, false if idle, or null if the payload isn't a recognised /serverinfo response.
    /// </summary>
    internal static bool? ParseServerInfo(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch { return null; }

        var root = doc.Root;
        if (root is null || !root.Name.LocalName.Equals("root", StringComparison.OrdinalIgnoreCase)) return null;

        var state = root.Element("state")?.Value.Trim();
        var currentGame = root.Element("currentgame")?.Value.Trim();
        if (state is null && currentGame is null) return null;

        if (state is not null && state.EndsWith("_BUSY", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(currentGame) && currentGame != "0") return true;

        var sessions = root.Element("RustHostSessionCount")?.Value.Trim();
        if (int.TryParse(sessions, out var sessionCount) && sessionCount > 0) return true;

        var rustActive = root.Element("RustHostApplicationActive")?.Value.Trim();
        if (rustActive is "1" || string.Equals(rustActive, "true", StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    private static bool Listening(int port) => port > 0 && (OperatingSystem.IsWindows()
        ? System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(e => e.Port == port)
        : new[] { "/proc/net/udp", "/proc/net/udp6" }.Where(File.Exists).Any(f => HasUdpPort(File.ReadLines(f), port)));

    /// <summary>The second column is "address:port" in hex.</summary>
    internal static bool HasUdpPort(IEnumerable<string> lines, int port) => lines.Skip(1)
        .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "")
        .Any(local => local.EndsWith($":{port:X4}", StringComparison.OrdinalIgnoreCase));

    private Task OnRemoteAsync(string payload) => RunCommandAsync("Game streaming override", async () =>
    {
        var value = payload.Trim().ToUpperInvariant();
        if (value is not ("ON" or "OFF"))
        {
            Log.LogWarning("Unknown game_streaming command {Payload}", payload);
            return;
        }
        _remote = value == "ON";
        _remoteOnAt = DateTime.UtcNow;
        _localFailSince = null;
        await EvaluateAsync(immediate: true, Stopping);
    });

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("game_streaming", "Game Streaming", "sensors/game_streaming") { Icon = "mdi:gamepad-variant", StateClass = null };
    }

    protected override IEnumerable<CommandBinding> BuildExtraCommands() => [new("control/game_streaming/set", OnRemoteAsync)];
}
