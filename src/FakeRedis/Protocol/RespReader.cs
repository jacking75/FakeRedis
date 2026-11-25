using System.Buffers;
using System.Text;

namespace FakeRedis.Protocol;

public sealed class ProtocolException(string message) : Exception(message);

/// <summary>Reads client requests (RESP multibulk or inline commands) from a stream.</summary>
public sealed class RespReader(Stream stream)
{
    /// <summary>
    /// The read buffer is rented from <see cref="ArrayPool{T}.Shared"/> only while there is unprocessed input, so an idle
    /// connection holds no buffer. Buffers bigger than <see cref="PoolMaxSize"/> (big requests) are plain arrays left to the GC.
    /// </summary>
    private const int InitialSize = 4 * 1024;
    private const int PoolMaxSize = 64 * 1024;

    private byte[] _buf = [];
    private int _pos, _len;
    /// <summary>Last line read by <see cref="ReadLineAsync"/>: _buf[_lineStart.._lineEnd), valid until the next read.</summary>
    private int _lineStart, _lineEnd;

    public bool HasBufferedData => _pos < _len;

    /// <summary>Returns null at end of stream. Empty inline lines are skipped.</summary>
    public async ValueTask<List<string>?> ReadCommandAsync(CancellationToken ct)
    {
        if (_pos == _len)
        {
            // nothing buffered: give the buffer back and wait for data with a zero-byte read (no buffer needed)
            ReleaseBuffer(_buf);
            _buf = [];
            _pos = _len = 0;
            _ = await stream.ReadAsync(Memory<byte>.Empty, ct); // always 0; EOF is detected by the next real read
        }
        while (true)
        {
            if (!await EnsureAsync(1, ct)) return null;
            if (_buf[_pos] == '*')
            {
                if (!await ReadLineAsync(ct)) return null;
                if (!TryParseLineNumber(out var count) || count > 1024 * 1024)
                    throw new ProtocolException("ERR Protocol error: invalid multibulk length");
                if (count <= 0) continue;
                var args = new List<string>((int)count);
                for (int i = 0; i < count; i++)
                {
                    if (!await ReadLineAsync(ct)) return null;
                    if (_lineEnd == _lineStart || _buf[_lineStart] != '$')
                        throw new ProtocolException($"ERR Protocol error: expected '$', got '{(_lineEnd == _lineStart ? ' ' : (char)_buf[_lineStart])}'");
                    if (!TryParseLineNumber(out var blen) || blen < 0 || blen > 512L * 1024 * 1024)
                        throw new ProtocolException("ERR Protocol error: invalid bulk length");
                    if (!await EnsureAsync((int)blen + 2, ct)) return null;
                    args.Add(RStr.FromBytes(_buf.AsSpan(_pos, (int)blen)));
                    _pos += (int)blen + 2;
                }
                return args;
            }
            else
            {
                if (!await ReadLineAsync(ct, allowLf: true)) return null;
                var line = RStr.FromBytes(_buf.AsSpan(_lineStart, _lineEnd - _lineStart));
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
        if (_buf.Length < n) Grow(Math.Max(n, Math.Max(InitialSize, _buf.Length * 2)));
        while (_len < n)
        {
            if (_len == _buf.Length) Grow(_buf.Length * 2);
            int r = await stream.ReadAsync(_buf.AsMemory(_len, _buf.Length - _len), ct);
            if (r <= 0) return false;
            _len += r;
        }
        return true;
    }

    private void Grow(int size)
    {
        var bigger = size <= PoolMaxSize ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
        Buffer.BlockCopy(_buf, 0, bigger, 0, _len);
        ReleaseBuffer(_buf);
        _buf = bigger;
    }

    private static void ReleaseBuffer(byte[] buf)
    {
        if (buf.Length is > 0 and <= PoolMaxSize) ArrayPool<byte>.Shared.Return(buf);
    }

    /// <summary>Number after the type character of the last line (same parsing as long.TryParse on the line text).</summary>
    private bool TryParseLineNumber(out long value)
    {
        int len = _lineEnd - _lineStart - 1;
        Span<char> chars = len <= 64 ? stackalloc char[len] : new char[len];
        for (int i = 0; i < len; i++) chars[i] = (char)_buf[_lineStart + 1 + i];
        return long.TryParse(chars, out value);
    }

    /// <summary>Reads one line into _lineStart/_lineEnd. Returns false at end of stream.</summary>
    private async ValueTask<bool> ReadLineAsync(CancellationToken ct, bool allowLf = false)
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
                _lineStart = _pos;
                _lineEnd = end;
                _pos = idx + 1;
                return true;
            }
            if (_len - _pos > 64 * 1024) throw new ProtocolException("ERR Protocol error: too big inline request");
            int have = _len - _pos;
            scanFrom = _pos + have;
            if (!await EnsureAsync(have + 1, ct)) return false;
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
