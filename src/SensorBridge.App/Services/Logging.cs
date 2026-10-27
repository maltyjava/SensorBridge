using System.IO;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SensorBridge.Core;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.Services;

public sealed record LogLine(DateTimeOffset Time, LogEventLevel Level, string Source, string Message)
{
    public string LevelText => Level switch
    {
        LogEventLevel.Verbose or LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        _ => "ERR",
    };
}

/// <summary>Keeps the most recent log lines in memory for the Logs page.</summary>
public sealed class LogBuffer : ILogEventSink
{
    private const int Capacity = 2000;
    private readonly Queue<LogLine> _lines = new();
    private readonly object _gate = new();

    public static LogBuffer Instance { get; } = new();

    public event Action<LogLine>? LineAdded;

    public IReadOnlyList<LogLine> Snapshot()
    {
        lock (_gate) return _lines.ToList();
    }

    public void Emit(LogEvent e)
    {
        var source = e.Properties.TryGetValue("SourceContext", out var ctx) ? ShortName(ctx.ToString().Trim('"')) : "";
        var message = e.RenderMessage();
        if (e.Exception is not null) message += Environment.NewLine + e.Exception.Message;
        var line = new LogLine(e.Timestamp, e.Level, source, message);
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > Capacity) _lines.Dequeue();
        }
        LineAdded?.Invoke(line);
    }

    internal static string ShortName(string context) => context[(context.LastIndexOf('.') + 1)..];
}

/// <summary>Turns "SensorBridge.Core.Mqtt.MqttConnection" into "MqttConnection" for readable log files.</summary>
internal sealed class ShortSourceEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent e, ILogEventPropertyFactory factory)
    {
        if (e.Properties.TryGetValue("SourceContext", out var ctx))
            e.AddOrUpdateProperty(factory.CreateProperty("Source", LogBuffer.ShortName(ctx.ToString().Trim('"'))));
    }
}

public static class AppLogging
{
    public static LoggingLevelSwitch Level { get; } = new(LogEventLevel.Information);

    public static void Configure(LogVerbosity verbosity)
    {
        Apply(verbosity);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(Level)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.With<ShortSourceEnricher>()
            .WriteTo.File(
                Path.Combine(AppPaths.LogDirectory, "sensorbridge-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3} {Source}: {Message:lj}{NewLine}{Exception}")
            .WriteTo.Sink(LogBuffer.Instance)
            .CreateLogger();
    }

    public static void Apply(LogVerbosity verbosity) => Level.MinimumLevel = verbosity switch
    {
        LogVerbosity.Debug => LogEventLevel.Debug,
        LogVerbosity.Warning => LogEventLevel.Warning,
        LogVerbosity.Error => LogEventLevel.Error,
        _ => LogEventLevel.Information,
    };
}
