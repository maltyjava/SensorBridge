using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

/// <summary>
/// Gets access to the hardware only root can use by default (CPU power, the cooler). Shown as a banner on the
/// dashboard and, once per launch while it's missing, as a prompt at startup.
/// </summary>
public sealed partial class HardwareAccessViewModel(SettingsStore settings, RuntimeStateStore state, HardwareMonitor monitor) : ObservableObject
{
    [ObservableProperty] public partial bool NeedsCpuPower { get; private set; }
    [ObservableProperty] public partial bool NeedsCooler { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool PromptDismissed => state.Read(s => s.HardwareAccessPromptDismissed);
    public bool ShowBanner => NeedsCpuPower || NeedsCooler;
    public string Title => "SensorBridge needs access to some hardware";

    public string Message => Error ?? (NeedsCpuPower, NeedsCooler) switch
    {
        (true, true) => "CPU power and the laptop cooler are only available to the administrator by default.",
        (true, false) => "CPU power is only available to the administrator by default.",
        (false, true) => "The laptop cooler is only available to the administrator by default.",
        _ => "",
    };

    private (int Vendor, int Product) CoolerIds =>
        HexId.TryParse(settings.Current.Cooler.VendorId, out var v) && HexId.TryParse(settings.Current.Cooler.ProductId, out var p) ? (v, p) : (0x374A, 0xB101);

    public async Task RecheckAsync()
    {
        var s = settings.Current;
        var (vendor, product) = CoolerIds;
        var (power, cooler) = await Task.Run(() => (
            s.Hardware.Enabled && s.Hardware.Cpu && !HardwareAccess.CanReadCpuPower,
            s.Cooler.Enabled && !HardwareAccess.CanUseCooler(vendor, product)));
        Ui.Post(() =>
        {
            NeedsCpuPower = power;
            NeedsCooler = cooler;
            OnPropertyChanged(nameof(ShowBanner));
            OnPropertyChanged(nameof(Message));
        });
    }

    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(Message));
    partial void OnIsBusyChanged(bool value) => GrantCommand.NotifyCanExecuteChanged();

    /// <summary>Asks at startup, unless the user said not to.</summary>
    public async Task PromptAtStartupAsync()
    {
        const string grant = "Grant access", never = "Don't ask again";
        if (!ShowBanner || PromptDismissed) return;
        var answer = await Ui.AskAsync(Title,
            Message + "\n\nGrant your user access now? You'll be asked for the administrator password once. This installs /etc/udev/rules.d/70-sensorbridge.rules.",
            grant, never, "Not now");
        if (answer == grant) await GrantAsync();
        else if (answer == never) state.Update(s => s.HardwareAccessPromptDismissed = true);
    }

    [RelayCommand(CanExecute = nameof(CanGrant))]
    private async Task GrantAsync()
    {
        IsBusy = true;
        try
        {
            var (vendor, product) = CoolerIds;
            Error = await HardwareAccess.GrantAsync(vendor, product);
            await RecheckAsync();
            if (Error is null) monitor.RequestReopen();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanGrant() => !IsBusy;
}
