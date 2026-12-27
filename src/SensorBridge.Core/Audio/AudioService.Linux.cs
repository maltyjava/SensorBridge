using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;

namespace SensorBridge.Core.Audio;

/// <summary>Playback devices, default output, volume and mute through pactl (PipeWire or PulseAudio).</summary>
public sealed partial class AudioService(ILogger<AudioService> log) : IDisposable
{
    private readonly object _gate = new();
    private LineWatcher? _events;
    private Action? _changed;
    private bool? _pipeWire;

    /// <summary>Raised when the default device, the device list, the volume or mute changes.</summary>
    public event Action? Changed
    {
        add
        {
            lock (_gate)
            {
                _changed += value;
                _events ??= new LineWatcher("pactl", ["subscribe"], OnEvent, () => OnEvent("on server"));
            }
        }
        remove { lock (_gate) _changed -= value; }
    }

    private void OnEvent(string line)
    {
        if (!SinkEvent().IsMatch(line)) return;
        try { _changed?.Invoke(); }
        catch (Exception ex) { log.LogDebug(ex, "Audio change handler failed"); }
    }

    /// <summary>"sink " but not "sink-input": apps starting and stopping sound don't matter here.</summary>
    [GeneratedRegex(@"on (sink|server|card)( |$)")]
    internal static partial Regex SinkEvent();

    public async Task<IReadOnlyList<AudioDevice>> GetDevicesAsync() => ParseSinks(await PactlAsync("-f", "json", "list", "sinks"));

    internal static IReadOnlyList<AudioDevice> ParseSinks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(s => new AudioDevice(Text(s, "name"), Text(s, "description"), PortAvailable(s))).ToList();
    }

    /// <summary>A sink is unusable while the port it plays through is unplugged (e.g. a monitor that is off).</summary>
    private static bool PortAvailable(JsonElement sink)
    {
        var active = Text(sink, "active_port");
        if (active.Length == 0 || !sink.TryGetProperty("ports", out var ports)) return true;
        return !ports.EnumerateArray().Any(p => Text(p, "name") == active && Text(p, "availability") == "not available");
    }

    public async Task<AudioDevice?> GetDefaultAsync()
    {
        var name = (await PactlAsync("get-default-sink")).Trim();
        return (await GetDevicesAsync()).FirstOrDefault(d => d.Id == name);
    }

    public Task SetDefaultAsync(string deviceId) => PactlAsync("set-default-sink", deviceId);

    public async Task<(int Volume, bool Muted)> GetVolumeAsync()
    {
        var volume = ParseVolume(await PactlAsync("get-sink-volume", "@DEFAULT_SINK@"));
        return (volume, (await PactlAsync("get-sink-mute", "@DEFAULT_SINK@")).Contains("yes"));
    }

    /// <summary>The loudest channel. PipeWire allows more than 100%; Home Assistant's slider doesn't.</summary>
    internal static int ParseVolume(string output) =>
        Math.Min(100, Percent().Matches(output).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max());

    [GeneratedRegex(@"(\d+)%")]
    private static partial Regex Percent();

    public Task SetVolumeAsync(int percent) => PactlAsync("set-sink-volume", "@DEFAULT_SINK@", $"{Math.Clamp(percent, 0, 100)}%");

    public Task SetMuteAsync(bool muted) => PactlAsync("set-sink-mute", "@DEFAULT_SINK@", muted ? "1" : "0");

    /// <summary>Loudest current peak (0–1) of any app playing sound, ignoring system sounds.</summary>
    public async Task<float> MaxSessionPeakAsync()
    {
        var streams = ParseStreams(await PactlAsync("-f", "json", "list", "sink-inputs"));
        if (streams.Count == 0) return 0;
        // Streams that are open but silent (a paused browser tab) are common, so listen to each one briefly.
        _pipeWire ??= Shell.Exists("pw-record") && (await PactlAsync("info")).Contains("PipeWire", StringComparison.Ordinal);
        return (await Task.WhenAll(streams.Take(8).Select(s => PeakAsync(s, _pipeWire.Value)))).Max();
    }

    internal static IReadOnlyList<int> ParseStreams(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Where(s => !(s.TryGetProperty("corked", out var c) && c.GetBoolean()) && !(s.TryGetProperty("mute", out var m) && m.GetBoolean()))
            .Where(s => !(s.TryGetProperty("properties", out var p) && Text(p, "media.role") is "event" or "Notification"))
            .Select(s => s.GetProperty("index").GetInt32()).ToList();
    }

    /// <summary>
    /// The command that writes a stream's sound to its output. On PipeWire it is an "Internal" stream, so desktops
    /// don't show the microphone icon for it, and it never falls back to a real microphone if the stream ends.
    /// </summary>
    internal static (string File, string[] Args) MeterCommand(int stream, bool pipeWire) => pipeWire
        ? ("pw-record", ["--raw", "--format", "f32", "--channels", "1", "--rate", "8000", "--latency", "50ms", "--target", stream.ToString(), "-P",
            "{ node.name=\"SensorBridge level meter\" media.class=\"Stream/Input/Audio/Internal\" stream.monitor=true node.passive=true node.dont-fallback=true node.dont-reconnect=true }", "-"])
        : ("parec", [$"--monitor-stream={stream}", "--raw", "--format=float32le", "--channels=1", "--rate=8000", "--latency-msec=50"]);

    private static async Task<float> PeakAsync(int stream, bool pipeWire)
    {
        const int wanted = 8000 / 5 * 4; // a fifth of a second of mono 32-bit samples at 8 kHz
        var (file, args) = MeterCommand(stream, pipeWire);
        var psi = Shell.StartInfo(file, args);
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(1000));
        using var process = Process.Start(psi);
        if (process is null) return 0;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var buffer = new byte[wanted];
        var read = 0;
        try
        {
            while (read < wanted)
            {
                var n = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(read), limit.Token);
                if (n == 0) break;
                read += n;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { process.Kill(); process.WaitForExit(100); } catch { /* already gone */ }
        }
        float peak = 0;
        for (var i = 0; i + 4 <= read; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer, i)));
        return peak;
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static async Task<string> PactlAsync(params string[] args)
    {
        var result = await Shell.RunAsync("pactl", args);
        return result.Ok ? result.Output : throw new InvalidOperationException($"pactl: {result.Message}");
    }

    public void Dispose() => _events?.Dispose();
}
