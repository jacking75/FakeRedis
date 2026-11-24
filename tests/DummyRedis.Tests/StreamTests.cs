using System.Text.RegularExpressions;

namespace DummyRedis.Tests;

public class StreamTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public StreamTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private void WaitBlocked(int n)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_srv.Server.BlockedClientCount < n)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("client did not block");
            Thread.Sleep(10);
        }
    }

    private void Fill(string key, int n, int startMs = 1)
    {
        for (int i = 0; i < n; i++) _c.Call("XADD", key, $"{startMs + i}-0", "f", $"v{startMs + i}");
    }

    // ---------------------------------------------------------------- XADD

    [Fact]
    public void XAddIds()
    {
        Assert.Equal("1-1", _c.Call("XADD", "s", "1-1", "a", "1"));
        Assert.Equal("-ERR The ID specified in XADD is equal or smaller than the target stream top item", _c.Call("XADD", "s", "1-1", "b", "2"));
        Assert.Equal("-ERR The ID specified in XADD is equal or smaller than the target stream top item", _c.Call("XADD", "s", "0-5", "b", "2"));
        Assert.Equal("1-2", _c.Call("XADD", "s", "1-*", "b", "2"));
        Assert.Equal("2-0", _c.Call("XADD", "s", "2-*", "c", "3"));
        Assert.Equal("5-0", _c.Call("XADD", "s", "5", "d", "4"));
        Assert.Equal("-ERR The ID specified in XADD is equal or smaller than the target stream top item", _c.Call("XADD", "s", "4-*", "b", "2"));
        var auto = _c.Call("XADD", "s", "*", "e", "5");
        Assert.Matches(@"^\d{13}-0$", auto);
        Assert.Equal(":5", _c.Call("XLEN", "s"));
        Assert.Equal("-ERR The ID specified in XADD must be greater than 0-0", _c.Call("XADD", "s2", "0-0", "x", "y"));
        Assert.Equal(":0", _c.Call("EXISTS", "s2"));
        Assert.Equal("0-1", _c.Call("XADD", "s3", "0-*", "f", "v"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XADD", "s", "abc", "f", "v"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XADD", "s", "1-x", "f", "v"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XADD", "s", "-", "f", "v"));
        Assert.Equal("-ERR wrong number of arguments for 'xadd' command", _c.Call("XADD", "s", "*", "f", "v", "g"));
        Assert.Equal("(nil)", _c.Call("XADD", "nokey", "NOMKSTREAM", "*", "f", "v"));
        Assert.Equal(":0", _c.Call("EXISTS", "nokey"));
        Assert.Equal("+stream", _c.Call("TYPE", "s"));
        Assert.Equal("18446744073709551615-18446744073709551615", _c.Call("XADD", "s4", "18446744073709551615-18446744073709551615", "f", "v"));
        Assert.Equal("-ERR The stream has exhausted the last possible ID, unable to add more items", _c.Call("XADD", "s4", "*", "f", "v"));
        Assert.Equal(":0", _c.Call("XLEN", "nokey"));
        _c.Call("SET", "str", "x");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("XADD", "str", "*", "f", "v"));
    }

    [Fact]
    public void XAddTrimming()
    {
        Fill("s", 5);
        Assert.Equal("6-0", _c.Call("XADD", "s", "MAXLEN", "2", "6-0", "f", "v"));
        Assert.Equal(":2", _c.Call("XLEN", "s"));
        Assert.Equal("7-0", _c.Call("XADD", "s", "MAXLEN", "=", "1", "7-0", "f", "v"));
        Assert.Equal("[[7-0, [f, v]]]", _c.Call("XRANGE", "s", "-", "+"));
        Fill("m", 5);
        Assert.Equal("6-0", _c.Call("XADD", "m", "MINID", "4", "6-0", "f", "v"));
        Assert.Equal("[[4-0, [f, v4]], [5-0, [f, v5]], [6-0, [f, v]]]", _c.Call("XRANGE", "m", "-", "+"));

        Assert.Equal("-ERR syntax error, LIMIT cannot be used without the special ~ option", _c.Call("XADD", "s", "MAXLEN", "1", "LIMIT", "10", "*", "f", "v"));
        Assert.Equal("-ERR The MAXLEN argument must be >= 0.", _c.Call("XADD", "s", "MAXLEN", "-1", "*", "f", "v"));
        Assert.Equal("-ERR The LIMIT argument must be >= 0.", _c.Call("XADD", "s", "MAXLEN", "~", "1", "LIMIT", "-1", "*", "f", "v"));
        Assert.Equal("-ERR syntax error, MAXLEN and MINID options at the same time are not compatible", _c.Call("XADD", "s", "MAXLEN", "1", "MINID", "1", "*", "f", "v"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("XADD", "s", "MAXLEN", "x", "*", "f", "v"));
    }

    [Fact]
    public void ApproximateTrimmingRemovesWholeNodes()
    {
        for (int i = 1; i <= 150; i++) _c.Call("XADD", "big", $"{i}-0", "f", "v");
        Assert.Equal("151-0", _c.Call("XADD", "big", "MAXLEN", "~", "60", "151-0", "f", "v"));
        Assert.Equal(":151", _c.Call("XLEN", "big"));
        Assert.Equal("152-0", _c.Call("XADD", "big", "MAXLEN", "~", "50", "152-0", "f", "v"));
        Assert.Equal(":52", _c.Call("XLEN", "big"));
        Assert.Equal(":0", _c.Call("XTRIM", "big", "MAXLEN", "~", "10"));
        Assert.Equal(":42", _c.Call("XTRIM", "big", "MAXLEN", "10"));
        // LIMIT smaller than a node prevents approximate trimming
        for (int i = 200; i < 400; i++) _c.Call("XADD", "big", $"{i}-0", "f", "v");
        Assert.Equal(":0", _c.Call("XTRIM", "big", "MAXLEN", "~", "0", "LIMIT", "50"));
        Assert.Equal(":200", _c.Call("XTRIM", "big", "MAXLEN", "~", "0", "LIMIT", "200"));
    }

    [Fact]
    public void XTrim()
    {
        Fill("s", 10);
        Assert.Equal(":5", _c.Call("XTRIM", "s", "MAXLEN", "5"));
        Assert.Equal(":2", _c.Call("XTRIM", "s", "MINID", "=", "8"));
        Assert.Equal(":0", _c.Call("XTRIM", "s", "MINID", "8"));
        Assert.Equal(":0", _c.Call("XTRIM", "nokey", "MAXLEN", "5"));
        Assert.Equal("-ERR syntax error", _c.Call("XTRIM", "s", "FOO", "5"));
        Assert.Equal("-ERR syntax error, LIMIT cannot be used without specifying a trimming strategy", _c.Call("XTRIM", "s", "LIMIT", "5"));
        Assert.Equal("-ERR syntax error, XTRIM must be called with a trimming strategy", _c.Call("XTRIM", "s", "ACKED", "KEEPREF"));
        Assert.Equal("-ERR syntax error, LIMIT cannot be used without the special ~ option", _c.Call("XTRIM", "s", "MAXLEN", "1", "LIMIT", "5"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XTRIM", "s", "MINID", "+"));
        Assert.Equal("-ERR wrong number of arguments for 'xtrim' command", _c.Call("XTRIM", "s", "MAXLEN"));
    }

    // ---------------------------------------------------------------- XRANGE / XDEL

    [Fact]
    public void XRangeAndXRevRange()
    {
        _c.Call("XADD", "s", "1-1", "a", "1");
        _c.Call("XADD", "s", "1-2", "b", "2");
        _c.Call("XADD", "s", "2-0", "c", "3");
        Assert.Equal("[[1-1, [a, 1]], [1-2, [b, 2]], [2-0, [c, 3]]]", _c.Call("XRANGE", "s", "-", "+"));
        Assert.Equal("[[1-2, [b, 2]], [2-0, [c, 3]]]", _c.Call("XRANGE", "s", "(1-1", "+"));
        Assert.Equal("[[1-1, [a, 1]], [1-2, [b, 2]]]", _c.Call("XRANGE", "s", "-", "(2-0"));
        Assert.Equal("[[1-1, [a, 1]], [1-2, [b, 2]]]", _c.Call("XRANGE", "s", "1", "1"));
        Assert.Equal("[[1-1, [a, 1]]]", _c.Call("XRANGE", "s", "-", "+", "COUNT", "1"));
        Assert.Equal("(nilarray)", _c.Call("XRANGE", "s", "-", "+", "COUNT", "0"));
        Assert.Equal("(nilarray)", _c.Call("XRANGE", "s", "-", "+", "COUNT", "-5"));
        Assert.Equal("[]", _c.Call("XRANGE", "s", "3", "+"));
        Assert.Equal("[]", _c.Call("XRANGE", "s", "+", "-"));
        Assert.Equal("[[2-0, [c, 3]]]", _c.Call("XREVRANGE", "s", "+", "-", "COUNT", "1"));
        Assert.Equal("[[2-0, [c, 3]], [1-2, [b, 2]], [1-1, [a, 1]]]", _c.Call("XREVRANGE", "s", "+", "-"));
        Assert.Equal("[[1-2, [b, 2]]]", _c.Call("XREVRANGE", "s", "(2-0", "(1-1"));
        Assert.Equal("[]", _c.Call("XRANGE", "nokey", "-", "+"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XRANGE", "s", "(-", "+"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XRANGE", "s", "foo", "+"));
        Assert.Equal("-ERR invalid end ID for the interval", _c.Call("XRANGE", "s", "-", "(0-0"));
        Assert.Equal("-ERR invalid start ID for the interval", _c.Call("XRANGE", "s", "(18446744073709551615-18446744073709551615", "+"));
        Assert.Equal("-ERR syntax error", _c.Call("XRANGE", "s", "-", "+", "FOO"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("XRANGE", "s", "-", "+", "COUNT", "x"));
    }

    [Fact]
    public void XDelAndInfo()
    {
        Fill("s", 3);
        Assert.Equal(":1", _c.Call("XDEL", "s", "2-0", "9-0"));
        Assert.Equal(":0", _c.Call("XDEL", "s", "2-0"));
        Assert.Equal(":0", _c.Call("XDEL", "nokey", "2-0"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XDEL", "s", "x"));
        Assert.Equal(":2", _c.Call("XLEN", "s"));
        Assert.Equal("[length, :2, radix-tree-keys, :1, radix-tree-nodes, :2, last-generated-id, 3-0, max-deleted-entry-id, 2-0, entries-added, :3, recorded-first-entry-id, 1-0, groups, :0, first-entry, [1-0, [f, v1]], last-entry, [3-0, [f, v3]]]",
            _c.Call("XINFO", "STREAM", "s"));
        Assert.Equal(":2", _c.Call("XDEL", "s", "1-0", "3-0"));
        Assert.Equal(":1", _c.Call("EXISTS", "s"));
        _c.Call("HELLO", "3");
        Assert.Equal("{length: :0, radix-tree-keys: :0, radix-tree-nodes: :1, last-generated-id: 3-0, max-deleted-entry-id: 3-0, entries-added: :3, recorded-first-entry-id: 0-0, groups: :0, first-entry: (null), last-entry: (null)}",
            _c.Call("XINFO", "STREAM", "s"));
    }

    // ---------------------------------------------------------------- XREAD

    [Fact]
    public void XReadBasics()
    {
        Fill("s1", 2);
        Fill("s2", 1, 10);
        Assert.Equal("[[s1, [[1-0, [f, v1]], [2-0, [f, v2]]]], [s2, [[10-0, [f, v10]]]]]", _c.Call("XREAD", "STREAMS", "s1", "s2", "0", "0"));
        Assert.Equal("[[s1, [[1-0, [f, v1]]]], [s2, [[10-0, [f, v10]]]]]", _c.Call("XREAD", "COUNT", "1", "STREAMS", "s1", "s2", "0", "0"));
        Assert.Equal("[[s1, [[2-0, [f, v2]]]]]", _c.Call("XREAD", "STREAMS", "s1", "s2", "1-0", "10-0"));
        Assert.Equal("(nilarray)", _c.Call("XREAD", "STREAMS", "s1", "$"));
        Assert.Equal("(nilarray)", _c.Call("XREAD", "STREAMS", "nokey", "0"));
        Assert.Equal("[[s1, [[2-0, [f, v2]]]]]", _c.Call("XREAD", "STREAMS", "s1", "+"));
        Assert.Equal("(nilarray)", _c.Call("XREAD", "STREAMS", "nokey", "+"));
        _c.Call("HELLO", "3");
        Assert.Equal("{s1: [[2-0, [f, v2]]]}", _c.Call("XREAD", "STREAMS", "s1", "1-0"));
        Assert.Equal("(null)", _c.Call("XREAD", "STREAMS", "s1", "2-0"));
    }

    [Fact]
    public void XReadErrors()
    {
        Fill("s", 1);
        Assert.Equal("-ERR Unbalanced 'xread' list of streams: for each stream key an ID or '$' must be specified.", _c.Call("XREAD", "STREAMS", "s", "s2", "0"));
        Assert.Equal("-ERR syntax error", _c.Call("XREAD", "COUNT", "1", "s", "0"));
        Assert.Equal("-ERR The GROUP option is only supported by XREADGROUP. You called XREAD instead.", _c.Call("XREAD", "GROUP", "g", "c", "STREAMS", "s", "0"));
        Assert.Equal("-ERR The NOACK option is only supported by XREADGROUP. You called XREAD instead.", _c.Call("XREAD", "NOACK", "STREAMS", "s", "0"));
        Assert.Equal("-ERR The > ID can be specified only when calling XREADGROUP using the GROUP <group> <consumer> option.", _c.Call("XREAD", "STREAMS", "s", ">"));
        Assert.Equal("-ERR timeout is not an integer or out of range", _c.Call("XREAD", "BLOCK", "x", "STREAMS", "s", "0"));
        Assert.Equal("-ERR timeout is negative", _c.Call("XREAD", "BLOCK", "-1", "STREAMS", "s", "0"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XREAD", "STREAMS", "s", "-"));
        _c.Call("SET", "str", "x");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("XREAD", "STREAMS", "str", "0"));
    }

    [Fact]
    public void XReadBlocking()
    {
        Fill("s", 2);
        using var c2 = _srv.Client();
        c2.SendOnly("XREAD", "BLOCK", "0", "STREAMS", "s", "$");
        WaitBlocked(1);
        _c.Call("XADD", "s", "10-0", "new", "entry");
        Assert.Equal("[[s, [[10-0, [new, entry]]]]]", c2.Read());

        // blocking on a key that does not exist yet
        c2.SendOnly("XREAD", "BLOCK", "0", "STREAMS", "nokey", "$");
        WaitBlocked(1);
        _c.Call("XADD", "nokey", "5-0", "a", "b");
        Assert.Equal("[[nokey, [[5-0, [a, b]]]]]", c2.Read());

        // modifications that do not add entries do not wake the client with data
        c2.SendOnly("XREAD", "BLOCK", "0", "STREAMS", "s", "$");
        WaitBlocked(1);
        _c.Call("XDEL", "s", "1-0");
        Thread.Sleep(50);
        Assert.Equal(1, _srv.Server.BlockedClientCount);
        _c.Call("XADD", "s", "11-0", "x", "y");
        Assert.Equal("[[s, [[11-0, [x, y]]]]]", c2.Read());

        // timeout
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("(nilarray)", c2.Call("XREAD", "BLOCK", "100", "STREAMS", "s", "$"));
        Assert.True(sw.ElapsedMilliseconds >= 90);

        // served synchronously when data is available
        Assert.Equal("[[s, [[11-0, [x, y]]]]]", c2.Call("XREAD", "BLOCK", "0", "STREAMS", "s", "10-0"));

        // inside MULTI blocking behaves like a timeout
        _c.Call("MULTI");
        _c.Call("XREAD", "BLOCK", "0", "STREAMS", "s", "$");
        Assert.Equal("[(nilarray)]", _c.Call("EXEC"));
    }

    [Fact]
    public void XReadBlockingResp3()
    {
        using var c2 = _srv.Client();
        c2.Call("HELLO", "3");
        c2.SendOnly("XREAD", "BLOCK", "0", "STREAMS", "s", "$");
        WaitBlocked(1);
        _c.Call("XADD", "s", "1-0", "f", "v");
        Assert.Equal("{s: [[1-0, [f, v]]]}", c2.Read());
        Assert.Equal("(null)", c2.Call("XREAD", "BLOCK", "50", "STREAMS", "s", "$"));
    }

    // ---------------------------------------------------------------- consumer groups

    [Fact]
    public void ConsumerGroupFlow()
    {
        Fill("s", 3);
        Assert.Equal("+OK", _c.Call("XGROUP", "CREATE", "s", "g", "0"));
        Assert.Equal("-BUSYGROUP Consumer Group name already exists", _c.Call("XGROUP", "CREATE", "s", "g", "0"));
        Assert.Equal("[[s, [[1-0, [f, v1]]]]]", _c.Call("XREADGROUP", "GROUP", "g", "alice", "COUNT", "1", "STREAMS", "s", ">"));
        Assert.Equal("[[s, [[2-0, [f, v2]], [3-0, [f, v3]]]]]", _c.Call("XREADGROUP", "GROUP", "g", "bob", "STREAMS", "s", ">"));
        Assert.Equal("(nilarray)", _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", ">"));
        // history
        Assert.Equal("[[s, [[1-0, [f, v1]]]]]", _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", "0"));
        Assert.Equal("[[s, []]]", _c.Call("XREADGROUP", "GROUP", "g", "carol", "STREAMS", "s", "0"));
        Assert.Equal("[[s, [[3-0, [f, v3]]]]]", _c.Call("XREADGROUP", "GROUP", "g", "bob", "STREAMS", "s", "2-0"));

        Assert.Equal("[:3, 1-0, 3-0, [[alice, 1], [bob, 2]]]", _c.Call("XPENDING", "s", "g"));
        var ext = _c.Call("XPENDING", "s", "g", "-", "+", "10");
        Assert.Matches(@"^\[\[1-0, alice, :\d+, :2\], \[2-0, bob, :\d+, :1\], \[3-0, bob, :\d+, :2\]\]$", ext);
        Assert.Matches(@"^\[\[2-0, bob, :\d+, :1\]\]$", _c.Call("XPENDING", "s", "g", "-", "+", "1", "bob"));
        Assert.Matches(@"^\[\[3-0, bob, :\d+, :2\]\]$", _c.Call("XPENDING", "s", "g", "(2-0", "+", "10"));
        Assert.Equal("[]", _c.Call("XPENDING", "s", "g", "IDLE", "100000", "-", "+", "10"));
        Assert.Equal("[]", _c.Call("XPENDING", "s", "g", "-", "+", "10", "nobody"));

        Assert.Equal(":1", _c.Call("XACK", "s", "g", "1-0"));
        Assert.Equal(":0", _c.Call("XACK", "s", "g", "1-0"));
        Assert.Equal(":0", _c.Call("XACK", "s", "nogroup", "1-0"));
        Assert.Equal(":0", _c.Call("XACK", "nokey", "g", "1-0"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XACK", "s", "g", "x"));
        Assert.Equal(":2", _c.Call("XACK", "s", "g", "2-0", "3-0", "4-0"));
        Assert.Equal("[:0, (nil), (nil), (nilarray)]", _c.Call("XPENDING", "s", "g"));

        // new entries after the last delivered id
        _c.Call("XADD", "s", "4-0", "f", "v4");
        Assert.Equal("[[s, [[4-0, [f, v4]]]]]", _c.Call("XREADGROUP", "GROUP", "g", "alice", "NOACK", "STREAMS", "s", ">"));
        Assert.Equal("[:0, (nil), (nil), (nilarray)]", _c.Call("XPENDING", "s", "g"));
    }

    [Fact]
    public void ConsumerGroupErrors()
    {
        Fill("s", 1);
        _c.Call("XGROUP", "CREATE", "s", "g", "$");
        Assert.Equal("-NOGROUP No such key 's' or consumer group 'nog' in XREADGROUP with GROUP option", _c.Call("XREADGROUP", "GROUP", "nog", "alice", "STREAMS", "s", ">"));
        Assert.Equal("-NOGROUP No such key 'nokey' or consumer group 'g' in XREADGROUP with GROUP option", _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "nokey", ">"));
        Assert.Equal("-ERR The $ ID is meaningless in the context of XREADGROUP: you want to read the history of this consumer by specifying a proper ID, or use the > ID to get new messages. The $ ID would just return an empty result set.",
            _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", "$"));
        Assert.Equal("-ERR The + ID is meaningless in the context of XREADGROUP: you want to read the history of this consumer by specifying a proper ID, or use the > ID to get new messages. The + ID would just return an empty result set.",
            _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", "+"));
        Assert.Equal("-ERR Missing GROUP option for XREADGROUP", _c.Call("XREADGROUP", "COUNT", "1", "NOACK", "STREAMS", "s", ">"));
        Assert.Equal("-ERR Unbalanced 'xreadgroup' list of streams: for each stream key an ID or '>' must be specified.", _c.Call("XREADGROUP", "GROUP", "g", "a", "STREAMS", "s", "s2", ">"));
        Assert.Equal("-NOGROUP No such key 'nokey' or consumer group 'g'", _c.Call("XPENDING", "nokey", "g"));
        Assert.Equal("-ERR syntax error", _c.Call("XPENDING", "s", "g", "-", "+"));
        Assert.Equal("-ERR The XGROUP subcommand requires the key to exist. Note that for CREATE you may want to use the MKSTREAM option to create an empty stream automatically.",
            _c.Call("XGROUP", "CREATE", "nokey", "g", "$"));
        Assert.Equal("-NOGROUP No such consumer group 'nog' for key name 's'", _c.Call("XGROUP", "SETID", "s", "nog", "0"));
        Assert.Equal("-NOGROUP No such consumer group 'nog' for key name 's'", _c.Call("XGROUP", "CREATECONSUMER", "s", "nog", "c"));
        Assert.Equal("-ERR value for ENTRIESREAD must be positive or -1", _c.Call("XGROUP", "CREATE", "s", "g2", "0", "ENTRIESREAD", "-5"));
        Assert.Equal("-ERR unknown subcommand or wrong number of arguments for 'CREATE'. Try XGROUP HELP.", _c.Call("XGROUP", "CREATE", "s", "g2", "0", "FOO"));
        Assert.Equal("-ERR unknown subcommand 'FOO'. Try XGROUP HELP.", _c.Call("XGROUP", "FOO"));
        Assert.Equal("-ERR wrong number of arguments for 'xgroup|destroy' command", _c.Call("XGROUP", "DESTROY", "s"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XGROUP", "CREATE", "s", "g3", "zz"));
    }

    [Fact]
    public void XGroupManagement()
    {
        Assert.Equal("+OK", _c.Call("XGROUP", "CREATE", "s", "g", "$", "MKSTREAM"));
        Assert.Equal(":0", _c.Call("XLEN", "s"));
        Assert.Equal("+stream", _c.Call("TYPE", "s"));
        Assert.Equal(":1", _c.Call("XGROUP", "CREATECONSUMER", "s", "g", "c1"));
        Assert.Equal(":0", _c.Call("XGROUP", "CREATECONSUMER", "s", "g", "c1"));
        Fill("s", 3);
        _c.Call("XREADGROUP", "GROUP", "g", "c2", "STREAMS", "s", ">");
        Assert.Equal(":0", _c.Call("XGROUP", "DELCONSUMER", "s", "g", "c1"));
        Assert.Equal(":0", _c.Call("XGROUP", "DELCONSUMER", "s", "g", "nobody"));
        Assert.Equal(":3", _c.Call("XGROUP", "DELCONSUMER", "s", "g", "c2"));
        Assert.Equal("[:0, (nil), (nil), (nilarray)]", _c.Call("XPENDING", "s", "g"));
        Assert.Equal("+OK", _c.Call("XGROUP", "SETID", "s", "g", "1-0"));
        Assert.Equal("[[name, g, consumers, :0, pending, :0, last-delivered-id, 1-0, entries-read, (nil), lag, :2]]",
            _c.Call("XINFO", "GROUPS", "s"));
        Assert.Equal("+OK", _c.Call("XGROUP", "SETID", "s", "g", "$", "ENTRIESREAD", "3"));
        Assert.Equal("[[name, g, consumers, :0, pending, :0, last-delivered-id, 3-0, entries-read, :3, lag, :0]]", _c.Call("XINFO", "GROUPS", "s"));
        Assert.Equal(":1", _c.Call("XGROUP", "DESTROY", "s", "g"));
        Assert.Equal(":0", _c.Call("XGROUP", "DESTROY", "s", "g"));
        Assert.Equal("[]", _c.Call("XINFO", "GROUPS", "s"));
        var help = _c.Call("XGROUP", "HELP");
        Assert.StartsWith("[+XGROUP <subcommand> [<arg> [value] [opt] ...]. Subcommands are:, +CREATE <key> <groupname> <id|$> [option]", help);
        Assert.EndsWith("+HELP, +    Print this help.]", help);
        Assert.StartsWith("[+XINFO <subcommand>", _c.Call("XINFO", "HELP"));
    }

    [Fact]
    public void XInfoGroupsConsumersAndLag()
    {
        Fill("s", 2);
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("HELLO", "3");
        Assert.Equal("[{name: g, consumers: :0, pending: :0, last-delivered-id: 0-0, entries-read: (null), lag: :2}]", _c.Call("XINFO", "GROUPS", "s"));
        _c.Call("XREADGROUP", "GROUP", "g", "alice", "COUNT", "1", "STREAMS", "s", ">");
        Assert.Equal("[{name: g, consumers: :1, pending: :1, last-delivered-id: 1-0, entries-read: :1, lag: :1}]", _c.Call("XINFO", "GROUPS", "s"));
        _c.Call("XREADGROUP", "GROUP", "g", "alice", "COUNT", "1", "STREAMS", "s", ">");
        Assert.Equal("[{name: g, consumers: :1, pending: :2, last-delivered-id: 2-0, entries-read: :2, lag: :0}]", _c.Call("XINFO", "GROUPS", "s"));
        _c.Call("XGROUP", "CREATECONSUMER", "s", "g", "bob");
        Assert.Matches(@"^\[\{name: alice, pending: :2, idle: :\d+, inactive: :\d+\}, \{name: bob, pending: :0, idle: :\d+, inactive: :-1\}\]$", _c.Call("XINFO", "CONSUMERS", "s", "g"));
        Assert.Equal("-NOGROUP No such consumer group 'nog' for key name 's'", _c.Call("XINFO", "CONSUMERS", "s", "nog"));
        Assert.Equal("-ERR no such key", _c.Call("XINFO", "STREAM", "nokey"));
        Assert.Equal("-ERR no such key", _c.Call("XINFO", "GROUPS", "nokey"));
        Assert.Equal("-ERR syntax error", _c.Call("XINFO", "STREAM", "s", "FULL", "COUNT"));
        Assert.Equal("-ERR syntax error", _c.Call("XINFO", "STREAM", "s", "FOO"));

        var full = _c.Call("XINFO", "STREAM", "s", "FULL");
        Assert.Matches(new Regex(@"^\{length: :2, radix-tree-keys: :1, radix-tree-nodes: :2, last-generated-id: 2-0, max-deleted-entry-id: 0-0, entries-added: :2, recorded-first-entry-id: 1-0, entries: \[\[1-0, \[f, v1\]\], \[2-0, \[f, v2\]\]\], groups: \[\{name: g, last-delivered-id: 2-0, entries-read: :2, lag: :0, pel-count: :2, pending: \[\[1-0, alice, :\d+, :1\], \[2-0, alice, :\d+, :1\]\], consumers: \[\{name: alice, seen-time: :\d+, active-time: :\d+, pel-count: :2, pending: \[\[1-0, :\d+, :1\], \[2-0, :\d+, :1\]\]\}, \{name: bob, seen-time: :\d+, active-time: :-1, pel-count: :0, pending: \[\]\}\]\}\]\}$"), full);
        var limited = _c.Call("XINFO", "STREAM", "s", "FULL", "COUNT", "1");
        Assert.Contains("entries: [[1-0, [f, v1]]], groups", limited);
    }

    [Fact]
    public void LagWithXDelsMatchesRedis()
    {
        _c.Call("HELLO", "3");
        Fill("x", 5);
        _c.Call("XDEL", "x", "3-0");
        _c.Call("XGROUP", "CREATE", "x", "g1", "0");
        _c.Call("XGROUP", "CREATE", "x", "g2", "0");
        string G(string name, string lastId, string er, string lag) => $"name: {name}, last-delivered-id: {lastId}, entries-read: {er}, lag: {lag}";
        Assert.Contains(G("g1", "0-0", "(null)", "(null)"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XREADGROUP", "GROUP", "g1", "c11", "COUNT", "1", "STREAMS", "x", ">");
        Assert.Contains(G("g1", "1-0", "(null)", "(null)"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XREADGROUP", "GROUP", "g1", "c11", "COUNT", "1", "STREAMS", "x", ">");
        Assert.Contains(G("g1", "2-0", "(null)", "(null)"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XREADGROUP", "GROUP", "g1", "c11", "COUNT", "1", "STREAMS", "x", ">");
        Assert.Contains(G("g1", "4-0", "(null)", "(null)"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XREADGROUP", "GROUP", "g1", "c11", "COUNT", "1", "STREAMS", "x", ">");
        Assert.Contains(G("g1", "5-0", ":5", ":0"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XADD", "x", "6-0", "f", "v");
        Assert.Contains(G("g1", "5-0", ":5", ":1"), _c.Call("XINFO", "STREAM", "x", "FULL"));
        _c.Call("XTRIM", "x", "MINID", "=", "3-0");
        var full = _c.Call("XINFO", "STREAM", "x", "FULL");
        Assert.Contains(G("g1", "5-0", ":5", ":1"), full);
        Assert.Contains(G("g2", "0-0", "(null)", ":3"), full);
        _c.Call("XTRIM", "x", "MINID", "=", "5-0");
        full = _c.Call("XINFO", "STREAM", "x", "FULL");
        Assert.Contains(G("g1", "5-0", ":5", ":1"), full);
        Assert.Contains(G("g2", "0-0", "(null)", ":2"), full);
    }

    [Fact]
    public void XReadGroupBlocking()
    {
        _c.Call("XGROUP", "CREATE", "s", "g", "$", "MKSTREAM");
        using var c2 = _srv.Client();
        c2.SendOnly("XREADGROUP", "GROUP", "g", "alice", "BLOCK", "0", "STREAMS", "s", ">");
        WaitBlocked(1);
        _c.Call("XADD", "s", "1-0", "f", "v");
        Assert.Equal("[[s, [[1-0, [f, v]]]]]", c2.Read());
        Assert.Equal("[:1, 1-0, 1-0, [[alice, 1]]]", _c.Call("XPENDING", "s", "g"));

        // two consumers blocked: each new entry goes to one of them only
        using var c3 = _srv.Client();
        c2.SendOnly("XREADGROUP", "GROUP", "g", "alice", "BLOCK", "0", "STREAMS", "s", ">");
        c3.SendOnly("XREADGROUP", "GROUP", "g", "bob", "BLOCK", "0", "STREAMS", "s", ">");
        WaitBlocked(2);
        _c.Call("XADD", "s", "2-0", "f", "v2");
        _c.Call("XADD", "s", "3-0", "f", "v3");
        var r1 = c2.Read();
        var r2 = c3.Read();
        Assert.Contains("[[s, [[", r1);
        Assert.Contains("[[s, [[", r2);
        Assert.NotEqual(r1, r2);
        Assert.Equal(":3", _c.Call("XPENDING", "s", "g").Split(',')[0].TrimStart('['));

        // deleting the key while blocked -> NOGROUP
        c2.SendOnly("XREADGROUP", "GROUP", "g", "alice", "BLOCK", "0", "STREAMS", "s", ">");
        WaitBlocked(1);
        _c.Call("DEL", "s");
        Assert.Equal("-NOGROUP No such key 's' or consumer group 'g' in XREADGROUP with GROUP option", c2.Read());

        // timeout
        _c.Call("XGROUP", "CREATE", "s", "g", "$", "MKSTREAM");
        Assert.Equal("(nilarray)", c2.Call("XREADGROUP", "GROUP", "g", "alice", "BLOCK", "50", "STREAMS", "s", ">"));
    }

    // ---------------------------------------------------------------- claiming

    [Fact]
    public void XClaim()
    {
        Fill("s", 3);
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", ">");
        Assert.Equal("[[2-0, [f, v2]]]", _c.Call("XCLAIM", "s", "g", "carol", "0", "2-0"));
        Assert.Matches(@"^\[\[2-0, carol, :\d+, :2\]\]$", _c.Call("XPENDING", "s", "g", "2-0", "2-0", "1"));
        Assert.Equal("[2-0]", _c.Call("XCLAIM", "s", "g", "carol", "0", "2-0", "JUSTID"));
        Assert.Matches(@"^\[\[2-0, carol, :\d+, :2\]\]$", _c.Call("XPENDING", "s", "g", "2-0", "2-0", "1"));
        Assert.Equal("[]", _c.Call("XCLAIM", "s", "g", "carol", "3600000", "3-0"));
        Assert.Equal("[3-0]", _c.Call("XCLAIM", "s", "g", "carol", "0", "3-0", "RETRYCOUNT", "7", "JUSTID", "IDLE", "5000"));
        var p = _c.Call("XPENDING", "s", "g", "3-0", "3-0", "1");
        var m = Regex.Match(p, @"^\[\[3-0, carol, :(\d+), :7\]\]$");
        Assert.True(m.Success, p);
        Assert.InRange(long.Parse(m.Groups[1].Value), 5000, 6000);
        Assert.Equal("[]", _c.Call("XPENDING", "s", "g", "IDLE", "100000", "-", "+", "10"));
        Assert.Matches(@"^\[\[3-0, carol, :\d+, :7\]\]$", _c.Call("XPENDING", "s", "g", "IDLE", "4000", "-", "+", "10"));

        // deleted entries are removed from the PEL
        _c.Call("XDEL", "s", "1-0");
        Assert.Equal("[]", _c.Call("XCLAIM", "s", "g", "carol", "0", "1-0"));
        Assert.Equal(":2", _c.Call("XPENDING", "s", "g").Split(',')[0].TrimStart('['));

        // FORCE creates PEL entries
        _c.Call("XACK", "s", "g", "2-0");
        Assert.Equal("[2-0]", _c.Call("XCLAIM", "s", "g", "dave", "0", "2-0", "FORCE", "JUSTID"));
        Assert.Matches(@"^\[\[2-0, dave, :\d+, :1\]\]$", _c.Call("XPENDING", "s", "g", "2-0", "2-0", "1"));

        // LASTID advances the group
        Assert.Equal("[]", _c.Call("XCLAIM", "s", "g", "dave", "0", "9-0", "LASTID", "9-0"));
        Assert.Contains("last-delivered-id, 9-0", _c.Call("XINFO", "GROUPS", "s"));

        Assert.Equal("-NOGROUP No such key 'nokey' or consumer group 'g'", _c.Call("XCLAIM", "nokey", "g", "c", "0", "1-0"));
        Assert.Equal("-ERR Invalid min-idle-time argument for XCLAIM", _c.Call("XCLAIM", "s", "g", "c", "x", "1-0"));
        Assert.Equal("-ERR Unrecognized XCLAIM option 'FOO'", _c.Call("XCLAIM", "s", "g", "c", "0", "1-0", "FOO"));
        Assert.Equal("-ERR Invalid RETRYCOUNT option argument for XCLAIM", _c.Call("XCLAIM", "s", "g", "c", "0", "1-0", "RETRYCOUNT", "x"));
    }

    [Fact]
    public void XAutoClaim()
    {
        Fill("s", 5);
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("XREADGROUP", "GROUP", "g", "a", "STREAMS", "s", ">");
        _c.Call("XDEL", "s", "3-0");
        Assert.Equal("[3-0, [[1-0, [f, v1]], [2-0, [f, v2]]], []]", _c.Call("XAUTOCLAIM", "s", "g", "b", "0", "0-0", "COUNT", "2"));
        Assert.Equal("[5-0, [[4-0, [f, v4]]], [3-0]]", _c.Call("XAUTOCLAIM", "s", "g", "b", "0", "3-0", "COUNT", "2"));
        Assert.Equal("[0-0, [5-0], []]", _c.Call("XAUTOCLAIM", "s", "g", "b", "0", "5-0", "JUSTID"));
        Assert.Equal("[0-0, [], []]", _c.Call("XAUTOCLAIM", "s", "g", "c", "3600000", "-"));
        Assert.Equal("[0-0, [2-0, 4-0, 5-0], []]", _c.Call("XAUTOCLAIM", "s", "g", "c", "0", "(1-0", "JUSTID"));
        Assert.Matches(@"^\[\[1-0, b, :\d+, :2\], \[2-0, c, :\d+, :2\], \[4-0, c, :\d+, :2\], \[5-0, c, :\d+, :1\]\]$", _c.Call("XPENDING", "s", "g", "-", "+", "10"));
        Assert.Equal("-ERR COUNT must be > 0", _c.Call("XAUTOCLAIM", "s", "g", "c", "0", "0", "COUNT", "0"));
        Assert.Equal("-ERR syntax error", _c.Call("XAUTOCLAIM", "s", "g", "c", "0", "0", "FOO"));
        Assert.Equal("-ERR Invalid min-idle-time argument for XAUTOCLAIM", _c.Call("XAUTOCLAIM", "s", "g", "c", "x", "0"));
        Assert.Equal("-NOGROUP No such key 's' or consumer group 'nog'", _c.Call("XAUTOCLAIM", "s", "nog", "c", "0", "0"));
    }

    // ---------------------------------------------------------------- XSETID

    [Fact]
    public void XSetId()
    {
        Fill("s", 3);
        Assert.Equal("+OK", _c.Call("XSETID", "s", "5-0"));
        Assert.Equal("-ERR The ID specified in XADD is equal or smaller than the target stream top item", _c.Call("XADD", "s", "4-0", "f", "v"));
        Assert.Equal("-ERR The ID specified in XSETID is smaller than the target stream top item", _c.Call("XSETID", "s", "1-0"));
        Assert.Equal("-ERR no such key", _c.Call("XSETID", "nokey", "1-0"));
        Assert.Equal("-ERR The entries_added specified in XSETID is smaller than the target stream length", _c.Call("XSETID", "s", "9-0", "ENTRIESADDED", "1"));
        Assert.Equal("-ERR The ID specified in XSETID is smaller than the provided max_deleted_entry_id", _c.Call("XSETID", "s", "9-0", "MAXDELETEDID", "10-0"));
        Assert.Equal("-ERR entries_added must be positive", _c.Call("XSETID", "s", "9-0", "ENTRIESADDED", "-1"));
        Assert.Equal("-ERR syntax error", _c.Call("XSETID", "s", "9-0", "FOO"));
        Assert.Equal("+OK", _c.Call("XSETID", "s", "9-0", "ENTRIESADDED", "100", "MAXDELETEDID", "8-0"));
        var info = _c.Call("XINFO", "STREAM", "s");
        Assert.Contains("last-generated-id, 9-0, max-deleted-entry-id, 8-0, entries-added, :100", info);
        Assert.Equal("-ERR The ID specified in XSETID is smaller than current max_deleted_entry_id", _c.Call("XSETID", "s", "7-0"));
    }

    // ---------------------------------------------------------------- Redis 8.2

    [Fact]
    public void XDelExAndXAckDel()
    {
        Fill("s", 4);
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("XREADGROUP", "GROUP", "g", "c", "COUNT", "2", "STREAMS", "s", ">");
        // 1-0 and 2-0 pending, 3-0 and 4-0 not yet delivered
        Assert.Equal("[:2, :2, :-1]", _c.Call("XDELEX", "s", "ACKED", "IDS", "3", "1-0", "3-0", "9-0"));
        Assert.Equal("[:1]", _c.Call("XACKDEL", "s", "g", "ACKED", "IDS", "1", "1-0"));
        Assert.Equal("[:1]", _c.Call("XDELEX", "s", "IDS", "1", "2-0"));
        Assert.Equal("[:1, 2-0, 2-0, [[c, 1]]]", _c.Call("XPENDING", "s", "g"));
        Assert.Equal("[:-1]", _c.Call("XACKDEL", "s", "g", "IDS", "1", "2-0"));
        Assert.Equal("[:0, (nil), (nil), (nilarray)]", _c.Call("XPENDING", "s", "g"));
        _c.Call("XREADGROUP", "GROUP", "g", "c", "COUNT", "1", "STREAMS", "s", ">");
        Assert.Equal("[:1]", _c.Call("XDELEX", "s", "DELREF", "IDS", "1", "3-0"));
        Assert.Equal("[:0, (nil), (nil), (nilarray)]", _c.Call("XPENDING", "s", "g"));
        Assert.Equal("[[4-0, [f, v4]]]", _c.Call("XRANGE", "s", "-", "+"));
        Assert.Equal("[:-1, :-1]", _c.Call("XDELEX", "nokey", "IDS", "2", "1-0", "2-0"));
        Assert.Equal("[:-1]", _c.Call("XACKDEL", "s", "nog", "IDS", "1", "4-0"));

        Assert.Equal("-ERR Number of IDs must be a positive integer", _c.Call("XDELEX", "s", "IDS", "0", "1-0"));
        Assert.Equal("-ERR The `numids` parameter must match the number of arguments", _c.Call("XDELEX", "s", "IDS", "2", "1-0"));
        Assert.Equal("-ERR syntax error", _c.Call("XDELEX", "s", "FOO", "IDS", "1", "1-0"));
        Assert.Equal("-ERR Invalid stream ID specified as stream command argument", _c.Call("XDELEX", "s", "IDS", "1", "abc"));
    }

    [Fact]
    public void TrimmingWithReferenceStrategies()
    {
        Fill("s", 4);
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("XREADGROUP", "GROUP", "g", "c", "COUNT", "2", "STREAMS", "s", ">");
        _c.Call("XACK", "s", "g", "2-0");
        // ACKED: only 2-0 is delivered and acknowledged
        Assert.Equal(":1", _c.Call("XTRIM", "s", "MAXLEN", "0", "ACKED"));
        Assert.Equal("[[1-0, [f, v1]], [3-0, [f, v3]], [4-0, [f, v4]]]", _c.Call("XRANGE", "s", "-", "+"));
        // KEEPREF (default) keeps the PEL reference
        Assert.Equal(":1", _c.Call("XTRIM", "s", "MAXLEN", "2"));
        Assert.Equal("[:1, 1-0, 1-0, [[c, 1]]]", _c.Call("XPENDING", "s", "g"));
        _c.Call("XREADGROUP", "GROUP", "g", "c", "COUNT", "1", "STREAMS", "s", ">");
        // DELREF drops the references of trimmed entries
        Assert.Equal("5-0", _c.Call("XADD", "s", "MAXLEN", "1", "DELREF", "5-0", "f", "v5"));
        Assert.Equal("[:1, 1-0, 1-0, [[c, 1]]]", _c.Call("XPENDING", "s", "g"));
        Assert.Equal("[[5-0, [f, v5]]]", _c.Call("XRANGE", "s", "-", "+"));
    }

    // ---------------------------------------------------------------- notifications / propagation

    [Fact]
    public void KeyspaceNotifications()
    {
        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("PSUBSCRIBE", "__keyevent@0__:*");
        void Expect(string evt, string key) => Assert.Equal($"[pmessage, __keyevent@0__:*, __keyevent@0__:{evt}, {key}]", sub.Read());

        _c.Call("XADD", "s", "MAXLEN", "1", "1-0", "f", "v");
        Expect("xadd", "s");
        _c.Call("XADD", "s", "MAXLEN", "1", "2-0", "f", "v");
        Expect("xadd", "s");
        Expect("xtrim", "s");
        _c.Call("XDEL", "s", "2-0");
        Expect("xdel", "s");
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        Expect("xgroup-create", "s");
        _c.Call("XGROUP", "CREATECONSUMER", "s", "g", "c");
        Expect("xgroup-createconsumer", "s");
        _c.Call("XGROUP", "SETID", "s", "g", "0");
        Expect("xgroup-setid", "s");
        _c.Call("XGROUP", "DELCONSUMER", "s", "g", "c");
        Expect("xgroup-delconsumer", "s");
        _c.Call("XGROUP", "DESTROY", "s", "g");
        Expect("xgroup-destroy", "s");
        _c.Call("XSETID", "s", "5-0");
        Expect("xsetid", "s");
        _c.Call("XTRIM", "s", "MAXLEN", "0");
        _c.Call("XADD", "s", "6-0", "f", "v");
        Expect("xadd", "s");
    }

    [Fact]
    public void Propagation()
    {
        var log = new List<string>();
        _srv.Server.Propagated += (_, args) => { lock (log) log.Add(string.Join(" ", args)); };
        var id = _c.Call("XADD", "s", "*", "f", "v");
        lock (log) Assert.Equal($"XADD s {id} f v", log[^1]);
        _c.Call("XADD", "s", "MAXLEN", "~", "5", "*", "f", "v");
        lock (log) Assert.Matches(@"^XADD s MAXLEN = 2 \d+-\d+ f v$", log[^1]);
        _c.Call("XADD", "s9", "10-*", "f", "v");
        lock (log) Assert.Equal("XADD s9 10-0 f v", log[^1]);

        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        lock (log) log.Clear();
        _c.Call("XREADGROUP", "GROUP", "g", "alice", "COUNT", "1", "STREAMS", "s", ">");
        lock (log)
        {
            Assert.Equal(3, log.Count);
            Assert.Equal("XGROUP CREATECONSUMER s g alice", log[0]);
            Assert.Matches($@"^XCLAIM s g alice 0 {id} TIME \d+ RETRYCOUNT 1 FORCE JUSTID LASTID {id}$", log[1]);
            Assert.Equal($"XGROUP SETID s g {id} ENTRIESREAD 1", log[2]);
            log.Clear();
        }
        _c.Call("XREADGROUP", "GROUP", "g", "alice", "STREAMS", "s", "0");
        lock (log) Assert.Empty(log);
        _c.Call("XCLAIM", "s", "g", "bob", "0", id);
        lock (log)
        {
            Assert.Single(log);
            Assert.Matches($@"^XCLAIM s g bob 0 {id} TIME \d+ RETRYCOUNT 3 FORCE JUSTID LASTID {id}$", log[0]);
        }
    }
}
