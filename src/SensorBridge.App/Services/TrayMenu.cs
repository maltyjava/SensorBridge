using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SensorBridge.App.ViewModels;
using SensorBridge.Core.Features;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.Services;

/// <summary>Tray icon with quick controls. The desktop reads the menu over D-Bus, so it is rebuilt whenever something in it changes.</summary>
public sealed class TrayMenu : IDisposable
{
    private readonly FeatureHost _host;
    private readonly MqttConnection _mqtt;
    private readonly AutostartService _autostart;
    private readonly UpdateService _updates;
    private readonly SettingsStore _settings;
    private readonly ILogger<TrayMenu> _log;
    private readonly TrayIcon _icon;
    private readonly DispatcherTimer _rebuild = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _mqttAlertTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly MqttNotificationGuard _mqttAlert = new();
    private string? _notifiedUpdateVersion;

    public TrayMenu(FeatureHost host, MqttConnection mqtt, AutostartService autostart, UpdateService updates, SettingsStore settings, ILogger<TrayMenu> log)
    {
        _host = host;
        _mqtt = mqtt;
        _autostart = autostart;
        _updates = updates;
        _settings = settings;
        _log = log;

        using var stream = AssetLoader.Open(new Uri("avares://SensorBridge/Assets/tray.png"));
        _icon = new TrayIcon { Icon = new WindowIcon(stream), ToolTipText = "SensorBridge", IsVisible = false };
        _icon.Clicked += (_, _) => App.Current.ShowMainWindow();
        _rebuild.Tick += (_, _) =>
        {
            _rebuild.Stop();
            Rebuild();
        };
        _mqttAlertTimer.Tick += (_, _) => CheckMqttNotification();

        foreach (var feature in host.Features) feature.PropertyChanged += OnFeatureChanged;
        mqtt.PropertyChanged += (_, e) => Ui.Post(() =>
        {
            if (e.PropertyName == nameof(MqttConnection.State)) OnConnectionChanged();
            _rebuild.Start();
        });
        updates.PropertyChanged += (_, e) => Ui.Post(() =>
        {
            if (e.PropertyName != nameof(UpdateService.AvailableVersion)) return;
            if (updates.AvailableVersion is { } v && v != _notifiedUpdateVersion)
            {
                _notifiedUpdateVersion = v;
                Notify("Update available", $"SensorBridge {v} is ready to install. Open SensorBridge → About to update.");
            }
            _rebuild.Start();
        });
    }

    /// <summary>Sensor values change constantly and aren't in the menu.</summary>
    private void OnFeatureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IFeature.State) or nameof(DisplayFeature.ActiveDisplay) or nameof(DisplayFeature.Options)
            or nameof(AudioFeature.CurrentSink) or nameof(AudioFeature.SinkNames)
            or nameof(PowerProfileFeature.CurrentProfile) or nameof(PowerProfileFeature.ProfileNames)
            or nameof(LaptopFansFeature.HasFans) or nameof(LaptopFansFeature.Preset) or nameof(LaptopFansFeature.PresetNames)
            or nameof(PcPowerFeature.CanSleep) or nameof(PcPowerFeature.CanHibernate)
            or nameof(CoolerFeature.IsOn) or nameof(CoolerFeature.Preset) or nameof(CoolerFeature.PresetNames))
            Ui.Post(_rebuild.Start);
    }

    public void Show()
    {
        Rebuild();
        TrayIcon.SetIcons(App.Current, [_icon]);
        _icon.IsVisible = true;
    }

    public void Hide() => Ui.Post(() => _icon.IsVisible = false);

    public void Notify(string title, string text)
    {
        if (_settings.Current.General.ShowNotifications) Native.Notify(title, text);
    }

    private void OnConnectionChanged()
    {
        var state = _mqtt.State;
        _mqttAlert.OnStateChanged(state, DateTime.UtcNow);
        if (state == MqttConnectionState.Error)
        {
            if (!_mqttAlertTimer.IsEnabled) _mqttAlertTimer.Start();
            CheckMqttNotification();
        }
        else if (state is MqttConnectionState.Connected or MqttConnectionState.Disabled)
        {
            _mqttAlertTimer.Stop();
        }
    }

    private void CheckMqttNotification()
    {
        var now = DateTime.UtcNow;
        if (_mqtt.State != MqttConnectionState.Error)
        {
            _mqttAlertTimer.Stop();
            return;
        }
        if (!_settings.Current.General.NotifyOnMqttErrors) return;
        // Skip popups while the user is already looking at SensorBridge (e.g. configuring MQTT).
        if (App.Current.Window is { IsVisible: true, IsActive: true }) return;
        if (_mqttAlert.ShouldNotify(_mqtt.State, now))
        {
            Notify("SensorBridge can't reach MQTT", _mqtt.StatusText);
            _mqttAlertTimer.Stop();
        }
    }

    private void Rebuild()
    {
        var menu = new NativeMenu();
        var items = menu.Items;

        items.Add(new NativeMenuItem($"SensorBridge — {_mqtt.StatusText}") { IsEnabled = false });
        items.Add(UiItem("Open SensorBridge", () => App.Current.ShowMainWindow()));
        items.Add(new NativeMenuItemSeparator());

        var display = _host.Get<DisplayFeature>();
        if (display.IsRunning)
            items.Add(Submenu("Active display", display.Options.Select(o => Item(o, o == display.ActiveDisplay, () => display.SelectAsync(o)))));

        var audio = _host.Get<AudioFeature>();
        if (audio.IsRunning)
            items.Add(Submenu("Audio output", audio.SinkNames.Select(o => Item(o, o == audio.CurrentSink, () => audio.SelectAsync(o)))));

        var power = _host.Get<PowerProfileFeature>();
        if (power.IsRunning)
            items.Add(Submenu("Power mode", power.ProfileNames.Select(o => Item(o, o == power.CurrentProfile, () => power.SelectAsync(o)))));

        var laptopFans = _host.Get<LaptopFansFeature>();
        if (laptopFans.IsRunning && laptopFans.HasFans)
            items.Add(Submenu("Built-in fans", laptopFans.PresetNames.Select(p => Item(p, laptopFans.Preset == p, () => laptopFans.SetPresetAsync(p)))));

        var cooler = _host.Get<CoolerFeature>();
        if (cooler.IsRunning)
            items.Add(Submenu("Laptop cooler",
            [
                Item("On", cooler.IsOn, () => cooler.SetPowerAsync(true)),
                Item("Off", !cooler.IsOn, () => cooler.SetPowerAsync(false)),
                new NativeMenuItemSeparator(),
                .. cooler.PresetNames.Select(p => Item(p, cooler.Preset == p, () => cooler.SetPresetAsync(p))),
            ]));

        var sqm = _host.Get<SqmFeature>();
        if (sqm.IsRunning || sqm.State == FeatureState.Warning)
            items.Add(Submenu("Router SQM",
            [
                Item("On", sqm.IsOn == true, () => sqm.SetAsync(true)),
                Item("Off", sqm.IsOn == false, () => sqm.SetAsync(false)),
            ]));

        var away = _host.Get<AwayModeFeature>();
        if (away.IsRunning)
            items.Add(Item("Away mode", away.IsOn, () => away.SetAsync(!away.IsOn)));

        var keepAwake = _host.Get<KeepAwakeFeature>();
        if (keepAwake.IsRunning)
            items.Add(Item("Keep awake", keepAwake.IsOn, () => keepAwake.SetAsync(!keepAwake.IsOn)));

        var pc = _host.Get<PcPowerFeature>();
        if (pc.IsRunning)
        {
            items.Add(new NativeMenuItemSeparator());
            items.Add(Submenu("PC",
            [
                Item("Lock", null, pc.LockAsync),
                .. pc.CanSleep ? [Item("Sleep", null, pc.SleepAsync)] : Array.Empty<NativeMenuItemBase>(),
                .. pc.CanHibernate ? [Item("Hibernate", null, pc.HibernateAsync)] : Array.Empty<NativeMenuItemBase>(),
                Item("Restart…", null, pc.RestartAsync, confirm: "Restart the PC?"),
                Item("Shut down…", null, pc.ShutdownAsync, confirm: "Shut down the PC?"),
                Item("Cancel restart/shutdown", null, pc.CancelShutdownAsync),
            ]));
        }

        items.Add(new NativeMenuItemSeparator());
        items.Add(Item(AutostartService.Label, _autostart.IsEnabled, () => Task.Run(() =>
        {
            var ok = _autostart.IsEnabled ? _autostart.Disable() : _autostart.Enable();
            if (!ok) Notify("Autostart", "The startup service couldn't be changed.");
            Ui.Post(_rebuild.Start);
        })));
        items.Add(_updates.AvailableVersion is { } version
            ? Item($"Install update {version}", null, _updates.InstallAsync)
            : Item("Check for updates", null, _updates.CheckAsync));
        items.Add(UiItem("Settings", () => App.Current.ShowPage("Settings")));
        items.Add(new NativeMenuItemSeparator());
        items.Add(UiItem("Quit", () => _ = App.Current.QuitAsync()));
        _icon.Menu = menu;
    }

    private static NativeMenuItem Submenu(string title, IEnumerable<NativeMenuItemBase> children)
    {
        var menu = new NativeMenu();
        foreach (var child in children) menu.Items.Add(child);
        return new NativeMenuItem(title) { Menu = menu };
    }

    private static NativeMenuItem UiItem(string text, Action action)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => Ui.Post(action);
        return item;
    }

    /// <param name="isChecked">Null for actions that are never ticked.</param>
    private NativeMenuItemBase Item(string text, bool? isChecked, Func<Task> action, string? confirm = null)
    {
        var item = new NativeMenuItem(text);
        if (isChecked is { } on)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.IsChecked = on;
        }
        item.Click += async (_, _) =>
        {
            if (confirm is not null && !await Ui.ConfirmAsync("SensorBridge", confirm, "OK")) return;
            _ = Task.Run(async () =>
            {
                try { await action(); }
                catch (Exception ex) { _log.LogError(ex, "Tray action '{Action}' failed", text); }
            });
        };
        return item;
    }

    public void Dispose()
    {
        _rebuild.Stop();
        _mqttAlertTimer.Stop();
    }
}

/// <summary>
/// Prevents MQTT outage notification spam: waits for a sustained outage (60s), fires at most once per outage,
/// ignores brief flaps (&lt;30s connected), and enforces a cooldown (1h) between alerts.
/// </summary>
public sealed class MqttNotificationGuard
{
    public static readonly TimeSpan OutageGrace = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(1);

    private DateTime? _errorSince;
    private DateTime? _connectedSince;
    private DateTime? _lastNotifiedAt;
    private bool _notifiedForOutage;

    public void OnStateChanged(MqttConnectionState state, DateTime now)
    {
        switch (state)
        {
            case MqttConnectionState.Connected:
                _connectedSince ??= now;
                _errorSince = null;
                break;
            case MqttConnectionState.Disabled:
                _connectedSince = null;
                _errorSince = null;
                _notifiedForOutage = false;
                break;
            case MqttConnectionState.Error:
                // Only treat this as a fresh outage if MQTT was stably connected before failing.
                if (_connectedSince is { } c && now - c >= StableConnection)
                    _notifiedForOutage = false;
                _connectedSince = null;
                _errorSince ??= now;
                break;
            default:
                // Connecting / Disconnected during reconnect retries: preserve outage tracking.
                if (_connectedSince is { } since && now - since >= StableConnection)
                    _notifiedForOutage = false;
                _connectedSince = null;
                break;
        }
    }

    public bool ShouldNotify(MqttConnectionState currentState, DateTime now)
    {
        if (currentState != MqttConnectionState.Error || _notifiedForOutage || _errorSince is not { } since)
            return false;
        if (now - since < OutageGrace)
            return false;
        if (_lastNotifiedAt is { } last && now - last < Cooldown)
            return false;

        _notifiedForOutage = true;
        _lastNotifiedAt = now;
        return true;
    }
}
