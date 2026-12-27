using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

/// <summary>Values for [Choices] drop-downs, read from the settings being edited so new entries show up immediately.</summary>
public sealed class ChoiceProvider(Func<AppSettings> draft)
{
    public IReadOnlyList<string> Get(string source)
    {
        var s = draft();
        return source switch
        {
            ChoiceSources.Displays => s.Displays.Displays.Select(d => d.Name).Where(n => n.Length > 0).ToList(),
            ChoiceSources.OptionalDisplays => ["", .. s.Displays.Displays.Select(d => d.Name).Where(n => n.Length > 0)],
            ChoiceSources.AudioSinks => s.Audio.Sinks.Select(a => a.Name).Where(n => n.Length > 0).ToList(),
            ChoiceSources.CoolerPresets => ["Manual", .. s.Cooler.Curves.Select(c => c.Name).Where(n => n.Length > 0)],
            ChoiceSources.LaptopFanPresets => ["Auto", "Max", "Manual", .. s.LaptopFans.Curves.Select(c => c.Name).Where(n => n.Length > 0)],
            ChoiceSources.GpuPowerLevels => OmenMon.GpuPowerLevels,
            _ => [],
        };
    }
}

/// <summary>One editable setting, bound to a property of the settings object being edited.</summary>
public abstract class SettingField : ObservableObject
{
    protected SettingField(object target, PropertyInfo property, SettingAttribute attribute)
    {
        Target = target;
        Property = property;
        Label = attribute.Label;
        Description = attribute.DescriptionHere;
    }

    protected object Target { get; }
    public PropertyInfo Property { get; }
    public string Label { get; }
    public string? Description { get; }

    public event Action? Changed;

    /// <summary>Writes pending edits (tables) back to the settings object.</summary>
    public virtual void Commit() { }

    protected object? Read() => Property.GetValue(Target);

    protected void Write(object? value)
    {
        Property.SetValue(Target, value);
        OnPropertyChanged(nameof(Value));
        RaiseChanged();
    }

    protected void RaiseChanged() => Changed?.Invoke();

    public abstract object? Value { get; }
}

public sealed class BoolField(object t, PropertyInfo p, SettingAttribute a) : SettingField(t, p, a)
{
    public override object? Value => Read();
    public bool IsOn { get => (bool)Read()!; set { if (value != IsOn) Write(value); } }
}

public sealed class TextField(object t, PropertyInfo p, SettingAttribute a, bool secret) : SettingField(t, p, a)
{
    public bool IsSecret { get; } = secret;
    public char PasswordChar => IsSecret ? '•' : '\0';
    public override object? Value => Read();
    public string Text { get => (string?)Read() ?? ""; set { if ((value ?? "") != Text) Write(value ?? ""); } }
}

public sealed class NumberField(object t, PropertyInfo p, SettingAttribute a) : SettingField(t, p, a)
{
    public bool IsInteger { get; } = p.PropertyType == typeof(int);
    public decimal Minimum { get; } = double.IsNaN(a.Min) ? int.MinValue : (decimal)a.Min;
    public decimal Maximum { get; } = double.IsNaN(a.Max) ? int.MaxValue : (decimal)a.Max;
    public decimal Step { get; } = p.PropertyType == typeof(int) ? 1 : a.Max <= 1 ? 0.001m : 0.5m;
    public string Format => IsInteger ? "0" : "0.####";
    public override object? Value => Read();

    /// <summary>Null while the box is empty; the setting then keeps its value.</summary>
    public decimal? Number
    {
        get => Convert.ToDecimal(Read());
        set
        {
            if (value is not { } v) return;
            var clamped = Math.Clamp(v, Minimum, Maximum);
            object result = IsInteger ? (object)(int)Math.Round(clamped) : (double)clamped; // without the cast both become double
            if (!result.Equals(Read())) Write(result);
        }
    }
}

public sealed class ChoiceField : SettingField
{
    private readonly Func<IReadOnlyList<string>> _options;

    public ChoiceField(object t, PropertyInfo p, SettingAttribute a, Func<IReadOnlyList<string>> options, bool isEnum) : base(t, p, a)
    {
        _options = options;
        IsEnum = isEnum;
    }

    /// <summary>Enums only allow listed values (shown with readable labels); other choices also accept free text.</summary>
    public bool IsEnum { get; }
    public IReadOnlyList<string> Options => IsEnum ? EnumLabels.Values(Property.PropertyType).Select(EnumLabels.Label).ToList() : _options();
    public override object? Value => Read();

    public string Selected
    {
        get => IsEnum && Read() is Enum e ? EnumLabels.Label(e) : Read()?.ToString() ?? "";
        set
        {
            if (value is null || value == Selected) return;
            if (!IsEnum) Write(value);
            else if (EnumLabels.Values(Property.PropertyType).FirstOrDefault(v => EnumLabels.Label(v) == value) is { } parsed) Write(parsed);
        }
    }
}

public static partial class EnumLabels
{
    /// <summary>The values that mean something on this system.</summary>
    public static IEnumerable<Enum> Values(Type type) =>
        Enum.GetValues(type).Cast<Enum>().Where(v => OnlyOnAttribute.Shows(type.GetField(v.ToString())));

    /// <summary>The value's [Description], or its name split into words ("RestoreLast" → "Restore last").</summary>
    public static string Label(Enum value)
    {
        var description = value.GetType().GetField(value.ToString())?.GetCustomAttribute<DescriptionAttribute>()?.Description;
        if (description is not null) return description;
        var words = Words().Replace(value.ToString(), " ");
        return words.Length == 0 ? words : words[0] + words[1..].ToLowerInvariant();
    }

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex Words();
}

/// <summary>A list of strings, edited one per line.</summary>
public sealed class StringListField(object t, PropertyInfo p, SettingAttribute a) : SettingField(t, p, a)
{
    public override object? Value => Read();

    public string Text
    {
        get => string.Join(Environment.NewLine, (IEnumerable<string>)Read()!);
        set => Write((value ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList());
    }
}

public sealed record TableColumn(PropertyInfo Property, string Header, string? ChoicesSource);

/// <summary>A list of objects (displays, audio outputs, fan curves…) edited as a table.</summary>
public sealed partial class TableField : SettingField
{
    public TableField(object t, PropertyInfo p, SettingAttribute a, ChoiceProvider choices) : base(t, p, a)
    {
        ItemType = p.PropertyType.GetGenericArguments()[0];
        Choices = choices;
        Columns = ItemType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(c => c.CanRead && c.CanWrite)
            .Select(c => new TableColumn(c, c.GetCustomAttribute<SettingAttribute>()?.Label ?? c.Name, c.GetCustomAttribute<ChoicesAttribute>()?.Source))
            .ToList();
        Rows = new ObservableCollection<object>(((IEnumerable)Read()!).Cast<object>());
        Rows.CollectionChanged += OnRowsChanged;
    }

    public Type ItemType { get; }
    public ChoiceProvider Choices { get; }
    public IReadOnlyList<TableColumn> Columns { get; }
    public ObservableCollection<object> Rows { get; }
    public override object? Value => Read();

    [ObservableProperty] public partial object? SelectedRow { get; set; }

    [RelayCommand]
    private void AddRow() => Rows.Add(Activator.CreateInstance(ItemType)!);

    public void AddRow(object row) => Rows.Add(row);

    [RelayCommand]
    private void RemoveRow()
    {
        if (SelectedRow is not null) Rows.Remove(SelectedRow);
    }

    [RelayCommand]
    private void MoveRowUp() => MoveSelectedRow(-1);

    [RelayCommand]
    private void MoveRowDown() => MoveSelectedRow(1);

    private void MoveSelectedRow(int offset)
    {
        if (SelectedRow is null) return;
        var from = Rows.IndexOf(SelectedRow);
        var to = from + offset;
        if (from >= 0 && to >= 0 && to < Rows.Count) Rows.Move(from, to);
    }

    /// <summary>Called by the grid after a cell edit, so the page knows there are unsaved changes.</summary>
    public void MarkEdited() => RaiseChanged();

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Commit();

    public override void Commit()
    {
        var list = (IList)Read()!;
        list.Clear();
        foreach (var row in Rows) list.Add(row);
        RaiseChanged();
    }
}

public static class SettingFieldFactory
{
    /// <summary>Creates editors for every [Setting] property of <paramref name="section"/>, in Order.</summary>
    public static IReadOnlyList<SettingField> Create(object section, ChoiceProvider choices)
    {
        var fields = new List<SettingField>();
        var props = section.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => (Property: p, Attribute: p.GetCustomAttribute<SettingAttribute>()))
            .Where(x => x.Attribute is not null && x.Property.CanRead && x.Property.CanWrite && OnlyOnAttribute.Shows(x.Property))
            .OrderBy(x => x.Attribute!.Order);

        foreach (var (p, a) in props)
        {
            var type = p.PropertyType;
            SettingField? field = type switch
            {
                _ when type == typeof(bool) => new BoolField(section, p, a!),
                _ when type == typeof(int) || type == typeof(double) => new NumberField(section, p, a!),
                _ when type.IsEnum => new ChoiceField(section, p, a!, () => [], isEnum: true),
                _ when type == typeof(string) && p.GetCustomAttribute<ChoicesAttribute>() is { } c =>
                    new ChoiceField(section, p, a!, () => choices.Get(c.Source), isEnum: false),
                _ when type == typeof(string) => new TextField(section, p, a!, p.GetCustomAttribute<SecretAttribute>() is not null),
                _ when type == typeof(List<string>) => new StringListField(section, p, a!),
                _ when type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) => new TableField(section, p, a!, choices),
                _ => null,
            };
            if (field is not null) fields.Add(field);
        }
        return fields;
    }
}
