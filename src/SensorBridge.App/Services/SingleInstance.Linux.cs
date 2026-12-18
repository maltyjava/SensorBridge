using System.Net.Sockets;

namespace SensorBridge.App.Services;

/// <summary>One SensorBridge per user; a second launch just shows the first one's window.</summary>
public sealed class SingleInstance : IDisposable
{
    private static string RuntimeDir => Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } d ? d : Path.GetTempPath();
    private static string LockPath => Path.Combine(RuntimeDir, "sensorbridge.lock");
    private static string SocketPath => Path.Combine(RuntimeDir, "sensorbridge.sock");

    private readonly FileStream? _lock;
    private Socket? _listener;

    private SingleInstance(FileStream? file) => _lock = file;

    public bool IsPrimary => _lock is not null;

    /// <summary>Waits a little in case a previous instance is just handing over. The lock ends with the process.</summary>
    public static SingleInstance Acquire(TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try { return new SingleInstance(new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(200); }
            catch (IOException) { return new SingleInstance(null); }
        }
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
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                return true;
            }
            catch (SocketException) when (DateTime.UtcNow < until) { Thread.Sleep(200); }
            catch (SocketException) { return false; }
        }
    }

    /// <summary>Calls <paramref name="onShow"/> whenever another launch asks this instance to show itself.</summary>
    public void ListenForShowRequests(Action onShow)
    {
        File.Delete(SocketPath); // left over from a crash; we hold the lock, so nobody else uses it
        var listener = _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen();
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    listener.Accept().Dispose();
                    onShow();
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }) { IsBackground = true, Name = "ShowRequests" }.Start();
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _lock?.Dispose();
    }
}
