using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.App.Services;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;
using Wpf.Ui.Controls;

namespace SensorBridge.App.ViewModels;

/// <summary>
/// Gets the PawnIO driver installed (CPU temperature/power need it) and SensorBridge restarted so it is used.
/// Shown as a banner on the dashboard and, once per launch while it's missing, as a prompt at startup.
/// </summary>
public sealed partial class PawnIoViewModel(PawnIoInstaller installer, SettingsStore settings, RuntimeStateStore state) : ObservableObject
{
    [ObservableProperty] public partial PawnIoStatus Status { get; private set; } = PawnIo.Status;
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    /// <summary>Only matters when CPU sensors are on; the driver is only used for those (and the motherboard).</summary>
    private bool Needed => settings.Current.Hardware.Cpu || settings.Current.Hardware.Motherboard;

    public bool ShowBanner => Needed && Status != PawnIoStatus.Ready;
    public bool CanInstall => Status is PawnIoStatus.Missing or PawnIoStatus.Outdated;
    public bool CanRestart => Status == PawnIoStatus.NeedsRestart;

    public string Title => Status switch
    {
        PawnIoStatus.Missing => "CPU temperature needs the PawnIO driver",
        PawnIoStatus.Outdated => "PawnIO driver is out of date",
        PawnIoStatus.NeedsRestart => "Restart SensorBridge to use PawnIO",
        _ => "",
    };

    public string Message => Error ?? Status switch
    {
        PawnIoStatus.Missing => "CPU temperature and power (and the cooler's fan curves) are read through PawnIO, a free signed driver installed separately.",
        PawnIoStatus.Outdated => $"Version {PawnIo.InstalledVersion} is installed; CPU sensors need {PawnIo.MinimumVersion.ToString(2)} or newer.",
        PawnIoStatus.NeedsRestart => "PawnIO was installed after SensorBridge started. CPU sensors work after a restart.",
        _ => "",
    };

    public InfoBarSeverity Severity => Error is not null ? InfoBarSeverity.Error : Status == PawnIoStatus.NeedsRestart ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;

    partial void OnStatusChanged(PawnIoStatus value) => Refresh();
    partial void OnErrorChanged(string? value) => Refresh();
    partial void OnIsBusyChanged(bool value) => Refresh();

    public void Recheck() => Ui.Post(() =>
    {
        Status = PawnIo.Status;
        Refresh();
    });

    private void Refresh()
    {
        OnPropertyChanged(nameof(ShowBanner));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRestart));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(Severity));
        InstallCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Asks at startup, unless the user said not to or CPU sensors are off.</summary>
    public async Task PromptAtStartupAsync()
    {
        if (!ShowBanner || !CanInstall || state.Read(s => s.PawnIoPromptDismissed)) return;
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = Title,
            Content = Message + "\n\nInstall it now? Windows will ask for administrator rights, then SensorBridge restarts.",
            PrimaryButtonText = "Install PawnIO",
            SecondaryButtonText = "Don't ask again",
            CloseButtonText = "Not now",
        };
        var result = await box.ShowDialogAsync();
        if (result == Wpf.Ui.Controls.MessageBoxResult.Primary) await InstallAsync();
        else if (result == Wpf.Ui.Controls.MessageBoxResult.Secondary) state.Update(s => s.PawnIoPromptDismissed = true);
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task InstallAsync()
    {
        IsBusy = true;
        Error = null;
        try
        {
            Error = await Task.Run(() => installer.InstallAsync());
            Status = PawnIo.Status;
            if (Error is null && Status == PawnIoStatus.NeedsRestart) await RestartAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRunInstall() => !IsBusy;

    [RelayCommand]
    private Task RestartAsync() => ((App)System.Windows.Application.Current).RestartAsync();

    [RelayCommand]
    private void OpenDownloadPage() => Process.Start(new ProcessStartInfo(PawnIoInstaller.DownloadPage) { UseShellExecute = true });
}
