using System.Buffers.Binary;
using System.Globalization;
using DummyRedis.Storage;

namespace DummyRedis.Persistence;

/// <summary>Error while decoding an RDB file / DUMP payload.</summary>
public sealed class RdbException(string message) : Exception(message);

/// <summary>Deserializes RDB values (rdbLoad* functions of Redis). Reads every encoding Redis 2.x .. 8.x writes.</summary>
public sealed class RdbReader(byte[] data, int offset = 0, int? end = null)
{
    private readonly byte[] _data = data;
    private readonly int _end = end ?? data.Length;
    public int Position { get; set; } = offset;
    public bool AtEnd => Position >= _end;

    /// <summary>RDB version of the data being read (affects a few legacy encodings).</summary>
    public int RdbVersion { get; set; } = Rdb.Version;

    private void Need(int n)
    {
        if (Position + n > _end) throw new RdbException("Unexpected EOF reading RDB file");
    }

    public byte ReadByte()
    {
        Need(1);
        return _data[Position++];
    }

    public ReadOnlySpan<byte> ReadBytes(int n)
    {
        Need(n);
        var s = _data.AsSpan(Position, n);
        Position += n;
        return s;
    }

    /// <summary>rdbLoadLen. <paramref name="encoded"/> is true for the special string encodings (value = encoding type).</summary>
    public ulong ReadLen(out bool encoded)
    {
        encoded = false;
        byte b = ReadByte();
        int type = (b & 0xC0) >> 6;
        switch (type)
        {
            case 0: return (ulong)(b & 0x3F);
            case 1: return (ulong)(((b & 0x3F) << 8) | ReadByte());
            case 2:
                if (b == 0x80) return BinaryPrimitives.ReadUInt32BigEndian(ReadBytes(4));
                if (b == 0x81) return BinaryPrimitives.ReadUInt64BigEndian(ReadBytes(8));
                throw new RdbException($"Unknown length encoding {b} in rdbLoadLen()");
            default:
                encoded = true;
                return (ulong)(b & 0x3F);
        }
    }

    public ulong ReadLen()
    {
        var v = ReadLen(out bool enc);
        if (enc) throw new RdbException("Unexpected encoded length");
        return v;
    }

    public int ReadLenInt()
    {
        var v = ReadLen();
        if (v > int.MaxValue) throw new RdbException("Length out of range");
        return (int)v;
    }

    public long ReadMillis() => BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8));
    public double ReadBinaryDouble() => BinaryPrimitives.ReadDoubleLittleEndian(ReadBytes(8));

    /// <summary>Legacy string-encoded double (RDB_TYPE_ZSET).</summary>
    public double ReadStringDouble()
    {
        byte len = ReadByte();
        switch (len)
        {
            case 255: return double.NegativeInfinity;
            case 254: return double.PositiveInfinity;
            case 253: return double.NaN;
        }
        var s = RStr.FromBytes(ReadBytes(len));
        return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>rdbGenericLoadStringObject: handles int and LZF encodings. Returns raw bytes.</summary>
    public byte[] ReadStringBytes()
    {
        var len = ReadLen(out bool encoded);
        if (encoded)
        {
            switch ((int)len)
            {
                case 0: return Ascii(((sbyte)ReadByte()).ToString(CultureInfo.InvariantCulture));
                case 1: return Ascii(BinaryPrimitives.ReadInt16LittleEndian(ReadBytes(2)).ToString(CultureInfo.InvariantCulture));
                case 2: return Ascii(BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4)).ToString(CultureInfo.InvariantCulture));
                case 3:
                {
                    int clen = ReadLenInt();
                    int ulen = ReadLenInt();
                    var comp = ReadBytes(clen);
                    try { return Lzf.Decompress(comp, ulen); }
                    catch (InvalidDataException) { throw new RdbException("Invalid LZF compressed string"); }
                }
                default: throw new RdbException($"Unknown RDB string encoding type {len}");
            }
        }
        if (len > int.MaxValue) throw new RdbException("String too long");
        return ReadBytes((int)len).ToArray();
    }

    private static byte[] Ascii(string s) => System.Text.Encoding.ASCII.GetBytes(s);

    public string ReadString() => RStr.FromBytes(ReadStringBytes());

    public StreamId ReadRawStreamId()
    {
        var b = ReadBytes(16);
        return new StreamId(BinaryPrimitives.ReadUInt64BigEndian(b), BinaryPrimitives.ReadUInt64BigEndian(b[8..]));
    }

    // ------------------------------------------------------------------ objects

    /// <summary>
    /// rdbLoadObject. Returns the value; hash fields already expired at <paramref name="nowMs"/> are dropped when
    /// <paramref name="dropExpiredFields"/> is set. May return an empty collection (caller decides to skip).
    /// </summary>
    public RedisObject ReadObject(int type, long nowMs = 0, bool dropExpiredFields = false)
    {
        switch (type)
        {
            case Rdb.TypeString:
                return new RString(ReadString());

            case Rdb.TypeList:
            {
                var l = new RList();
                int n = ReadLenInt();
                for (int i = 0; i < n; i++) l.Items.Add(ReadString());
                return l;
            }
            case Rdb.TypeListZiplist:
                return new RList { Items = Decode(Encodings.ReadZiplist) };
            case Rdb.TypeListQuicklist:
            case Rdb.TypeListQuicklist2:
            {
                var l = new RList();
                int nodes = ReadLenInt();
                for (int i = 0; i < nodes; i++)
                {
                    int container = Rdb.QuicklistNodePacked;
                    if (type == Rdb.TypeListQuicklist2)
                    {
                        container = ReadLenInt();
                        if (container != Rdb.QuicklistNodePacked && container != Rdb.QuicklistNodePlain)
                            throw new RdbException($"Quicklist integrity check failed (unknown container {container})");
                    }
                    var blob = ReadStringBytes();
                    if (container == Rdb.QuicklistNodePlain) { l.Items.Add(RStr.FromBytes(blob)); continue; }
                    l.Items.AddRange(type == Rdb.TypeListQuicklist2 ? Safe(Encodings.ReadListpack, blob) : Safe(Encodings.ReadZiplist, blob));
                }
                return l;
            }

            case Rdb.TypeSet:
            {
                var s = new RSet();
                int n = ReadLenInt();
                for (int i = 0; i < n; i++)
                    if (!s.Members.Add(ReadString())) throw new RdbException("Duplicate set members detected");
                return s;
            }
            case Rdb.TypeSetIntset:
                return new RSet { Members = new HashSet<string>(Decode(Encodings.ReadIntset), StringComparer.Ordinal) };
            case Rdb.TypeSetListpack:
                return new RSet { Members = new HashSet<string>(Decode(Encodings.ReadListpack), StringComparer.Ordinal) };

            case Rdb.TypeZSet:
            case Rdb.TypeZSet2:
            {
                var z = new RZSet();
                int n = ReadLenInt();
                for (int i = 0; i < n; i++)
                {
                    var m = ReadString();
                    double score = type == Rdb.TypeZSet2 ? ReadBinaryDouble() : ReadStringDouble();
                    if (double.IsNaN(score)) throw new RdbException("Zset with NAN score detected");
                    if (z.GetScore(m) != null) throw new RdbException("Duplicate zset fields detected");
                    z.Add(m, score);
                }
                return z;
            }
            case Rdb.TypeZSetZiplist:
            case Rdb.TypeZSetListpack:
            {
                var items = type == Rdb.TypeZSetZiplist ? Decode(Encodings.ReadZiplist) : Decode(Encodings.ReadListpack);
                if (items.Count % 2 != 0) throw new RdbException("Zset listpack integrity check failed.");
                var z = new RZSet();
                for (int i = 0; i < items.Count; i += 2)
                {
                    if (!RStr.TryParseDouble(items[i + 1], out var sc))
                        throw new RdbException("Zset listpack integrity check failed.");
                    z.Add(items[i], sc);
                }
                return z;
            }

            case Rdb.TypeHash:
            {
                var h = new RHash();
                int n = ReadLenInt();
                for (int i = 0; i < n; i++)
                {
                    var f = ReadString();
                    var v = ReadString();
                    if (!h.Fields.TryAdd(f, v)) throw new RdbException("Duplicate hash fields detected");
                }
                return h;
            }
            case Rdb.TypeHashZipmap:
            case Rdb.TypeHashZiplist:
            case Rdb.TypeHashListpack:
            {
                var items = type switch
                {
                    Rdb.TypeHashZipmap => Decode(Encodings.ReadZipmap),
                    Rdb.TypeHashZiplist => Decode(Encodings.ReadZiplist),
                    _ => Decode(Encodings.ReadListpack)
                };
                if (items.Count % 2 != 0) throw new RdbException("Hash listpack integrity check failed.");
                var h = new RHash();
                for (int i = 0; i < items.Count; i += 2)
                    if (!h.Fields.TryAdd(items[i], items[i + 1])) throw new RdbException("Duplicate hash fields detected");
                return h;
            }
            case Rdb.TypeHashMetadata:
            case Rdb.TypeHashMetadataPreGa:
            {
                long min = type == Rdb.TypeHashMetadata ? ReadMillis() : 0;
                var h = new RHash();
                int n = ReadLenInt();
                for (int i = 0; i < n; i++)
                {
                    ulong ttl = ReadLen();
                    var f = ReadString();
                    var v = ReadString();
                    long expireAt = ttl == 0 ? 0 : type == Rdb.TypeHashMetadata ? (long)ttl + min - 1 : (long)ttl;
                    if (dropExpiredFields && expireAt != 0 && expireAt <= nowMs) continue;
                    if (!h.Fields.TryAdd(f, v)) throw new RdbException("Duplicate hash fields detected");
                    if (expireAt != 0) h.FieldExpires[f] = expireAt;
                }
                return h;
            }
            case Rdb.TypeHashListpackEx:
            case Rdb.TypeHashListpackExPreGa:
            {
                if (type == Rdb.TypeHashListpackEx) ReadMillis(); // min expire hint
                var items = Decode(Encodings.ReadListpack);
                if (items.Count % 3 != 0) throw new RdbException("Hash listpackex integrity check failed.");
                var h = new RHash();
                for (int i = 0; i < items.Count; i += 3)
                {
                    if (!long.TryParse(items[i + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ttl))
                        throw new RdbException("Hash listpackex integrity check failed.");
                    if (dropExpiredFields && ttl != 0 && ttl <= nowMs) continue;
                    if (!h.Fields.TryAdd(items[i], items[i + 1])) throw new RdbException("Duplicate hash fields detected");
                    if (ttl != 0) h.FieldExpires[items[i]] = ttl;
                }
                return h;
            }

            case Rdb.TypeStreamListpacks:
            case Rdb.TypeStreamListpacks2:
            case Rdb.TypeStreamListpacks3:
                return ReadStream(type);

            case Rdb.TypeModule2:
                return ReadModule();
            case Rdb.TypeModulePreGa:
                throw new RdbException("Module value of type MODULE_PRE_GA (RDB type 6) is not supported");

            default:
                throw new RdbException($"Unknown RDB encoding type {type}");
        }
    }

    private List<string> Decode(Func<byte[], List<string>> decoder) => Safe(decoder, ReadStringBytes());

    private static List<string> Safe(Func<byte[], List<string>> decoder, byte[] blob)
    {
        try { return decoder(blob); }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException or ArgumentException)
        {
            throw new RdbException("Integrity check failed: " + ex.Message);
        }
    }

    private RedisObject ReadModule()
    {
        ulong id = ReadLen();
        var (name, encver) = Rdb.DecodeModuleId(id);
        if (!ModuleTypeRegistry.TryGet(name, out var loader))
            throw new RdbException($"The RDB file contains module data I can't load: no matching module type '{name}'");
        var op = ReadLen();
        if (op != Rdb.ModuleOpString)
            throw new RdbException($"Module type '{name}' payload has an unsupported layout (expected a single string, got module opcode {op})");
        var payload = ReadStringBytes();
        var eof = ReadLen();
        if (eof != Rdb.ModuleOpEof)
            throw new RdbException($"Module type '{name}' payload has an unsupported layout (missing EOF opcode)");
        try { return loader(payload, encver); }
        catch (Exception ex) when (ex is not RdbException)
        {
            throw new RdbException($"Error loading data of module type '{name}': {ex.Message}");
        }
    }

    /// <summary>Skips a module value body (opcodes until EOF). Used for RDB_OPCODE_MODULE_AUX.</summary>
    public void SkipModuleBody()
    {
        while (true)
        {
            var op = ReadLen();
            switch ((int)op)
            {
                case Rdb.ModuleOpEof: return;
                case Rdb.ModuleOpSInt: case Rdb.ModuleOpUInt: ReadLen(out _); break;
                case Rdb.ModuleOpFloat: ReadBytes(4); break;
                case Rdb.ModuleOpDouble: ReadBytes(8); break;
                case Rdb.ModuleOpString: ReadStringBytes(); break;
                default: throw new RdbException($"Unknown module opcode {op}");
            }
        }
    }

    private RStream ReadStream(int type)
    {
        var s = new RStream();
        int nodes = ReadLenInt();
        for (int n = 0; n < nodes; n++)
        {
            var key = ReadStringBytes();
            if (key.Length != 16) throw new RdbException("Stream node key entry is not the size of a stream ID");
            var master = new StreamId(BinaryPrimitives.ReadUInt64BigEndian(key), BinaryPrimitives.ReadUInt64BigEndian(key.AsSpan(8)));
            var lp = Safe(Encodings.ReadListpack, ReadStringBytes());
            if (lp.Count == 0) throw new RdbException("Empty listpack inside stream");
            ParseStreamNode(s, master, lp);
        }
        long length = (long)ReadLen();
        s.LastId = new StreamId(ReadLen(), ReadLen());
        if (type >= Rdb.TypeStreamListpacks2)
        {
            ReadLen(); ReadLen(); // first id (recomputed from entries)
            s.MaxDeletedId = new StreamId(ReadLen(), ReadLen());
            s.EntriesAdded = (long)ReadLen();
        }
        else
        {
            s.EntriesAdded = length;
        }
        if (length != s.Entries.Count) throw new RdbException("Stream length inconsistent with number of entries");

        int groups = ReadLenInt();
        for (int g = 0; g < groups; g++)
        {
            var group = new StreamGroup(ReadString());
            group.LastDeliveredId = new StreamId(ReadLen(), ReadLen());
            if (type >= Rdb.TypeStreamListpacks2) group.EntriesRead = unchecked((long)ReadLen());
            else group.EntriesRead = group.LastDeliveredId == s.LastId ? s.EntriesAdded : group.LastDeliveredId == default ? 0 : -1;
            int pelSize = ReadLenInt();
            for (int i = 0; i < pelSize; i++)
            {
                var id = ReadRawStreamId();
                var pe = new StreamPendingEntry { DeliveryTimeMs = ReadMillis(), DeliveryCount = (long)ReadLen() };
                if (!group.Pel.TryAdd(id, pe)) throw new RdbException("Duplicated global PEL entry loading stream consumer group");
            }
            int consumers = ReadLenInt();
            for (int c = 0; c < consumers; c++)
            {
                var consumer = new StreamConsumer(ReadString());
                consumer.SeenTimeMs = ReadMillis();
                consumer.ActiveTimeMs = type >= Rdb.TypeStreamListpacks3 ? ReadMillis() : consumer.SeenTimeMs;
                int cpel = ReadLenInt();
                for (int i = 0; i < cpel; i++)
                {
                    var id = ReadRawStreamId();
                    if (!group.Pel.TryGetValue(id, out var pe)) throw new RdbException("Consumer entry not found in group global PEL");
                    pe.Consumer = consumer.Name;
                    consumer.Pending.Add(id);
                }
                if (!group.Consumers.TryAdd(consumer.Name, consumer)) throw new RdbException("Duplicated consumer name in stream consumer group");
            }
            if (!s.Groups.TryAdd(group.Name, group)) throw new RdbException("Duplicated consumer group name");
        }
        return s;
    }

    private static void ParseStreamNode(RStream s, StreamId master, List<string> lp)
    {
        int p = 0;
        long L(int i)
        {
            if (i >= lp.Count || !long.TryParse(lp[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                throw new RdbException("Stream listpack integrity check failed");
            return v;
        }
        string S(int i) => i < lp.Count ? lp[i] : throw new RdbException("Stream listpack integrity check failed");

        long count = L(p++);
        long deleted = L(p++);
        int masterFieldCount = (int)L(p++);
        var masterFields = new List<string>();
        for (int i = 0; i < masterFieldCount; i++) masterFields.Add(S(p++));
        if (L(p++) != 0) throw new RdbException("Stream listpack integrity check failed (master terminator)");
        long total = count + deleted;
        for (long e = 0; e < total; e++)
        {
            int flags = (int)L(p++);
            var id = new StreamId(unchecked(master.Ms + (ulong)L(p++)), unchecked(master.Seq + (ulong)L(p++)));
            var fv = new List<string>();
            if ((flags & 2) != 0)
            {
                foreach (var f in masterFields) { fv.Add(f); fv.Add(S(p++)); }
            }
            else
            {
                int nf = (int)L(p++);
                for (int i = 0; i < nf * 2; i++) fv.Add(S(p++));
            }
            p++; // lp-count
            if ((flags & 1) != 0) continue; // deleted entry
            s.Entries.Add(new StreamEntry(id, fv));
        }
    }
}
