using System.Globalization;
using System.Text;
using FakeRedis.Persistence;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _dir;
    private readonly List<RedisServer> _servers = new();

    public PersistenceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "fakeredis-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var s in _servers) try { s.Stop(); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ------------------------------------------------------------------ helpers

    private RedisServer NewServer(params (string Name, string Value)[] config)
    {
        var cfg = new ServerConfig();
        cfg.Set("web-port", "0", startup: true);
        cfg.Set("loglevel", "nothing", startup: true);
        cfg.Set("dir", _dir, startup: true);
        foreach (var (n, v) in config) Assert.Null(cfg.Set(n, v, startup: true));
        var s = new RedisServer(cfg);
        _servers.Add(s);
        return s;
    }

    private static void Stop(RedisServer s) => s.Stop();

    private sealed class Conn(RedisServer server)
    {
        public readonly Client Client = server.CreateFakeClient();
        public Reply Raw(params string[] args) { lock (server.Lock) return server.Execute(Client, args); }
        public string Call(params string[] args) => Render(Raw(args));
    }

    private static string Render(Reply r) => r switch
    {
        SimpleReply s => "+" + s.Value,
        ErrorReply e => "-" + e.Message,
        IntReply i => ":" + i.Value,
        BulkReply b => b.Value ?? "(nil)",
        ArrayReply a => a.Items == null ? "(nilarray)" : "[" + string.Join(", ", a.Items.Select(Render)) + "]",
        NullReply => "(null)",
        VerbatimReply v => v.Text,
        _ => r.ToString()!,
    };

    private static string Describe(RedisObject o) => o switch
    {
        RString s => "string:" + s.Value,
        RList l => "list:" + string.Join("|", l.Items),
        RSet s => "set:" + string.Join("|", s.Members.OrderBy(x => x, StringComparer.Ordinal)),
        RZSet z => "zset:" + string.Join("|", z.Sorted.Select(e => e.Member + "=" + e.Score.ToString("R", CultureInfo.InvariantCulture))),
        RHash h => "hash:" + string.Join("|", h.Fields.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + "=" + kv.Value + (h.FieldExpires.TryGetValue(kv.Key, out var t) ? "@" + t : ""))),
        RStream st => DescribeStream(st),
        TestModuleValue m => "module:" + m.Data,
        _ => o.GetType().Name
    };

    private static string DescribeStream(RStream s)
    {
        var sb = new StringBuilder("stream:");
        foreach (var e in s.Entries) sb.Append(e.Id).Append('{').Append(string.Join(",", e.FieldValues)).Append('}');
        sb.Append(" last=").Append(s.LastId).Append(" maxdel=").Append(s.MaxDeletedId).Append(" added=").Append(s.EntriesAdded);
        foreach (var g in s.Groups.Values.OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            sb.Append(" group ").Append(g.Name).Append(" last=").Append(g.LastDeliveredId).Append(" read=").Append(g.EntriesRead);
            foreach (var (id, pe) in g.Pel) sb.Append(" pel ").Append(id).Append(':').Append(pe.Consumer).Append(':').Append(pe.DeliveryTimeMs).Append(':').Append(pe.DeliveryCount);
            foreach (var c in g.Consumers.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
                sb.Append(" consumer ").Append(c.Name).Append(':').Append(c.SeenTimeMs).Append(':').Append(c.ActiveTimeMs).Append(':').Append(string.Join(",", c.Pending));
        }
        return sb.ToString();
    }

    private static string DescribeServer(RedisServer s)
    {
        var sb = new StringBuilder();
        foreach (var db in s.Databases)
            foreach (var key in db.RawDict.Keys.OrderBy(k => k, StringComparer.Ordinal))
                sb.Append(db.Index).Append(':').Append(key).Append(" ttl=").Append(db.GetExpire(key)).Append(' ').Append(Describe(db.RawDict[key])).Append('\n');
        return sb.ToString();
    }

    private static RZSet ZSet(params (string, double)[] items)
    {
        var z = new RZSet();
        foreach (var (m, s) in items) z.Add(m, s);
        return z;
    }

    private static RStream SampleStream()
    {
        var s = new RStream();
        // 250 entries: several macro nodes, changing field sets, ms changes with seq resets (negative seq diff)
        ulong ms = 1700000000000;
        for (int i = 0; i < 250; i++)
        {
            ulong seq = 5 + (ulong)(i % 3);
            if (i % 3 == 0) ms++;
            var id = new StreamId(ms, seq);
            var fv = i % 7 == 0 ? new List<string> { "other", "x" + i, "f2", "y" } : new List<string> { "name", "n" + i, "value", i.ToString() };
            s.Entries.Add(new StreamEntry(id, fv));
        }
        s.LastId = s.Entries[^1].Id;
        s.MaxDeletedId = new StreamId(5, 1);
        s.EntriesAdded = 260;
        var g = new StreamGroup("grp") { LastDeliveredId = s.Entries[10].Id, EntriesRead = 11 };
        var alice = new StreamConsumer("alice") { SeenTimeMs = 1700000001000, ActiveTimeMs = 1700000002000 };
        var bob = new StreamConsumer("bob") { SeenTimeMs = 1700000003000, ActiveTimeMs = -1 };
        for (int i = 0; i < 5; i++)
        {
            var id = s.Entries[i].Id;
            var c = i % 2 == 0 ? alice : bob;
            g.Pel[id] = new StreamPendingEntry { Consumer = c.Name, DeliveryTimeMs = 1700000000500 + i, DeliveryCount = i + 1 };
            c.Pending.Add(id);
        }
        g.Consumers["alice"] = alice;
        g.Consumers["bob"] = bob;
        g.Consumers["carol"] = new StreamConsumer("carol") { SeenTimeMs = 1, ActiveTimeMs = 2 };
        s.Groups["grp"] = g;
        s.Groups["empty"] = new StreamGroup("empty") { LastDeliveredId = default, EntriesRead = -1 };
        return s;
    }

    private static void Populate(RedisServer s)
    {
        long future = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000;
        var db0 = s.Databases[0];
        db0.LoadRaw("str", new RString("hello"), -1);
        db0.LoadRaw("int", new RString("12345"), -1);
        db0.LoadRaw("neg", new RString("-7"), -1);
        db0.LoadRaw("bigint", new RString("9223372036854775807"), -1);
        db0.LoadRaw("notcanon", new RString("007"), -1);
        db0.LoadRaw("long", new RString(string.Concat(Enumerable.Repeat("abcdefghij", 50))), future);
        db0.LoadRaw("bin", new RString(new string(Enumerable.Range(0, 256).Select(i => (char)i).ToArray())), -1);
        db0.LoadRaw("empty", new RString(""), -1);
        db0.LoadRaw("list", new RList { Items = ["a", "1", "-5000", "70000", new string('b', 88), "4294967296", ""] }, -1);
        db0.LoadRaw("biglist", new RList { Items = Enumerable.Range(0, 1000).Select(i => i % 5 == 0 ? new string('z', 300) + i : "e" + i).ToList() }, -1);
        db0.LoadRaw("intset", new RSet { Members = new HashSet<string>(["1", "-2", "300000", "99999999999"], StringComparer.Ordinal) }, -1);
        db0.LoadRaw("lpset", new RSet { Members = new HashSet<string>(["a", "b", "12"], StringComparer.Ordinal) }, -1);
        db0.LoadRaw("bigset", new RSet { Members = new HashSet<string>(Enumerable.Range(0, 300).Select(i => "m" + i), StringComparer.Ordinal) }, -1);
        db0.LoadRaw("zset", ZSet(("a", 1), ("b", 2.5), ("c", -3), ("d", double.PositiveInfinity), ("e", 1e100)), -1);
        db0.LoadRaw("bigzset", ZSet(Enumerable.Range(0, 200).Select(i => ("member" + i, i * 1.5)).ToArray()), -1);
        db0.LoadRaw("hash", new RHash { Fields = new Dictionary<string, string> { ["f1"] = "v1", ["f2"] = "2", ["f3"] = "" } }, -1);
        db0.LoadRaw("bighash", new RHash { Fields = Enumerable.Range(0, 200).ToDictionary(i => "field" + i, i => "value" + i) }, -1);
        var hx = new RHash { Fields = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2", ["c"] = "3" } };
        hx.FieldExpires["a"] = future + 5000;
        hx.FieldExpires["c"] = future;
        db0.LoadRaw("hashttl", hx, -1);
        var bighx = new RHash { Fields = Enumerable.Range(0, 200).ToDictionary(i => "field" + i, i => "value" + i) };
        bighx.FieldExpires["field3"] = future + 1;
        bighx.FieldExpires["field7"] = future + 100000;
        db0.LoadRaw("bighashttl", bighx, future + 10);
        db0.LoadRaw("stream", SampleStream(), -1);
        db0.LoadRaw("emptystream", new RStream { LastId = new StreamId(10, 2), EntriesAdded = 3, MaxDeletedId = new StreamId(10, 2) }, -1);
        s.Databases[3].LoadRaw("indb3", new RString("three"), future);
    }

    // ------------------------------------------------------------------ primitives

    [Fact]
    public void Crc64CheckVector()
    {
        Assert.Equal(0xe9c6d914c4b8d9caUL, Crc64.Compute("123456789"u8));
        Assert.Equal(0UL, Crc64.Compute(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void LzfRoundTrip()
    {
        var rnd = new Random(42);
        foreach (var size in new[] { 21, 100, 1000, 70000 })
        {
            var data = new byte[size];
            for (int i = 0; i < size; i++) data[i] = (byte)(i % 37 < 20 ? 'a' + i % 7 : rnd.Next(256));
            var comp = Lzf.Compress(data, size - 4);
            Assert.NotNull(comp);
            Assert.True(comp!.Length < size);
            Assert.Equal(data, Lzf.Decompress(comp, size));
        }
        var repetitive = Encoding.ASCII.GetBytes(new string('x', 5000));
        var c2 = Lzf.Compress(repetitive, repetitive.Length - 4)!;
        Assert.True(c2.Length < 100);
        Assert.Equal(repetitive, Lzf.Decompress(c2, repetitive.Length));
        // incompressible data is rejected
        var noise = new byte[64];
        new Random(1).NextBytes(noise);
        Assert.Null(Lzf.Compress(noise, noise.Length - 4));
        // literal-only stream from liblzf: ctrl=2 (3 literals)
        Assert.Equal("abc"u8.ToArray(), Lzf.Decompress([2, (byte)'a', (byte)'b', (byte)'c'], 3));
        // back reference: "abcabcabc" = literals "abc" + ref(len 6, off 2)
        Assert.Equal("abcabcabc"u8.ToArray(), Lzf.Decompress([2, (byte)'a', (byte)'b', (byte)'c', (4 << 5) | 0, 2], 9));
    }

    [Fact]
    public void ListpackGoldenBytesAndRoundTrip()
    {
        Assert.Equal(new byte[] { 0x0c, 0, 0, 0, 2, 0, 0x81, (byte)'a', 2, 0x01, 1, 0xff }, Encodings.BuildListpack(["a", "1"]));
        var items = new List<string> { "0", "127", "128", "-1", "4095", "-4096", "4096", "32767", "-32768", "32768", "8388607", "-8388608",
            "8388608", "2147483647", "-2147483648", "2147483648", "9223372036854775807", "-9223372036854775808", "01", "-0", "+1", "1.5",
            new string('a', 63), new string('b', 64), new string('c', 4095), new string('d', 4096), "" };
        var lp = Encodings.BuildListpack(items);
        Assert.Equal(items, Encodings.ReadListpack(lp));
        Assert.Equal(new byte[] { 2, 0, 0, 0, 2, 0, 0, 0, 0xfe, 0xff, 0x7f, 0x00 }, Encodings.BuildIntset([127, -2]));
        Assert.Equal(["-2", "127"], Encodings.ReadIntset(Encodings.BuildIntset([127, -2])));
        Assert.Equal(["-5", "70000", "5000000000"], Encodings.ReadIntset(Encodings.BuildIntset([70000, -5, 5000000000])));
    }

    [Fact]
    public void ZiplistDecoding()
    {
        // ziplist with entries "ab", 7 (immediate), 300 (int16), -1 (int8 via 0xFE)
        var entries = new List<byte>();
        entries.AddRange([0x00, 0x02, (byte)'a', (byte)'b']);
        entries.AddRange([0x04, 0xF8]);           // immediate 7 => 0xF1 + 7
        entries.AddRange([0x02, 0xC0, 0x2C, 0x01]); // int16 300
        entries.AddRange([0x04, 0xFE, 0xFF]);       // int8 -1
        var zl = new List<byte>();
        int total = 10 + entries.Count + 1;
        zl.AddRange(BitConverter.GetBytes(total));
        zl.AddRange(BitConverter.GetBytes(0));
        zl.AddRange(BitConverter.GetBytes((ushort)4));
        zl.AddRange(entries);
        zl.Add(0xFF);
        Assert.Equal(["ab", "7", "300", "-1"], Encodings.ReadZiplist(zl.ToArray()));
    }

    [Fact]
    public void ModuleIdEncoding()
    {
        ulong id = Rdb.EncodeModuleId("ReJSON-RL", 3);
        Assert.Equal(3, (int)(id & 1023));
        Assert.Equal(("ReJSON-RL", 3), Rdb.DecodeModuleId(id));
        Assert.Equal(("MBbloom--", 0), Rdb.DecodeModuleId(Rdb.EncodeModuleId("MBbloom--", 0)));
        // 'A' is index 0, so "AAAAAAAAA" with encver 1 is 1
        Assert.Equal(1UL, Rdb.EncodeModuleId("AAAAAAAAA", 1));
        Assert.Equal((63UL << 10) | 5, Rdb.EncodeModuleId("AAAAAAAA_", 5));
    }

    // ------------------------------------------------------------------ DUMP payloads

    [Fact]
    public void DumpGoldenBytes()
    {
        var p = RStr.ToBytes(RdbPersistence.CreateDumpPayload(new RString("bar")));
        Assert.Equal(new byte[] { 0x00, 0x03, (byte)'b', (byte)'a', (byte)'r', 0x0c, 0x00 }, p[..7]);
        Assert.Equal(Crc64.Compute(p.AsSpan(0, 7)), BitConverter.ToUInt64(p, 7));
        Assert.Equal(15, p.Length);

        // integer encoded string: SET mykey 10 -> "\x00\xc0\n" + version + crc
        var p2 = RStr.ToBytes(RdbPersistence.CreateDumpPayload(new RString("10")));
        Assert.Equal(new byte[] { 0x00, 0xc0, 0x0a, 0x0c, 0x00 }, p2[..5]);

        // Payload produced by a real Redis (RDB 10, from the DUMP documentation): SET mykey 10; DUMP mykey
        var real = new byte[] { 0x00, 0xc0, 0x0a, 0x0a, 0x00, 0x6e, 0x9f, 0x57, 0x45, 0x0e, 0xae, 0x63, 0xbb };
        Assert.True(RdbPersistence.VerifyPayload(real, out var ver));
        Assert.Equal(10, ver);
        Assert.Equal("string:10", Describe(RdbPersistence.ParseDumpPayload(RStr.FromBytes(real))));
    }

    [Fact]
    public void DumpListpackHashGolden()
    {
        // small hash -> RDB_TYPE_HASH_LISTPACK (16) with listpack bytes
        var h = new RHash { Fields = new Dictionary<string, string> { ["f"] = "v" } };
        var p = RStr.ToBytes(RdbPersistence.CreateDumpPayload(h));
        Assert.Equal(new byte[] { 16, 13, 0x0d, 0, 0, 0, 2, 0, 0x81, (byte)'f', 2, 0x81, (byte)'v', 2, 0xff, 0x0c, 0x00 }, p[..17]);
        var list = new RList { Items = ["a"] };
        var pl = RStr.ToBytes(RdbPersistence.CreateDumpPayload(list));
        // QUICKLIST_2, 1 node, PACKED container, listpack of 1 entry
        Assert.Equal(new byte[] { 18, 1, 2, 10, 10, 0, 0, 0, 1, 0, 0x81, (byte)'a', 2, 0xff }, pl[..14]);
    }

    [Fact]
    public void DumpRoundTripAllTypes()
    {
        var s = NewServer();
        Populate(s);
        foreach (var (key, obj) in s.Databases[0].RawDict)
        {
            var payload = RdbPersistence.CreateDumpPayload(obj);
            var back = RdbPersistence.ParseDumpPayload(payload);
            Assert.Equal(Describe(obj), Describe(back));
            var uncompressed = RdbPersistence.CreateDumpPayload(obj, compress: false);
            Assert.Equal(Describe(obj), Describe(RdbPersistence.ParseDumpPayload(uncompressed)));
        }
    }

    [Fact]
    public void DumpRestoreCommands()
    {
        var s = NewServer();
        var c = new Conn(s);
        Assert.Equal("(nil)", c.Call("DUMP", "nokey"));
        c.Call("SET", "k", "value");
        var payload = ((BulkReply)c.Raw("DUMP", "k")).Value!;
        Assert.Equal("-BUSYKEY Target key name already exists.", c.Call("RESTORE", "k", "0", payload));
        Assert.Equal("+OK", c.Call("RESTORE", "k2", "0", payload));
        Assert.Equal("value", c.Call("GET", "k2"));
        Assert.Equal("+OK", c.Call("RESTORE", "k", "0", payload, "REPLACE"));
        Assert.Equal("-ERR DUMP payload version or checksum are wrong", c.Call("RESTORE", "k3", "0", payload[..^1] + "x"));
        Assert.Equal("-ERR DUMP payload version or checksum are wrong", c.Call("RESTORE", "k3", "0", "short"));
        // version higher than ours
        var bytes = RStr.ToBytes(payload);
        bytes[^10] = 99;
        Assert.Equal("-ERR DUMP payload version or checksum are wrong", c.Call("RESTORE", "k3", "0", RStr.FromBytes(bytes)));
        Assert.Equal("-ERR Invalid TTL value, must be >= 0", c.Call("RESTORE", "k3", "-1", payload));
        Assert.Equal("-ERR value is not an integer or out of range", c.Call("RESTORE", "k3", "abc", payload));
        Assert.Equal("-ERR syntax error", c.Call("RESTORE", "k3", "0", payload, "BOGUS"));
        Assert.Equal("-ERR syntax error", c.Call("RESTORE", "k3", "0", payload, "IDLETIME", "1", "FREQ", "2"));
        Assert.Equal("-ERR Invalid IDLETIME value, must be >= 0", c.Call("RESTORE", "k3", "0", payload, "IDLETIME", "-1"));
        Assert.Equal("-ERR Invalid FREQ value, must be >= 0 and <= 255", c.Call("RESTORE", "k3", "0", payload, "FREQ", "256"));
        Assert.Equal("-ERR wrong number of arguments for 'restore' command", c.Call("RESTORE", "k3", "0"));
        // bad data with a valid checksum
        var bad = new List<byte> { 0x63, 0x01, 0x02 };
        bad.Add(12); bad.Add(0);
        bad.AddRange(BitConverter.GetBytes(Crc64.Compute(bad.ToArray())));
        Assert.Equal("-ERR Bad data format", c.Call("RESTORE", "k3", "0", RStr.FromBytes(bad.ToArray())));

        // TTL handling
        Assert.Equal("+OK", c.Call("RESTORE", "t1", "100000", payload));
        var pttl = long.Parse(c.Call("PTTL", "t1")[1..]);
        Assert.InRange(pttl, 90000, 100000);
        long abs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 50000;
        Assert.Equal("+OK", c.Call("RESTORE", "t2", abs.ToString(), payload, "ABSTTL"));
        Assert.Equal(abs.ToString(), c.Call("PEXPIRETIME", "t2")[1..]);
        // already expired absolute TTL: OK but no key
        Assert.Equal("+OK", c.Call("RESTORE", "t3", "1000", payload, "ABSTTL"));
        Assert.Equal(":0", c.Call("EXISTS", "t3"));
        Assert.Equal("+OK", c.Call("RESTORE", "t4", "0", payload, "IDLETIME", "1000", "REPLACE"));
        Assert.Equal("+OK", c.Call("RESTORE-ASKING", "t5", "0", payload));
        Assert.Equal("value", c.Call("GET", "t5"));
    }

    [Fact]
    public void DumpRestoreOverTheWire()
    {
        using var srv = new TestServer(cfg => cfg.Set("dir", _dir, startup: true));
        using var mux = srv.Multiplexer();
        var db = mux.GetDatabase();
        db.StringSet("bin", new byte[] { 0, 1, 2, 255, 254, 10, 13 });
        var dump = db.KeyDump("bin")!;
        db.KeyRestore("bin2", dump);
        Assert.Equal(new byte[] { 0, 1, 2, 255, 254, 10, 13 }, (byte[])db.StringGet("bin2")!);
    }

    [Fact]
    public void FunctionDumpPayloadRoundTrip()
    {
        var libs = new[] { "#!lua name=mylib\nredis.register_function('f', function() return 1 end)", "#!lua name=other\n" };
        var payload = RdbPersistence.CreateFunctionDump(libs);
        Assert.Equal(libs, RdbPersistence.ParseFunctionDump(payload));
        var bytes = RStr.ToBytes(payload);
        Assert.Equal(Rdb.OpFunction2, bytes[0]);
        bytes[3] ^= 1;
        Assert.Throws<RedisException>(() => RdbPersistence.ParseFunctionDump(RStr.FromBytes(bytes)));
    }

    // ------------------------------------------------------------------ RDB files

    [Fact]
    public void RdbRoundTripAllTypes()
    {
        foreach (var compression in new[] { "yes", "no" })
        {
            var a = NewServer(("rdbcompression", compression), ("maxmemory-policy", "allkeys-lfu"));
            Populate(a);
            var expected = DescribeServer(a);
            var data = RdbPersistence.Serialize(a);
            Assert.Equal("REDIS0012", Encoding.ASCII.GetString(data, 0, 9));
            var b = NewServer();
            RdbPersistence.Load(b, data, 0, aofPreamble: false);
            Assert.Equal(expected, DescribeServer(b));
            Assert.Equal(a.Databases[0].RawDict.Count + 1, PersistenceState.Of(b).LastLoadKeysLoaded);
        }
    }

    [Fact]
    public void RdbChooseRedisEncodings()
    {
        Assert.Equal(Rdb.TypeSetIntset, RdbWriter.TypeOf(new RSet { Members = ["1", "2"] }));
        Assert.Equal(Rdb.TypeSetListpack, RdbWriter.TypeOf(new RSet { Members = ["a"] }));
        Assert.Equal(Rdb.TypeSet, RdbWriter.TypeOf(new RSet { Members = new HashSet<string>(Enumerable.Range(0, 200).Select(i => "x" + i)) }));
        Assert.Equal(Rdb.TypeZSetListpack, RdbWriter.TypeOf(ZSet(("a", 1))));
        Assert.Equal(Rdb.TypeZSet2, RdbWriter.TypeOf(ZSet(Enumerable.Range(0, 200).Select(i => ("m" + i, (double)i)).ToArray())));
        var h = new RHash { Fields = new Dictionary<string, string> { ["a"] = "b" } };
        Assert.Equal(Rdb.TypeHashListpack, RdbWriter.TypeOf(h));
        h.FieldExpires["a"] = 1;
        Assert.Equal(Rdb.TypeHashListpackEx, RdbWriter.TypeOf(h));
        Assert.Equal(Rdb.TypeListQuicklist2, RdbWriter.TypeOf(new RList()));
        Assert.Equal(Rdb.TypeStreamListpacks3, RdbWriter.TypeOf(new RStream()));
    }

    [Fact]
    public void RdbSkipsExpiredKeysAndFields()
    {
        var a = NewServer();
        long past = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000;
        a.Databases[0].LoadRaw("gone", new RString("x"), past);
        a.Databases[0].LoadRaw("kept", new RString("y"), -1);
        var h = new RHash { Fields = new Dictionary<string, string> { ["old"] = "1", ["new"] = "2" } };
        h.FieldExpires["old"] = past;
        a.Databases[0].LoadRaw("h", h, -1);
        var allOld = new RHash { Fields = new Dictionary<string, string> { ["old"] = "1" } };
        allOld.FieldExpires["old"] = past;
        a.Databases[0].LoadRaw("h2", allOld, -1);
        var data = RdbPersistence.Serialize(a);
        var b = NewServer();
        RdbPersistence.Load(b, data, 0, false);
        Assert.Equal(new[] { "h", "kept" }, b.Databases[0].RawDict.Keys.OrderBy(x => x));
        Assert.Equal("hash:new=2", Describe(b.Databases[0].RawDict["h"]));
        Assert.Equal(1, PersistenceState.Of(b).LastLoadKeysExpired);
        // in an AOF preamble expired keys are kept
        var c = NewServer();
        RdbPersistence.Load(c, data, 0, aofPreamble: true);
        Assert.Equal(4, c.Databases[0].Count);
    }

    [Fact]
    public void RdbChecksum()
    {
        var a = NewServer();
        a.Databases[0].LoadRaw("k", new RString("v"), -1);
        var data = RdbPersistence.Serialize(a);
        Assert.Equal(Crc64.Compute(data.AsSpan(0, data.Length - 8)), BitConverter.ToUInt64(data, data.Length - 8));
        var corrupt = (byte[])data.Clone();
        corrupt[^1] ^= 0x55;
        var ex = Assert.Throws<RdbException>(() => RdbPersistence.Load(NewServer(), corrupt, 0, false));
        Assert.StartsWith("Wrong RDB checksum", ex.Message);
        // checksum verification disabled
        RdbPersistence.Load(NewServer(("rdbchecksum", "no")), corrupt, 0, false);
        // zero checksum (written with rdbchecksum no) is accepted
        var noCrc = RdbPersistence.Serialize(NewServer(("rdbchecksum", "no")));
        Assert.Equal(0UL, BitConverter.ToUInt64(noCrc, noCrc.Length - 8));
        RdbPersistence.Load(NewServer(), noCrc, 0, false);
        // bad header / version
        Assert.Throws<RdbException>(() => RdbPersistence.Load(NewServer(), "REDIS0099"u8.ToArray(), 0, false));
        Assert.Throws<RdbException>(() => RdbPersistence.Load(NewServer(), "NOTREDIS0"u8.ToArray(), 0, false));
    }

    /// <summary>Hand-built RDB v9 file with legacy encodings (ziplist list/hash/zset, intset, zipmap, old zset, quicklist v1).</summary>
    [Fact]
    public void RdbLoadsLegacyEncodings()
    {
        var w = new RdbWriter();
        w.WriteBytes("REDIS0009"u8);
        w.WriteAux("redis-ver", "5.0.0");
        w.WriteByte(Rdb.OpSelectDb); w.WriteLen(0UL);
        // ziplist helper
        static byte[] Ziplist(params string[] items)
        {
            var e = new List<byte>();
            foreach (var it in items) { e.Add(0); e.Add((byte)it.Length); e.AddRange(Encoding.ASCII.GetBytes(it)); }
            var zl = new List<byte>();
            zl.AddRange(BitConverter.GetBytes(10 + e.Count + 1)); zl.AddRange(BitConverter.GetBytes(0)); zl.AddRange(BitConverter.GetBytes((ushort)items.Length));
            zl.AddRange(e); zl.Add(0xFF);
            return zl.ToArray();
        }
        w.WriteByte(Rdb.TypeListZiplist); w.WriteString("zl"); w.WriteRawString(Ziplist("a", "b"));
        w.WriteByte(Rdb.TypeHashZiplist); w.WriteString("zh"); w.WriteRawString(Ziplist("f", "v"));
        w.WriteByte(Rdb.TypeZSetZiplist); w.WriteString("zz"); w.WriteRawString(Ziplist("m", "1.5"));
        w.WriteByte(Rdb.TypeListQuicklist); w.WriteString("ql"); w.WriteLen(2UL); w.WriteRawString(Ziplist("x")); w.WriteRawString(Ziplist("y", "z"));
        w.WriteByte(Rdb.TypeSetIntset); w.WriteString("is"); w.WriteRawString(Encodings.BuildIntset([3, 1]));
        // zipmap: zmlen, klen, key, vlen, free, value, end
        w.WriteByte(Rdb.TypeHashZipmap); w.WriteString("zm"); w.WriteRawString([1, 1, (byte)'k', 2, 0, (byte)'v', (byte)'1', 0xFF]);
        // old zset with string scores
        w.WriteByte(Rdb.TypeZSet); w.WriteString("oz"); w.WriteLen(2UL);
        w.WriteString("a"); w.WriteByte(3); w.WriteBytes("2.5"u8);
        w.WriteString("b"); w.WriteByte(254);
        // old plain list
        w.WriteByte(Rdb.TypeList); w.WriteString("pl"); w.WriteLen(1UL); w.WriteString("only");
        // expire in seconds (old opcode)
        long futureSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1000;
        w.WriteByte(Rdb.OpExpireTime); w.WriteBytes(BitConverter.GetBytes((int)futureSec));
        w.WriteByte(Rdb.TypeString); w.WriteString("sec"); w.WriteString("v");
        // module aux data from an unknown module is skipped
        w.WriteByte(Rdb.OpModuleAux); w.WriteLen(Rdb.EncodeModuleId("unknownmd", 1)); w.WriteLen(2UL); w.WriteLen(2UL);
        w.WriteLen(2UL); w.WriteLen(5UL); w.WriteLen(5UL); w.WriteString("hello"); w.WriteLen(0UL);
        w.WriteByte(Rdb.OpEof);
        var body = w.ToArray();
        var file = body.Concat(BitConverter.GetBytes(Crc64.Compute(body))).ToArray();

        var s = NewServer();
        RdbPersistence.Load(s, file, 0, false);
        var db = s.Databases[0];
        Assert.Equal("list:a|b", Describe(db.RawDict["zl"]));
        Assert.Equal("hash:f=v", Describe(db.RawDict["zh"]));
        Assert.Equal("zset:m=1.5", Describe(db.RawDict["zz"]));
        Assert.Equal("list:x|y|z", Describe(db.RawDict["ql"]));
        Assert.Equal("set:1|3", Describe(db.RawDict["is"]));
        Assert.Equal("hash:k=v1", Describe(db.RawDict["zm"]));
        Assert.Equal("zset:a=2.5|b=∞".Replace("∞", double.PositiveInfinity.ToString("R", CultureInfo.InvariantCulture)), Describe(db.RawDict["oz"]));
        Assert.Equal("list:only", Describe(db.RawDict["pl"]));
        Assert.Equal(futureSec * 1000, db.GetExpire("sec"));
    }

    [Fact]
    public void RdbStreamV1AndV2Loading()
    {
        // Write a v3 stream, then rewrite it into v2/v1 layouts by hand to check the legacy readers.
        var st = new RStream();
        st.Entries.Add(new StreamEntry(new StreamId(1, 1), ["a", "1"]));
        st.LastId = new StreamId(1, 1);
        st.EntriesAdded = 1;
        var g = new StreamGroup("g") { LastDeliveredId = new StreamId(1, 1), EntriesRead = 1 };
        var c = new StreamConsumer("c") { SeenTimeMs = 77, ActiveTimeMs = 88 };
        g.Pel[new StreamId(1, 1)] = new StreamPendingEntry { Consumer = "c", DeliveryTimeMs = 5, DeliveryCount = 2 };
        c.Pending.Add(new StreamId(1, 1));
        g.Consumers["c"] = c;
        st.Groups["g"] = g;

        foreach (int type in new[] { Rdb.TypeStreamListpacks, Rdb.TypeStreamListpacks2 })
        {
            var w = new RdbWriter();
            w.WriteByte((byte)type);
            // nodes
            var lp = Encodings.BuildListpack(["1", "0", "1", "a", "0", "2", "0", "0", "1", "4"]);
            w.WriteLen(1UL);
            var key = new byte[16]; key[7] = 1; key[15] = 1;
            w.WriteRawString(key);
            w.WriteRawString(lp);
            w.WriteLen(1UL); w.WriteLen(1UL); w.WriteLen(1UL);
            if (type == Rdb.TypeStreamListpacks2) { w.WriteLen(1UL); w.WriteLen(1UL); w.WriteLen(0UL); w.WriteLen(0UL); w.WriteLen(1UL); }
            w.WriteLen(1UL);
            w.WriteString("g"); w.WriteLen(1UL); w.WriteLen(1UL);
            if (type == Rdb.TypeStreamListpacks2) w.WriteLen(1UL);
            w.WriteLen(1UL); w.WriteBytes(key); w.WriteMillis(5); w.WriteLen(2UL);
            w.WriteLen(1UL); w.WriteString("c"); w.WriteMillis(77); w.WriteLen(1UL); w.WriteBytes(key);
            var payload = w.ToArray().Concat(new byte[] { 12, 0 }).ToArray();
            payload = payload.Concat(BitConverter.GetBytes(Crc64.Compute(payload))).ToArray();
            var back = (RStream)RdbPersistence.ParseDumpPayload(RStr.FromBytes(payload));
            Assert.Equal("1-1{a,1} last=1-1 maxdel=0-0 added=1 group g last=1-1 read=1 pel 1-1:c:5:2 consumer c:77:77:1-1", DescribeStream(back)["stream:".Length..]);
        }
    }

    [Fact]
    public void RdbLoadsHashMetadataTypes()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long min = now + 10000;
        // RDB_TYPE_HASH_METADATA (24): min expire, then [ttl relative to min (+1), 0 = none][field][value]
        var w = new RdbWriter();
        w.WriteByte(Rdb.TypeHashMetadata);
        w.WriteMillis(min);
        w.WriteLen(3UL);
        w.WriteLen(1UL); w.WriteString("a"); w.WriteString("1");
        w.WriteLen(0UL); w.WriteString("b"); w.WriteString("2");
        w.WriteLen(501UL); w.WriteString("c"); w.WriteString("3");
        var r = new RdbReader(w.ToArray());
        Assert.Equal($"hash:a=1@{min}|b=2|c=3@{min + 500}", Describe(r.ReadObject(r.ReadByte())));
        // RDB_TYPE_HASH_METADATA_PRE_GA (22): absolute TTLs, no min expire
        w = new RdbWriter();
        w.WriteByte(Rdb.TypeHashMetadataPreGa);
        w.WriteLen(1UL);
        w.WriteLen((ulong)min); w.WriteString("a"); w.WriteString("1");
        r = new RdbReader(w.ToArray());
        Assert.Equal($"hash:a=1@{min}", Describe(r.ReadObject(r.ReadByte())));
        // RDB_TYPE_HASH_LISTPACK_EX_PRE_GA (23): listpack triplets, no min expire
        w = new RdbWriter();
        w.WriteByte(Rdb.TypeHashListpackExPreGa);
        w.WriteRawString(Encodings.BuildListpack(["f", "v", min.ToString(), "g", "w", "0"]));
        r = new RdbReader(w.ToArray());
        Assert.Equal($"hash:f=v@{min}|g=w", Describe(r.ReadObject(r.ReadByte())));
    }

    [Fact]
    public void ModuleValuesRoundTrip()
    {
        ModuleTypeRegistry.Register(TestModuleValue.TypeName9, (bytes, encver) => new TestModuleValue { Data = Encoding.UTF8.GetString(bytes) + "#v" + encver });
        var a = NewServer();
        a.Databases[0].LoadRaw("mod", new TestModuleValue { Data = new string('q', 100) }, -1);
        var data = RdbPersistence.Serialize(a);
        var b = NewServer();
        RdbPersistence.Load(b, data, 0, false);
        Assert.Equal("module:" + new string('q', 100) + "#v2", Describe(b.Databases[0].RawDict["mod"]));

        // unknown module type: clear error
        var w = new RdbWriter();
        w.WriteByte(Rdb.TypeModule2);
        w.WriteLen(Rdb.EncodeModuleId("nomodule1", 0));
        w.WriteLen(5UL); w.WriteString("x"); w.WriteLen(0UL);
        var r = new RdbReader(w.ToArray());
        var ex = Assert.Throws<RdbException>(() => r.ReadObject(r.ReadByte()));
        Assert.Contains("nomodule1", ex.Message);
    }

    [Fact]
    public void SaveCommandAndStartupLoad()
    {
        var a = NewServer();
        var c = new Conn(a);
        c.Call("SET", "foo", "bar");
        c.Call("SELECT", "5");
        c.Call("SET", "in5", "x");
        Assert.Contains("rdb_changes_since_last_save:2", c.Call("INFO", "persistence"));
        Assert.Equal("+OK", c.Call("SAVE"));
        var info = c.Call("INFO", "persistence");
        Assert.Contains("rdb_changes_since_last_save:0", info);
        Assert.Contains("rdb_saves:1", info);
        Assert.Contains("rdb_last_bgsave_status:ok", info);
        Assert.Equal("+Background saving started", c.Call("BGSAVE"));
        Assert.Equal("+Background saving started", c.Call("BGSAVE", "SCHEDULE"));
        Assert.Equal("-ERR syntax error", c.Call("BGSAVE", "NOW"));
        long last = long.Parse(c.Call("LASTSAVE")[1..]);
        Assert.InRange(last, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        Assert.True(File.Exists(Path.Combine(_dir, "dump.rdb")));
        Stop(a);

        var b = NewServer();
        var cb = new Conn(b);
        Assert.Equal("bar", cb.Call("GET", "foo"));
        cb.Call("SELECT", "5");
        Assert.Equal("x", cb.Call("GET", "in5"));
        Assert.Contains("rdb_last_load_keys_loaded:2", cb.Call("INFO", "persistence"));
        Assert.Contains("rdb_changes_since_last_save:0", cb.Call("INFO", "persistence"));

        // custom dbfilename
        var d = NewServer(("dbfilename", "other.rdb"));
        Assert.Equal(0, d.Databases[0].Count);
    }

    [Fact]
    public void ShutdownSaveBehaviour()
    {
        var path = Path.Combine(_dir, "dump.rdb");
        // no save points: SHUTDOWN does not save
        var a = NewServer();
        new Conn(a).Call("SET", "k", "1");
        lock (a.Lock) a.Shutdown(null);
        Assert.False(File.Exists(path));
        // SHUTDOWN SAVE forces a save
        var b = NewServer();
        new Conn(b).Call("SET", "k", "2");
        lock (b.Lock) b.Shutdown("save");
        Assert.True(File.Exists(path));
        Assert.Equal("2", new Conn(NewServer()).Call("GET", "k"));
        // save points configured: Ctrl+C / SHUTDOWN saves, NOSAVE does not
        var c = NewServer(("save", "3600 1"));
        new Conn(c).Call("SET", "k", "3");
        lock (c.Lock) c.Shutdown(null);
        Assert.Equal("3", new Conn(NewServer()).Call("GET", "k"));
        var d = NewServer(("save", "3600 1"));
        new Conn(d).Call("SET", "k", "4");
        lock (d.Lock) d.Shutdown("nosave");
        Assert.Equal("3", new Conn(NewServer()).Call("GET", "k"));
    }

    [Fact]
    public void SavePointsInCron()
    {
        var s = NewServer(("save", "10 2 60 1"));
        var c = new Conn(s);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (s.Lock) s.LastSaveUnix = now - 5;
        c.Call("SET", "a", "1");
        lock (s.Lock) Assert.False(PersistenceFeature.CheckSavePoints(s, now));
        c.Call("SET", "b", "1");
        lock (s.Lock) Assert.False(PersistenceFeature.CheckSavePoints(s, now)); // 2 changes but only 5 seconds
        lock (s.Lock) Assert.True(PersistenceFeature.CheckSavePoints(s, now + 6)); // 11 seconds > 10
        Assert.Equal(0, s.Dirty);
        Assert.True(File.Exists(Path.Combine(_dir, "dump.rdb")));
        c.Call("SET", "c", "1");
        long t = s.LastSaveUnix;
        lock (s.Lock) Assert.False(PersistenceFeature.CheckSavePoints(s, t + 30));
        lock (s.Lock) Assert.True(PersistenceFeature.CheckSavePoints(s, t + 61));
    }

    [Fact]
    public void SavePointTriggersFromRealCron()
    {
        using var srv = new TestServer(cfg => { cfg.Set("dir", _dir, startup: true); cfg.Set("save", "1 1", startup: true); });
        using var cl = srv.Client();
        cl.Call("SET", "x", "y");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(Path.Combine(_dir, "dump.rdb")) && DateTime.UtcNow < deadline) Thread.Sleep(100);
        Assert.True(File.Exists(Path.Combine(_dir, "dump.rdb")));
    }

    [Fact]
    public void FlushAllSavesWithSavePoints()
    {
        var s = NewServer(("save", "3600 100"));
        var c = new Conn(s);
        c.Call("SET", "a", "1");
        c.Call("FLUSHALL");
        Assert.True(File.Exists(Path.Combine(_dir, "dump.rdb")));
        Assert.Contains("rdb_saves:1", c.Call("INFO", "persistence"));
    }

    [Fact]
    public void DebugReloadHelper()
    {
        var s = NewServer();
        Populate(s);
        var expected = DescribeServer(s);
        lock (s.Lock) RdbPersistence.SaveAndReload(s);
        Assert.Equal(expected, DescribeServer(s));
    }

    // ------------------------------------------------------------------ AOF

    private string AofDir => Path.Combine(_dir, "appendonlydir");

    private string ReadManifest() => File.ReadAllText(Path.Combine(AofDir, "appendonly.aof.manifest"));

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return Encoding.Latin1.GetString(ms.ToArray());
    }

    [Fact]
    public void AofWriteRestartReplay()
    {
        var a = NewServer(("appendonly", "yes"));
        Assert.Equal("file appendonly.aof.1.base.rdb seq 1 type b\nfile appendonly.aof.1.incr.aof seq 1 type i\n", ReadManifest());
        Assert.True(File.Exists(Path.Combine(AofDir, "appendonly.aof.1.base.rdb")));
        var c = new Conn(a);
        c.Call("SET", "k1", "v1");
        c.Call("SET", "k2", "v2");
        c.Call("GET", "k1"); // read-only: not written
        c.Call("SELECT", "2");
        c.Call("SET", "k3", "v3");
        c.Call("MULTI");
        c.Call("SET", "k4", "v4");
        c.Call("INCR", "n");
        c.Call("EXEC");
        c.Call("SELECT", "0");
        c.Call("DEL", "k2");
        c.Call("DEL", "nothing"); // no change: not written
        var incr = ReadShared(Path.Combine(AofDir, "appendonly.aof.1.incr.aof"));
        Assert.Equal(
            "*2\r\n$6\r\nSELECT\r\n$1\r\n0\r\n" +
            "*3\r\n$3\r\nSET\r\n$2\r\nk1\r\n$2\r\nv1\r\n" +
            "*3\r\n$3\r\nSET\r\n$2\r\nk2\r\n$2\r\nv2\r\n" +
            "*2\r\n$6\r\nSELECT\r\n$1\r\n2\r\n" +
            "*3\r\n$3\r\nSET\r\n$2\r\nk3\r\n$2\r\nv3\r\n" +
            "*1\r\n$5\r\nMULTI\r\n" +
            "*3\r\n$3\r\nSET\r\n$2\r\nk4\r\n$2\r\nv4\r\n" +
            "*2\r\n$4\r\nINCR\r\n$1\r\nn\r\n" +
            "*1\r\n$4\r\nEXEC\r\n" +
            "*2\r\n$6\r\nSELECT\r\n$1\r\n0\r\n" +
            "*2\r\n$3\r\nDEL\r\n$2\r\nk2\r\n", incr);
        Assert.Contains("aof_enabled:1", c.Call("INFO", "persistence"));
        Stop(a);

        var b = NewServer(("appendonly", "yes"));
        var cb = new Conn(b);
        Assert.Equal("v1", cb.Call("GET", "k1"));
        Assert.Equal("(nil)", cb.Call("GET", "k2"));
        cb.Call("SELECT", "2");
        Assert.Equal("v3", cb.Call("GET", "k3"));
        Assert.Equal("v4", cb.Call("GET", "k4"));
        Assert.Equal("1", cb.Call("GET", "n"));
        Assert.Equal(0, b.Dirty);
        // keeps appending to the same incr file
        cb.Call("SET", "k5", "v5");
        Assert.EndsWith("*2\r\n$6\r\nSELECT\r\n$1\r\n2\r\n*3\r\n$3\r\nSET\r\n$2\r\nk5\r\n$2\r\nv5\r\n", ReadShared(Path.Combine(AofDir, "appendonly.aof.1.incr.aof")));
        Stop(b);
        var c3 = new Conn(NewServer(("appendonly", "yes")));
        c3.Call("SELECT", "2");
        Assert.Equal("v5", c3.Call("GET", "k5"));
    }

    [Fact]
    public void DebugLoadAofHelper()
    {
        var a = NewServer(("appendonly", "yes"));
        var c = new Conn(a);
        c.Call("SET", "k", "v");
        lock (a.Lock) a.Databases[0].LoadRaw("notinaof", new RString("x"), -1);
        lock (a.Lock) AofManager.DebugLoadAof(a);
        Assert.Equal("v", c.Call("GET", "k"));
        Assert.Equal("(nil)", c.Call("GET", "notinaof"));
        c.Call("SET", "k2", "v2"); // still appending
        Assert.Contains("k2", ReadShared(Path.Combine(AofDir, "appendonly.aof.1.incr.aof")));
    }

    [Fact]
    public void AofTakesPrecedenceOverRdb()
    {
        var a = NewServer();
        new Conn(a).Call("SET", "fromrdb", "1");
        new Conn(a).Call("SAVE");
        Stop(a);
        var b = NewServer(("appendonly", "yes"));
        Assert.Equal("(nil)", new Conn(b).Call("GET", "fromrdb"));
    }

    [Fact]
    public void BgRewriteAof()
    {
        var a = NewServer(("appendonly", "yes"));
        var c = new Conn(a);
        for (int i = 0; i < 10; i++) c.Call("SET", "key", "v" + i);
        c.Call("SET", "other", "x");
        Assert.Equal("+Background append only file rewriting started", c.Call("BGREWRITEAOF"));
        Assert.Equal("file appendonly.aof.2.base.rdb seq 2 type b\nfile appendonly.aof.2.incr.aof seq 2 type i\n", ReadManifest());
        Assert.False(File.Exists(Path.Combine(AofDir, "appendonly.aof.1.base.rdb")));
        Assert.False(File.Exists(Path.Combine(AofDir, "appendonly.aof.1.incr.aof")));
        Assert.Equal("", ReadShared(Path.Combine(AofDir, "appendonly.aof.2.incr.aof")));
        var baseRdb = File.ReadAllBytes(Path.Combine(AofDir, "appendonly.aof.2.base.rdb"));
        Assert.Equal("REDIS0012", Encoding.ASCII.GetString(baseRdb, 0, 9));
        Assert.Contains("aof-base", Encoding.ASCII.GetString(baseRdb));
        c.Call("SET", "after", "rewrite");
        Assert.Contains("aof_rewrites:1", c.Call("INFO", "persistence"));
        Stop(a);

        var b = new Conn(NewServer(("appendonly", "yes")));
        Assert.Equal("v9", b.Call("GET", "key"));
        Assert.Equal("x", b.Call("GET", "other"));
        Assert.Equal("rewrite", b.Call("GET", "after"));
    }

    [Fact]
    public void AofWithoutRdbPreamble()
    {
        var a = NewServer(("appendonly", "yes"), ("aof-use-rdb-preamble", "no"));
        var c = new Conn(a);
        c.Call("SET", "s", "1");
        c.Call("SET", "t", "2", "PX", "100000000");
        c.Call("SELECT", "1");
        c.Call("SET", "d1", "x");
        c.Call("XGROUP", "CREATE", "es", "g", "$", "MKSTREAM"); // empty stream with last id 0-0
        c.Call("BGREWRITEAOF");
        var manifest = ReadManifest();
        Assert.Contains("appendonly.aof.2.base.aof seq 2 type b", manifest);
        var baseText = File.ReadAllText(Path.Combine(AofDir, "appendonly.aof.2.base.aof"), Encoding.Latin1);
        Assert.Contains("*3\r\n$3\r\nSET\r\n$1\r\ns\r\n$1\r\n1\r\n", baseText);
        Assert.Contains("PEXPIREAT", baseText);
        Assert.Contains("*2\r\n$6\r\nSELECT\r\n$1\r\n1\r\n", baseText);
        Stop(a);
        var b = new Conn(NewServer(("appendonly", "yes"), ("aof-use-rdb-preamble", "no")));
        Assert.Equal("1", b.Call("GET", "s"));
        Assert.Equal("2", b.Call("GET", "t"));
        Assert.True(long.Parse(b.Call("PTTL", "t")[1..]) > 90000000);
        b.Call("SELECT", "1");
        Assert.Equal("x", b.Call("GET", "d1"));
        Assert.Equal(":0", b.Call("XLEN", "es"));
        Assert.Equal(":1", b.Call("XGROUP", "CREATECONSUMER", "es", "g", "c1")); // group survived
    }

    [Fact]
    public void AofRewriterCommandsForCollections()
    {
        var s = NewServer();
        Populate(s);
        var cmds = AofRewriter.GenerateCommands(s).Select(c => string.Join(" ", c)).ToList();
        Assert.Contains("RPUSH list a 1 -5000 70000 " + new string('b', 88) + " 4294967296 ", cmds);
        Assert.Contains(cmds, c => c.StartsWith("SADD intset "));
        Assert.Contains("ZADD zset -3 c 1 a 2.5 b 1e+100 e inf d", cmds);
        Assert.Contains("HMSET hash f1 v1 f2 2 f3 ", cmds);
        Assert.Contains(cmds, c => c.StartsWith("HPEXPIREAT hashttl ") && c.EndsWith(" FIELDS 1 a"));
        Assert.Contains(cmds, c => c == "XADD stream 1700000000001-5 other x0 f2 y");
        Assert.Contains("XSETID stream " + ((RStream)s.Databases[0].RawDict["stream"]).LastId + " ENTRIESADDED 260 MAXDELETEDID 5-1", cmds);
        Assert.Contains(cmds, c => c.StartsWith("XGROUP CREATE stream grp "));
        Assert.Contains(cmds, c => c.StartsWith("XCLAIM stream grp alice 0 ") && c.EndsWith("JUSTID FORCE"));
        Assert.Contains("XGROUP CREATECONSUMER stream grp carol", cmds);
        Assert.Contains("XADD emptystream MAXLEN 0 0-1 x y", cmds);
        Assert.Equal(16, cmds.Count(c => c.StartsWith("RPUSH biglist "))); // 1000 items / 64 per command
        Assert.Contains("SELECT 3", cmds);
    }

    [Fact]
    public void AofTruncatedTail()
    {
        var a = NewServer(("appendonly", "yes"));
        var c = new Conn(a);
        c.Call("SET", "a", "1");
        c.Call("SET", "b", "2");
        Stop(a);
        var incr = Path.Combine(AofDir, "appendonly.aof.1.incr.aof");
        long goodLen = new FileInfo(incr).Length;
        File.AppendAllText(incr, "*3\r\n$3\r\nSET\r\n$1\r\nc\r\n$1", Encoding.Latin1);

        // aof-load-truncated no => fatal
        var ex = Assert.Throws<InvalidOperationException>(() => NewServer(("appendonly", "yes"), ("aof-load-truncated", "no")));
        Assert.Contains("Unexpected end of file", ex.Message);

        // default yes => loads and truncates the file
        var b = NewServer(("appendonly", "yes"));
        Assert.Equal("2", new Conn(b).Call("GET", "b"));
        Assert.Equal("(nil)", new Conn(b).Call("GET", "c"));
        Assert.Equal(goodLen, new FileInfo(incr).Length);
        Stop(b);

        // incomplete MULTI at the end is reverted
        File.AppendAllText(incr, "*1\r\n$5\r\nMULTI\r\n*3\r\n$3\r\nSET\r\n$1\r\nm\r\n$1\r\n1\r\n", Encoding.Latin1);
        var d = NewServer(("appendonly", "yes"));
        Assert.Equal("(nil)", new Conn(d).Call("GET", "m"));
        Assert.Equal(goodLen, new FileInfo(incr).Length);
        Stop(d);

        // garbage => bad format
        File.AppendAllText(incr, "garbage\r\n", Encoding.Latin1);
        var ex2 = Assert.Throws<InvalidOperationException>(() => NewServer(("appendonly", "yes")));
        Assert.Contains("Bad file format", ex2.Message);
    }

    [Fact]
    public void AofBaseWithPreambleAndTrailingCommands()
    {
        // a legacy-style base file: RDB preamble followed by commands; plus annotations in the incr file
        var src = NewServer();
        src.Databases[0].LoadRaw("pre", new RString("amble"), -1);
        var rdb = RdbPersistence.Serialize(src, aofBase: true);
        Directory.CreateDirectory(AofDir);
        var tail = Encoding.Latin1.GetBytes("*2\r\n$6\r\nSELECT\r\n$1\r\n0\r\n*3\r\n$3\r\nSET\r\n$4\r\ntail\r\n$1\r\n1\r\n");
        File.WriteAllBytes(Path.Combine(AofDir, "appendonly.aof.1.base.aof"), rdb.Concat(tail).ToArray());
        File.WriteAllText(Path.Combine(AofDir, "appendonly.aof.3.incr.aof"), "#TS:1700000000\r\n*3\r\n$3\r\nSET\r\n$4\r\nincr\r\n$1\r\n2\r\n", Encoding.Latin1);
        File.WriteAllText(Path.Combine(AofDir, "appendonly.aof.manifest"), "file appendonly.aof.1.base.aof seq 1 type b\nfile appendonly.aof.3.incr.aof seq 3 type i\n");
        var s = NewServer(("appendonly", "yes"));
        var c = new Conn(s);
        Assert.Equal("amble", c.Call("GET", "pre"));
        Assert.Equal("1", c.Call("GET", "tail"));
        Assert.Equal("2", c.Call("GET", "incr"));
        // next rewrite uses seq 2 for base and 4 for incr
        c.Call("BGREWRITEAOF");
        Assert.Equal("file appendonly.aof.2.base.rdb seq 2 type b\nfile appendonly.aof.4.incr.aof seq 4 type i\n", ReadManifest());
    }

    [Fact]
    public void AofEnableAtRuntime()
    {
        var a = NewServer();
        var c = new Conn(a);
        c.Call("SET", "before", "1");
        Assert.False(Directory.Exists(AofDir));
        Assert.Equal("+OK", c.Call("CONFIG", "SET", "appendonly", "yes"));
        Assert.Contains("type b", ReadManifest());
        Assert.Contains("type i", ReadManifest());
        c.Call("SET", "after", "2");
        Assert.Contains("aof_enabled:1", c.Call("INFO", "persistence"));
        Assert.Equal("+OK", c.Call("CONFIG", "SET", "appendonly", "no"));
        Assert.Contains("aof_enabled:0", c.Call("INFO", "persistence"));
        c.Call("SET", "notlogged", "3");
        Stop(a);
        var b = new Conn(NewServer(("appendonly", "yes")));
        Assert.Equal("1", b.Call("GET", "before"));
        Assert.Equal("2", b.Call("GET", "after"));
        Assert.Equal("(nil)", b.Call("GET", "notlogged"));
    }

    [Fact]
    public void AofAutoRewrite()
    {
        var a = NewServer(("appendonly", "yes"), ("auto-aof-rewrite-min-size", "100"), ("auto-aof-rewrite-percentage", "100"));
        var c = new Conn(a);
        for (int i = 0; i < 50; i++) c.Call("SET", "key" + i, new string('x', 50));
        var aof = PersistenceState.Of(a).Aof!;
        lock (a.Lock) aof.Cron();
        Assert.Equal(1, aof.Rewrites);
        Assert.Contains("seq 2 type b", ReadManifest());
    }

    [Fact]
    public void BgRewriteAofWhenAofDisabled()
    {
        var a = NewServer();
        var c = new Conn(a);
        c.Call("SET", "k", "v");
        Assert.Equal("+Background append only file rewriting started", c.Call("BGREWRITEAOF"));
        Assert.Equal("file appendonly.aof.1.base.rdb seq 1 type b\n", ReadManifest());
    }

    [Fact]
    public void ManifestParsing()
    {
        var m = AofManager.ParseManifest("file appendonly.aof.1.base.rdb seq 1 type b\n# comment\nfile \"name with space.aof\" seq 2 type i\n\n");
        Assert.Equal(2, m.Count);
        Assert.Equal("name with space.aof", m[1].Name);
        Assert.Equal("file appendonly.aof.1.base.rdb seq 1 type b\nfile \"name with space.aof\" seq 2 type i\n", AofManager.FormatManifest(m));
        Assert.Throws<RdbException>(() => AofManager.ParseManifest("file x seq 1 type z\n"));
        Assert.Throws<RdbException>(() => AofManager.ParseManifest("file a seq 1 type b\nfile b seq 2 type b\n"));
    }
}

/// <summary>Module-like value used to test RDB_TYPE_MODULE_2 framing.</summary>
public sealed class TestModuleValue : RedisObject, IModuleValue
{
    public const string TypeName9 = "faketest1";
    public string Data = "";
    public override string TypeName => TypeName9;
    public override string Encoding => "raw";
    public override RedisObject Clone() => new TestModuleValue { Data = Data };
    public string ModuleTypeName => TypeName9;
    public int EncodingVersion => 2;
    public byte[] SaveModule() => System.Text.Encoding.UTF8.GetBytes(Data);
}
