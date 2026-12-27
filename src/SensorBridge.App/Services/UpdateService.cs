using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core;
using SensorBridge.Core.Settings;
using Velopack;
using Velopack.Sources;

namespace SensorBridge.App.Services;

/// <summary>Checks GitHub Releases for new versions and installs them with Velopack.</summary>
public sealed partial class UpdateService(SettingsStore settings, ILogger<UpdateService> log) : ObservableObject, IDisposable
{
    private UpdateManager? _manager;
    private UpdateInfo? _pending;
    private Timer? _timer;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private bool? _isInstalled;

    [ObservableProperty] public partial string Status { get; private set; } = "Not checked yet";
    [ObservableProperty] public partial string? AvailableVersion { get; private set; }
    [ObservableProperty] public partial bool IsDownloading { get; private set; }
    [ObservableProperty] public partial int Progress { get; private set; }

    public string CurrentVersion => AppInfo.Version;

    /// <summary>True when running from the Velopack installation (updates don't apply to dev builds).</summary>
    public bool IsInstalled => _isInstalled ??= new UpdateManager(new GithubSource(settings.Current.Updates.RepositoryUrl, null, false)).IsInstalled;

    /// <summary>Raised when an update is downloaded and the app should shut down cleanly and restart.</summary>
    public event Func<Task>? RestartRequested;

    public void Start()
    {
        _timer = new Timer(_ => _ = AutomaticCheckAsync(), null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(1));
    }

    private DateTime _lastAutomaticCheck = DateTime.MinValue;

    private async Task AutomaticCheckAsync()
    {
        var s = settings.Current.Updates;
        if (!s.CheckAutomatically || DateTime.UtcNow - _lastAutomaticCheck < TimeSpan.FromHours(Math.Max(1, s.CheckIntervalHours))) return;
        _lastAutomaticCheck = DateTime.UtcNow;
        await CheckAsync();
        if (AvailableVersion is not null && s.InstallAutomatically) await InstallAsync();
    }

    public async Task CheckAsync()
    {
        if (!await _busy.WaitAsync(0)) return;
        try
        {
            var s = settings.Current.Updates;
            _manager = new UpdateManager(new GithubSource(s.RepositoryUrl, string.IsNullOrWhiteSpace(s.GitHubToken) ? null : s.GitHubToken, s.IncludePrereleases));
            if (!_manager.IsInstalled)
            {
                Status = "Updates only work in the installed app (this is a development build).";
                return;
            }
            Status = "Checking for updates…";
            _pending = await _manager.CheckForUpdatesAsync();
            if (_pending is null)
            {
                AvailableVersion = null;
                Status = $"You're on the latest version ({CurrentVersion}).";
            }
            else
            {
                AvailableVersion = _pending.TargetFullRelease.Version.ToString();
                Status = $"Version {AvailableVersion} is available.";
                log.LogInformation("Update available: {Version}", AvailableVersion);
            }
        }
        catch (Exception ex)
        {
            var hint = string.IsNullOrWhiteSpace(settings.Current.Updates.GitHubToken)
                ? " The repository is private, so add a GitHub access token in Settings → Updates."
                : "";
            Status = $"Update check failed: {ex.Message}.{hint}";
            log.LogWarning("Update check failed: {Message}", ex.Message);
        }
        finally
        {
            _busy.Release();
        }
    }

    public async Task InstallAsync()
    {
        if (_manager is null || _pending is null) return;
        if (!await _busy.WaitAsync(0)) return;
        try
        {
            IsDownloading = true;
            Status = $"Downloading {AvailableVersion}…";
            await _manager.DownloadUpdatesAsync(_pending, p => Progress = p);
            Status = "Restarting to finish the update…";
            log.LogInformation("Installing update {Version}", AvailableVersion);
            if (RestartRequested is not null) await RestartRequested();
            _manager.ApplyUpdatesAndRestart(_pending.TargetFullRelease);
        }
        catch (Exception ex)
        {
            Status = $"Update failed: {ex.Message}";
            log.LogError(ex, "Update failed");
        }
        finally
        {
            IsDownloading = false;
            _busy.Release();
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        _busy.Dispose();
    }
}
