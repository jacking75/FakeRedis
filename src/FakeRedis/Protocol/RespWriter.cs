using System.Buffers;
using System.Globalization;

namespace FakeRedis.Protocol;

/// <summary>Serializes <see cref="Reply"/> trees to RESP2 / RESP3 bytes.</summary>
public static class RespWriter
{
    public static byte[] Serialize(Reply reply, int protocol)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        Write(buf, reply, protocol);
        return buf.WrittenSpan.ToArray();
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
                Line(w, ':', i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case BulkReply b:
                if (b.Value == null) { if (r3) Raw(w, "_\r\n"); else Raw(w, "$-1\r\n"); }
                else Bulk(w, '$', b.Value);
                break;
            case ArrayReply a:
                if (a.Items == null) { if (r3) Raw(w, "_\r\n"); else Raw(w, "*-1\r\n"); break; }
                Line(w, '*', a.Items.Count.ToString(CultureInfo.InvariantCulture));
                foreach (var item in a.Items) Write(w, item, protocol);
                break;
            case MapReply m:
                if (r3) Line(w, '%', m.Items.Count.ToString(CultureInfo.InvariantCulture));
                else Line(w, '*', (m.Items.Count * 2).ToString(CultureInfo.InvariantCulture));
                foreach (var kv in m.Items) { Write(w, kv.Key, protocol); Write(w, kv.Value, protocol); }
                break;
            case SetReply st:
                Line(w, r3 ? '~' : '*', st.Items.Count.ToString(CultureInfo.InvariantCulture));
                foreach (var item in st.Items) Write(w, item, protocol);
                break;
            case PushReply p:
                Line(w, r3 ? '>' : '*', p.Items.Count.ToString(CultureInfo.InvariantCulture));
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

    private static void Bulk(IBufferWriter<byte> w, char prefix, string s)
    {
        Line(w, prefix, s.Length.ToString(CultureInfo.InvariantCulture));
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
        Line(buf, '*', args.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var a in args) Bulk(buf, '$', a);
        return buf.WrittenSpan.ToArray();
    }
}
