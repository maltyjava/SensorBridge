using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Audio;

public sealed record AudioDevice(string Id, string Name, bool IsActive);

/// <summary>
/// Playback devices, default output, volume and mute via Core Audio. All COM work runs on
/// thread-pool (MTA) threads, so callers on the UI thread are safe.
/// </summary>
public sealed class AudioService : IDisposable
{
    private readonly ILogger<AudioService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IMMDeviceEnumerator? _enumerator;
    private NotificationClient? _notifications;
    private IAudioEndpointVolume? _volume;
    private VolumeCallback? _volumeCallback;
    private string _volumeDeviceId = "";

    public AudioService(ILogger<AudioService> log) => _log = log;

    /// <summary>Raised when Windows reports a default-device, device-list, volume or mute change.</summary>
    public event Action? Changed;

    public Task<IReadOnlyList<AudioDevice>> GetDevicesAsync() => RunAsync(() =>
    {
        var result = new List<AudioDevice>();
        Check(Enumerator.EnumAudioEndpoints(EDataFlow.Render, AudioConstants.DEVICE_STATEMASK_ALL, out var collection));
        Check(collection.GetCount(out var count));
        for (uint i = 0; i < count; i++)
        {
            if (collection.Item(i, out var device) != 0) continue;
            device.GetId(out var id);
            device.GetState(out var state);
            result.Add(new AudioDevice(id, FriendlyName(device), (state & AudioConstants.DEVICE_STATE_ACTIVE) != 0));
        }
        return (IReadOnlyList<AudioDevice>)result;
    });

    public Task<AudioDevice?> GetDefaultAsync() => RunAsync(() =>
    {
        if (Enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var device) != 0) return null;
        device.GetId(out var id);
        return new AudioDevice(id, FriendlyName(device), true);
    });

    /// <summary>Makes the device the default for all roles (console, multimedia, communications).</summary>
    public Task SetDefaultAsync(string deviceId) => RunAsync(() =>
    {
        var policy = (IPolicyConfig)new PolicyConfigComObject();
        try
        {
            foreach (var role in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
                Check(policy.SetDefaultEndpoint(deviceId, role));
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
        return true;
    });

    public Task<(int Volume, bool Muted)> GetVolumeAsync() => RunAsync(() =>
    {
        var v = DefaultVolume();
        if (v is null) return (0, false);
        v.GetMasterVolumeLevelScalar(out var level);
        v.GetMute(out var muted);
        return ((int)Math.Round(level * 100), muted);
    });

    public Task SetVolumeAsync(int percent) => RunAsync(() =>
    {
        var v = DefaultVolume() ?? throw new InvalidOperationException("No default playback device");
        Check(v.SetMasterVolumeLevelScalar(Math.Clamp(percent, 0, 100) / 100f, Guid.Empty));
        return true;
    });

    public Task SetMuteAsync(bool muted) => RunAsync(() =>
    {
        var v = DefaultVolume() ?? throw new InvalidOperationException("No default playback device");
        Check(v.SetMute(muted, Guid.Empty));
        return true;
    });

    /// <summary>Loudest current peak (0–1) of any app playing on the default device, ignoring system sounds.</summary>
    public Task<float> MaxSessionPeakAsync() => RunAsync(() =>
    {
        if (Enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var device) != 0) return 0f;
        var iid = AudioConstants.IID_IAudioSessionManager2;
        if (device.Activate(ref iid, AudioConstants.CLSCTX_ALL, IntPtr.Zero, out var managerObj) != 0) return 0f;
        var manager = (IAudioSessionManager2)managerObj;
        if (manager.GetSessionEnumerator(out var sessions) != 0) return 0f;
        sessions.GetCount(out var count);
        float max = 0;
        for (var i = 0; i < count; i++)
        {
            if (sessions.GetSession(i, out var session) != 0) continue;
            if (session.IsSystemSoundsSession() == 0) continue; // S_OK means "this is the system sounds session"
            if (session is IAudioMeterInformation meter && meter.GetPeakValue(out var peak) == 0)
                max = Math.Max(max, peak);
        }
        return max;
    });

    private IMMDeviceEnumerator Enumerator
    {
        get
        {
            if (_enumerator is not null) return _enumerator;
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _notifications = new NotificationClient(this);
            _enumerator.RegisterEndpointNotificationCallback(_notifications);
            return _enumerator;
        }
    }

    /// <summary>Endpoint volume of the current default device, re-created when the default changes.</summary>
    private IAudioEndpointVolume? DefaultVolume()
    {
        if (Enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var device) != 0) return null;
        device.GetId(out var id);
        if (_volume is not null && id == _volumeDeviceId) return _volume;

        if (_volume is not null && _volumeCallback is not null)
            _volume.UnregisterControlChangeNotify(_volumeCallback);

        var iid = AudioConstants.IID_IAudioEndpointVolume;
        Check(device.Activate(ref iid, AudioConstants.CLSCTX_ALL, IntPtr.Zero, out var obj));
        _volume = (IAudioEndpointVolume)obj;
        _volumeCallback ??= new VolumeCallback(this);
        _volume.RegisterControlChangeNotify(_volumeCallback);
        _volumeDeviceId = id;
        return _volume;
    }

    private static string FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(AudioConstants.STGM_READ, out var store) != 0) return "";
        if (store.GetValue(AudioConstants.PKEY_Device_FriendlyName, out var value) != 0) return "";
        try
        {
            return value.vt == PROPVARIANT.VT_LPWSTR ? Marshal.PtrToStringUni(value.pointerValue) ?? "" : "";
        }
        finally
        {
            Ole32.PropVariantClear(ref value);
        }
    }

    private async Task<T> RunAsync<T>(Func<T> work)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(work);
        }
        catch (InvalidComObjectException)
        {
            // The audio service restarted underneath us; start over with fresh COM objects.
            _enumerator = null;
            _volume = null;
            return await Task.Run(work);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Check(int hr)
    {
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { _log.LogDebug(ex, "Audio change handler failed"); }
    }

    public void Dispose()
    {
        try
        {
            if (_volume is not null && _volumeCallback is not null) _volume.UnregisterControlChangeNotify(_volumeCallback);
            if (_enumerator is not null && _notifications is not null) _enumerator.UnregisterEndpointNotificationCallback(_notifications);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Audio cleanup failed");
        }
    }

    [ComVisible(true)]
    private sealed class NotificationClient(AudioService owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, uint newState) { owner.RaiseChanged(); return 0; }
        public int OnDeviceAdded(string deviceId) { owner.RaiseChanged(); return 0; }
        public int OnDeviceRemoved(string deviceId) { owner.RaiseChanged(); return 0; }
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
        {
            if (flow == EDataFlow.Render && role == ERole.Multimedia) owner.RaiseChanged();
            return 0;
        }
        public int OnPropertyValueChanged(string deviceId, PROPERTYKEY key) => 0;
    }

    [ComVisible(true)]
    private sealed class VolumeCallback(AudioService owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr notifyData)
        {
            owner.RaiseChanged();
            return 0;
        }
    }
}
