using System.Globalization;
using System.Text.Json.Nodes;

namespace SensorBridge.Core.HomeAssistant;

/// <summary>An MQTT command topic (relative to the base topic) and what to do when a message arrives.</summary>
public sealed record CommandBinding(string TopicSuffix, Func<string, Task> Handler, string? RequiredPayload = null);

/// <summary>
/// A Home Assistant entity announced through MQTT discovery. Topic properties are relative to the
/// device base topic (e.g. "sensors/cpu" becomes "sensor_bridge/my_pc/sensors/cpu").
/// </summary>
public abstract class Entity(string component, string objectId, string name)
{
    public string Component { get; } = component;
    public string ObjectId { get; } = objectId;
    public string Name { get; } = name;
    public string? Icon { get; init; }
    public string? EntityCategory { get; init; }
    public string? JsonAttributesTopic { get; init; }

    public virtual IEnumerable<CommandBinding> Commands => [];

    internal void WriteConfig(JsonObject config, Func<string, string> topic)
    {
        if (Icon is not null) config["icon"] = Icon;
        if (EntityCategory is not null) config["entity_category"] = EntityCategory;
        if (JsonAttributesTopic is not null) config["json_attributes_topic"] = topic(JsonAttributesTopic);
        WriteSpecific(config, topic);
    }

    protected abstract void WriteSpecific(JsonObject config, Func<string, string> topic);

    protected static bool IsOn(string payload) => payload.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
}

public sealed class SensorEntity(string objectId, string name, string stateTopic) : Entity("sensor", objectId, name)
{
    public string StateTopic { get; } = stateTopic;
    public string? ValueTemplate { get; init; }
    public string? Unit { get; init; }
    public string? DeviceClass { get; init; }

    /// <summary>"measurement" suits numbers; set null for text and timestamps.</summary>
    public string? StateClass { get; init; } = "measurement";

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["state_topic"] = topic(StateTopic);
        if (Unit is not null) c["unit_of_measurement"] = Unit;
        if (DeviceClass is not null) c["device_class"] = DeviceClass;
        if (StateClass is not null) c["state_class"] = StateClass;
        if (ValueTemplate is not null) c["value_template"] = ValueTemplate;
    }
}

public sealed class SwitchEntity(string objectId, string name, string commandTopic, string stateTopic, Func<bool, Task> onSet)
    : Entity("switch", objectId, name)
{
    public string CommandTopic { get; } = commandTopic;
    public string StateTopic { get; } = stateTopic;

    public override IEnumerable<CommandBinding> Commands => [new(CommandTopic, p => onSet(IsOn(p)))];

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["command_topic"] = topic(CommandTopic);
        c["state_topic"] = topic(StateTopic);
    }
}

public sealed class SelectEntity(string objectId, string name, IReadOnlyList<string> options, string commandTopic, string stateTopic, Func<string, Task> onSelect)
    : Entity("select", objectId, name)
{
    public IReadOnlyList<string> Options { get; } = options;
    public string CommandTopic { get; } = commandTopic;
    public string StateTopic { get; } = stateTopic;

    public override IEnumerable<CommandBinding> Commands => [new(CommandTopic, p => onSelect(p.Trim()))];

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["options"] = new JsonArray(Options.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray());
        c["command_topic"] = topic(CommandTopic);
        c["state_topic"] = topic(StateTopic);
    }
}

public sealed class NumberEntity(string objectId, string name, string commandTopic, string stateTopic, Func<double, Task> onSet)
    : Entity("number", objectId, name)
{
    public string CommandTopic { get; } = commandTopic;
    public string StateTopic { get; } = stateTopic;
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double Step { get; init; } = 1;
    public string? Unit { get; init; }

    public override IEnumerable<CommandBinding> Commands =>
    [
        new(CommandTopic, p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? onSet(v) : Task.CompletedTask),
    ];

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["command_topic"] = topic(CommandTopic);
        c["state_topic"] = topic(StateTopic);
        c["min"] = Min;
        c["max"] = Max;
        c["step"] = Step;
        if (Unit is not null) c["unit_of_measurement"] = Unit;
    }
}

public sealed class ButtonEntity(string objectId, string name, string commandTopic, Func<Task> onPress)
    : Entity("button", objectId, name)
{
    public const string PressPayload = "PRESS";
    public string CommandTopic { get; } = commandTopic;

    // Only an exact "PRESS" fires: stray or stale payloads must never trigger a button.
    public override IEnumerable<CommandBinding> Commands => [new(CommandTopic, _ => onPress(), PressPayload)];

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["command_topic"] = topic(CommandTopic);
        c["payload_press"] = PressPayload;
    }
}

public sealed class FanEntity(string objectId, string name) : Entity("fan", objectId, name)
{
    public required string CommandTopic { get; init; }
    public required string StateTopic { get; init; }
    public required string PercentageCommandTopic { get; init; }
    public required string PercentageStateTopic { get; init; }
    public required string PresetCommandTopic { get; init; }
    public required string PresetStateTopic { get; init; }
    public required IReadOnlyList<string> PresetModes { get; init; }
    public required Func<bool, Task> OnPower { get; init; }
    public required Func<int, Task> OnPercentage { get; init; }
    public required Func<string, Task> OnPreset { get; init; }

    public override IEnumerable<CommandBinding> Commands =>
    [
        new(CommandTopic, p => OnPower(IsOn(p))),
        new(PercentageCommandTopic, p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? OnPercentage((int)Math.Round(v)) : Task.CompletedTask),
        new(PresetCommandTopic, p => OnPreset(p.Trim())),
    ];

    protected override void WriteSpecific(JsonObject c, Func<string, string> topic)
    {
        c["command_topic"] = topic(CommandTopic);
        c["state_topic"] = topic(StateTopic);
        c["percentage_command_topic"] = topic(PercentageCommandTopic);
        c["percentage_state_topic"] = topic(PercentageStateTopic);
        c["preset_mode_command_topic"] = topic(PresetCommandTopic);
        c["preset_mode_state_topic"] = topic(PresetStateTopic);
        c["preset_modes"] = new JsonArray(PresetModes.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray());
        c["speed_range_min"] = 1;
        c["speed_range_max"] = 100;
    }
}
