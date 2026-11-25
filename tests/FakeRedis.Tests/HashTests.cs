namespace FakeRedis.Tests;

public class HashTests : CollectionTestBase
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Fact]
    public void Basics()
    {
        Assert.Equal(":2", C.Call("HSET", "h", "a", "1", "b", "2"));
        Assert.Equal(":0", C.Call("HSET", "h", "a", "x"));
        Assert.Equal("-ERR wrong number of arguments for 'hset' command", C.Call("HSET", "h", "a", "1", "b"));
        Assert.Equal("+OK", C.Call("HMSET", "h", "c", "3"));
        Assert.Equal(":0", C.Call("HSETNX", "h", "a", "y"));
        Assert.Equal(":1", C.Call("HSETNX", "h", "d", "4"));
        Assert.Equal("x", C.Call("HGET", "h", "a"));
        Assert.Equal("(nil)", C.Call("HGET", "h", "zz"));
        Assert.Equal("(nil)", C.Call("HGET", "nope", "zz"));
        Assert.Equal("[x, (nil), 3]", C.Call("HMGET", "h", "a", "zz", "c"));
        Assert.Equal("[(nil)]", C.Call("HMGET", "nope", "a"));
        Assert.Equal("[a, x, b, 2, c, 3, d, 4]", C.Call("HGETALL", "h"));
        Assert.Equal("[]", C.Call("HGETALL", "nope"));
        Assert.Equal("[a, b, c, d]", C.Call("HKEYS", "h"));
        Assert.Equal("[x, 2, 3, 4]", C.Call("HVALS", "h"));
        Assert.Equal(":4", C.Call("HLEN", "h"));
        Assert.Equal(":1", C.Call("HSTRLEN", "h", "a"));
        Assert.Equal(":0", C.Call("HSTRLEN", "h", "zz"));
        Assert.Equal(":1", C.Call("HEXISTS", "h", "a"));
        Assert.Equal(":0", C.Call("HEXISTS", "h", "zz"));
        Assert.Equal(":2", C.Call("HDEL", "h", "a", "b", "zz"));
        Assert.Equal(":2", C.Call("HDEL", "h", "c", "d"));
        Assert.Equal(":0", C.Call("EXISTS", "h"));
        C.Call("SET", "s", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("HGET", "s", "a"));
    }

    [Fact]
    public void Resp3Shapes()
    {
        C.Call("HSET", "h", "a", "1", "b", "2");
        using var c3 = Resp3Client();
        Assert.Equal("{a: 1, b: 2}", c3.Call("HGETALL", "h"));
        Assert.Equal("{}", c3.Call("HGETALL", "nope"));
        var r = c3.Call("HRANDFIELD", "h", "2", "WITHVALUES");
        Assert.True(r == "[[a, 1], [b, 2]]" || r == "[[b, 2], [a, 1]]", r);
        var r2 = C.Call("HRANDFIELD", "h", "2", "WITHVALUES");
        Assert.True(r2 == "[a, 1, b, 2]" || r2 == "[b, 2, a, 1]", r2);
    }

    [Fact]
    public void Increments()
    {
        Assert.Equal(":5", C.Call("HINCRBY", "h", "n", "5"));
        Assert.Equal(":2", C.Call("HINCRBY", "h", "n", "-3"));
        C.Call("HSET", "h", "s", "abc", "big", "9223372036854775807");
        Assert.Equal("-ERR hash value is not an integer", C.Call("HINCRBY", "h", "s", "1"));
        Assert.Equal("-ERR increment or decrement would overflow", C.Call("HINCRBY", "h", "big", "1"));
        Assert.Equal("-ERR value is not an integer or out of range", C.Call("HINCRBY", "h", "n", "x"));
        Assert.Equal("10.5", C.Call("HINCRBYFLOAT", "h", "f", "10.5"));
        Assert.Equal("5010.5", C.Call("HINCRBYFLOAT", "h", "f", "5.0e3"));
        Assert.Equal("-ERR hash value is not a float", C.Call("HINCRBYFLOAT", "h", "s", "1"));
        Assert.Equal("-ERR value is not a valid float", C.Call("HINCRBYFLOAT", "h", "f", "x"));
        TakePropagated();
        C.Call("HINCRBYFLOAT", "h", "f", "1");
        Assert.Contains("HSET h f 5011.5", TakePropagated());
    }

    [Fact]
    public void RandFieldAndScan()
    {
        C.Call("HSET", "h", "a", "1", "b", "2", "c", "3");
        Assert.Contains(C.Call("HRANDFIELD", "h"), new[] { "a", "b", "c" });
        Assert.Equal("(nil)", C.Call("HRANDFIELD", "nope"));
        Assert.Equal("[]", C.Call("HRANDFIELD", "nope", "3"));
        Assert.Equal("[]", C.Call("HRANDFIELD", "h", "0"));
        Assert.Equal(3, C.Call("HRANDFIELD", "h", "10").Split(',').Length);
        Assert.Equal(7, C.Call("HRANDFIELD", "h", "-7").Split(',').Length);
        Assert.Equal("-ERR syntax error", C.Call("HRANDFIELD", "h", "1", "FOO"));
        Assert.Equal("-ERR value is not an integer or out of range", C.Call("HRANDFIELD", "h", "x"));

        Assert.Equal("[0, [a, 1, b, 2, c, 3]]", C.Call("HSCAN", "h", "0"));
        Assert.Equal("[0, [b, 2]]", C.Call("HSCAN", "h", "0", "MATCH", "b*"));
        Assert.Equal("[0, [a, b, c]]", C.Call("HSCAN", "h", "0", "NOVALUES", "COUNT", "100"));
        Assert.Equal("[0, []]", C.Call("HSCAN", "nope", "0"));
        Assert.Equal("-ERR invalid cursor", C.Call("HSCAN", "h", "abc"));
        Assert.Equal("-ERR syntax error", C.Call("HSCAN", "h", "0", "COUNT", "0"));
        Assert.Equal("-ERR syntax error", C.Call("HSCAN", "h", "0", "FOO"));
        C.Call("SADD", "s", "x");
        Assert.Equal("-ERR NOVALUES option can only be used in HSCAN", C.Call("SSCAN", "s", "0", "NOVALUES"));
    }

    [Fact]
    public void FieldExpiration()
    {
        C.Call("HSET", "h", "a", "1", "b", "2", "c", "3");
        Assert.Equal("[:1, :-2]", C.Call("HEXPIRE", "h", "100", "FIELDS", "2", "a", "zz"));
        Assert.Equal("[:100, :-1, :-2]", C.Call("HTTL", "h", "FIELDS", "3", "a", "b", "zz"));
        var pttl = long.Parse(C.Call("HPTTL", "h", "FIELDS", "1", "a")[2..^1]);
        Assert.InRange(pttl, 99000, 100000);
        Assert.Equal("[:0]", C.Call("HEXPIRE", "h", "200", "NX", "FIELDS", "1", "a"));
        Assert.Equal("[:0]", C.Call("HEXPIRE", "h", "200", "XX", "FIELDS", "1", "b"));
        Assert.Equal("[:0]", C.Call("HEXPIRE", "h", "50", "GT", "FIELDS", "1", "a"));
        Assert.Equal("[:1]", C.Call("HEXPIRE", "h", "50", "LT", "FIELDS", "1", "a"));
        Assert.Equal("[:0]", C.Call("HEXPIRE", "h", "50", "GT", "FIELDS", "1", "b"));
        Assert.Equal("[:1]", C.Call("HEXPIRE", "h", "50", "LT", "FIELDS", "1", "b"));
        long at = Now / 1000 + 1000;
        Assert.Equal("[:1]", C.Call("HEXPIREAT", "h", at.ToString(), "FIELDS", "1", "c"));
        Assert.Equal($"[:{at}]", C.Call("HEXPIRETIME", "h", "FIELDS", "1", "c"));
        Assert.Equal($"[:{at * 1000}]", C.Call("HPEXPIRETIME", "h", "FIELDS", "1", "c"));
        Assert.Equal("[:1, :-1, :-2]", C.Call("HPERSIST", "h", "FIELDS", "3", "c", "c", "zz"));
        Assert.Equal("[:-2, :-2]", C.Call("HPERSIST", "nope", "FIELDS", "2", "c", "d"));
        Assert.Equal("[:-2]", C.Call("HEXPIRE", "nope", "10", "FIELDS", "1", "a"));
        Assert.Equal("[:-2]", C.Call("HTTL", "nope", "FIELDS", "1", "a"));

        // HSET clears a field TTL
        C.Call("HSET", "h", "a", "new");
        Assert.Equal("[:-1]", C.Call("HTTL", "h", "FIELDS", "1", "a"));

        // past time deletes
        Assert.Equal("[:2]", C.Call("HPEXPIREAT", "h", "1", "FIELDS", "1", "a"));
        Assert.Equal("(nil)", C.Call("HGET", "h", "a"));
        Assert.Equal("[:2, :2]", C.Call("HEXPIRE", "h", "0", "FIELDS", "2", "b", "c"));
        Assert.Equal(":0", C.Call("EXISTS", "h"));
    }

    [Fact]
    public void FieldExpirationErrors()
    {
        C.Call("HSET", "h", "a", "1");
        Assert.Equal("-ERR Mandatory argument FIELDS is missing or not at the right position", C.Call("HEXPIRE", "h", "10", "FOO", "1", "a"));
        Assert.Equal("-ERR Number of fields must be a positive integer", C.Call("HEXPIRE", "h", "10", "FIELDS", "0", "a"));
        Assert.Equal("-ERR Number of fields must be a positive integer", C.Call("HEXPIRE", "h", "10", "FIELDS", "x", "a"));
        Assert.Equal("-ERR The `numfields` parameter must match the number of arguments", C.Call("HEXPIRE", "h", "10", "FIELDS", "2", "a"));
        Assert.Equal("-ERR invalid expire time, must be >= 0", C.Call("HEXPIRE", "h", "-1", "FIELDS", "1", "a"));
        Assert.Equal("-ERR invalid expire time in 'hexpire' command", C.Call("HEXPIRE", "h", "281474976710656", "FIELDS", "1", "a"));
        Assert.Equal("-ERR value is not an integer or out of range", C.Call("HEXPIRE", "h", "abc", "FIELDS", "1", "a"));
        Assert.Equal("-ERR wrong number of arguments for 'hexpire' command", C.Call("HEXPIRE", "h", "10", "FIELDS", "1"));
        Assert.Equal("-ERR Mandatory argument FIELDS is missing or not at the right position", C.Call("HTTL", "h", "FIELD", "1", "a"));
        C.Call("SET", "s", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("HEXPIRE", "s", "10", "FIELDS", "1", "a"));
    }

    [Fact]
    public void FieldExpirationLazyAndActive()
    {
        C.Call("HSET", "h", "a", "1", "b", "2");
        Assert.Equal("[:1]", C.Call("HPEXPIRE", "h", "30", "FIELDS", "1", "a"));
        Thread.Sleep(80);
        Assert.Equal(":1", C.Call("HLEN", "h"));
        Assert.Equal("[b, 2]", C.Call("HGETALL", "h"));
        Assert.Equal("[:1]", C.Call("HPEXPIRE", "h", "30", "FIELDS", "1", "b"));
        Thread.Sleep(80);
        Assert.Equal(":0", C.Call("HLEN", "h"));
        Assert.Equal(":0", C.Call("EXISTS", "h"));
    }

    [Fact]
    public void FieldExpirationActiveOnly()
    {
        // EXISTS does not expire hash fields lazily: only the cron can remove the key here
        C.Call("HSET", "h", "a", "1");
        Assert.Equal("[:1]", C.Call("HPEXPIRE", "h", "30", "FIELDS", "1", "a"));
        C.Call("HSET", "h2", "a", "1");
        Assert.Equal("+OK", C.Call("SWAPDB", "0", "1"));
        Assert.Equal("+OK", C.Call("SELECT", "1"));
        Thread.Sleep(400);
        Assert.Equal(":0", C.Call("EXISTS", "h"));
        Assert.Equal(":1", C.Call("EXISTS", "h2"));
    }

    [Fact]
    public void FieldExpirationPropagation()
    {
        C.Call("HSET", "h", "a", "1", "b", "2");
        TakePropagated();
        C.Call("HEXPIRE", "h", "100", "FIELDS", "2", "a", "zz");
        var p = TakePropagated();
        Assert.Single(p);
        Assert.StartsWith("HPEXPIREAT h ", p[0]);
        Assert.EndsWith(" FIELDS 1 a", p[0]);
        C.Call("HEXPIRE", "h", "100", "NX", "FIELDS", "1", "a");
        Assert.Empty(TakePropagated());
        C.Call("HPEXPIREAT", "h", "1", "FIELDS", "1", "b");
        Assert.Equal(new[] { "HDEL h b" }, TakePropagated());
    }

    [Fact]
    public void HGetDelExSetEx()
    {
        C.Call("HSET", "h", "a", "1", "b", "2", "c", "3");
        Assert.Equal("[1, (nil)]", C.Call("HGETDEL", "h", "FIELDS", "2", "a", "zz"));
        Assert.Equal(":2", C.Call("HLEN", "h"));
        Assert.Equal("[(nil)]", C.Call("HGETDEL", "nope", "FIELDS", "1", "a"));
        Assert.Equal("-ERR The `numfields` parameter must match the number of arguments", C.Call("HGETDEL", "h", "FIELDS", "2", "a"));

        Assert.Equal("[2, (nil)]", C.Call("HGETEX", "h", "EX", "100", "FIELDS", "2", "b", "zz"));
        Assert.Equal("[:100]", C.Call("HTTL", "h", "FIELDS", "1", "b"));
        Assert.Equal("[2]", C.Call("HGETEX", "h", "PERSIST", "FIELDS", "1", "b"));
        Assert.Equal("[:-1]", C.Call("HTTL", "h", "FIELDS", "1", "b"));
        Assert.Equal("[3]", C.Call("HGETEX", "h", "FIELDS", "1", "c"));
        Assert.Equal("[(nil)]", C.Call("HGETEX", "nope", "PX", "100", "FIELDS", "1", "c"));
        Assert.Equal("-ERR Only one of EX, PX, EXAT, PXAT or PERSIST arguments can be specified", C.Call("HGETEX", "h", "EX", "1", "PX", "1", "FIELDS", "1", "c"));
        Assert.Equal("-ERR invalid expire time, must be >= 0", C.Call("HGETEX", "h", "PX", "-1", "FIELDS", "1", "c"));
        Assert.Equal("[3]", C.Call("HGETEX", "h", "PXAT", "1", "FIELDS", "1", "c"));
        Assert.Equal(":0", C.Call("HEXISTS", "h", "c"));

        Assert.Equal(":1", C.Call("HSETEX", "s", "EX", "100", "FIELDS", "2", "f1", "v1", "f2", "v2"));
        Assert.Equal("[:100, :100]", C.Call("HTTL", "s", "FIELDS", "2", "f1", "f2"));
        Assert.Equal(":0", C.Call("HSETEX", "s", "FNX", "FIELDS", "1", "f1", "x"));
        Assert.Equal(":0", C.Call("HSETEX", "s", "FXX", "FIELDS", "2", "f1", "x", "f3", "y"));
        Assert.Equal(":1", C.Call("HSETEX", "s", "FXX", "KEEPTTL", "FIELDS", "1", "f1", "x"));
        Assert.Equal("[:100]", C.Call("HTTL", "s", "FIELDS", "1", "f1"));
        Assert.Equal(":1", C.Call("HSETEX", "s", "FIELDS", "1", "f1", "y"));
        Assert.Equal("[:-1]", C.Call("HTTL", "s", "FIELDS", "1", "f1"));
        Assert.Equal(":0", C.Call("HSETEX", "nope", "FXX", "FIELDS", "1", "f1", "x"));
        Assert.Equal("-ERR Only one of FXX or FNX arguments can be specified", C.Call("HSETEX", "s", "FXX", "FNX", "FIELDS", "1", "f1", "x"));
        Assert.Equal("-ERR Only one of EX, PX, EXAT, PXAT or KEEPTTL arguments can be specified", C.Call("HSETEX", "s", "EX", "1", "KEEPTTL", "FIELDS", "1", "f1", "x"));
        Assert.Equal("-ERR unknown argument", C.Call("HSETEX", "s", "FIELDS", "1", "f1", "x", "y"));
        Assert.Equal("-ERR wrong number of arguments for 'hsetex' command", C.Call("HSETEX", "s", "FIELDS", "2", "f1", "x"));
        Assert.Equal("-ERR invalid number of fields", C.Call("HSETEX", "s", "FIELDS", "0", "f1", "x"));

        TakePropagated();
        C.Call("HSETEX", "p", "PX", "5000", "FIELDS", "1", "f", "v");
        var p = TakePropagated();
        Assert.Single(p);
        Assert.Matches(@"^HSETEX p PXAT \d+ FIELDS 1 f v$", p[0]);
    }

    [Fact]
    public void Notifications()
    {
        using var sub = EventSubscriber();
        C.Call("HSET", "h", "a", "1", "b", "2");
        Assert.Equal("hset h", NextEvent(sub));
        C.Call("HINCRBY", "h", "n", "1");
        Assert.Equal("hincrby h", NextEvent(sub));
        C.Call("HEXPIRE", "h", "100", "FIELDS", "1", "a");
        Assert.Equal("hexpire h", NextEvent(sub));
        C.Call("HPERSIST", "h", "FIELDS", "1", "a");
        Assert.Equal("hpersist h", NextEvent(sub));
        C.Call("HDEL", "h", "a", "b", "n");
        Assert.Equal("hdel h", NextEvent(sub));
        Assert.Equal("del h", NextEvent(sub));
    }
}
