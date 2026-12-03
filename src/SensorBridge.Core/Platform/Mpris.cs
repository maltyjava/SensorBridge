using System.Text.Json;

namespace SensorBridge.Core.Platform;

public sealed record MediaInfo(string? Title, string? Artist, string? Album, string? App, string Status);

/// <summary>Media players on the session bus (MPRIS).</summary>
public static class Mpris
{
    private const string Prefix = "org.mpris.MediaPlayer2.";

    /// <summary>The player that is playing, else the first one.</summary>
    public static async Task<MediaInfo?> CurrentAsync(CancellationToken ct)
    {
        var names = await Shell.RunAsync("busctl", ["--user", "--json=short", "call", "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListNames"], null, ct);
        if (!names.Ok) throw new InvalidOperationException(names.Message);
        MediaInfo? first = null;
        foreach (var name in ParseNames(names.Output))
        {
            var reply = await Shell.RunAsync("busctl", ["--user", "--json=short", "call", "--timeout=2", name, "/org/mpris/MediaPlayer2",
                "org.freedesktop.DBus.Properties", "GetAll", "s", "org.mpris.MediaPlayer2.Player"], null, ct);
            if (!reply.Ok || Parse(reply.Output, name[Prefix.Length..]) is not { } info) continue;
            if (info.Status == "playing") return info;
            first ??= info;
        }
        return first;
    }

    /// <summary>playerctld only repeats another player.</summary>
    internal static IReadOnlyList<string> ParseNames(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data")[0].EnumerateArray().Select(n => n.GetString() ?? "")
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n != Prefix + "playerctld").Order(StringComparer.Ordinal).ToList();
    }

    internal static MediaInfo? Parse(string json, string app)
    {
        using var doc = JsonDocument.Parse(json);
        var player = doc.RootElement.GetProperty("data")[0];
        if (Value(player, "PlaybackStatus") is not { ValueKind: JsonValueKind.String } status) return null;
        var meta = Value(player, "Metadata") is { ValueKind: JsonValueKind.Object } m ? m : default;
        var artists = Value(meta, "xesam:artist");
        var artist = artists is { ValueKind: JsonValueKind.Array } a ? string.Join(", ", a.EnumerateArray().Select(x => x.GetString())) : Text(artists);
        return new MediaInfo(Text(Value(meta, "xesam:title")), artist, Text(Value(meta, "xesam:album")),
            app.Split(".instance")[0], status.GetString()!.ToLowerInvariant());
    }

    /// <summary>busctl wraps variants as {"type": …, "data": …}.</summary>
    private static JsonElement? Value(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetProperty("data", out var data) ? data : null;

    private static string? Text(JsonElement? e) => e is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
}
