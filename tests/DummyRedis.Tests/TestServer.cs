using System.Net.Sockets;
using System.Text;
using DummyRedis.Server;
using StackExchange.Redis;

namespace DummyRedis.Tests;

/// <summary>Starts an in-process DummyRedis on a random port.</summary>
public sealed class TestServer : IDisposable
{
    public RedisServer Server { get; }
    public int Port => Server.ActualPort;

    public TestServer(Action<ServerConfig>? configure = null)
    {
        var cfg = new ServerConfig();
        cfg.Set("web-port", "0", startup: true);
        cfg.Set("loglevel", "warning", startup: true);
        cfg.Set("bind", "127.0.0.1", startup: true);
        configure?.Invoke(cfg);
        Server = new RedisServer(cfg);
        Server.Start(0);
    }

    public RespClient Client() => new("127.0.0.1", Port);

    public ConnectionMultiplexer Multiplexer(int protocol = 2)
        => ConnectionMultiplexer.Connect(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", Port } },
            AllowAdmin = true,
            Protocol = protocol == 3 ? RedisProtocol.Resp3 : RedisProtocol.Resp2,
            ConnectTimeout = 5000,
            SyncTimeout = 5000,
        });

    public void Dispose() => Server.Stop();
}

/// <summary>
/// Minimal raw RESP client used to assert exact protocol replies.
/// Replies are rendered into a compact text form:
///   simple: "+OK"  error: "-ERR ..."  int: ":1"  bulk: "hello"  nil: "(nil)"
///   array: "[a, b]"  map: "{k: v}"  set: "~[a]"  double: ",1.5"  bool: "#t"  push: "&gt;[...]"  null: "(null)"
/// </summary>
public sealed class RespClient : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly byte[] _buf = new byte[1 << 16];
    private int _pos, _len;

    public RespClient(string host, int port)
    {
        _tcp = new TcpClient(host, port) { NoDelay = true };
        _stream = _tcp.GetStream();
        _stream.ReadTimeout = 10000;
    }

    public void SendOnly(params string[] args)
    {
        var sb = new StringBuilder();
        sb.Append('*').Append(args.Length).Append("\r\n");
        foreach (var a in args)
        {
            var bytes = Encoding.UTF8.GetByteCount(a);
            sb.Append('$').Append(bytes).Append("\r\n").Append(a).Append("\r\n");
        }
        var data = Encoding.UTF8.GetBytes(sb.ToString());
        _stream.Write(data);
    }

    public void SendRaw(string raw) => _stream.Write(Encoding.UTF8.GetBytes(raw));

    /// <summary>Sends a command and returns the rendered reply.</summary>
    public string Call(params string[] args)
    {
        SendOnly(args);
        return Read();
    }

    public string Read() => Render(ReadValue());

    public object? ReadValue()
    {
        var line = ReadLine();
        char t = line[0];
        var rest = line[1..];
        switch (t)
        {
            case '+': return new Simple(rest);
            case '-': return new Err(rest);
            case ':': return long.Parse(rest);
            case '$':
            {
                int n = int.Parse(rest);
                if (n < 0) return null;
                var s = ReadExact(n);
                ReadExact(2);
                return s;
            }
            case '=':
            {
                int n = int.Parse(rest);
                var s = ReadExact(n);
                ReadExact(2);
                return new Verbatim(s[4..]);
            }
            case '*': case '~': case '>':
            {
                int n = int.Parse(rest);
                if (n < 0) return new NilArray();
                var list = new List<object?>();
                for (int i = 0; i < n; i++) list.Add(ReadValue());
                return t == '*' ? list : t == '~' ? new SetVal(list) : new PushVal(list);
            }
            case '%':
            {
                int n = int.Parse(rest);
                var map = new List<KeyValuePair<object?, object?>>();
                for (int i = 0; i < n; i++) map.Add(new(ReadValue(), ReadValue()));
                return map;
            }
            case '_': return new NullVal();
            case ',': return new Dbl(rest);
            case '#': return rest == "t";
            case '(': return new Simple("(" + rest);
            default: throw new InvalidOperationException("Unknown RESP type " + line);
        }
    }

    public sealed record Simple(string V);
    public sealed record Err(string V);
    public sealed record Verbatim(string V);
    public sealed record NilArray;
    public sealed record NullVal;
    public sealed record Dbl(string V);
    public sealed record SetVal(List<object?> V);
    public sealed record PushVal(List<object?> V);

    public static string Render(object? v) => v switch
    {
        null => "(nil)",
        Simple s => "+" + s.V,
        Err e => "-" + e.V,
        long l => ":" + l,
        string s => s,
        Verbatim vb => vb.V,
        NilArray => "(nilarray)",
        NullVal => "(null)",
        Dbl d => "," + d.V,
        bool b => b ? "#t" : "#f",
        SetVal sv => "~[" + string.Join(", ", sv.V.Select(Render)) + "]",
        PushVal pv => ">[" + string.Join(", ", pv.V.Select(Render)) + "]",
        List<object?> list => "[" + string.Join(", ", list.Select(Render)) + "]",
        List<KeyValuePair<object?, object?>> map => "{" + string.Join(", ", map.Select(kv => Render(kv.Key) + ": " + Render(kv.Value))) + "}",
        _ => v.ToString()!,
    };

    private string ReadLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _len) Fill();
            byte b = _buf[_pos++];
            if (b == '\r')
            {
                if (_pos >= _len) Fill();
                _pos++; // \n
                return sb.ToString();
            }
            sb.Append((char)b);
        }
    }

    private string ReadExact(int n)
    {
        var bytes = new byte[n];
        int got = 0;
        while (got < n)
        {
            if (_pos >= _len) Fill();
            int take = Math.Min(n - got, _len - _pos);
            Array.Copy(_buf, _pos, bytes, got, take);
            _pos += take;
            got += take;
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private void Fill()
    {
        _len = _stream.Read(_buf, 0, _buf.Length);
        _pos = 0;
        if (_len <= 0) throw new IOException("connection closed");
    }

    public void Dispose() => _tcp.Dispose();
}
