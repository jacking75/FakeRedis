using System.Text;

namespace DummyRedis.Protocol;

public sealed class ProtocolException(string message) : Exception(message);

/// <summary>Reads client requests (RESP multibulk or inline commands) from a stream.</summary>
public sealed class RespReader(Stream stream)
{
    private byte[] _buf = new byte[16 * 1024];
    private int _pos, _len;

    public bool HasBufferedData => _pos < _len;

    /// <summary>Returns null at end of stream. Empty inline lines are skipped.</summary>
    public async ValueTask<List<string>?> ReadCommandAsync(CancellationToken ct)
    {
        while (true)
        {
            if (!await EnsureAsync(1, ct)) return null;
            if (_buf[_pos] == '*')
            {
                var line = await ReadLineAsync(ct);
                if (line == null) return null;
                if (!long.TryParse(line.AsSpan(1), out var count) || count > 1024 * 1024)
                    throw new ProtocolException("ERR Protocol error: invalid multibulk length");
                if (count <= 0) continue;
                var args = new List<string>((int)count);
                for (int i = 0; i < count; i++)
                {
                    var hdr = await ReadLineAsync(ct);
                    if (hdr == null) return null;
                    if (hdr.Length == 0 || hdr[0] != '$')
                        throw new ProtocolException($"ERR Protocol error: expected '$', got '{(hdr.Length == 0 ? ' ' : hdr[0])}'");
                    if (!long.TryParse(hdr.AsSpan(1), out var blen) || blen < 0 || blen > 512L * 1024 * 1024)
                        throw new ProtocolException("ERR Protocol error: invalid bulk length");
                    if (!await EnsureAsync((int)blen + 2, ct)) return null;
                    args.Add(RStr.FromBytes(_buf.AsSpan(_pos, (int)blen)));
                    _pos += (int)blen + 2;
                }
                return args;
            }
            else
            {
                var line = await ReadLineAsync(ct, allowLf: true);
                if (line == null) return null;
                var args = SplitArgs(line) ?? throw new ProtocolException("ERR Protocol error: unbalanced quotes in request");
                if (args.Count == 0) continue;
                return args;
            }
        }
    }

    private async ValueTask<bool> EnsureAsync(int n, CancellationToken ct)
    {
        if (_len - _pos >= n) return true;
        if (_pos > 0)
        {
            Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos);
            _len -= _pos;
            _pos = 0;
        }
        if (_buf.Length < n) Array.Resize(ref _buf, Math.Max(n, _buf.Length * 2));
        while (_len < n)
        {
            if (_len == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
            int r = await stream.ReadAsync(_buf.AsMemory(_len, _buf.Length - _len), ct);
            if (r <= 0) return false;
            _len += r;
        }
        return true;
    }

    private async ValueTask<string?> ReadLineAsync(CancellationToken ct, bool allowLf = false)
    {
        int scanFrom = _pos;
        while (true)
        {
            int idx = Array.IndexOf(_buf, (byte)'\n', scanFrom, _len - scanFrom);
            if (idx >= 0)
            {
                int end = idx;
                if (end > _pos && _buf[end - 1] == '\r') end--;
                else if (!allowLf && end == _pos) { /* tolerate */ }
                var s = RStr.FromBytes(_buf.AsSpan(_pos, end - _pos));
                _pos = idx + 1;
                return s;
            }
            if (_len - _pos > 64 * 1024) throw new ProtocolException("ERR Protocol error: too big inline request");
            int have = _len - _pos;
            scanFrom = _pos + have;
            if (!await EnsureAsync(have + 1, ct)) return null;
            scanFrom = _pos + have;
        }
    }

    /// <summary>Port of sdssplitargs: splits an inline command with quote handling. Returns null on unbalanced quotes.</summary>
    public static List<string>? SplitArgs(string line)
    {
        var result = new List<string>();
        int p = 0;
        while (true)
        {
            while (p < line.Length && char.IsWhiteSpace(line[p])) p++;
            if (p >= line.Length) return result;
            bool inq = false, insq = false, done = false;
            var cur = new StringBuilder();
            while (!done)
            {
                if (inq)
                {
                    if (p >= line.Length) return null;
                    if (line[p] == '\\' && p + 3 < line.Length && line[p + 1] == 'x' && IsHex(line[p + 2]) && IsHex(line[p + 3]))
                    {
                        cur.Append((char)Convert.ToInt32(line.Substring(p + 2, 2), 16));
                        p += 3;
                    }
                    else if (line[p] == '\\' && p + 1 < line.Length)
                    {
                        p++;
                        cur.Append(line[p] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'a' => '\a', _ => line[p] });
                    }
                    else if (line[p] == '"')
                    {
                        if (p + 1 < line.Length && !char.IsWhiteSpace(line[p + 1])) return null;
                        done = true;
                    }
                    else cur.Append(line[p]);
                }
                else if (insq)
                {
                    if (p >= line.Length) return null;
                    if (line[p] == '\\' && p + 1 < line.Length && line[p + 1] == '\'')
                    {
                        p++;
                        cur.Append('\'');
                    }
                    else if (line[p] == '\'')
                    {
                        if (p + 1 < line.Length && !char.IsWhiteSpace(line[p + 1])) return null;
                        done = true;
                    }
                    else cur.Append(line[p]);
                }
                else
                {
                    if (p >= line.Length) { done = true; break; }
                    switch (line[p])
                    {
                        case ' ': case '\n': case '\r': case '\t': case '\0': done = true; break;
                        case '"': inq = true; break;
                        case '\'': insq = true; break;
                        default: cur.Append(line[p]); break;
                    }
                }
                if (p < line.Length) p++;
            }
            result.Add(cur.ToString());
        }
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);
}
