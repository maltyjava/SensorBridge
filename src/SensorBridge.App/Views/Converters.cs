using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using SensorBridge.Core.Features;
using SensorBridge.Core.Mqtt;

namespace SensorBridge.App.Views;

/// <summary>ConverterParameter is "text when true|text when false".</summary>
public sealed class BoolToText : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var parts = (parameter as string ?? "On|Off").Split('|');
        return value is true ? parts[0] : parts.ElementAtOrDefault(1) ?? "";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True when the bound string equals ConverterParameter (case-insensitive).</summary>
public sealed class EqualsText : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StateToBrush : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        MqttConnectionState.Connected or FeatureState.Running => Brushes.MediumSeaGreen,
        MqttConnectionState.Connecting or FeatureState.Starting or FeatureState.Warning => Brushes.Goldenrod,
        MqttConnectionState.Error or FeatureState.Error => Brushes.IndianRed,
        _ => Brushes.Gray,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Shows the cooler state as "CPU 61°C · fan 21%".</summary>
public sealed class CoolerSummary : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.ElementAtOrDefault(0) is not true) return "Not connected";
        var temp = values.ElementAtOrDefault(1) is double t ? $"CPU {t:0}°C" : "CPU temperature unknown";
        return values.ElementAtOrDefault(2) is true ? $"{temp} · fan {values.ElementAtOrDefault(3)}%" : $"{temp} · off";
    }
}

/// <summary>Shows the built-in laptop fans state as "76°C · 3400 / 3600 RPM · 56%".</summary>
public sealed class LaptopFansSummary : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var parts = new List<string>();
        if (values.ElementAtOrDefault(0) is double t) parts.Add($"{t:0}°C");
        var rpms = new[] { values.ElementAtOrDefault(1), values.ElementAtOrDefault(2) }.OfType<int>().ToList();
        if (rpms.Count > 0) parts.Add(string.Join(" / ", rpms) + " RPM");
        if (values.ElementAtOrDefault(3) is int pct) parts.Add($"{pct}%");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Waiting for readings…";
    }
}
