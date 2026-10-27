using System.Globalization;
using System.Windows;
using System.Windows.Data;
using SensorBridge.Core.Features;
using SensorBridge.Core.Mqtt;

namespace SensorBridge.App.Views;

public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value is true) ^ Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible (or true, for bool targets) when the value is a non-empty string or any non-null object.</summary>
public sealed class HasValueToVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var has = value is not null && value is not string { Length: 0 };
        if (targetType == typeof(bool) || targetType == typeof(bool?)) return has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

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

/// <summary>Visible when the bound string equals ConverterParameter (case-insensitive).</summary>
public sealed class EqualsToVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InvertBool : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Maps connection/feature states to the theme's success/caution/critical colours.</summary>
public sealed class StateToBrush : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            MqttConnectionState.Connected or FeatureState.Running => "SystemFillColorSuccessBrush",
            MqttConnectionState.Connecting or FeatureState.Starting or FeatureState.Warning => "SystemFillColorCautionBrush",
            MqttConnectionState.Error or FeatureState.Error => "SystemFillColorCriticalBrush",
            _ => "TextFillColorTertiaryBrush",
        };
        return Application.Current.TryFindResource(key);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Shows the cooler state as "61°C · 21%".</summary>
public sealed class CoolerSummary : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var connected = values.ElementAtOrDefault(0) is true;
        if (!connected) return "Not connected";
        var temp = values.ElementAtOrDefault(1) is double t ? $"CPU {t:0}°C" : "CPU temperature unknown";
        var on = values.ElementAtOrDefault(2) is true;
        var speed = values.ElementAtOrDefault(3) is int s ? s : 0;
        return on ? $"{temp} · fan {speed}%" : $"{temp} · off";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
