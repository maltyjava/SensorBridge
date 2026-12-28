using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Holds a systemd-inhibit lock while Keep awake is on. Runs <c>cat</c> with redirected stdin so the inhibitor
/// is released immediately if SensorBridge turns it off or exits unexpectedly.
/// </summary>
internal sealed class KeepAwakeLock(ILogger log) : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private bool _keepScreenOn;

    public bool IsActive { get { lock (_gate) return _process is { HasExited: false }; } }

    internal static string[] Arguments(bool keepScreenOn) =>
    [
        $"--what={(keepScreenOn ? "sleep:idle" : "sleep")}",
        "--who=SensorBridge",
        "--why=Keep awake is enabled in SensorBridge",
        "--mode=block",
        "cat",
    ];

    public void Set(bool active, bool keepScreenOn)
    {
        lock (_gate)
        {
            if (!active)
            {
                StopLocked();
                return;
            }

            if (_process is { HasExited: false } && _keepScreenOn == keepScreenOn) return;
            StopLocked();

            var psi = new ProcessStartInfo("systemd-inhibit")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in Arguments(keepScreenOn)) psi.ArgumentList.Add(arg);

            var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start systemd-inhibit.");
            _process = process;
            _keepScreenOn = keepScreenOn;
        }
    }

    private void StopLocked()
    {
        if (_process is null) return;
        var process = _process;
        _process = null;
        try
        {
            if (!process.HasExited)
            {
                try { process.StandardInput.Close(); } catch { }
                if (!process.WaitForExit(1000)) process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Stopping systemd-inhibit failed");
        }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate) StopLocked();
    }
}
