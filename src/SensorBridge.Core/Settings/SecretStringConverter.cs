using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SensorBridge.Core.Settings;

/// <summary>
/// Stores secrets encrypted with a per-user key (see <see cref="SecretKey"/>) as "aes:&lt;base64&gt;".
/// Plain-text values are accepted on read (e.g. a hand-edited file) and encrypted on the next save.
/// </summary>
public sealed class SecretStringConverter : JsonConverter<string>
{
    private const string Prefix = "aes:";

    /// <summary>Encrypted by Windows; only Windows can read it, so the secret has to be re-entered.</summary>
    private const string WindowsPrefix = "dpapi:";

    [ThreadStatic] private static bool _sawPlainText;
    [ThreadStatic] private static int _inMemory;

    /// <summary>
    /// While the returned scope is open, secrets are written and read unencrypted on this thread. Used for
    /// in-memory copies and comparisons: encrypted output differs every time, so encrypted JSON can't be compared.
    /// </summary>
    public static IDisposable InMemory()
    {
        _inMemory++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _inMemory--;
        }
    }

    /// <summary>True if a plain-text secret was read on this thread since the last call; resets the flag.</summary>
    public static bool TakeSawPlainText()
    {
        var saw = _sawPlainText;
        _sawPlainText = false;
        return saw;
    }

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString() ?? "";
        if (raw.StartsWith(WindowsPrefix, StringComparison.Ordinal)) return "";
        if (!raw.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (raw.Length > 0 && _inMemory == 0) _sawPlainText = true;
            return raw;
        }
        try
        {
            var bytes = SecretKey.Unprotect(Convert.FromBase64String(raw[Prefix.Length..]));
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            // Encrypted with another key: the secret has to be re-entered.
            return "";
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(value) || _inMemory > 0)
        {
            writer.WriteStringValue(value);
            return;
        }
        var cipher = SecretKey.Protect(Encoding.UTF8.GetBytes(value));
        writer.WriteStringValue(Prefix + Convert.ToBase64String(cipher));
    }
}
