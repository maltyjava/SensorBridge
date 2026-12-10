using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>Time since the last keyboard or mouse input (Windows tracks it for every session).</summary>
#pragma warning disable CS9113 // Same constructor as the Linux version, which logs.
public sealed class IdleMonitor(ILogger log) : IDisposable
#pragma warning restore CS9113
{
    public Task<TimeSpan?> IdleTimeAsync(CancellationToken ct) => Task.FromResult<TimeSpan?>(Native.IdleTime());

    public void Dispose() { }
}
