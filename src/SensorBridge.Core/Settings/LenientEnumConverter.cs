using System.Text.Json;
using System.Text.Json.Serialization;

namespace SensorBridge.Core.Settings;

/// <summary>
/// Reads values this platform doesn't have (e.g. a settings file copied from Windows) as the default,
/// instead of rejecting the whole file.
/// </summary>
public sealed class LenientEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return Enum.TryParse<T>(reader.GetString(), true, out var v) && Enum.IsDefined(v) ? v : default;
        reader.Skip();
        return default;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
