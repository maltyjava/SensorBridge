namespace SensorBridge.Core.Settings;

/// <summary>
/// Marks a settings property as editable in the GUI. Properties without this attribute are
/// persisted but never shown, so add it to anything a user should be able to change.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SettingAttribute(string label) : Attribute
{
    public string Label { get; } = label;
    public string? Description { get; init; }
    public int Order { get; init; }
    public double Min { get; init; } = double.NaN;
    public double Max { get; init; } = double.NaN;
}

/// <summary>Rendered as a password box and stored DPAPI-encrypted on disk.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretAttribute : Attribute;

/// <summary>
/// Offers a drop-down of values from a named source (see <see cref="ChoiceSources"/>).
/// Free text is still accepted so a setting never becomes uneditable.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ChoicesAttribute(string source) : Attribute
{
    public string Source { get; } = source;
}

public static class ChoiceSources
{
    public const string Displays = "displays";
    /// <summary>The configured displays plus an empty entry for "none".</summary>
    public const string OptionalDisplays = "optionalDisplays";
    public const string AudioSinks = "audioSinks";
    public const string CoolerPresets = "coolerPresets";
    public const string GpuPowerLevels = "gpuPowerLevels";
}
