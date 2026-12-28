using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace SensorBridge.App.Views;

/// <summary>Line icons on a 24×24 grid, drawn with a stroke (see the Path.icon style).</summary>
public static class Icons
{
    private static readonly Dictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        // Navigation
        ["dashboard"] = "M3.5,3.5 H10 V10 H3.5 Z M14,3.5 H20.5 V10 H14 Z M3.5,14 H10 V20.5 H3.5 Z M14,14 H20.5 V20.5 H14 Z",
        ["features"] = "M7,3 H17 A4,4 0 0 1 17,11 H7 A4,4 0 0 1 7,3 Z M15,7 A2,2 0 1 0 19,7 A2,2 0 1 0 15,7 M7,13 H17 A4,4 0 0 1 17,21 H7 A4,4 0 0 1 7,13 Z M5,17 A2,2 0 1 0 9,17 A2,2 0 1 0 5,17",
        ["settings"] = "M4,6 H20 M4,12 H20 M4,18 H20 M8,4 V8 M15,10 V14 M10,16 V20",
        ["sensors"] = "M2,12 H6 L9,5 L15,19 L18,12 H22",
        ["logs"] = "M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,12 H16 M9,16 H16",
        ["about"] = "M12,3 A9,9 0 1 1 12,21 A9,9 0 1 1 12,3 Z M12,11 V16.5 M12,7.5 V8",
        // Displays
        ["monitor"] = "M3,4.5 H21 V15.5 H3 Z M9,20 H15 M12,15.5 V20",
        ["laptop"] = "M5,5.5 H19 V15 H5 Z M2.5,18.5 H21.5",
        ["tv"] = "M2.5,7 H21.5 V19 H2.5 Z M8,3 L12,7 L16,3",
        ["virtual"] = "M3,4.5 H21 V15.5 H3 Z M9,20 H15 M12,15.5 V20 M9.5,7.5 L12,12.5 L14.5,7.5",
        // Audio
        ["speaker"] = "M4,9 H8 L13,5 V19 L8,15 H4 Z M16.5,9.5 A3.5,3.5 0 0 1 16.5,14.5 M19,7 A7,7 0 0 1 19,17",
        ["mute"] = "M4,9 H8 L13,5 V19 L8,15 H4 Z M16.5,9.5 L21.5,14.5 M21.5,9.5 L16.5,14.5",
        ["headphones"] = "M4,16 V12 A8,8 0 0 1 20,12 V16 M4,14 H7.5 V20 H4 Z M16.5,14 H20 V20 H16.5 Z",
        // Power
        ["performance"] = "M13,2.5 L4.5,13.5 H11 L10,21.5 L19.5,10 H13 Z",
        ["balanced"] = "M12,4 V20 M7.5,20 H16.5 M5,7 H19 M5,7 L2.5,13 A2.6,2.6 0 0 0 7.5,13 Z M19,7 L16.5,13 A2.6,2.6 0 0 0 21.5,13 Z",
        ["eco"] = "M5,19 C5,10 11,4.5 20,4.5 C20,13 14.5,19 5,19 Z M5,19 L13,11",
        ["level1"] = "M6,20 V15",
        ["level2"] = "M6,20 V15 M12,20 V10",
        ["level3"] = "M6,20 V15 M12,20 V10 M18,20 V4",
        ["cpu"] = "M7,7 H17 V17 H7 Z M10,10 H14 V14 H10 Z M9,3 V7 M15,3 V7 M9,17 V21 M15,17 V21 M3,9 H7 M3,15 H7 M17,9 H21 M17,15 H21",
        // Cooler
        ["fan"] = "M3,8 H14 A3,3 0 1 0 11,5 M3,12 H19 A3,3 0 1 1 16,15 M3,16 H10",
        ["manual"] = "M4,6 H20 M4,12 H20 M4,18 H20 M8,4 V8 M15,10 V14 M10,16 V20",
        // PC and toggles
        ["lock"] = "M6,11 H18 V21 H6 Z M8,11 V7.5 A4,4 0 0 1 16,7.5 V11",
        ["sleep"] = "M20,14.5 A8,8 0 1 1 9.5,4 A6.5,6.5 0 0 0 20,14.5 Z",
        ["hibernate"] = "M12,2.5 V21.5 M3.8,7.25 L20.2,16.75 M3.8,16.75 L20.2,7.25",
        ["restart"] = "M20,12 A8,8 0 1 1 17.7,6.3 M20,3 V8 H15",
        ["shutdown"] = "M12,3 V12 M6.3,6.3 A8,8 0 1 0 17.7,6.3",
        ["cancel"] = "M6,6 L18,18 M18,6 L6,18",
        ["shield"] = "M12,3 L20,6 V12 C20,16.5 16.5,20 12,21.5 C7.5,20 4,16.5 4,12 V6 Z",
        ["awake"] = "M5,8 H16 V15 A4,4 0 0 1 12,19 H9 A4,4 0 0 1 5,15 Z M16,9.5 H18.5 A2,2 0 0 1 18.5,13.5 H16 M4,21 H17 M8.5,5 V3 M12.5,5 V3",
        ["globe"] = "M12,3 A9,9 0 1 1 12,21 A9,9 0 1 1 12,3 Z M3,12 H21 M12,3 C8.5,6.5 8.5,17.5 12,21 M12,3 C15.5,6.5 15.5,17.5 12,21",
        ["activity"] = "M12,3 A9,9 0 1 1 12,21 A9,9 0 1 1 12,3 Z M12,7 V12 L15.5,14",
        ["chart"] = "M3,3 V21 H21 M7,15 L11,10 L14,13 L20,6",
        ["chevron"] = "M6,9 L12,15 L18,9",
        ["reset"] = "M4,12 A8,8 0 1 0 6.3,6.3 M4,3 V8 H9",
        ["check"] = "M5,12.5 L10,17.5 L19,7",
        ["plus"] = "M12,5 V19 M5,12 H19",
    };

    private static readonly Dictionary<string, Geometry> Cache = [];

    public static Geometry? Get(string? key)
    {
        if (key is null || !Paths.TryGetValue(key, out var data)) return null;
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var geometry)) Cache[key] = geometry = Geometry.Parse(data);
            return geometry;
        }
    }

    /// <summary>Picks an icon from a display's name.</summary>
    public static string ForDisplay(string name) => Matches(name, "laptop", "internal", "built-in", "edp") ? "laptop"
        : Matches(name, "tv", "television") ? "tv"
        : Matches(name, "virtual", "dongle", "dummy", "headless") ? "virtual"
        : "monitor";

    /// <summary>Picks an icon from an audio output's name.</summary>
    public static string ForAudio(string name) => Matches(name, "headphone", "headset", "buds", "earphone") ? "headphones"
        : Matches(name, "tv", "television") ? "tv"
        : Matches(name, "monitor", "display", "hdmi") ? "monitor"
        : Matches(name, "virtual") ? "virtual"
        : "speaker";

    private static bool Matches(string name, params string[] words) => words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Icon name → geometry, for Path.Data.</summary>
public sealed class IconConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Icons.Get((value ?? parameter) as string);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
