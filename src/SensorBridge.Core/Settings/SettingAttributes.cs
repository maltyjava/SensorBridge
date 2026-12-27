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
    /// <summary>Shown instead of <see cref="Description"/> on Windows, where the setting works differently.</summary>
    public string? WindowsDescription { get; init; }
    public string? DescriptionHere => OperatingSystem.IsWindows() ? WindowsDescription ?? Description : Description;
    public int Order { get; init; }
    public double Min { get; init; } = double.NaN;
    public double Max { get; init; } = double.NaN;
}

/// <summary>Rendered as a password box and stored encrypted on disk.</summary>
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
    public const string LaptopFanPresets = "laptopFanPresets";
    public const string GpuPowerLevels = "gpuPowerLevels";
}

public enum OnlyOn { Windows, Linux }

/// <summary>
/// A setting (or enum value) that only means something on one system. It is still stored, so one settings file
/// works on both, but it is only shown on its own system.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class OnlyOnAttribute(OnlyOn system) : Attribute
{
    public OnlyOn Platform { get; } = system;
    public bool AppliesHere => Platform == OnlyOn.Windows ? OperatingSystem.IsWindows() : !OperatingSystem.IsWindows();

    /// <summary>True unless <paramref name="member"/> is marked for the other system.</summary>
    public static bool Shows(System.Reflection.MemberInfo? member) =>
        member is null || System.Reflection.CustomAttributeExtensions.GetCustomAttribute<OnlyOnAttribute>(member) is not { AppliesHere: false };
}
