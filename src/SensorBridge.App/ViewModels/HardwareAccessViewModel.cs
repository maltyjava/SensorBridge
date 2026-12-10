using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

/// <summary>
/// Gets access to the hardware only root can use by default (CPU power and its limits, the cooler, GPU power). Shown as a banner on the
/// dashboard and, once per launch while it's missing, as a prompt at startup.
/// </summary>
public sealed partial class HardwareAccessViewModel(SettingsStore settings, RuntimeStateStore state, HardwareMonitor monitor, ILogger<HardwareAccessViewModel> log) : ObservableObject
{
    [ObservableProperty] public partial bool NeedsCpuPower { get; private set; }
    [ObservableProperty] public partial bool NeedsCooler { get; private set; }
    [ObservableProperty] public partial bool NeedsGpuPower { get; private set; }
    [ObservableProperty] public partial bool NeedsCpuLimit { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool PromptDismissed => state.Read(s => s.HardwareAccessPromptDismissed);
    public bool ShowBanner => NeedsCpuPower || NeedsCooler || NeedsGpuPower || NeedsCpuLimit;
    public string Title => "SensorBridge needs access to some hardware";

    public string Message => Error ?? (Needed.Count == 0 ? "" : $"{Capitalized(Join(Needed))} {(Needed.Count == 1 ? "is" : "are")} only available to the administrator by default.");

    private List<string> Needed =>
    [
        .. NeedsCpuPower ? ["CPU power"] : Array.Empty<string>(),
        .. NeedsCpuLimit ? ["the CPU power limit"] : Array.Empty<string>(),
        .. NeedsGpuPower ? ["GPU power"] : Array.Empty<string>(),
        .. NeedsCooler ? ["the laptop cooler"] : Array.Empty<string>(),
    ];

    private static string Join(List<string> items) => items.Count <= 1 ? string.Concat(items) : string.Join(", ", items[..^1]) + " and " + items[^1];
    private static string Capitalized(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private (int Vendor, int Product) CoolerIds =>
        HexId.TryParse(settings.Current.Cooler.VendorId, out var v) && HexId.TryParse(settings.Current.Cooler.ProductId, out var p) ? (v, p) : (0x374A, 0xB101);

    public async Task RecheckAsync()
    {
        var s = settings.Current;
        var (vendor, product) = CoolerIds;
        var (power, cooler, cpuLimit, gpu) = await Task.Run(() => (
            s.Hardware.Enabled && s.Hardware.Cpu && !HardwareAccess.CanReadCpuPower,
            s.Cooler.Enabled && !HardwareAccess.CanUseCooler(vendor, product),
            s.PowerProfiles.Enabled && s.PowerProfiles.CpuLimitEnabled && !CpuPowerLimit.CanWrite(),
            s.PowerProfiles.Enabled && OmenGpu.NeedsAccess));
        Ui.Post(() =>
        {
            NeedsCpuPower = power;
            NeedsCooler = cooler;
            NeedsCpuLimit = cpuLimit;
            NeedsGpuPower = gpu;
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
            Message + "\n\nGrant your user access now? You'll be asked for the administrator password once. This installs /etc/udev/rules.d/70-sensorbridge.rules"
                + (OmenGpu.IsSupported() ? $", and for GPU power {OmenGpu.HelperPath} with a polkit rule that lets you run it, plus the acpi_call kernel module if it's missing (this can take a minute)." : "."),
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
            if (Error is null) log.LogInformation("Hardware access granted");
            else log.LogWarning("Hardware access: {Error}", Error);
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
