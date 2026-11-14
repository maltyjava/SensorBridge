using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SensorBridge.Core;
using SensorBridge.Core.Platform;

namespace SensorBridge.App.Services;

/// <summary>
/// Downloads the official PawnIO setup from its GitHub release, checks it against the published SHA-256 and runs it.
/// The version is pinned so the hash can be checked; bump both together when a newer PawnIO is released, here and in
/// installer/build-installer.ps1 (which bundles the same setup into the installer).
/// </summary>
public sealed class PawnIoInstaller(ILogger<PawnIoInstaller> log)
{
    public const string SetupVersion = "2.2.0";
    private const string SetupUrl = $"https://github.com/namazso/PawnIO.Setup/releases/download/{SetupVersion}/PawnIO_setup.exe";
    private const string SetupSha256 = "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032";
    private const int ErrorCancelled = 1223;

    public const string DownloadPage = "https://pawnio.eu/";

    /// <summary>Installs or updates PawnIO. Returns null on success, else why it didn't work.</summary>
    public async Task<string?> InstallAsync(CancellationToken ct = default)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"SensorBridge-PawnIO-{Guid.NewGuid():N}");
        var setup = Path.Combine(folder, "PawnIO_setup.exe");
        try
        {
            Directory.CreateDirectory(folder);
            log.LogInformation("Downloading PawnIO {Version} setup", SetupVersion);
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"SensorBridge/{AppInfo.Version}");
                var bytes = await http.GetByteArrayAsync(SetupUrl, ct);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (hash != SetupSha256)
                {
                    log.LogError("PawnIO setup failed its integrity check (SHA-256 {Hash})", hash);
                    return "The downloaded PawnIO setup didn't match its published checksum, so it wasn't run.";
                }
                await File.WriteAllBytesAsync(setup, bytes, ct);
            }

            // The setup asks for administrator rights itself; "runas" makes Windows show the UAC prompt if we aren't elevated.
            var psi = new ProcessStartInfo(setup, "-install") { UseShellExecute = true, WorkingDirectory = folder };
            if (!Native.IsElevated) psi.Verb = "runas";
            using (var process = Process.Start(psi))
            {
                if (process is not null) await process.WaitForExitAsync(ct);
            }

            if (PawnIo.IsUsable)
            {
                log.LogInformation("PawnIO {Version} installed", PawnIo.InstalledVersion);
                return null;
            }
            return "PawnIO setup finished, but the driver isn't installed.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return "Administrator rights were declined, so PawnIO wasn't installed.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "PawnIO install failed");
            return $"PawnIO couldn't be installed: {ex.Message}";
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        }
    }
}
