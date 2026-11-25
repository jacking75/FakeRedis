using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace FakeRedis.Server;

/// <summary>
/// syslog(3) as used by Redis (openlog(ident, LOG_PID, facility) + syslog(level, msg)): datagrams in the glibc format
/// to the local syslog socket. Where there is none (Windows, no daemon) messages are dropped, like syslog() does.
/// </summary>
internal sealed class Syslog
{
    private readonly Lazy<Socket?> _socket = new(Open);

    public void Write(ServerConfig cfg, string level, string message)
    {
        var socket = _socket.Value;
        if (socket == null) return;
        int idx = Array.IndexOf(ServerConfig.SyslogFacilities, cfg.Get("syslog-facility"));
        int facility = idx == 0 ? 1 : 15 + idx; // LOG_USER = 1, LOG_LOCAL0..7 = 16..23
        int severity = level switch { "debug" => 7, "verbose" => 6, "notice" => 5, _ => 4 };
        var now = DateTime.Now;
        var line = $"<{facility * 8 + severity}>{now.ToString("MMM", CultureInfo.InvariantCulture)} {now.Day,2} {now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {cfg.Get("syslog-ident")}[{Environment.ProcessId}]: {message}";
        try { socket.Send(Encoding.UTF8.GetBytes(line)); } catch (SocketException) { }
    }

    private static Socket? Open()
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var path in new[] { "/dev/log", "/var/run/syslog" })
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            try { s.Connect(new UnixDomainSocketEndPoint(path)); return s; }
            catch (SocketException) { s.Dispose(); }
        }
        return null;
    }
}
