using System.Threading;

namespace SensorBridge.App.Services;

/// <summary>One SensorBridge per Windows session; a second launch just shows the first one's window.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\SensorBridge.v2";
    private const string ShowEventName = @"Local\SensorBridge.v2.Show";

    // SensorBridge 1.x (Python) used this mutex; running both would fight over the MQTT connection.
    private const string LegacyMutexName = @"Local\sensor-bridge-tray-singleton";

    private readonly Mutex _mutex;
    private EventWaitHandle? _showEvent;
    private Thread? _listener;

    private SingleInstance(Mutex mutex, bool owned)
    {
        _mutex = mutex;
        IsPrimary = owned;
    }

    public bool IsPrimary { get; private set; }

    /// <summary>Waits a little in case a previous instance is just handing over (e.g. relaunching elevated).</summary>
    public static SingleInstance Acquire(TimeSpan wait)
    {
        var mutex = new Mutex(false, MutexName);
        bool owned;
        try { owned = mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { owned = true; }
        return new SingleInstance(mutex, owned);
    }

    public void Release()
    {
        if (!IsPrimary) return;
        _mutex.ReleaseMutex();
        IsPrimary = false;
    }

    public bool Reacquire()
    {
        try { IsPrimary = _mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { IsPrimary = true; }
        return IsPrimary;
    }

    /// <summary>
    /// Asks the running copy to show its window. It may still be starting (it only listens once it's ready), so this
    /// waits up to <paramref name="wait"/> for it.
    /// </summary>
    public static bool SignalPrimary(TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var handle))
            {
                using (handle) handle.Set();
                return true;
            }
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(200);
        }
    }

    /// <summary>Calls <paramref name="onShow"/> whenever another launch asks this instance to show itself.</summary>
    public void ListenForShowRequests(Action onShow)
    {
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    _showEvent.WaitOne();
                    onShow();
                }
                catch (ObjectDisposedException) { return; }
            }
        }) { IsBackground = true, Name = "ShowRequests" };
        _listener.Start();
    }

    public static bool LegacyVersionRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(LegacyMutexName, out var legacy)) return false;
            legacy.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, but was created by an elevated process
        }
    }

    public void Dispose()
    {
        Release();
        _showEvent?.Dispose();
        _mutex.Dispose();
    }
}
