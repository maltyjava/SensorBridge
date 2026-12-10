using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Time since the last keyboard or mouse input. Wayland compositors with ext-idle-notify (KDE, wlroots, Hyprland,
/// COSMIC) tell us when input stops and starts; GNOME and X11 are asked for the idle time instead.
/// </summary>
public sealed class IdleMonitor(ILogger log) : IDisposable
{
    private WaylandIdle? _wayland;
    private DateTime _waylandRetryAt;

    public async Task<TimeSpan?> IdleTimeAsync(CancellationToken ct)
    {
        if (_wayland is { Alive: true }) return _wayland.IdleTime;
        if (DateTime.UtcNow >= _waylandRetryAt && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 })
        {
            _waylandRetryAt = DateTime.UtcNow.AddSeconds(30);
            _wayland?.Dispose();
            _wayland = null;
            try
            {
                _wayland = WaylandIdle.Connect();
                log.LogInformation("Idle detection uses the Wayland idle protocol");
                return _wayland.IdleTime;
            }
            catch (Exception ex) { log.LogDebug("Wayland idle protocol unavailable: {Message}", ex.Message); }
        }

        var mutter = await Shell.RunAsync("busctl", ["--user", "--json=short", "call", "org.gnome.Mutter.IdleMonitor",
            "/org/gnome/Mutter/IdleMonitor/Core", "org.gnome.Mutter.IdleMonitor", "GetIdletime"], null, ct);
        if (mutter.Ok)
        {
            using var doc = JsonDocument.Parse(mutter.Output);
            return TimeSpan.FromMilliseconds(doc.RootElement.GetProperty("data")[0].GetDouble());
        }
        var x11 = await Shell.RunAsync("xprintidle", [], null, ct);
        return x11.Ok && long.TryParse(x11.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? TimeSpan.FromMilliseconds(ms)
            : null;
    }

    public void Dispose() => _wayland?.Dispose();
}

/// <summary>A minimal Wayland client speaking only wl_registry and ext_idle_notifier_v1 (neither needs libwayland).</summary>
internal sealed class WaylandIdle : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private const uint Display = 1, Registry = 2, Callback = 3, Seat = 4, Notifier = 5, Notification = 6;

    private readonly Socket _socket;
    private readonly object _gate = new();
    private DateTime? _idleSince;
    private volatile bool _alive = true;

    private WaylandIdle(Socket socket) => _socket = socket;

    public bool Alive => _alive;

    public TimeSpan IdleTime
    {
        get { lock (_gate) return _idleSince is { } since ? DateTime.UtcNow - since : TimeSpan.Zero; }
    }

    public static WaylandIdle Connect()
    {
        var name = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")!;
        var path = Path.IsPathRooted(name) ? name : Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "", name);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
            socket.ReceiveTimeout = 5000;
            Send(socket, Display, 1, U32(Registry)); // get_registry
            Send(socket, Display, 0, U32(Callback)); // sync

            (uint Name, uint Version)? seat = null, notifier = null;
            for (var done = false; !done;)
            {
                var (id, op, body) = Receive(socket);
                if (id == Display && op == 0) throw new IOException("the compositor reported an error");
                if (id == Callback) done = true;
                if (id != Registry || op != 0) continue;
                var (globalName, iface, version) = ParseGlobal(body);
                if (iface == "wl_seat") seat ??= (globalName, version);
                else if (iface == "ext_idle_notifier_v1") notifier = (globalName, version);
            }
            if (seat is null || notifier is null) throw new NotSupportedException("the compositor has no ext_idle_notifier_v1");

            var v = Math.Min(notifier.Value.Version, 2);
            Send(socket, Registry, 0, [.. U32(seat.Value.Name), .. Str("wl_seat"), .. U32(1), .. U32(Seat)]);
            Send(socket, Registry, 0, [.. U32(notifier.Value.Name), .. Str("ext_idle_notifier_v1"), .. U32(v), .. U32(Notifier)]);
            // Version 2 can ignore "keep the screen on" requests, so watching a video still counts as idle, as on Windows.
            Send(socket, Notifier, v >= 2 ? (ushort)2 : (ushort)1, [.. U32(Notification), .. U32((uint)Timeout.TotalMilliseconds), .. U32(Seat)]);
            socket.ReceiveTimeout = 0;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var idle = new WaylandIdle(socket);
        new Thread(idle.Listen) { IsBackground = true, Name = "Wayland idle" }.Start();
        return idle;
    }

    private void Listen()
    {
        try
        {
            while (true)
            {
                var (id, op, _) = Receive(_socket);
                if (id == Display && op == 0) break;
                if (id != Notification) continue;
                lock (_gate) _idleSince = op == 0 ? DateTime.UtcNow - Timeout : null; // 0 = idled, 1 = resumed
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException) { }
        _alive = false;
    }

    private static void Send(Socket socket, uint id, ushort opcode, byte[] body)
    {
        var message = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, id);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)message.Length << 16 | opcode);
        body.CopyTo(message, 8);
        socket.Send(message);
    }

    private static (uint Id, int Opcode, byte[] Body) Receive(Socket socket)
    {
        var header = ReadExactly(socket, 8);
        var id = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var word = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        var size = (int)(word >> 16);
        if (size < 8) throw new IOException("malformed Wayland message");
        return (id, (int)(word & 0xFFFF), ReadExactly(socket, size - 8));
    }

    private static byte[] ReadExactly(Socket socket, int count)
    {
        var buffer = new byte[count];
        for (var read = 0; read < count;)
        {
            var n = socket.Receive(buffer, read, count - read, SocketFlags.None);
            if (n == 0) throw new IOException("the compositor closed the connection");
            read += n;
        }
        return buffer;
    }

    internal static (uint Name, string Interface, uint Version) ParseGlobal(byte[] body)
    {
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4));
        var iface = Encoding.UTF8.GetString(body, 8, length - 1); // without the trailing NUL
        return (BinaryPrimitives.ReadUInt32LittleEndian(body), iface, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8 + (length + 3) / 4 * 4)));
    }

    private static byte[] U32(uint value) => BitConverter.GetBytes(value);

    internal static byte[] Str(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var padded = new byte[(bytes.Length + 1 + 3) / 4 * 4];
        bytes.CopyTo(padded, 0);
        return [.. U32((uint)bytes.Length + 1), .. padded];
    }

    public void Dispose() => _socket.Dispose();
}
