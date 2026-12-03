using System.Text.Json;
using SensorBridge.Core.Platform;

namespace SensorBridge.Core.Hardware;

/// <summary>Key matches the hwmon sensors' drive, e.g. "/nvme/0".</summary>
public sealed record DiskInfo(string Key, string Model, double? FreeGb);

/// <summary>Free space per physical disk: the sum of its mounted file systems, each counted once.</summary>
public static class DiskSpace
{
    public static IReadOnlyList<DiskInfo> Query()
    {
        var result = Shell.Run("lsblk", "--json", "--bytes", "-o", "NAME,TYPE,MODEL,MOUNTPOINTS,UUID,FSAVAIL");
        return result.Ok ? Parse(result.Output) : throw new InvalidOperationException(result.Message);
    }

    internal static IReadOnlyList<DiskInfo> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var disks = new List<DiskInfo>();
        foreach (var disk in doc.RootElement.GetProperty("blockdevices").EnumerateArray())
        {
            var name = Text(disk, "name");
            if (Text(disk, "type") != "disk" || name.StartsWith("zram") || name.StartsWith("loop")) continue;
            var free = new Dictionary<string, double>();
            Collect(disk, free);
            disks.Add(new DiskInfo(Key(name), Text(disk, "model"), free.Count == 0 ? null : free.Values.Sum() / (1024d * 1024 * 1024)));
        }
        return disks.OrderBy(d => d.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>"nvme0n1" → "/nvme/0", "sda" → "/hdd/sda".</summary>
    private static string Key(string name) => name.StartsWith("nvme") ? $"/nvme/{string.Concat(name[4..].TakeWhile(char.IsDigit))}" : $"/hdd/{name}";

    private static void Collect(JsonElement device, Dictionary<string, double> free)
    {
        if (device.TryGetProperty("fsavail", out var avail) && Bytes(avail) is { } bytes)
            free[Text(device, "uuid") is { Length: > 0 } uuid ? uuid : Text(device, "name")] = bytes;
        if (!device.TryGetProperty("children", out var children)) return;
        foreach (var child in children.EnumerateArray()) Collect(child, free);
    }

    /// <summary>Older versions of lsblk print numbers as strings.</summary>
    private static double? Bytes(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String when double.TryParse(e.GetString(), out var v) => v,
        _ => null,
    };

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
}
