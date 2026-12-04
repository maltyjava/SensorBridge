using System.Text.Json;
using System.Text.Json.Serialization;

namespace SensorBridge.Core.Settings;

/// <summary>
/// Drops NUL characters. MQTT forbids them, so one in a display name makes the broker close the connection,
/// and they are invisible in the settings window.
/// </summary>
public sealed class CleanStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Clean(reader.GetString());

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(Clean(value));

    public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Clean(reader.GetString())!;

    public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WritePropertyName(Clean(value)!);

    private static string? Clean(string? s) => s?.Replace("\0", "");
}
