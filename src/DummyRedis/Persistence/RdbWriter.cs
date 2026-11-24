using System.Buffers.Binary;
using DummyRedis.Storage;

namespace DummyRedis.Persistence;

/// <summary>RDB opcodes and object type ids (rdb.h of Redis 8.x, RDB version 12).</summary>
public static class Rdb
{
    public const int Version = 12;

    // object types
    public const byte TypeString = 0;
    public const byte TypeList = 1;
    public const byte TypeSet = 2;
    public const byte TypeZSet = 3;
    public const byte TypeHash = 4;
    public const byte TypeZSet2 = 5;
    public const byte TypeModulePreGa = 6;
    public const byte TypeModule2 = 7;
    public const byte TypeHashZipmap = 9;
    public const byte TypeListZiplist = 10;
    public const byte TypeSetIntset = 11;
    public const byte TypeZSetZiplist = 12;
    public const byte TypeHashZiplist = 13;
    public const byte TypeListQuicklist = 14;
    public const byte TypeStreamListpacks = 15;
    public const byte TypeHashListpack = 16;
    public const byte TypeZSetListpack = 17;
    public const byte TypeListQuicklist2 = 18;
    public const byte TypeStreamListpacks2 = 19;
    public const byte TypeSetListpack = 20;
    public const byte TypeStreamListpacks3 = 21;
    public const byte TypeHashMetadataPreGa = 22;
    public const byte TypeHashListpackExPreGa = 23;
    public const byte TypeHashMetadata = 24;
    public const byte TypeHashListpackEx = 25;

    // opcodes
    public const byte OpSlotInfo = 244;
    public const byte OpFunction2 = 245;
    public const byte OpFunctionPreGa = 246;
    public const byte OpModuleAux = 247;
    public const byte OpIdle = 248;
    public const byte OpFreq = 249;
    public const byte OpAux = 250;
    public const byte OpResizeDb = 251;
    public const byte OpExpireTimeMs = 252;
    public const byte OpExpireTime = 253;
    public const byte OpSelectDb = 254;
    public const byte OpEof = 255;

    // module value opcodes
    public const int ModuleOpEof = 0;
    public const int ModuleOpSInt = 1;
    public const int ModuleOpUInt = 2;
    public const int ModuleOpFloat = 3;
    public const int ModuleOpDouble = 4;
    public const int ModuleOpString = 5;

    public const int QuicklistNodePlain = 1;
    public const int QuicklistNodePacked = 2;

    public static bool IsObjectType(int t) => t is >= 0 and <= 7 and not 6 || t is >= 9 and <= 25;

    private const string ModuleCharset = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Port of moduleTypeEncodeId: 9 chars * 6 bits + 10 bits encoding version.</summary>
    public static ulong EncodeModuleId(string name, int encver)
    {
        if (name.Length != 9) throw new ArgumentException($"Module type name must be 9 characters: '{name}'");
        ulong id = 0;
        foreach (var ch in name)
        {
            int pos = ModuleCharset.IndexOf(ch);
            if (pos < 0) throw new ArgumentException($"Invalid character in module type name '{name}'");
            id = (id << 6) | (uint)pos;
        }
        return (id << 10) | (uint)(encver & 1023);
    }

    public static (string Name, int EncVer) DecodeModuleId(ulong id)
    {
        int encver = (int)(id & 1023);
        ulong rest = id >> 10;
        var chars = new char[9];
        for (int i = 8; i >= 0; i--)
        {
            chars[i] = ModuleCharset[(int)(rest & 63)];
            rest >>= 6;
        }
        return (new string(chars), encver);
    }
}

/// <summary>Serializes values in the RDB format (rdbSave* functions of Redis).</summary>
public sealed class RdbWriter
{
    private readonly MemoryStream _ms = new();

    /// <summary>LZF-compress strings longer than 20 bytes (rdbcompression).</summary>
    public bool Compress { get; set; }

    public RdbWriter(bool compress = false) => Compress = compress;

    public long Length => _ms.Length;
    public byte[] ToArray() => _ms.ToArray();

    public void WriteByte(byte b) => _ms.WriteByte(b);
    public void WriteBytes(ReadOnlySpan<byte> b) => _ms.Write(b);

    public void WriteLen(ulong len)
    {
        Span<byte> buf = stackalloc byte[9];
        if (len < (1 << 6)) _ms.WriteByte((byte)len);
        else if (len < (1 << 14))
        {
            _ms.WriteByte((byte)(((len >> 8) & 0x3F) | 0x40));
            _ms.WriteByte((byte)(len & 0xFF));
        }
        else if (len <= uint.MaxValue)
        {
            buf[0] = 0x80;
            BinaryPrimitives.WriteUInt32BigEndian(buf[1..], (uint)len);
            _ms.Write(buf[..5]);
        }
        else
        {
            buf[0] = 0x81;
            BinaryPrimitives.WriteUInt64BigEndian(buf[1..], len);
            _ms.Write(buf);
        }
    }

    public void WriteLen(long len) => WriteLen(unchecked((ulong)len));

    public void WriteMillis(long ms)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, ms);
        _ms.Write(buf);
    }

    public void WriteBinaryDouble(double d)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, d);
        _ms.Write(buf);
    }

    /// <summary>rdbSaveRawString for a binary (Latin1) string.</summary>
    public void WriteString(string s) => WriteRawString(RStr.ToBytes(s), s);

    public void WriteRawString(byte[] bytes) => WriteRawString(bytes, null);

    private void WriteRawString(byte[] bytes, string? asString)
    {
        int len = bytes.Length;
        if (len <= 11)
        {
            asString ??= RStr.FromBytes(bytes);
            if (Encodings.TryCanonicalInt(asString, out var v) && TryWriteEncodedInt(v)) return;
        }
        if (Compress && len > 20)
        {
            var comp = Lzf.Compress(bytes, len - 4);
            if (comp != null)
            {
                _ms.WriteByte(0xC3);
                WriteLen((ulong)comp.Length);
                WriteLen((ulong)len);
                _ms.Write(comp);
                return;
            }
        }
        WriteLen((ulong)len);
        _ms.Write(bytes);
    }

    private bool TryWriteEncodedInt(long v)
    {
        Span<byte> buf = stackalloc byte[5];
        if (v >= sbyte.MinValue && v <= sbyte.MaxValue)
        {
            _ms.WriteByte(0xC0);
            _ms.WriteByte((byte)(sbyte)v);
        }
        else if (v >= short.MinValue && v <= short.MaxValue)
        {
            buf[0] = 0xC1;
            BinaryPrimitives.WriteInt16LittleEndian(buf[1..], (short)v);
            _ms.Write(buf[..3]);
        }
        else if (v >= int.MinValue && v <= int.MaxValue)
        {
            buf[0] = 0xC2;
            BinaryPrimitives.WriteInt32LittleEndian(buf[1..], (int)v);
            _ms.Write(buf);
        }
        else return false;
        return true;
    }

    public void WriteAux(string key, string value)
    {
        WriteByte(Rdb.OpAux);
        WriteString(key);
        WriteString(value);
    }

    // ------------------------------------------------------------------ objects

    /// <summary>Type byte Redis 8 would use for this value.</summary>
    public static byte TypeOf(RedisObject o) => o switch
    {
        RString => Rdb.TypeString,
        RList => Rdb.TypeListQuicklist2,
        RSet s => s.Encoding switch { "intset" => Rdb.TypeSetIntset, "listpack" => Rdb.TypeSetListpack, _ => Rdb.TypeSet },
        RZSet z => z.Encoding == "listpack" ? Rdb.TypeZSetListpack : Rdb.TypeZSet2,
        // Hashes with field TTLs are always written as HASH_LISTPACK_EX (absolute TTLs inside the listpack);
        // Redis converts it to a hashtable on load when it exceeds hash-max-listpack-* limits.
        RHash h => h.FieldExpires.Count > 0 ? Rdb.TypeHashListpackEx : (h.Encoding == "hashtable" ? Rdb.TypeHash : Rdb.TypeHashListpack),
        RStream => Rdb.TypeStreamListpacks3,
        IModuleValue => Rdb.TypeModule2,
        _ => throw new InvalidOperationException($"Type '{o.TypeName}' can't be serialized to RDB (it does not implement IModuleValue)")
    };

    /// <summary>
    /// Writes the type byte, the key (when given, as in rdbSaveKeyValuePair) and the value
    /// (rdbSaveObjectType + rdbSaveObject).
    /// </summary>
    public void WriteObject(RedisObject o, string? key = null)
    {
        byte type = TypeOf(o);
        WriteByte(type);
        if (key != null) WriteString(key);
        switch (o)
        {
            case RString s:
                WriteString(s.Value);
                break;
            case RList l:
                WriteQuicklist(l.Items);
                break;
            case RSet set:
                if (type == Rdb.TypeSetIntset)
                    WriteRawString(Encodings.BuildIntset(set.Members.Select(m => long.Parse(m, System.Globalization.CultureInfo.InvariantCulture))));
                else if (type == Rdb.TypeSetListpack)
                    WriteRawString(Encodings.BuildListpack(set.Members));
                else
                {
                    WriteLen((ulong)set.Members.Count);
                    foreach (var m in set.Members) WriteString(m);
                }
                break;
            case RZSet z:
                if (type == Rdb.TypeZSetListpack)
                {
                    var items = new List<string>(z.Count * 2);
                    foreach (var e in z.Sorted) { items.Add(e.Member); items.Add(RStr.FormatDouble(e.Score)); }
                    WriteRawString(Encodings.BuildListpack(items));
                }
                else
                {
                    WriteLen((ulong)z.Count);
                    // Redis saves from the tail (highest score) to the head.
                    for (int i = z.Sorted.Count - 1; i >= 0; i--)
                    {
                        WriteString(z.Sorted[i].Member);
                        WriteBinaryDouble(z.Sorted[i].Score);
                    }
                }
                break;
            case RHash h:
                WriteHash(h, type);
                break;
            case RStream st:
                WriteStream(st);
                break;
            case IModuleValue mv:
                WriteLen(Rdb.EncodeModuleId(mv.ModuleTypeName, mv.EncodingVersion));
                WriteLen((ulong)Rdb.ModuleOpString);
                WriteRawString(mv.SaveModule());
                WriteLen((ulong)Rdb.ModuleOpEof);
                break;
        }
    }

    private void WriteQuicklist(List<string> items)
    {
        // Split into listpack nodes of at most 128 entries / ~8kb (like list-max-listpack-size -2).
        var nodes = new List<List<string>>();
        var cur = new List<string>();
        long curBytes = 0;
        foreach (var it in items)
        {
            if (cur.Count > 0 && (cur.Count >= 128 || curBytes + it.Length > 8192))
            {
                nodes.Add(cur);
                cur = new List<string>();
                curBytes = 0;
            }
            cur.Add(it);
            curBytes += it.Length + 11;
        }
        if (cur.Count > 0) nodes.Add(cur);
        WriteLen((ulong)nodes.Count);
        foreach (var n in nodes)
        {
            WriteLen((ulong)Rdb.QuicklistNodePacked);
            WriteRawString(Encodings.BuildListpack(n));
        }
    }

    private void WriteHash(RHash h, byte type)
    {
        switch (type)
        {
            case Rdb.TypeHashListpack:
            {
                var items = new List<string>(h.Fields.Count * 2);
                foreach (var (f, v) in h.Fields) { items.Add(f); items.Add(v); }
                WriteRawString(Encodings.BuildListpack(items));
                break;
            }
            case Rdb.TypeHash:
                WriteLen((ulong)h.Fields.Count);
                foreach (var (f, v) in h.Fields) { WriteString(f); WriteString(v); }
                break;
            case Rdb.TypeHashListpackEx:
            {
                long min = h.FieldExpires.Values.Min();
                WriteMillis(min);
                // listpackex keeps fields sorted by TTL, fields without TTL at the end
                var ordered = h.Fields
                    .Select(kv => (kv.Key, kv.Value, Ttl: h.FieldExpires.TryGetValue(kv.Key, out var t) ? t : 0L))
                    .OrderBy(x => x.Ttl == 0 ? long.MaxValue : x.Ttl).ToList();
                var items = new List<string>(ordered.Count * 3);
                foreach (var (f, v, t) in ordered)
                {
                    items.Add(f); items.Add(v); items.Add(t.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                WriteRawString(Encodings.BuildListpack(items));
                break;
            }
        }
    }

    private static byte[] StreamIdBytes(StreamId id)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(b, id.Ms);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(8), id.Seq);
        return b;
    }

    private static string I(long v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);


    private void WriteStream(RStream s)
    {
        // Build macro nodes (listpacks) the way t_stream.c does: master entry + entries with diffs.
        var nodes = new List<(StreamId Master, byte[] Lp)>();
        int idx = 0;
        while (idx < s.Entries.Count)
        {
            var master = s.Entries[idx];
            var masterFields = new List<string>();
            for (int i = 0; i < master.FieldValues.Count; i += 2) masterFields.Add(master.FieldValues[i]);
            var body = new List<string>();
            int count = 0;
            long approxBytes = 0;
            while (idx < s.Entries.Count && count < 100 && (count == 0 || approxBytes < 4096))
            {
                var e = s.Entries[idx];
                int nf = e.FieldValues.Count / 2;
                bool same = nf == masterFields.Count;
                for (int i = 0; same && i < nf; i++) same = e.FieldValues[i * 2] == masterFields[i];
                body.Add(same ? "2" : "0");
                // diffs are computed as int64 like lpAppendInteger(id.ms - master.ms) (seq diff may be negative)
                body.Add(I(unchecked((long)(e.Id.Ms - master.Id.Ms))));
                body.Add(I(unchecked((long)(e.Id.Seq - master.Id.Seq))));
                if (same)
                {
                    for (int i = 0; i < nf; i++) body.Add(e.FieldValues[i * 2 + 1]);
                    body.Add(I(nf + 3));
                }
                else
                {
                    body.Add(I(nf));
                    body.AddRange(e.FieldValues);
                    body.Add(I(nf + 3 + nf + 1));
                }
                approxBytes += e.FieldValues.Sum(x => (long)x.Length + 2) + 8;
                count++;
                idx++;
            }
            var all = new List<string> { I(count), "0", I(masterFields.Count) };
            all.AddRange(masterFields);
            all.Add("0");
            all.AddRange(body);
            nodes.Add((master.Id, Encodings.BuildListpack(all)));
        }

        WriteLen((ulong)nodes.Count);
        foreach (var (m, lp) in nodes)
        {
            WriteRawString(StreamIdBytes(m));
            WriteRawString(lp);
        }
        WriteLen((ulong)s.Entries.Count);
        WriteLen(s.LastId.Ms);
        WriteLen(s.LastId.Seq);
        var first = s.Entries.Count > 0 ? s.Entries[0].Id : default;
        WriteLen(first.Ms);
        WriteLen(first.Seq);
        WriteLen(s.MaxDeletedId.Ms);
        WriteLen(s.MaxDeletedId.Seq);
        WriteLen(s.EntriesAdded);

        WriteLen((ulong)s.Groups.Count);
        foreach (var g in s.Groups.Values.OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            WriteString(g.Name);
            WriteLen(g.LastDeliveredId.Ms);
            WriteLen(g.LastDeliveredId.Seq);
            WriteLen(g.EntriesRead);
            WriteLen((ulong)g.Pel.Count);
            foreach (var (id, pe) in g.Pel)
            {
                WriteBytes(StreamIdBytes(id));
                WriteMillis(pe.DeliveryTimeMs);
                WriteLen(pe.DeliveryCount);
            }
            WriteLen((ulong)g.Consumers.Count);
            foreach (var c in g.Consumers.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                WriteString(c.Name);
                WriteMillis(c.SeenTimeMs);
                WriteMillis(c.ActiveTimeMs);
                var pending = g.Pel.Where(kv => kv.Value.Consumer == c.Name).Select(kv => kv.Key).ToList();
                WriteLen((ulong)pending.Count);
                foreach (var id in pending) WriteBytes(StreamIdBytes(id));
            }
        }
    }
}
