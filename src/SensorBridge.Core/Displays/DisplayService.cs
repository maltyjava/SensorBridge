using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Displays;

public sealed class DisplayException(string message) : Exception(message);

/// <summary>A connected monitor. Key is its connector (e.g. "DP-3").</summary>
public sealed record MonitorInfo(
    string Key,
    string MonitorId,
    string FriendlyName,
    string DevicePath,
    bool IsActive,
    bool IsAvailable)
{
    public bool Matches(string fragment) =>
        !string.IsNullOrWhiteSpace(fragment) &&
        (MonitorId.Equals(fragment.Trim(), StringComparison.OrdinalIgnoreCase)
         || DevicePath.Contains(fragment.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>An output as reported by kscreen-doctor, wlr-randr or xrandr.</summary>
internal sealed record Output(string Name, bool Connected, bool Enabled);

/// <summary>Reads and changes which monitors are part of the desktop, with the desktop's own tool.</summary>
public sealed partial class DisplayService(ILogger<DisplayService> log)
{
    private readonly object _gate = new();

    public DisplayBackend Backend { get; set; } = DisplayBackend.Auto;

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        lock (_gate)
            return Outputs().Where(o => o.Connected).Select(o =>
            {
                var (id, name) = Edid(o.Name);
                return new MonitorInfo(o.Name, id, name.Length > 0 ? name : o.Name, $"{id}#{o.Name}", o.Enabled, true);
            }).ToList();
    }

    /// <summary>Makes exactly <paramref name="targets"/> active; everything else is removed from the desktop.</summary>
    public void SetActive(IReadOnlyCollection<MonitorInfo> targets)
    {
        if (targets.Count == 0) throw new DisplayException("At least one display must stay on.");
        lock (_gate)
        {
            var outputs = Outputs().Where(o => o.Connected).ToList();
            var on = targets.Select(t => t.Key).ToHashSet();
            if (outputs.All(o => o.Enabled == on.Contains(o.Name))) return;
            var backend = Resolve();
            foreach (var (file, args) in Commands(backend, outputs, on))
            {
                var result = Shell.Run(file, args);
                if (!result.Ok) throw new DisplayException($"{file} rejected the display change: {result.Message}");
            }

            // The tools can report success for a change the compositor refused.
            for (var i = 0; i < 20; i++)
            {
                if (Outputs().Where(o => o.Connected).All(o => o.Enabled == on.Contains(o.Name))) return;
                Thread.Sleep(250);
            }
            throw new DisplayException("The desktop didn't apply the display change.");
        }
    }

    /// <summary>Last resort: turn on every connected display.</summary>
    public bool ExtendAll()
    {
        try
        {
            SetActive(GetMonitors().ToList());
            return true;
        }
        catch (DisplayException ex)
        {
            log.LogWarning("Could not turn on every display: {Message}", ex.Message);
            return false;
        }
    }

    private DisplayBackend Resolve()
    {
        if (Backend != DisplayBackend.Auto) return Backend;
        var wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 };
        var kde = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("KDE", StringComparison.OrdinalIgnoreCase);
        if (kde && Shell.Exists("kscreen-doctor")) return DisplayBackend.KScreen;
        if (wayland && Shell.Exists("wlr-randr")) return DisplayBackend.WlrRandr;
        if (!wayland && Shell.Exists("xrandr")) return DisplayBackend.XRandr;
        throw new DisplayException("No supported way to switch displays on this desktop (KDE Plasma, wlr-randr or X11).");
    }

    private IReadOnlyList<Output> Outputs()
    {
        var backend = Resolve();
        var (file, args) = backend switch
        {
            DisplayBackend.KScreen => ("kscreen-doctor", new[] { "-j" }),
            DisplayBackend.WlrRandr => ("wlr-randr", ["--json"]),
            _ => ("xrandr", ["--query"]),
        };
        var result = Shell.Run(file, args);
        if (!result.Ok) throw new DisplayException($"{file} failed: {result.Message}");
        return backend switch
        {
            DisplayBackend.KScreen => ParseKScreen(result.Output),
            DisplayBackend.WlrRandr => ParseWlr(result.Output),
            _ => ParseXrandr(result.Output),
        };
    }

    internal static IReadOnlyList<Output> ParseKScreen(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("outputs").EnumerateArray()
            .Select(o => new Output(o.GetProperty("name").GetString() ?? "", o.GetProperty("connected").GetBoolean(), o.GetProperty("enabled").GetBoolean()))
            .ToList();
    }

    internal static IReadOnlyList<Output> ParseWlr(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(o => new Output(o.GetProperty("name").GetString() ?? "", true, o.GetProperty("enabled").GetBoolean())).ToList();
    }

    internal static IReadOnlyList<Output> ParseXrandr(string text) => XrandrOutput().Matches(text)
        .Select(m => new Output(m.Groups["name"].Value, m.Groups["state"].Value == "connected", m.Groups["mode"].Success)).ToList();

    [GeneratedRegex(@"^(?<name>\S+) (?<state>connected|disconnected)(?: primary)?(?<mode> \d+x\d+\+\d+\+\d+)?", RegexOptions.Multiline)]
    private static partial Regex XrandrOutput();

    /// <summary>One command that turns everything on before turning anything off, so there is never no display.</summary>
    internal static IReadOnlyList<(string File, string[] Args)> Commands(DisplayBackend backend, IReadOnlyList<Output> outputs, IReadOnlySet<string> on)
    {
        var wanted = outputs.Where(o => on.Contains(o.Name)).Select(o => o.Name).ToList();
        var others = outputs.Where(o => !on.Contains(o.Name) && o.Enabled).Select(o => o.Name).ToList();
        return backend switch
        {
            DisplayBackend.KScreen =>
                [("kscreen-doctor", [.. wanted.Select(n => $"output.{n}.enable"), .. others.Select(n => $"output.{n}.disable")])],
            DisplayBackend.WlrRandr =>
                [("wlr-randr", [.. wanted.SelectMany(n => new[] { "--output", n, "--on" }), .. others.SelectMany(n => new[] { "--output", n, "--off" })])],
            _ =>
                [("xrandr", [
                    .. wanted.SelectMany((n, i) => outputs.First(o => o.Name == n).Enabled ? Array.Empty<string>()
                        : i == 0 ? ["--output", n, "--auto"] : new[] { "--output", n, "--auto", "--right-of", wanted[i - 1] }),
                    .. others.SelectMany(n => new[] { "--output", n, "--off" })])],
        };
    }

    /// <summary>The monitor's ID (as Windows shows it, e.g. "GSM5BBF") and name, from its EDID.</summary>
    private static (string Id, string Name) Edid(string connector)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories("/sys/class/drm", $"card*-{connector}"))
            {
                var edid = File.ReadAllBytes(Path.Combine(dir, "edid"));
                if (edid.Length >= 128) return ParseEdid(edid);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return ("", "");
    }

    internal static (string Id, string Name) ParseEdid(byte[] edid)
    {
        var vendor = edid[8] << 8 | edid[9];
        var id = string.Concat(new[] { 10, 5, 0 }.Select(shift => (char)('A' - 1 + (vendor >> shift & 31))))
                 + (edid[11] << 8 | edid[10]).ToString("X4", CultureInfo.InvariantCulture);
        for (var i = 54; i + 18 <= 126; i += 18)
        {
            if (edid[i] == 0 && edid[i + 1] == 0 && edid[i + 3] == 0xFC)
                return (id, System.Text.Encoding.ASCII.GetString(edid, i + 5, 13).Split('\n', '\0')[0].Trim()); // ends with LF, but some monitors pad with NUL
        }
        return (id, "");
    }
}
