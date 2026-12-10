using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Settings;

public sealed class SettingsChangedEventArgs(AppSettings oldSettings, AppSettings newSettings) : EventArgs
{
    public AppSettings Old { get; } = oldSettings;
    public AppSettings New { get; } = newSettings;
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(), new CleanStringConverter() },
    };

    /// <summary>Deep copy. Secrets are not encrypted on the way through (see <see cref="SecretStringConverter.InMemory"/>).</summary>
    public static T Clone<T>(T value)
    {
        using var _ = SecretStringConverter.InMemory();
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
    }

    /// <summary>True when both serialise to the same JSON (with secrets compared unencrypted).</summary>
    public static bool SameContent<T>(T a, T b)
    {
        using var _ = SecretStringConverter.InMemory();
        return JsonSerializer.Serialize(a, Options) == JsonSerializer.Serialize(b, Options);
    }

    /// <summary>Writes via a temp file so a crash mid-write never leaves a truncated file.</summary>
    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        // Only this user may read it: it can hold credentials.
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(tmp, options))
            JsonSerializer.Serialize(file, value, Options);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class SettingsStore(ILogger<SettingsStore> log)
{
    private readonly object _gate = new();

    public AppSettings Current { get; private set; } = new();

    /// <summary>Raised after a successful save, on the saving thread.</summary>
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public string FilePath => AppPaths.SettingsFile;

    public void Load()
    {
        SecretStringConverter.TakeSawPlainText();
        Current = ReadFile(FilePath, log);
        var migrated = Current.Migrate();
        // Write defaults on first run, keep migrations, and re-write if a secret was typed into the file in plain text so it gets encrypted.
        if (!File.Exists(FilePath) || migrated || SecretStringConverter.TakeSawPlainText())
            Json.WriteAtomic(FilePath, Current);
    }

    /// <summary>Settings file read without logging or side effects, for decisions made before startup.</summary>
    public static AppSettings Peek() => ReadFile(AppPaths.SettingsFile, null);

    private static AppSettings ReadFile(string path, ILogger? log)
    {
        if (!File.Exists(path)) return new AppSettings();
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json.Options) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            var backup = path + ".invalid-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            try { File.Copy(path, backup, overwrite: true); } catch { /* best effort */ }
            log?.LogError(ex, "settings.json could not be read; using defaults. The broken file was saved as {Backup}", backup);
            return new AppSettings();
        }
    }

    public AppSettings CloneCurrent() => Json.Clone(Current);

    /// <summary>Validates, persists and publishes new settings. Returns validation errors (empty on success).</summary>
    public IReadOnlyList<string> Save(AppSettings updated)
    {
        var errors = updated.Validate().ToList();
        if (errors.Count > 0) return errors;

        AppSettings old;
        lock (_gate)
        {
            old = Current;
            Json.WriteAtomic(FilePath, updated);
            // Re-read through JSON so Current never shares references with the caller's object.
            Current = Json.Clone(updated);
        }
        log.LogInformation("Settings saved");
        Changed?.Invoke(this, new SettingsChangedEventArgs(old, Current));
        return errors;
    }

    public IReadOnlyList<string> Update(Action<AppSettings> mutate)
    {
        var clone = CloneCurrent();
        mutate(clone);
        return Save(clone);
    }
}
