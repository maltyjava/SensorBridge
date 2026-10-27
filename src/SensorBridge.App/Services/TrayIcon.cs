using System.Drawing;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Features;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.Services;

/// <summary>Notification-area icon with quick controls, rebuilt each time the menu opens.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly FeatureHost _host;
    private readonly MqttConnection _mqtt;
    private readonly AutostartService _autostart;
    private readonly UpdateService _updates;
    private readonly SettingsStore _settings;
    private readonly ILogger<TrayIcon> _log;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private MqttConnectionState _lastState;

    public TrayIcon(FeatureHost host, MqttConnection mqtt, AutostartService autostart, UpdateService updates, SettingsStore settings, ILogger<TrayIcon> log)
    {
        _host = host;
        _mqtt = mqtt;
        _autostart = autostart;
        _updates = updates;
        _settings = settings;
        _log = log;

        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("SensorBridge.icon.ico")!;
        _icon = new NotifyIcon
        {
            Icon = new Icon(stream, SystemInformation.SmallIconSize),
            Text = "SensorBridge",
            ContextMenuStrip = _menu,
        };
        _icon.DoubleClick += (_, _) => App().ShowMainWindow();
        _menu.Opening += (_, _) => Rebuild();
        _mqtt.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MqttConnection.State)) OnConnectionChanged();
        };
        _updates.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UpdateService.AvailableVersion) && _updates.AvailableVersion is { } v)
                Notify("Update available", $"SensorBridge {v} is ready to install. Open SensorBridge → About to update.");
        };
    }

    private static App App() => (App)System.Windows.Application.Current;

    public void Show()
    {
        _icon.Visible = true;
        UpdateTooltip();
    }

    public void Hide() => _icon.Visible = false;

    public void Notify(string title, string text)
    {
        if (!_settings.Current.General.ShowNotifications || !_icon.Visible) return;
        _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);
    }

    private void OnConnectionChanged()
    {
        var state = _mqtt.State;
        UpdateTooltip();
        if (state == MqttConnectionState.Error && _lastState != MqttConnectionState.Error)
            Notify("SensorBridge can't reach MQTT", _mqtt.StatusText);
        _lastState = state;
    }

    private void UpdateTooltip()
    {
        var status = _mqtt.State switch
        {
            MqttConnectionState.Connected => "connected",
            MqttConnectionState.Connecting => "connecting…",
            MqttConnectionState.Disabled => "MQTT off",
            _ => "not connected",
        };
        var text = $"SensorBridge — {status}";
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    private void Rebuild()
    {
        _menu.Items.Clear();
        var items = _menu.Items;

        items.Add(new ToolStripMenuItem($"SensorBridge — {_mqtt.StatusText}") { Enabled = false });
        items.Add("Open SensorBridge", null, (_, _) => App().ShowMainWindow());
        items.Add(new ToolStripSeparator());

        var display = _host.Get<DisplayFeature>();
        if (display.IsRunning)
            items.Add(Submenu("Active display", display.Options, display.ActiveDisplay, name => display.SelectAsync(name)));

        var audio = _host.Get<AudioFeature>();
        if (audio.IsRunning)
            items.Add(Submenu("Audio output", audio.SinkNames, audio.CurrentSink, name => audio.SelectAsync(name)));

        var power = _host.Get<PowerProfileFeature>();
        if (power.IsRunning)
            items.Add(Submenu("Power mode", power.ProfileNames, power.CurrentProfile, name => power.SelectAsync(name)));

        var cooler = _host.Get<CoolerFeature>();
        if (cooler.IsRunning)
        {
            var menu = new ToolStripMenuItem("Laptop cooler");
            menu.DropDownItems.Add(Item("On", cooler.IsOn, () => cooler.SetPowerAsync(true)));
            menu.DropDownItems.Add(Item("Off", !cooler.IsOn, () => cooler.SetPowerAsync(false)));
            menu.DropDownItems.Add(new ToolStripSeparator());
            foreach (var preset in cooler.PresetNames)
                menu.DropDownItems.Add(Item(preset, cooler.Preset == preset, () => cooler.SetPresetAsync(preset)));
            items.Add(menu);
        }

        var sqm = _host.Get<SqmFeature>();
        if (sqm.IsRunning || sqm.State == FeatureState.Warning)
        {
            var menu = new ToolStripMenuItem("Router SQM");
            menu.DropDownItems.Add(Item("On", sqm.IsOn == true, () => sqm.SetAsync(true)));
            menu.DropDownItems.Add(Item("Off", sqm.IsOn == false, () => sqm.SetAsync(false)));
            items.Add(menu);
        }

        var away = _host.Get<AwayModeFeature>();
        if (away.IsRunning)
            items.Add(Item("Away mode", away.IsOn, () => away.SetAsync(!away.IsOn)));

        var pc = _host.Get<PcPowerFeature>();
        if (pc.IsRunning)
        {
            items.Add(new ToolStripSeparator());
            var menu = new ToolStripMenuItem("PC");
            menu.DropDownItems.Add(Item("Lock", false, pc.LockAsync));
            menu.DropDownItems.Add(Item("Sleep", false, pc.SleepAsync));
            menu.DropDownItems.Add(Item("Hibernate", false, pc.HibernateAsync));
            menu.DropDownItems.Add(Item("Restart…", false, pc.RestartAsync, confirm: "Restart the PC?"));
            menu.DropDownItems.Add(Item("Shut down…", false, pc.ShutdownAsync, confirm: "Shut down the PC?"));
            menu.DropDownItems.Add(Item("Cancel restart/shutdown", false, pc.CancelShutdownAsync));
            items.Add(menu);
        }

        items.Add(new ToolStripSeparator());
        items.Add(Item("Start with Windows", _autostart.IsEnabled, () => Task.Run(() =>
        {
            var ok = _autostart.IsEnabled ? _autostart.Disable() : _autostart.Enable();
            if (!ok) Notify("Autostart", "Windows didn't allow changing the startup task.");
        })));
        items.Add(_updates.AvailableVersion is { } version
            ? Item($"Install update {version}", false, _updates.InstallAsync)
            : Item("Check for updates", false, _updates.CheckAsync));
        items.Add("Settings", null, (_, _) => App().ShowPage("Settings"));
        items.Add(new ToolStripSeparator());
        items.Add("Quit", null, (_, _) => _ = App().QuitAsync());
    }

    private ToolStripMenuItem Submenu(string title, IEnumerable<string> options, string current, Func<string, Task> select)
    {
        var menu = new ToolStripMenuItem(title);
        foreach (var option in options)
            menu.DropDownItems.Add(Item(option, option == current, () => select(option)));
        return menu;
    }

    private ToolStripMenuItem Item(string text, bool isChecked, Func<Task> action, string? confirm = null) =>
        new(text, null, (_, _) =>
        {
            if (confirm is not null && MessageBox.Show(confirm, "SensorBridge", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;
            _ = Task.Run(async () =>
            {
                try { await action(); }
                catch (Exception ex) { _log.LogError(ex, "Tray action '{Action}' failed", text); }
            });
        }) { Checked = isChecked };

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}
