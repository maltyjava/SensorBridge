using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;

namespace SensorBridge.Core.Platform;

/// <summary>
/// On Windows the only extra access SensorBridge needs is the PawnIO driver, through which LibreHardwareMonitor reads
/// CPU temperature and power. "Grant access" downloads the official PawnIO setup, checks it against the published
/// SHA-256 and runs it. The version is pinned so the hash can be checked; bump both together when a newer PawnIO is
/// released, here and in installer/build-installer.ps1 (which bundles the same setup into the installer).
/// </summary>
public static class HardwareAccess
{
    public const string PawnIoSetupVersion = "2.2.0";
    private const string SetupUrl = $"https://github.com/namazso/PawnIO.Setup/releases/download/{PawnIoSetupVersion}/PawnIO_setup.exe";
    private const string SetupSha256 = "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032";
    private const int ErrorCancelled = 1223;

    public static bool CanReadCpuPower => PawnIo.Status == PawnIoStatus.Ready;

    /// <summary>PawnIO is installed but only works once SensorBridge restarts.</summary>
    public static bool NeedsRestart => PawnIo.Status == PawnIoStatus.NeedsRestart;

    /// <summary>Windows lets every user open the cooler.</summary>
    public static bool CanUseCooler(int vendorId, int productId) => true;

    /// <summary>Built-in hwmon fan control is Linux-only.</summary>
    public static bool CanControlLaptopFans => true;

    /// <summary>Installs or updates PawnIO. Returns null on success, else why it didn't work.</summary>
    public static async Task<string?> GrantAsync(int vendorId, int productId)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"SensorBridge-PawnIO-{Guid.NewGuid():N}");
        var setup = Path.Combine(folder, "PawnIO_setup.exe");
        try
        {
            Directory.CreateDirectory(folder);
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"SensorBridge/{AppInfo.Version}");
                var bytes = await http.GetByteArrayAsync(SetupUrl);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (hash != SetupSha256)
                    return $"The downloaded PawnIO setup didn't match its published checksum (SHA-256 {hash}), so it wasn't run.";
                await File.WriteAllBytesAsync(setup, bytes);
            }

            // The setup asks for administrator rights itself; "runas" makes Windows show the UAC prompt if we aren't elevated.
            var psi = new ProcessStartInfo(setup, "-install") { UseShellExecute = true, WorkingDirectory = folder };
            if (!Native.IsElevated) psi.Verb = "runas";
            using (var process = Process.Start(psi))
            {
                if (process is not null) await process.WaitForExitAsync();
            }
            return PawnIo.IsUsable ? null : "PawnIO setup finished, but the driver isn't installed.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return "Administrator rights were declined, so PawnIO wasn't installed.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Win32Exception or TaskCanceledException or UnauthorizedAccessException)
        {
            return $"PawnIO couldn't be installed: {ex.Message}";
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
