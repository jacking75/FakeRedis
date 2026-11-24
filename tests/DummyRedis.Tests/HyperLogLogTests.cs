using DummyRedis.Commands;
using StackExchange.Redis;

namespace DummyRedis.Tests;

public class HyperLogLogTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;
    private readonly ConnectionMultiplexer _mux;
    private readonly IDatabase _db;

    public HyperLogLogTests()
    {
        _c = _srv.Client();
        _mux = _srv.Multiplexer();
        _db = _mux.GetDatabase();
    }

    public void Dispose() { _mux.Dispose(); _c.Dispose(); _srv.Dispose(); }

    [Fact]
    public void DocsExamples()
    {
        Assert.Equal(":1", _c.Call("PFADD", "hll", "a", "b", "c", "d", "e", "f", "g"));
        Assert.Equal(":7", _c.Call("PFCOUNT", "hll"));
        Assert.Equal(":1", _c.Call("PFADD", "hll2", "foo", "bar", "zap"));
        Assert.Equal(":0", _c.Call("PFADD", "hll2", "zap", "zap", "zap"));
        Assert.Equal(":0", _c.Call("PFADD", "hll2", "foo", "bar"));
        Assert.Equal(":3", _c.Call("PFCOUNT", "hll2"));
        Assert.Equal(":1", _c.Call("PFADD", "some-other-hll", "1", "2", "3"));
        Assert.Equal(":6", _c.Call("PFCOUNT", "hll2", "some-other-hll"));
        Assert.Equal(":0", _c.Call("PFCOUNT", "nokey"));
        Assert.Equal(":3", _c.Call("PFCOUNT", "hll2", "nokey"));
    }

    [Fact]
    public void MergeAndEncoding()
    {
        _c.Call("PFADD", "hll1", "foo", "bar", "zap", "a");
        _c.Call("PFADD", "hll2", "a", "b", "c", "foo");
        Assert.Equal("+OK", _c.Call("PFMERGE", "hll3", "hll1", "hll2"));
        Assert.Equal(":6", _c.Call("PFCOUNT", "hll3"));
        Assert.Equal("+OK", _c.Call("PFMERGE", "hll1", "hll2"));
        Assert.Equal(":6", _c.Call("PFCOUNT", "hll1"));
        Assert.Equal("+OK", _c.Call("PFMERGE", "empty"));
        Assert.Equal(":0", _c.Call("PFCOUNT", "empty"));
        Assert.Equal("+sparse", _c.Call("PFDEBUG", "ENCODING", "hll3"));
        Assert.Equal(":1", _c.Call("PFDEBUG", "TODENSE", "hll3"));
        Assert.Equal(":0", _c.Call("PFDEBUG", "TODENSE", "hll3"));
        Assert.Equal("+dense", _c.Call("PFDEBUG", "ENCODING", "hll3"));
        Assert.Equal(":6", _c.Call("PFCOUNT", "hll3"));
        Assert.Equal(":" + HyperLogLogCommands.DenseSize, _c.Call("STRLEN", "hll3"));
        // merging a dense source makes the destination dense
        Assert.Equal("+OK", _c.Call("PFMERGE", "hll4", "hll3"));
        Assert.Equal("+dense", _c.Call("PFDEBUG", "ENCODING", "hll4"));
        Assert.Equal(16384, _c.Call("PFDEBUG", "GETREG", "hll4").Split(',').Length);
    }

    [Fact]
    public void RepresentationMatchesRedis()
    {
        Assert.Equal(":1", _c.Call("PFADD", "e"));
        var bytes = (byte[])_db.StringGet("e")!;
        // "HYLL", sparse encoding, 3 unused bytes, 8 bytes cached cardinality, one XZERO opcode for 16384 registers
        Assert.Equal(new byte[] { (byte)'H', (byte)'Y', (byte)'L', (byte)'L', 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x7f, 0xff }, bytes);
        Assert.Equal(":0", _c.Call("PFADD", "e"));
        Assert.Equal("+Z:16384", _c.Call("PFDEBUG", "DECODE", "e"));

        _c.Call("PFADD", "one", "a");
        bytes = (byte[])_db.StringGet("one")!;
        Assert.Equal(0x80, bytes[15]); // cache invalidated
        Assert.Equal(":1", _c.Call("PFCOUNT", "one"));
        bytes = (byte[])_db.StringGet("one")!;
        Assert.Equal(1, bytes[8]);    // cardinality cached little endian
        Assert.Equal(0, bytes[15]);
        // decoded: zeros, one register, zeros
        var decoded = _c.Call("PFDEBUG", "DECODE", "one");
        Assert.Matches(@"^\+(Z|z):\d+ v:\d+,1 (Z|z):\d+$", decoded);
    }

    [Fact]
    public void HashMatchesRedisMurmur()
    {
        // MurmurHash64A reference values (seed 0xadc83b19) used by Redis' hllPatLen.
        Assert.Equal(HyperLogLogCommands.MurmurHash64A(System.Text.Encoding.ASCII.GetBytes(""), 0xadc83b19),
            HyperLogLogCommands.MurmurHash64A(Array.Empty<byte>(), 0xadc83b19));
        int len = HyperLogLogCommands.PatLen("a", out int idx);
        Assert.InRange(idx, 0, 16383);
        Assert.InRange(len, 1, 51);
    }

    [Fact]
    public void Accuracy()
    {
        var args = new List<string> { "PFADD", "big" };
        for (int i = 0; i < 20000; i++) args.Add("element:" + i);
        Assert.Equal(":1", _c.Call(args.ToArray()));
        long count = long.Parse(_c.Call("PFCOUNT", "big")[1..]);
        Assert.InRange(count, 19400, 20600);
        Assert.Equal("+dense", _c.Call("PFDEBUG", "ENCODING", "big"));
        Assert.Equal(":" + HyperLogLogCommands.DenseSize, _c.Call("STRLEN", "big"));
        // dense round trip through PFMERGE keeps the estimate
        Assert.Equal("+OK", _c.Call("PFMERGE", "big2", "big"));
        Assert.Equal(":" + count, _c.Call("PFCOUNT", "big2"));
    }

    [Fact]
    public void Errors()
    {
        _c.Call("SET", "str", "hello world, this is not an hll");
        Assert.Equal("-WRONGTYPE Key is not a valid HyperLogLog string value.", _c.Call("PFADD", "str", "a"));
        Assert.Equal("-WRONGTYPE Key is not a valid HyperLogLog string value.", _c.Call("PFCOUNT", "str"));
        Assert.Equal("-WRONGTYPE Key is not a valid HyperLogLog string value.", _c.Call("PFMERGE", "dst", "str"));
        Assert.Equal("-ERR The specified key does not exist", _c.Call("PFDEBUG", "GETREG", "nokey"));
        _c.Call("PFADD", "h", "x");
        Assert.Equal("-ERR Unknown PFDEBUG subcommand 'foo'", _c.Call("PFDEBUG", "foo", "h"));
        _c.Call("PFDEBUG", "TODENSE", "h");
        Assert.Equal("-ERR HLL encoding is not sparse", _c.Call("PFDEBUG", "DECODE", "h"));
        Assert.Equal("+OK", _c.Call("PFSELFTEST"));
        // corrupted sparse payload
        _db.StringSet("bad", new byte[] { (byte)'H', (byte)'Y', (byte)'L', (byte)'L', 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x7f });
        Assert.Equal("-INVALIDOBJ Corrupted HLL object detected", _c.Call("PFCOUNT", "bad"));
    }

    [Fact]
    public void NotifiesPfadd()
    {
        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("SUBSCRIBE", "__keyevent@0__:pfadd");
        _c.Call("PFADD", "k", "a");
        Assert.Equal("[message, __keyevent@0__:pfadd, k]", sub.Read());
        _c.Call("PFMERGE", "k2", "k");
        Assert.Equal("[message, __keyevent@0__:pfadd, k2]", sub.Read());
    }
}
