using System.Diagnostics;
using System.Globalization;

namespace SensorBridge.Core.Hardware;

/// <summary>Reads NVIDIA GPU sensors from nvidia-smi, used only when LibreHardwareMonitor has no GPU data.</summary>
public static class NvidiaSmi
{
    private static readonly string[] Keys =
        ["gpu_temp", "gpu_load", "gpu_mem_used_mb", "gpu_mem_total_mb", "gpu_power_w", "gpu_clock_mhz", "gpu_fan_pct"];

    public static async Task<Dictionary<string, object>?> QueryAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo("nvidia-smi",
            "--query-gpu=temperature.gpu,utilization.gpu,memory.used,memory.total,power.draw,clocks.current.graphics,fan.speed --format=csv,noheader,nounits")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? Parse(output) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static Dictionary<string, object> Parse(string output)
    {
        var data = new Dictionary<string, object>();
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var parts = line.Split(',', StringSplitOptions.TrimEntries);
        for (var i = 0; i < Math.Min(parts.Length, Keys.Length); i++)
        {
            if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                data[Keys[i]] = v;
        }
        if (data.TryGetValue("gpu_mem_used_mb", out var used) && data.TryGetValue("gpu_mem_total_mb", out var total) && (double)total > 0)
            data["gpu_mem_used_pct"] = Math.Round(100 * (double)used / (double)total, 1);
        return data;
    }
}
