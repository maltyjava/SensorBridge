using HidSharp;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Cooling;

/// <summary>
/// HID connection to the cooler. The handle is dropped whenever the system reports a USB device change
/// (e.g. re-enumeration after sleep), so commands never go to a dead handle.
/// </summary>
public sealed class CoolerDevice : IDisposable
{
    private readonly int _vendorId;
    private readonly int _productId;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private HidStream? _stream;
    private int _reportLength = 9;
    private byte _writeId;
    private volatile bool _stale;
    private bool _loggedMissing;
    private bool _loggedBlocked;

    public CoolerDevice(int vendorId, int productId, ILogger log)
    {
        _vendorId = vendorId;
        _productId = productId;
        _log = log;
        DeviceList.Local.Changed += OnDevicesChanged;
    }

    public bool IsConnected
    {
        get { lock (_gate) return EnsureOpen(); }
    }

    public bool Send(byte[] command)
    {
        lock (_gate)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureOpen()) return false;
                try
                {
                    var buffer = new byte[_reportLength];
                    buffer[0] = _writeId;
                    Array.Copy(command, 0, buffer, 1, Math.Min(command.Length, buffer.Length - 1));
                    _stream!.SetFeature(buffer);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    _log.LogDebug(ex, "Cooler write failed (attempt {Attempt})", attempt + 1);
                    CloseLocked();
                    Thread.Sleep(300);
                }
            }
            return false;
        }
    }

    public CoolerStatus? Poll()
    {
        lock (_gate)
        {
            if (!Send(LlanoProtocol.Poll)) return null;
            try
            {
                var buffer = new byte[_reportLength];
                // HidSharp on Linux shifts the answer by one byte when asked for report 0.
                buffer[0] = LlanoProtocol.ReportId;
                _stream!.GetFeature(buffer);
                return LlanoProtocol.Parse(buffer);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or UnauthorizedAccessException or NullReferenceException)
            {
                _log.LogDebug(ex, "Cooler read failed");
                CloseLocked();
                return null;
            }
        }
    }

    /// <summary>Forces a fresh handle on the next command (used around sleep/resume).</summary>
    public void Reset()
    {
        lock (_gate) CloseLocked();
    }

    private bool EnsureOpen()
    {
        if (_stream is not null && !_stale) return true;
        CloseLocked();
        _stale = false;

        var candidates = DeviceList.Local.GetHidDevices(_vendorId, _productId).ToList();
        // The cooler exposes several HID interfaces; the control one is the one with feature reports.
        var device = candidates.FirstOrDefault(d => SafeFeatureLength(d) > 0) ?? candidates.FirstOrDefault();
        if (device is null)
        {
            if (!_loggedMissing) _log.LogWarning("Cooler {Vid:X4}:{Pid:X4} is not connected", _vendorId, _productId);
            _loggedMissing = true;
            return false;
        }
        if (!device.TryOpen(out var stream))
        {
            if (!_loggedBlocked) _log.LogWarning("Cooler found but could not be opened; use Grant access on the Dashboard");
            _loggedBlocked = true;
            return false;
        }
        stream.ReadTimeout = 1000;
        stream.WriteTimeout = 1000;
        _stream = stream;
        _writeId = UsesReportIds(device) ? LlanoProtocol.ReportId : (byte)0;
        _reportLength = Math.Max(9, SafeFeatureLength(device));
        if (_loggedMissing) _log.LogInformation("Cooler connected");
        _loggedMissing = false;
        _loggedBlocked = false;
        return true;
    }

    private static int SafeFeatureLength(HidDevice device)
    {
        try { return device.GetMaxFeatureReportLength(); }
        catch { return 0; }
    }

    /// <summary>
    /// The cooler's reports are unnumbered. Windows ignores the ID then, but Linux would send a non-zero one as
    /// data, shifting the command so the cooler ignores it.
    /// </summary>
    private static bool UsesReportIds(HidDevice device)
    {
        try { return device.GetReportDescriptor().ReportsUseID; }
        catch { return false; }
    }

    private void CloseLocked()
    {
        try { _stream?.Dispose(); } catch { /* already closed */ }
        _stream = null;
    }

    private void OnDevicesChanged(object? sender, DeviceListChangedEventArgs e) => _stale = true;

    public void Dispose()
    {
        DeviceList.Local.Changed -= OnDevicesChanged;
        Reset();
    }
}
