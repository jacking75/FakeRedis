using StackExchange.Redis;

namespace DummyRedis.Tests;

public class BitmapTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;
    private readonly ConnectionMultiplexer _mux;
    private readonly IDatabase _db;

    public BitmapTests()
    {
        _c = _srv.Client();
        _mux = _srv.Multiplexer();
        _db = _mux.GetDatabase();
    }

    public void Dispose() { _mux.Dispose(); _c.Dispose(); _srv.Dispose(); }

    private void SetBytes(string key, params byte[] bytes) => _db.StringSet(key, bytes);
    private byte[] GetBytes(string key) => (byte[])_db.StringGet(key)!;

    [Fact]
    public void SetBitGetBit()
    {
        Assert.Equal(":0", _c.Call("SETBIT", "mykey", "7", "1"));
        Assert.Equal(":1", _c.Call("SETBIT", "mykey", "7", "0"));
        Assert.Equal(":0", _c.Call("SETBIT", "mykey", "7", "1"));
        Assert.Equal(":1", _c.Call("GETBIT", "mykey", "7"));
        Assert.Equal(":0", _c.Call("GETBIT", "mykey", "0"));
        Assert.Equal(":0", _c.Call("GETBIT", "mykey", "100"));
        Assert.Equal(":0", _c.Call("GETBIT", "nokey", "100"));
        Assert.Equal(new byte[] { 1 }, GetBytes("mykey"));
        Assert.Equal(":0", _c.Call("SETBIT", "mykey", "23", "1"));
        Assert.Equal(new byte[] { 1, 0, 1 }, GetBytes("mykey"));
        Assert.Equal(":3", _c.Call("STRLEN", "mykey"));
    }

    [Fact]
    public void SetBitErrors()
    {
        Assert.Equal("-ERR bit offset is not an integer or out of range", _c.Call("SETBIT", "k", "-1", "1"));
        Assert.Equal("-ERR bit offset is not an integer or out of range", _c.Call("SETBIT", "k", "4294967296", "1"));
        Assert.Equal("-ERR bit offset is not an integer or out of range", _c.Call("SETBIT", "k", "abc", "1"));
        Assert.Equal("-ERR bit is not an integer or out of range", _c.Call("SETBIT", "k", "1", "2"));
        Assert.Equal("-ERR bit is not an integer or out of range", _c.Call("SETBIT", "k", "1", "-1"));
        Assert.Equal("-ERR bit offset is not an integer or out of range", _c.Call("GETBIT", "k", "-1"));
        Assert.Equal(":0", _c.Call("EXISTS", "k"));
        _c.Call("LPUSH", "list", "a");
        if (_c.Call("TYPE", "list") == "+list")
            Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("SETBIT", "list", "1", "1"));
    }

    [Fact]
    public void BitCount()
    {
        _c.Call("SET", "mykey", "foobar");
        Assert.Equal(":26", _c.Call("BITCOUNT", "mykey"));
        Assert.Equal(":4", _c.Call("BITCOUNT", "mykey", "0", "0"));
        Assert.Equal(":6", _c.Call("BITCOUNT", "mykey", "1", "1"));
        Assert.Equal(":6", _c.Call("BITCOUNT", "mykey", "1", "1", "BYTE"));
        Assert.Equal(":17", _c.Call("BITCOUNT", "mykey", "5", "30", "BIT"));
        Assert.Equal(":26", _c.Call("BITCOUNT", "mykey", "0", "-1"));
        Assert.Equal(":0", _c.Call("BITCOUNT", "mykey", "-1", "-2"));
        Assert.Equal(":0", _c.Call("BITCOUNT", "nokey"));
        Assert.Equal(":0", _c.Call("BITCOUNT", "nokey", "0", "1"));
        Assert.Equal("-ERR syntax error", _c.Call("BITCOUNT", "mykey", "0"));
        Assert.Equal("-ERR syntax error", _c.Call("BITCOUNT", "mykey", "0", "1", "BOT"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("BITCOUNT", "mykey", "a", "1"));
    }

    [Fact]
    public void BitPos()
    {
        SetBytes("mykey", 0xff, 0xf0, 0x00);
        Assert.Equal(":12", _c.Call("BITPOS", "mykey", "0"));
        SetBytes("mykey", 0x00, 0xff, 0xf0);
        Assert.Equal(":8", _c.Call("BITPOS", "mykey", "1", "0"));
        Assert.Equal(":16", _c.Call("BITPOS", "mykey", "1", "2"));
        Assert.Equal(":16", _c.Call("BITPOS", "mykey", "1", "2", "-1", "BYTE"));
        Assert.Equal(":8", _c.Call("BITPOS", "mykey", "1", "7", "15", "BIT"));
        SetBytes("mykey", 0x00, 0x00, 0x00);
        Assert.Equal(":-1", _c.Call("BITPOS", "mykey", "1"));
        Assert.Equal(":-1", _c.Call("BITPOS", "mykey", "1", "7", "-3", "BIT"));
        SetBytes("ones", 0xff, 0xff, 0xff);
        Assert.Equal(":24", _c.Call("BITPOS", "ones", "0"));
        Assert.Equal(":24", _c.Call("BITPOS", "ones", "0", "0"));
        Assert.Equal(":-1", _c.Call("BITPOS", "ones", "0", "0", "-1"));
        Assert.Equal(":0", _c.Call("BITPOS", "nokey", "0"));
        Assert.Equal(":-1", _c.Call("BITPOS", "nokey", "1"));
        Assert.Equal("-ERR The bit argument must be 1 or 0.", _c.Call("BITPOS", "mykey", "2"));
        Assert.Equal("-ERR syntax error", _c.Call("BITPOS", "mykey", "1", "0", "1", "BOT"));
    }

    [Fact]
    public void BitOpClassic()
    {
        _c.Call("SET", "key1", "foobar");
        _c.Call("SET", "key2", "abcdef");
        Assert.Equal(":6", _c.Call("BITOP", "AND", "dest", "key1", "key2"));
        Assert.Equal("`bc`ab", _c.Call("GET", "dest"));
        Assert.Equal(":6", _c.Call("BITOP", "OR", "dest", "key1", "key2"));
        Assert.Equal("goofev", _c.Call("GET", "dest"));
        SetBytes("a", 0x0f, 0xf0);
        SetBytes("b", 0xff);
        Assert.Equal(":2", _c.Call("BITOP", "XOR", "dest", "a", "b"));
        Assert.Equal(new byte[] { 0xf0, 0xf0 }, GetBytes("dest"));
        Assert.Equal(":2", _c.Call("BITOP", "NOT", "dest", "a"));
        Assert.Equal(new byte[] { 0xf0, 0x0f }, GetBytes("dest"));
        Assert.Equal(":2", _c.Call("BITOP", "AND", "dest", "a", "b"));
        Assert.Equal(new byte[] { 0x0f, 0x00 }, GetBytes("dest"));
        Assert.Equal(":0", _c.Call("BITOP", "AND", "dest", "nokey1", "nokey2"));
        Assert.Equal(":0", _c.Call("EXISTS", "dest"));
        Assert.Equal("-ERR BITOP NOT must be called with a single source key.", _c.Call("BITOP", "NOT", "dest", "a", "b"));
        Assert.Equal("-ERR syntax error", _c.Call("BITOP", "NAND", "dest", "a", "b"));
    }

    [Fact]
    public void BitOpRedis82Operators()
    {
        SetBytes("x", 0b1111_0000);
        SetBytes("y1", 0b1100_1100);
        SetBytes("y2", 0b0000_0011);
        Assert.Equal(":1", _c.Call("BITOP", "DIFF", "d", "x", "y1", "y2"));
        Assert.Equal(new byte[] { 0b0011_0000 }, GetBytes("d"));
        Assert.Equal(":1", _c.Call("BITOP", "DIFF1", "d", "x", "y1", "y2"));
        Assert.Equal(new byte[] { 0b0000_1111 }, GetBytes("d"));
        Assert.Equal(":1", _c.Call("BITOP", "ANDOR", "d", "x", "y1", "y2"));
        Assert.Equal(new byte[] { 0b1100_0000 }, GetBytes("d"));
        Assert.Equal(":1", _c.Call("BITOP", "ONE", "d", "x", "y1", "y2"));
        Assert.Equal(new byte[] { 0b0011_1111 }, GetBytes("d"));
        Assert.Equal(":1", _c.Call("BITOP", "ONE", "d", "x"));
        Assert.Equal(new byte[] { 0b1111_0000 }, GetBytes("d"));
        Assert.Equal("-ERR BITOP DIFF must be called with at least two source keys.", _c.Call("BITOP", "DIFF", "d", "x"));
        Assert.Equal("-ERR BITOP ANDOR must be called with at least two source keys.", _c.Call("BITOP", "andor", "d", "x"));
    }

    [Fact]
    public void BitField()
    {
        Assert.Equal("[:1, :0]", _c.Call("BITFIELD", "mykey", "INCRBY", "i5", "100", "1", "GET", "u4", "0"));
        Assert.Equal("[:1, :1]", _c.Call("BITFIELD", "mykey2", "incrby", "u2", "100", "1", "OVERFLOW", "SAT", "incrby", "u2", "102", "1"));
        Assert.Equal("[:2, :2]", _c.Call("BITFIELD", "mykey2", "incrby", "u2", "100", "1", "OVERFLOW", "SAT", "incrby", "u2", "102", "1"));
        Assert.Equal("[:3, :3]", _c.Call("BITFIELD", "mykey2", "incrby", "u2", "100", "1", "OVERFLOW", "SAT", "incrby", "u2", "102", "1"));
        Assert.Equal("[:0, :3]", _c.Call("BITFIELD", "mykey2", "incrby", "u2", "100", "1", "OVERFLOW", "SAT", "incrby", "u2", "102", "1"));
        Assert.Equal("[(nil)]", _c.Call("BITFIELD", "mykey2", "OVERFLOW", "FAIL", "incrby", "u2", "102", "1"));

        Assert.Equal("[:0]", _c.Call("BITFIELD", "bf", "SET", "i8", "0", "-100"));
        Assert.Equal("[:-100]", _c.Call("BITFIELD", "bf", "GET", "i8", "0"));
        Assert.Equal("[:156]", _c.Call("BITFIELD", "bf", "GET", "u8", "0"));
        Assert.Equal("[:-100, :127]", _c.Call("BITFIELD", "bf", "OVERFLOW", "SAT", "SET", "i8", "0", "1000", "GET", "i8", "0"));
        Assert.Equal("[:-128, :-128]", _c.Call("BITFIELD", "bf", "OVERFLOW", "WRAP", "INCRBY", "i8", "0", "1", "GET", "i8", "0"));
        // #offset form
        Assert.Equal("[:0, :0]", _c.Call("BITFIELD", "h", "SET", "u8", "#1", "200", "SET", "u8", "#0", "100"));
        Assert.Equal(new byte[] { 100, 200 }, GetBytes("h"));
        Assert.Equal("[:200]", _c.Call("BITFIELD_RO", "h", "GET", "u8", "#1"));
        Assert.Equal("[:0]", _c.Call("BITFIELD", "nokey", "GET", "u8", "0"));
        Assert.Equal(":0", _c.Call("EXISTS", "nokey"));
        Assert.Equal("[]", _c.Call("BITFIELD", "nokey"));
        // i64 / u63
        Assert.Equal("[:0, :-1]", _c.Call("BITFIELD", "big", "SET", "i64", "0", "-1", "GET", "i64", "0"));
        Assert.Equal("[:9223372036854775807]", _c.Call("BITFIELD", "big", "GET", "u63", "0"));
    }

    [Fact]
    public void BitFieldWrapAndErrors()
    {
        Assert.Equal("[:127]", _c.Call("BITFIELD", "w", "INCRBY", "i8", "0", "127"));
        Assert.Equal("[:-128]", _c.Call("BITFIELD", "w", "INCRBY", "i8", "0", "1"));
        Assert.Equal("[:-128]", _c.Call("BITFIELD", "w", "OVERFLOW", "SAT", "INCRBY", "i8", "0", "-1"));
        Assert.Equal("[(nil)]", _c.Call("BITFIELD", "w", "OVERFLOW", "FAIL", "INCRBY", "i8", "0", "-1"));
        Assert.Equal("[:255]", _c.Call("BITFIELD", "u", "INCRBY", "u8", "0", "-1"));
        Assert.Equal("[:0]", _c.Call("BITFIELD", "u", "INCRBY", "u8", "0", "1"));

        Assert.Equal("-ERR Invalid bitfield type. Use something like i16 u8. Note that u64 is not supported but i64 is.", _c.Call("BITFIELD", "k", "GET", "u64", "0"));
        Assert.Equal("-ERR Invalid bitfield type. Use something like i16 u8. Note that u64 is not supported but i64 is.", _c.Call("BITFIELD", "k", "GET", "x8", "0"));
        Assert.Equal("-ERR Invalid bitfield type. Use something like i16 u8. Note that u64 is not supported but i64 is.", _c.Call("BITFIELD", "k", "GET", "i65", "0"));
        Assert.Equal("-ERR bit offset is not an integer or out of range", _c.Call("BITFIELD", "k", "GET", "u8", "-1"));
        Assert.Equal("-ERR Invalid OVERFLOW type specified", _c.Call("BITFIELD", "k", "OVERFLOW", "FOO"));
        Assert.Equal("-ERR syntax error", _c.Call("BITFIELD", "k", "FOO"));
        Assert.Equal("-ERR syntax error", _c.Call("BITFIELD", "k", "GET", "u8"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("BITFIELD", "k", "SET", "u8", "0", "x"));
        Assert.Equal("-ERR BITFIELD_RO only supports the GET subcommand", _c.Call("BITFIELD_RO", "k", "SET", "u8", "0", "1"));
    }

    [Fact]
    public void KeyspaceNotifications()
    {
        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("SUBSCRIBE", "__keyevent@0__:setbit");
        Assert.Equal(":0", _c.Call("SETBIT", "k", "1", "1"));
        Assert.Equal("[message, __keyevent@0__:setbit, k]", sub.Read());
        _c.Call("BITFIELD", "k", "SET", "u8", "8", "1");
        Assert.Equal("[message, __keyevent@0__:setbit, k]", sub.Read());
    }
}
