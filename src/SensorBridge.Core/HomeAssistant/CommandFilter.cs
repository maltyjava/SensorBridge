namespace SensorBridge.Core.HomeAssistant;

public enum CommandDecision { Run, IgnoreRetained, IgnoreWrongPayload }

/// <summary>Decides whether an incoming MQTT command may run.</summary>
public static class CommandFilter
{
    public static CommandDecision Decide(CommandBinding binding, string payload, bool retained, bool acceptRetained)
    {
        // Home Assistant never retains commands. A retained one is stale and would re-run on every reconnect.
        if (retained && !acceptRetained) return CommandDecision.IgnoreRetained;
        if (binding.RequiredPayload is { } required && !payload.Trim().Equals(required, StringComparison.OrdinalIgnoreCase))
            return CommandDecision.IgnoreWrongPayload;
        return CommandDecision.Run;
    }
}
