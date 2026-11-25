namespace FakeRedis.Tests;

/// <summary>Behaviour checked byte-for-byte against a real Redis server (expected values are real Redis replies).</summary>
public class CompatTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public CompatTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private string IncrFloat(string start, string incr)
    {
        _c.Call("SET", "f", start);
        return _c.Call("INCRBYFLOAT", "f", incr);
    }

    [Fact]
    public void IncrByFloatUsesLongDoubleArithmetic()
    {
        Assert.Equal("0.3", IncrFloat("0.1", "0.2"));
        Assert.Equal("1234.29999999999999993", IncrFloat("1234.1", "0.2"));
        Assert.Equal("1000000000000000000024696061952", IncrFloat("1e30", "1"));
        Assert.Equal("0", IncrFloat("-5e-18", "0"));
        Assert.Equal("0.00000000000000002", IncrFloat("0.000000000000000015", "0"));
        Assert.Equal("17", IncrFloat("0x10", "1"));
        Assert.Equal("-ERR value is not a valid float", IncrFloat("1e-5000", "0"));
        Assert.Equal("-ERR increment would produce NaN or Infinity", IncrFloat("1e4932", "1e4932"));
        _c.Call("HINCRBYFLOAT", "h", "f", "0.1");
        Assert.Equal("0.3", _c.Call("HINCRBYFLOAT", "h", "f", "0.2"));
    }

    [Fact]
    public void PubSubRepliesInsideExec()
    {
        _c.Call("MULTI");
        _c.Call("SUBSCRIBE", "a");
        _c.Call("SET", "k", "v"); // runs even though SUBSCRIBE ran first in the same EXEC
        _c.Call("UNSUBSCRIBE", "a");
        Assert.Equal("[[subscribe, a, :1], +OK, [unsubscribe, a, :0]]", _c.Call("EXEC"));
        Assert.Equal("+PONG", _c.Call("PING"));
    }

    [Fact]
    public void ScoreFormatting()
    {
        _c.Call("ZADD", "z", "1e17", "a", "0.00001", "b", "1.5e-7", "c", "0.0001234", "d", "12345678901234567890", "e", "1e20", "f", "-0", "g");
        Assert.Equal("100000000000000000", _c.Call("ZSCORE", "z", "a"));
        Assert.Equal("0.00001", _c.Call("ZSCORE", "z", "b"));
        Assert.Equal("1.5e-7", _c.Call("ZSCORE", "z", "c"));
        Assert.Equal("1.234e-4", _c.Call("ZSCORE", "z", "d"));
        Assert.Equal("12345678901234567000", _c.Call("ZSCORE", "z", "e"));
        Assert.Equal("1e+20", _c.Call("ZSCORE", "z", "f"));
        Assert.Equal("0", _c.Call("ZSCORE", "z", "g"));
        Assert.Equal("+OK", _c.Call("EVAL", "return redis.call('set','k',200000000000000000)", "0"));
        Assert.Equal("200000000000000000", _c.Call("GET", "k"));
    }

    [Fact]
    public void DecrementsNotifyIncrby()
    {
        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("SUBSCRIBE", "__keyevent@0__:incrby");
        _c.Call("DECR", "n");
        Assert.Equal("[message, __keyevent@0__:incrby, n]", sub.Read());
    }

    [Fact]
    public void FlushAndSwapOnlyDirtyExistingWatchedKeys()
    {
        using var other = _srv.Client();
        _c.Call("WATCH", "missing");
        other.Call("FLUSHALL");
        _c.Call("MULTI");
        _c.Call("PING");
        Assert.Equal("[+PONG]", _c.Call("EXEC"));

        _c.Call("SET", "w", "1");
        _c.Call("WATCH", "w");
        other.Call("SWAPDB", "0", "1");
        _c.Call("MULTI");
        _c.Call("PING");
        Assert.Equal("(nilarray)", _c.Call("EXEC"));
    }

    [Fact]
    public void AclKeyPermissionsFollowKeySpecs()
    {
        _c.Call("ACL", "SETUSER", "u1", "on", "nopass", "+@all", "%R~src*", "%W~dst*");
        _c.Call("ACL", "SETUSER", "u2", "on", "nopass", "+@all", "%W~w*");
        _c.Call("SET", "src1", "v");
        using var u = _srv.Client();
        u.Call("AUTH", "u1", "x");
        Assert.Equal(":1", u.Call("COPY", "src1", "dst1"));
        u.Call("AUTH", "u2", "x");
        Assert.Equal(":0", u.Call("EXISTS", "w1"));
        Assert.Equal("+OK", u.Call("SET", "w1", "1"));
        Assert.StartsWith("-NOPERM", u.Call("SET", "w1", "1", "GET"));
    }

    [Fact]
    public void CommandKeySpecsAndTips()
    {
        Assert.Equal("[[a, [+RW, +access, +delete]], [b, [+RW, +insert]]]",
            _c.Call("COMMAND", "GETKEYSANDFLAGS", "LMOVE", "a", "b", "LEFT", "RIGHT"));
        Assert.Equal("[[k, [+RO, +access]], [d, [+OW, +update]]]", _c.Call("COMMAND", "GETKEYSANDFLAGS", "SORT", "k", "STORE", "d"));
        Assert.Contains("[nondeterministic_output]", _c.Call("COMMAND", "INFO", "client|list"));
        Assert.StartsWith("[[zunionstore, :-4, [+write, +denyoom, +movablekeys], :1, :1, :1,", _c.Call("COMMAND", "INFO", "zunionstore"));
    }

    [Fact]
    public void ConfigSetValidation()
    {
        Assert.Equal("-ERR CONFIG SET failed (possibly related to argument 'maxmemory') - argument must be a memory value", _c.Call("CONFIG", "SET", "maxmemory", "abc"));
        Assert.Equal("-ERR CONFIG SET failed (possibly related to argument 'maxmemory-samples') - argument must be between 1 and 64 inclusive", _c.Call("CONFIG", "SET", "maxmemory-samples", "0"));
        Assert.Equal("-ERR CONFIG SET failed (possibly related to argument 'dir') - can't set protected config", _c.Call("CONFIG", "SET", "dir", "."));
        Assert.Equal("-ERR CONFIG SET failed (possibly related to argument 'rdbchecksum') - can't set immutable config", _c.Call("CONFIG", "SET", "rdbchecksum", "no"));
        _c.Call("CONFIG", "SET", "maxmemory-policy", "ALLKEYS-LRU");
        Assert.Equal("[maxmemory-policy, allkeys-lru]", _c.Call("CONFIG", "GET", "maxmemory-policy"));
        _c.Call("CONFIG", "SET", "hz", "0");
        Assert.Equal("[hz, 1]", _c.Call("CONFIG", "GET", "hz"));
        _c.Call("CONFIG", "SET", "client-output-buffer-limit", "replica 1gb 1kb 5");
        Assert.Equal("[client-output-buffer-limit, normal 0 0 0 slave 1073741824 1024 5 pubsub 33554432 8388608 60]", _c.Call("CONFIG", "GET", "client-output-buffer-limit"));
        Assert.Equal("-ERR syntax error", _c.Call("CONFIG", "SET", "maxmemory", "0", "timeout"));
    }

    [Fact]
    public void NumberAndRangeParsing()
    {
        Assert.Equal("-ERR value is not a valid float", _c.Call("ZADD", "z", "1e400", "m"));
        Assert.Equal(":1", _c.Call("ZADD", "z", "0x10", "m"));
        _c.Call("ZADD", "z", "2", "n");
        Assert.Equal("[n, m]", _c.Call("ZRANGE", "z", "0", "-1", "LIMIT", "5", "-1")); // m = 0x10 = 16
        Assert.Equal("-ERR wrong number of arguments for 'zrank' command", _c.Call("ZRANK", "z", "m", "WITHSCORE", "x"));
    }

    [Fact]
    public void ErrorTexts()
    {
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("SELECT", "abc"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("MOVE", "k", "abc"));
        _c.Call("RPUSH", "l", "a");
        Assert.Equal("-ERR The specified keys must contain string values", _c.Call("LCS", "l", "x"));
        Assert.Equal("-NOSCRIPT No matching script. Please use EVAL.", _c.Call("EVALSHA", "abc", "abc"));
        Assert.Equal(":0", _c.Call("XACK", "nosuch", "g", "bad-id"));
        Assert.Equal("-ERR unknown subcommand or wrong number of arguments for 'get'. Try SLOWLOG HELP.", _c.Call("SLOWLOG", "get", "1", "2"));
        Assert.Equal("-ERR unknown subcommand or wrong number of arguments for 'flush'. Try FUNCTION HELP.", _c.Call("FUNCTION", "flush", "async", "x"));
        Assert.Equal("-ERR Invalid library metadata", _c.Call("FUNCTION", "LOAD", "#!lua name=x return 1"));
        Assert.StartsWith("-ERR This Redis command is not allowed from script", _c.Call("EVAL", "return redis.call('auth','x')", "0"));
    }

    [Fact]
    public void XReadGroupClaimServesIdlePendingFirst()
    {
        // Redis 8.4 option: semantics from the docs; the extra reply items' layout is an assumption.
        _c.Call("XADD", "s", "1-1", "f", "v");
        _c.Call("XGROUP", "CREATE", "s", "g", "0");
        _c.Call("XREADGROUP", "GROUP", "g", "c1", "STREAMS", "s", ">");
        _c.Call("XADD", "s", "2-1", "f", "v");
        var r = _c.Call("XREADGROUP", "GROUP", "g", "c2", "CLAIM", "0", "STREAMS", "s", ">");
        Assert.StartsWith("[[s, [[1-1, [f, v], :", r);
        Assert.EndsWith(", :1], [2-1, [f, v]]]]]", r);
        Assert.StartsWith("[[1-1, c2, :", _c.Call("XPENDING", "s", "g", "-", "+", "10"));
    }

    [Fact]
    public void KeyspaceDetails()
    {
        _c.Call("SET", "k", "v");
        _c.Call("PEXPIREAT", "k", "4102444800600");
        Assert.Equal(":4102444801", _c.Call("EXPIRETIME", "k"));

        _c.Call("CONFIG", "RESETSTAT");
        _c.Call("LPUSH", "newlist", "a");
        _c.Call("SADD", "newset", "a");
        Assert.Contains("keyspace_hits:0\r\nkeyspace_misses:0", _c.Call("INFO", "stats"));

        _c.Call("SET", "a", "1");
        Assert.Equal("[a]", _c.Call("KEYS", "[a"));
        _c.Call("SADD", "ints", "10", "-1", "5");
        Assert.Equal("[-1, 5, 10]", _c.Call("SMEMBERS", "ints"));

        _c.Call("SET", "s", "a");
        _c.Call("APPEND", "s", "b");
        Assert.Equal("raw", _c.Call("OBJECT", "ENCODING", "s"));
        _c.Call("PFADD", "p", "a");
        Assert.Equal("raw", _c.Call("OBJECT", "ENCODING", "p"));
        _c.Call("HSET", "h", "f", "1");
        _c.Call("HEXPIRE", "h", "1000", "FIELDS", "1", "f");
        _c.Call("HPERSIST", "h", "FIELDS", "1", "f");
        Assert.Equal("listpackex", _c.Call("OBJECT", "ENCODING", "h"));
    }
}
