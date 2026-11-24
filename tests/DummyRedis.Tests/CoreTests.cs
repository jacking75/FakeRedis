using StackExchange.Redis;

namespace DummyRedis.Tests;

public class CoreTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public CoreTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    [Fact]
    public void PingEchoAndInline()
    {
        Assert.Equal("+PONG", _c.Call("PING"));
        Assert.Equal("hi", _c.Call("PING", "hi"));
        Assert.Equal("hello", _c.Call("ECHO", "hello"));
        _c.SendRaw("PING\r\n");
        Assert.Equal("+PONG", _c.Read());
        _c.SendRaw("SET \"a b\" 'c d'\r\n");
        Assert.Equal("+OK", _c.Read());
        Assert.Equal("c d", _c.Call("GET", "a b"));
    }

    [Fact]
    public void UnknownCommandAndArity()
    {
        Assert.Equal("-ERR unknown command 'FOO', with args beginning with: 'a' 'b' ", _c.Call("FOO", "a", "b"));
        Assert.Equal("-ERR wrong number of arguments for 'get' command", _c.Call("GET"));
        Assert.Equal("-ERR unknown subcommand 'NOPE'. Try CONFIG HELP.", _c.Call("CONFIG", "NOPE"));
        Assert.Equal("-ERR wrong number of arguments for 'config|get' command", _c.Call("CONFIG", "GET"));
    }

    [Fact]
    public void StringBasics()
    {
        Assert.Equal("+OK", _c.Call("SET", "k", "v"));
        Assert.Equal("v", _c.Call("GET", "k"));
        Assert.Equal("(nil)", _c.Call("GET", "missing"));
        Assert.Equal("(nil)", _c.Call("SET", "k", "x", "NX"));
        Assert.Equal("v", _c.Call("SET", "k", "x", "GET"));
        Assert.Equal(":2", _c.Call("APPEND", "k", "y"));
        Assert.Equal(":5", _c.Call("INCRBY", "n", "5"));
        Assert.Equal(":4", _c.Call("DECR", "n"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("INCR", "k"));
        Assert.Equal("10.6", _c.Call("INCRBYFLOAT", "f", "10.6"));
        Assert.Equal("xy", _c.Call("GETRANGE", "k", "0", "-1"));
        Assert.Equal(":5", _c.Call("SETRANGE", "k", "3", "zz"));
        Assert.Equal("[xy\0zz, (nil)]".Replace("\0", "\0"), _c.Call("MGET", "k", "nope"));
        Assert.Equal("+OK", _c.Call("MSET", "a", "1", "b", "2"));
        Assert.Equal(":0", _c.Call("MSETNX", "a", "1", "c", "2"));
    }

    [Fact]
    public void SetConditionalAndDigest()
    {
        _c.Call("SET", "k", "v1");
        Assert.Equal("(nil)", _c.Call("SET", "k", "v2", "IFEQ", "nope"));
        Assert.Equal("+OK", _c.Call("SET", "k", "v2", "IFEQ", "v1"));
        var digest = _c.Call("DIGEST", "k");
        Assert.Equal(16, digest.Length);
        Assert.Equal(":0", _c.Call("DELEX", "k", "IFDEQ", "0000000000000000"));
        Assert.Equal(":1", _c.Call("DELEX", "k", "IFDEQ", digest));
        Assert.Equal(":1", _c.Call("MSETEX", "2", "a", "1", "b", "2", "EX", "100"));
        Assert.Equal(":100", _c.Call("TTL", "a"));
        Assert.Equal(":0", _c.Call("MSETEX", "1", "a", "1", "NX"));
    }

    [Fact]
    public void ExpireAndTtl()
    {
        _c.Call("SET", "k", "v");
        Assert.Equal(":-1", _c.Call("TTL", "k"));
        Assert.Equal(":-2", _c.Call("TTL", "nope"));
        Assert.Equal(":1", _c.Call("EXPIRE", "k", "100"));
        Assert.Equal(":100", _c.Call("TTL", "k"));
        Assert.Equal(":0", _c.Call("EXPIRE", "k", "50", "GT"));
        Assert.Equal(":1", _c.Call("EXPIRE", "k", "50", "LT"));
        Assert.Equal(":1", _c.Call("PERSIST", "k"));
        Assert.Equal(":1", _c.Call("PEXPIRE", "k", "50"));
        Thread.Sleep(150);
        Assert.Equal("(nil)", _c.Call("GET", "k"));
        Assert.Equal("+OK", _c.Call("SET", "e", "v", "PX", "50"));
        Thread.Sleep(400); // active expiry
        Assert.Equal(":0", _c.Call("DBSIZE"));
    }

    [Fact]
    public void KeyspaceCommands()
    {
        for (int i = 0; i < 25; i++) _c.Call("SET", "key:" + i, "v");
        Assert.Equal(":25", _c.Call("DBSIZE"));
        var seen = new HashSet<string>();
        string cursor = "0";
        int rounds = 0;
        do
        {
            _c.SendOnly("SCAN", cursor, "COUNT", "10");
            var v = (List<object?>)_c.ReadValue()!;
            cursor = (string)v[0]!;
            foreach (var k in (List<object?>)v[1]!) seen.Add((string)k!);
            rounds++;
        } while (cursor != "0");
        Assert.Equal(25, seen.Count);
        Assert.True(rounds >= 3);
        Assert.Equal("+string", _c.Call("TYPE", "key:1"));
        Assert.Equal("+none", _c.Call("TYPE", "nope"));
        Assert.Equal("+OK", _c.Call("RENAME", "key:1", "renamed"));
        Assert.Equal("-ERR no such key", _c.Call("RENAME", "key:1", "x"));
        Assert.Equal(":1", _c.Call("COPY", "renamed", "copied"));
        Assert.Equal(":2", _c.Call("EXISTS", "renamed", "copied"));
        Assert.Equal(":1", _c.Call("MOVE", "copied", "1"));
        Assert.Equal("+OK", _c.Call("SELECT", "1"));
        Assert.Equal("v", _c.Call("GET", "copied"));
        Assert.Equal("+OK", _c.Call("SWAPDB", "0", "1"));
        Assert.Equal(":25", _c.Call("DBSIZE"));
        Assert.Equal("+OK", _c.Call("FLUSHALL"));
        Assert.Equal(":0", _c.Call("DBSIZE"));
        _c.Call("SET", "abc", "1"); _c.Call("SET", "abd", "1"); _c.Call("SET", "xyz", "1");
        _c.SendOnly("KEYS", "ab?");
        Assert.Equal(2, ((List<object?>)_c.ReadValue()!).Count);
        Assert.Equal("int", _c.Call("OBJECT", "ENCODING", "abc"));
    }

    [Fact]
    public void MultiExecWatch()
    {
        Assert.Equal("+OK", _c.Call("MULTI"));
        Assert.Equal("+QUEUED", _c.Call("SET", "a", "1"));
        Assert.Equal("+QUEUED", _c.Call("INCR", "a"));
        Assert.Equal("[+OK, :2]", _c.Call("EXEC"));

        _c.Call("MULTI");
        Assert.Equal("-ERR unknown command 'NOPE', with args beginning with: ", _c.Call("NOPE"));
        Assert.Equal("-EXECABORT Transaction discarded because of previous errors.", _c.Call("EXEC"));

        using var other = _srv.Client();
        _c.Call("WATCH", "a");
        other.Call("SET", "a", "changed");
        _c.Call("MULTI");
        _c.Call("SET", "a", "mine");
        Assert.Equal("(nilarray)", _c.Call("EXEC"));
        Assert.Equal("changed", _c.Call("GET", "a"));
        Assert.Equal("-ERR EXEC without MULTI", _c.Call("EXEC"));
    }

    [Fact]
    public void Resp3Hello()
    {
        var r = _c.Call("HELLO", "3");
        Assert.StartsWith("{server: redis, version: ", r);
        _c.Call("SET", "x", "1");
        Assert.Equal("(null)", _c.Call("GET", "nope"));
        Assert.StartsWith("{", _c.Call("CONFIG", "GET", "port"));
    }

    [Fact]
    public void PubSub()
    {
        using var sub = _srv.Client();
        Assert.Equal("[subscribe, ch, :1]", sub.Call("SUBSCRIBE", "ch"));
        Assert.Equal("[psubscribe, c*, :2]", sub.Call("PSUBSCRIBE", "c*"));
        Assert.StartsWith("-ERR Can't execute 'get'", sub.Call("GET", "x"));
        Assert.Equal(":2", _c.Call("PUBLISH", "ch", "hello"));
        Assert.Equal("[message, ch, hello]", sub.Read());
        Assert.Equal("[pmessage, c*, ch, hello]", sub.Read());
        Assert.Equal("[ch]", _c.Call("PUBSUB", "CHANNELS"));
        Assert.Equal("[ch, :1]", _c.Call("PUBSUB", "NUMSUB", "ch"));
    }

    [Fact]
    public void KeyspaceNotifications()
    {
        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("PSUBSCRIBE", "__key*__:*");
        _c.Call("SET", "foo", "bar");
        Assert.Equal("[pmessage, __key*__:*, __keyspace@0__:foo, set]", sub.Read());
        Assert.Equal("[pmessage, __key*__:*, __keyevent@0__:set, foo]", sub.Read());
    }

    [Fact]
    public void AuthWithRequirePass()
    {
        _c.Call("CONFIG", "SET", "requirepass", "secret");
        using var c2 = _srv.Client();
        Assert.Equal("-NOAUTH Authentication required.", c2.Call("GET", "x"));
        Assert.Equal("-WRONGPASS invalid username-password pair or user is disabled.", c2.Call("AUTH", "bad"));
        Assert.Equal("+OK", c2.Call("AUTH", "secret"));
        Assert.Equal("(nil)", c2.Call("GET", "x"));
    }

    [Fact]
    public void StackExchangeRedisWorks()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        db.StringSet("se", "value", TimeSpan.FromSeconds(30));
        Assert.Equal("value", (string?)db.StringGet("se"));
        Assert.True(db.KeyTimeToLive("se") > TimeSpan.FromSeconds(25));
        var tran = db.CreateTransaction();
        tran.AddCondition(Condition.KeyExists("se"));
        _ = tran.StringIncrementAsync("cnt");
        Assert.True(tran.Execute());
        Assert.Equal(1, (long)db.StringGet("cnt"));
        var server = mux.GetServer("127.0.0.1", _srv.Port);
        Assert.Contains(server.Keys(pattern: "*"), k => k == "se");
    }

    [Fact]
    public void StackExchangeResp3()
    {
        using var mux = _srv.Multiplexer(3);
        var db = mux.GetDatabase();
        db.StringSet("x", "1");
        Assert.Equal(2, db.StringIncrement("x"));
    }

    [Fact]
    public void InfoAndConfig()
    {
        var info = _c.Call("INFO", "server");
        Assert.Contains("redis_version:8.4.0", info);
        Assert.Equal("+OK", _c.Call("CONFIG", "SET", "maxmemory", "1mb"));
        Assert.Equal("[maxmemory, 1048576]", _c.Call("CONFIG", "GET", "maxmemory"));
        Assert.StartsWith("-ERR Unknown option", _c.Call("CONFIG", "SET", "nope", "1"));
    }
}
