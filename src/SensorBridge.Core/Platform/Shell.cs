using System.ComponentModel;
using System.Diagnostics;

namespace SensorBridge.Core.Platform;

public sealed record ShellResult(int Code, string Output, string Error)
{
    public bool Ok => Code == 0;
    public string Message => (Error.Trim().Length > 0 ? Error : Output).Trim();
}

/// <summary>Runs command-line tools. Never throws for a missing or failing tool: that is a result like any other.</summary>
public static class Shell
{
    public static async Task<ShellResult> RunAsync(string file, IEnumerable<string> args, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var psi = StartInfo(file, args);
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return new(-1, "", $"could not start {file}");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
                var stderr = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return new(process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                ct.ThrowIfCancellationRequested();
                return new(-1, "", $"{file} timed out");
            }
        }
        catch (Win32Exception)
        {
            return new(-1, "", $"{file} is not installed");
        }
    }

    public static Task<ShellResult> RunAsync(string file, params string[] args) => RunAsync(file, args, null);

    /// <summary>For callers that aren't async (and aren't on the UI thread).</summary>
    public static ShellResult Run(string file, params string[] args) =>
        Task.Run(() => RunAsync(file, args, null)).GetAwaiter().GetResult();

    public static bool Exists(string tool) => (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(dir => File.Exists(Path.Combine(dir, tool)) || OperatingSystem.IsWindows() && File.Exists(Path.Combine(dir, tool + ".exe")));

    internal static ProcessStartInfo StartInfo(string file, IEnumerable<string> args)
    {
        // CreateNoWindow: on Windows a console tool would otherwise flash up a window.
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["LC_ALL"] = "C.UTF-8"; // output is parsed
        return psi;
    }
}

/// <summary>Follows the output of a long-running tool (pactl subscribe, gdbus monitor), restarting it if it ends.</summary>
internal sealed class LineWatcher : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public LineWatcher(string file, string[] args, Action<string> onLine, Action? onRestart = null)
    {
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                Process? process = null;
                try
                {
                    process = Process.Start(Shell.StartInfo(file, args))!;
                    process.ErrorDataReceived += (_, _) => { };
                    process.BeginErrorReadLine();
                    while (await process.StandardOutput.ReadLineAsync(ct) is { } line) onLine(line);
                }
                catch (OperationCanceledException) { }
                catch (Win32Exception) { return; } // not installed; polling still works
                finally
                {
                    try { process?.Kill(); } catch { /* already gone */ }
                    process?.Dispose();
                }
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { }
                if (!ct.IsCancellationRequested) onRestart?.Invoke();
            }
        });
    }

    public void Dispose() => _cts.Cancel();
}
