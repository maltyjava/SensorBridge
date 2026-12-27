using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

/// <summary>
/// Gets access to the hardware only the administrator can use by default: on Linux CPU power and its limits, the cooler
/// and GPU power (udev rules and a helper); on Windows CPU temperature and power (the PawnIO driver, which then needs a
/// restart). Shown as a banner on the dashboard and, once per launch while it's missing, as a prompt at startup.
/// </summary>
public sealed partial class HardwareAccessViewModel(SettingsStore settings, RuntimeStateStore state, HardwareMonitor monitor, ILogger<HardwareAccessViewModel> log) : ObservableObject
{
    [ObservableProperty] public partial bool NeedsCpuPower { get; private set; }
    [ObservableProperty] public partial bool NeedsCooler { get; private set; }
    [ObservableProperty] public partial bool NeedsGpuPower { get; private set; }
    [ObservableProperty] public partial bool NeedsCpuLimit { get; private set; }
    [ObservableProperty] public partial bool NeedsLaptopFans { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool PromptDismissed => state.Read(s => s.HardwareAccessPromptDismissed);
    public bool ShowBanner => NeedsCpuPower || NeedsCooler || NeedsGpuPower || NeedsCpuLimit || NeedsLaptopFans;
    public string Title => HardwareAccess.NeedsRestart ? "Restart SensorBridge to use PawnIO"
        : OperatingSystem.IsWindows() ? "CPU temperature needs the PawnIO driver"
        : "SensorBridge needs access to some hardware";

    /// <summary>The banner's button.</summary>
    public string GrantLabel => HardwareAccess.NeedsRestart ? "Restart" : OperatingSystem.IsWindows() ? "Install PawnIO" : "Grant access";

    public string Message => Error ?? (HardwareAccess.NeedsRestart ? "PawnIO was installed after SensorBridge started. CPU sensors work after a restart."
        : OperatingSystem.IsWindows() && NeedsCpuPower ? "CPU temperature and power (and the cooler's fan curves) are read through PawnIO, a free signed driver installed separately."
        : Needed.Count == 0 ? "" : $"{Capitalized(Join(Needed))} {(Needed.Count == 1 ? "is" : "are")} only available to the administrator by default.");

    private List<string> Needed =>
    [
        .. NeedsCpuPower ? ["CPU power"] : Array.Empty<string>(),
        .. NeedsCpuLimit ? ["the CPU power limit"] : Array.Empty<string>(),
        .. NeedsGpuPower ? ["GPU power"] : Array.Empty<string>(),
        .. NeedsLaptopFans ? ["the built-in laptop fans"] : Array.Empty<string>(),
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
        var (power, cooler, cpuLimit, gpu, laptopFans) = await Task.Run(() => (
            s.Hardware.Enabled && s.Hardware.Cpu && !HardwareAccess.CanReadCpuPower,
            s.Cooler.Enabled && !HardwareAccess.CanUseCooler(vendor, product),
            s.PowerProfiles.Enabled && s.PowerProfiles.CpuLimitEnabled && !CpuPowerLimit.CanWrite(),
            s.PowerProfiles.Enabled && OmenGpu.NeedsAccess,
            s.LaptopFans.Enabled && !HardwareAccess.CanControlLaptopFans));
        Ui.Post(() =>
        {
            NeedsCpuPower = power;
            NeedsCooler = cooler;
            NeedsCpuLimit = cpuLimit;
            NeedsGpuPower = gpu;
            NeedsLaptopFans = laptopFans;
            OnPropertyChanged(nameof(ShowBanner));
            OnPropertyChanged(nameof(Message));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(GrantLabel));
        });
    }

    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(Message));
    partial void OnIsBusyChanged(bool value) => GrantCommand.NotifyCanExecuteChanged();

    /// <summary>Asks at startup, unless the user said not to.</summary>
    public async Task PromptAtStartupAsync()
    {
        var grant = GrantLabel;
        const string never = "Don't ask again";
        if (!ShowBanner || PromptDismissed) return;
        var answer = await Ui.AskAsync(Title, Message + "\n\n" + PromptDetail, grant, never, "Not now");
        if (answer == grant) await GrantAsync();
        else if (answer == never) state.Update(s => s.HardwareAccessPromptDismissed = true);
    }

#if WINDOWS
    private static string PromptDetail => HardwareAccess.NeedsRestart ? "Restart SensorBridge now?"
        : "Install it now? Windows will ask for administrator rights, then SensorBridge restarts.";
#else
    private static string PromptDetail =>
        "Grant your user access now? You'll be asked for the administrator password once. This installs /etc/udev/rules.d/70-sensorbridge.rules"
        + (OmenGpu.IsSupported() ? $", and for GPU power {OmenGpu.HelperPath} with a polkit rule that lets you run it, plus the acpi_call kernel module if it's missing (this can take a minute)." : ".");
#endif

    [RelayCommand(CanExecute = nameof(CanGrant))]
    private async Task GrantAsync()
    {
        if (HardwareAccess.NeedsRestart)
        {
            await App.Current.RestartAsync();
            return;
        }
        IsBusy = true;
        try
        {
            var (vendor, product) = CoolerIds;
            Error = await HardwareAccess.GrantAsync(vendor, product);
            if (Error is null) log.LogInformation("Hardware access granted");
            else log.LogWarning("Hardware access: {Error}", Error);
            await RecheckAsync();
            // Windows: LibreHardwareMonitor only picks PawnIO up in a new process.
            if (Error is null && HardwareAccess.NeedsRestart) await App.Current.RestartAsync();
            else if (Error is null) monitor.RequestReopen();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanGrant() => !IsBusy;
}
