using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Displays;

/// <summary>
/// Fallback that switches displays through MartinGC94's DisplayConfig PowerShell module, which is
/// what SensorBridge 1.x used. Only used if the module is installed.
/// </summary>
public sealed class PowerShellDisplayConfig(ILogger<PowerShellDisplayConfig> log)
{
    private bool? _installed;

    public async Task<bool> IsInstalledAsync()
    {
        if (_installed is { } known) return known;
        var (code, output) = await RunAsync("if (Get-Module -ListAvailable -Name DisplayConfig) { 'yes' }", TimeSpan.FromSeconds(20));
        _installed = code == 0 && output.Contains("yes", StringComparison.OrdinalIgnoreCase);
        return _installed.Value;
    }

    /// <summary>Enables the displays matching <paramref name="enable"/> and disables the other configured ones.</summary>
    public async Task SetActiveAsync(IReadOnlyCollection<string> enable, IReadOnlyCollection<string> disable)
    {
        var ids = await DisplayIdsAsync();
        int Id(string fragment) => ids.FirstOrDefault(kv => kv.Key.Contains(fragment, StringComparison.OrdinalIgnoreCase)).Value;

        var on = enable.Select(Id).Where(i => i > 0).Distinct().ToList();
        var off = disable.Select(Id).Where(i => i > 0 && !on.Contains(i)).Distinct().ToList();
        if (on.Count == 0) throw new DisplayException("DisplayConfig module could not find the requested display.");

        var command = $"Import-Module DisplayConfig; Enable-Display -DisplayId {string.Join(',', on)}";
        if (off.Count > 0) command += $" -DisplayIdToDisable {string.Join(',', off)}";
        var (code, output) = await RunAsync(command, TimeSpan.FromSeconds(25));
        if (code != 0) throw new DisplayException($"DisplayConfig module failed: {output.Trim()}");
        log.LogInformation("Displays switched with the DisplayConfig PowerShell module");
    }

    private async Task<Dictionary<string, int>> DisplayIdsAsync()
    {
        var (code, output) = await RunAsync(
            "Import-Module DisplayConfig; Get-DisplayConfig | Get-DisplayInfo | Select-Object DisplayId, DevicePath | ConvertTo-Json -Compress",
            TimeSpan.FromSeconds(25));
        if (code != 0) throw new DisplayException($"Get-DisplayInfo failed: {output.Trim()}");

        var result = new Dictionary<string, int>();
        using var doc = JsonDocument.Parse(output.Trim().Length == 0 ? "[]" : output);
        var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
        foreach (var item in items)
        {
            if (item.TryGetProperty("DevicePath", out var path) && item.TryGetProperty("DisplayId", out var id) && id.TryGetInt32(out var displayId))
                result[path.GetString() ?? ""] = displayId;
        }
        return result;
    }

    private static async Task<(int Code, string Output)> RunAsync(string command, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new DisplayException("Could not start PowerShell");
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            return (process.ExitCode, process.ExitCode == 0 ? await stdout : await stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (-1, "timed out");
        }
    }
}
