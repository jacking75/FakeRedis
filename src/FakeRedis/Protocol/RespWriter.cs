using System.Buffers;
using System.Globalization;

namespace FakeRedis.Protocol;

/// <summary>Serializes <see cref="Reply"/> trees to RESP2 / RESP3 bytes.</summary>
public static class RespWriter
{
    /// <summary>Per-thread scratch buffer reused by <see cref="Serialize"/> (only the final array is allocated per reply).</summary>
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_scratch;

    public static byte[] Serialize(Reply reply, int protocol)
    {
        var buf = t_scratch ??= new ArrayBufferWriter<byte>(256);
        buf.ResetWrittenCount();
        Write(buf, reply, protocol);
        var bytes = buf.WrittenSpan.ToArray();
        if (buf.Capacity > 16 * 1024) t_scratch = null; // a big reply's buffer is not kept around
        return bytes;
    }

    public static void Write(IBufferWriter<byte> w, Reply reply, int protocol)
    {
        bool r3 = protocol >= 3;
        switch (reply)
        {
            case SimpleReply s:
                Line(w, '+', Clean(s.Value));
                break;
            case ErrorReply e:
                Line(w, '-', Clean(e.Message));
                break;
            case IntReply i:
                NumLine(w, ':', i.Value);
                break;
            case BulkReply b:
                if (b.Value == null) { if (r3) Raw(w, "_\r\n"); else Raw(w, "$-1\r\n"); }
                else Bulk(w, '$', b.Value);
                break;
            case ArrayReply a:
                if (a.Items == null) { if (r3) Raw(w, "_\r\n"); else Raw(w, "*-1\r\n"); break; }
                NumLine(w, '*', a.Items.Count);
                foreach (var item in a.Items) Write(w, item, protocol);
                break;
            case MapReply m:
                if (r3) NumLine(w, '%', m.Items.Count);
                else NumLine(w, '*', m.Items.Count * 2L);
                foreach (var kv in m.Items) { Write(w, kv.Key, protocol); Write(w, kv.Value, protocol); }
                break;
            case SetReply st:
                NumLine(w, r3 ? '~' : '*', st.Items.Count);
                foreach (var item in st.Items) Write(w, item, protocol);
                break;
            case PushReply p:
                NumLine(w, r3 ? '>' : '*', p.Items.Count);
                foreach (var item in p.Items) Write(w, item, protocol);
                break;
            case DoubleReply d:
                if (r3) Line(w, ',', d.Text ?? RStr.FormatDouble(d.Value));
                else Bulk(w, '$', d.Text ?? RStr.FormatDouble(d.Value));
                break;
            case BoolReply bo:
                if (r3) Raw(w, bo.Value ? "#t\r\n" : "#f\r\n");
                else Raw(w, bo.Value ? ":1\r\n" : ":0\r\n");
                break;
            case NullReply n:
                if (r3) Raw(w, "_\r\n");
                else Raw(w, n.NullArrayInResp2 ? "*-1\r\n" : "$-1\r\n");
                break;
            case VerbatimReply v:
                if (r3) Bulk(w, '=', v.Format + ":" + v.Text);
                else Bulk(w, '$', v.Text);
                break;
            case BigNumberReply bn:
                if (r3) Line(w, '(', bn.Value);
                else Bulk(w, '$', bn.Value);
                break;
            case SequenceReply sq:
                foreach (var item in sq.Items) Write(w, item, protocol);
                break;
            case NoReply:
                break;
            case BlockedReply:
                throw new InvalidOperationException("BlockedReply must not be serialized");
            default:
                throw new InvalidOperationException("Unknown reply type " + reply.GetType());
        }
    }

    private static string Clean(string s) => s.Contains('\r') || s.Contains('\n') ? s.Replace('\r', ' ').Replace('\n', ' ') : s;

    private static void Raw(IBufferWriter<byte> w, string s)
    {
        var span = w.GetSpan(s.Length);
        for (int i = 0; i < s.Length; i++) span[i] = (byte)s[i];
        w.Advance(s.Length);
    }

    private static void Line(IBufferWriter<byte> w, char prefix, string s)
    {
        var span = w.GetSpan(s.Length + 3);
        span[0] = (byte)prefix;
        for (int i = 0; i < s.Length; i++) span[i + 1] = (byte)s[i];
        span[s.Length + 1] = (byte)'\r';
        span[s.Length + 2] = (byte)'\n';
        w.Advance(s.Length + 3);
    }

    /// <summary>Like <see cref="Line"/> for a number, without allocating its text.</summary>
    private static void NumLine(IBufferWriter<byte> w, char prefix, long n)
    {
        var span = w.GetSpan(23); // prefix + 20 chars max + CRLF
        span[0] = (byte)prefix;
        n.TryFormat(span[1..], out int len, default, CultureInfo.InvariantCulture);
        span[len + 1] = (byte)'\r';
        span[len + 2] = (byte)'\n';
        w.Advance(len + 3);
    }

    private static void Bulk(IBufferWriter<byte> w, char prefix, string s)
    {
        NumLine(w, prefix, s.Length);
        var span = w.GetSpan(s.Length + 2);
        for (int i = 0; i < s.Length; i++) span[i] = (byte)s[i];
        span[s.Length] = (byte)'\r';
        span[s.Length + 1] = (byte)'\n';
        w.Advance(s.Length + 2);
    }

    /// <summary>Encodes a command as a RESP multibulk (used for AOF and MONITOR-like feeds).</summary>
    public static byte[] EncodeCommand(IReadOnlyList<string> args)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        NumLine(buf, '*', args.Count);
        foreach (var a in args) Bulk(buf, '$', a);
        return buf.WrittenSpan.ToArray();
    }
}
