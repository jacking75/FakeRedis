namespace DummyRedis.Tests;

public class SortedSetTests : CollectionTestBase
{
    private void Seed() => C.Call("ZADD", "z", "1", "a", "2", "b", "3", "c", "4", "d");

    [Fact]
    public void ZAddOptions()
    {
        Assert.Equal(":2", C.Call("ZADD", "z", "1", "a", "2", "b"));
        Assert.Equal(":0", C.Call("ZADD", "z", "5", "a"));
        Assert.Equal("5", C.Call("ZSCORE", "z", "a"));
        Assert.Equal(":1", C.Call("ZADD", "z", "CH", "6", "a", "2", "b"));
        Assert.Equal(":0", C.Call("ZADD", "z", "NX", "1", "a"));
        Assert.Equal(":0", C.Call("ZADD", "z", "XX", "1", "new"));
        Assert.Equal("(nil)", C.Call("ZSCORE", "z", "new"));
        Assert.Equal(":0", C.Call("ZADD", "z", "GT", "CH", "1", "a"));
        Assert.Equal(":1", C.Call("ZADD", "z", "GT", "CH", "10", "a"));
        Assert.Equal(":1", C.Call("ZADD", "z", "LT", "CH", "1", "a"));
        Assert.Equal(":1", C.Call("ZADD", "z", "GT", "7", "c"));
        Assert.Equal("3", C.Call("ZADD", "z", "INCR", "2", "a"));
        Assert.Equal("(nil)", C.Call("ZADD", "z", "NX", "INCR", "2", "a"));
        Assert.Equal("(nil)", C.Call("ZADD", "z", "GT", "INCR", "-1", "a"));
        Assert.Equal(":0", C.Call("ZADD", "nope", "XX", "1", "a"));
        Assert.Equal(":0", C.Call("EXISTS", "nope"));
        Assert.Equal("-ERR XX and NX options at the same time are not compatible", C.Call("ZADD", "z", "NX", "XX", "1", "a"));
        Assert.Equal("-ERR GT, LT, and/or NX options at the same time are not compatible", C.Call("ZADD", "z", "GT", "LT", "1", "a"));
        Assert.Equal("-ERR GT, LT, and/or NX options at the same time are not compatible", C.Call("ZADD", "z", "NX", "GT", "1", "a"));
        Assert.Equal("-ERR INCR option supports a single increment-element pair", C.Call("ZADD", "z", "INCR", "1", "a", "2", "b"));
        Assert.Equal("-ERR syntax error", C.Call("ZADD", "z", "1", "a", "2"));
        Assert.Equal("-ERR syntax error", C.Call("ZADD", "z", "NX", "CH"));
        Assert.Equal("-ERR value is not a valid float", C.Call("ZADD", "z", "x", "a"));
        Assert.Equal("-ERR value is not a valid float", C.Call("ZADD", "z", "nan", "a"));
        C.Call("ZADD", "inf", "+inf", "m");
        Assert.Equal("-ERR resulting score is not a number (NaN)", C.Call("ZINCRBY", "inf", "-inf", "m"));
        Assert.Equal("4.5", C.Call("ZINCRBY", "z", "1.5", "a"));
        Assert.Equal("1", C.Call("ZINCRBY", "z", "1", "fresh"));
        Assert.Equal("-ERR value is not a valid float", C.Call("ZINCRBY", "z", "abc", "a"));
        C.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("ZADD", "str", "1", "a"));
    }

    [Fact]
    public void BasicReads()
    {
        Seed();
        Assert.Equal(":4", C.Call("ZCARD", "z"));
        Assert.Equal(":0", C.Call("ZCARD", "nope"));
        Assert.Equal("[1, (nil), 4]", C.Call("ZMSCORE", "z", "a", "zz", "d"));
        Assert.Equal("[(nil)]", C.Call("ZMSCORE", "nope", "a"));
        Assert.Equal(":1", C.Call("ZRANK", "z", "b"));
        Assert.Equal(":2", C.Call("ZREVRANK", "z", "b"));
        Assert.Equal("[:1, 2]", C.Call("ZRANK", "z", "b", "WITHSCORE"));
        Assert.Equal("(nil)", C.Call("ZRANK", "z", "zz"));
        Assert.Equal("(nilarray)", C.Call("ZRANK", "z", "zz", "WITHSCORE"));
        Assert.Equal("-ERR syntax error", C.Call("ZRANK", "z", "b", "FOO"));
        Assert.Equal(":3", C.Call("ZCOUNT", "z", "2", "+inf"));
        Assert.Equal(":2", C.Call("ZCOUNT", "z", "(2", "4"));
        Assert.Equal(":0", C.Call("ZCOUNT", "nope", "-inf", "+inf"));
        Assert.Equal("-ERR min or max is not a float", C.Call("ZCOUNT", "z", "x", "1"));
        Assert.Equal("-ERR min or max is not a float", C.Call("ZCOUNT", "z", "(", "1"));
    }

    [Fact]
    public void ZRangeVariants()
    {
        Seed();
        Assert.Equal("[a, b, c, d]", C.Call("ZRANGE", "z", "0", "-1"));
        Assert.Equal("[a, 1, b, 2]", C.Call("ZRANGE", "z", "0", "1", "WITHSCORES"));
        Assert.Equal("[d, c]", C.Call("ZRANGE", "z", "0", "1", "REV"));
        Assert.Equal("[d, c]", C.Call("ZREVRANGE", "z", "0", "1"));
        Assert.Equal("[]", C.Call("ZRANGE", "z", "5", "10"));
        Assert.Equal("[]", C.Call("ZRANGE", "nope", "0", "-1"));
        Assert.Equal("[b, c]", C.Call("ZRANGE", "z", "(1", "3", "BYSCORE"));
        Assert.Equal("[c, b]", C.Call("ZRANGE", "z", "3", "(1", "BYSCORE", "REV"));
        Assert.Equal("[c, 3]", C.Call("ZRANGE", "z", "-inf", "+inf", "BYSCORE", "LIMIT", "2", "1", "WITHSCORES"));
        Assert.Equal("[]", C.Call("ZRANGE", "z", "-inf", "+inf", "BYSCORE", "LIMIT", "-1", "1"));
        Assert.Equal("[b, c, d]", C.Call("ZRANGEBYSCORE", "z", "2", "inf"));
        Assert.Equal("[d, c]", C.Call("ZREVRANGEBYSCORE", "z", "+inf", "3"));
        Assert.Equal("[d, 4]", C.Call("ZREVRANGEBYSCORE", "z", "+inf", "-inf", "WITHSCORES", "LIMIT", "0", "1"));
        Assert.Equal("-ERR syntax error, LIMIT is only supported in combination with either BYSCORE or BYLEX", C.Call("ZRANGE", "z", "0", "1", "LIMIT", "0", "1"));
        Assert.Equal("-ERR syntax error, LIMIT is only supported in combination with either BYSCORE or BYLEX", C.Call("ZREVRANGE", "z", "0", "1", "LIMIT", "0", "1"));
        Assert.Equal("-ERR syntax error, WITHSCORES not supported in combination with BYLEX", C.Call("ZRANGE", "z", "-", "+", "BYLEX", "WITHSCORES"));
        Assert.Equal("-ERR syntax error, WITHSCORES not supported in combination with BYLEX", C.Call("ZRANGEBYLEX", "z", "-", "+", "WITHSCORES"));
        Assert.Equal("-ERR syntax error", C.Call("ZRANGEBYSCORE", "z", "0", "1", "REV"));
        Assert.Equal("-ERR syntax error", C.Call("ZRANGE", "z", "0", "1", "BYSCORE", "BYLEX"));
        Assert.Equal("-ERR min or max is not a float", C.Call("ZRANGEBYSCORE", "z", "a", "1"));
        Assert.Equal("-ERR value is not an integer or out of range", C.Call("ZRANGE", "z", "a", "1"));

        C.Call("ZADD", "lex", "0", "a", "0", "b", "0", "c", "0", "d", "0", "e");
        Assert.Equal("[a, b, c]", C.Call("ZRANGEBYLEX", "lex", "-", "[c"));
        Assert.Equal("[b, c]", C.Call("ZRANGEBYLEX", "lex", "(a", "(d"));
        Assert.Equal("[e, d]", C.Call("ZREVRANGEBYLEX", "lex", "+", "(c"));
        Assert.Equal("[c]", C.Call("ZRANGE", "lex", "-", "+", "BYLEX", "LIMIT", "2", "1"));
        Assert.Equal("[d, c]", C.Call("ZRANGE", "lex", "[d", "[b", "BYLEX", "REV", "LIMIT", "0", "2"));
        Assert.Equal(":3", C.Call("ZLEXCOUNT", "lex", "[b", "[d"));
        Assert.Equal("-ERR min or max not valid string range item", C.Call("ZRANGEBYLEX", "lex", "a", "+"));
        Assert.Equal("-ERR min or max not valid string range item", C.Call("ZLEXCOUNT", "lex", "-", "z"));

        Assert.Equal(":2", C.Call("ZRANGESTORE", "dst", "z", "0", "1"));
        Assert.Equal("[a, 1, b, 2]", C.Call("ZRANGE", "dst", "0", "-1", "WITHSCORES"));
        Assert.Equal(":0", C.Call("ZRANGESTORE", "dst", "z", "10", "20"));
        Assert.Equal(":0", C.Call("EXISTS", "dst"));
        Assert.Equal(":2", C.Call("ZRANGESTORE", "dst", "lex", "[b", "[c", "BYLEX"));
        Assert.Equal("-ERR syntax error", C.Call("ZRANGESTORE", "dst", "z", "0", "1", "WITHSCORES"));
    }

    [Fact]
    public void Resp3Shapes()
    {
        Seed();
        using var c3 = Resp3Client();
        Assert.Equal(",1", c3.Call("ZSCORE", "z", "a"));
        Assert.Equal("[,1, (null)]", c3.Call("ZMSCORE", "z", "a", "zz"));
        Assert.Equal(",3.5", c3.Call("ZINCRBY", "z", "2.5", "a"));
        c3.Call("ZADD", "z", "1", "a");
        Assert.Equal("[[a, ,1], [b, ,2]]", c3.Call("ZRANGE", "z", "0", "1", "WITHSCORES"));
        Assert.Equal("[[d, ,4]]", c3.Call("ZREVRANGEBYSCORE", "z", "+inf", "4", "WITHSCORES"));
        Assert.Equal("[a, b]", c3.Call("ZRANGE", "z", "0", "1"));
        Assert.Equal("[:1, ,2]", c3.Call("ZRANK", "z", "b", "WITHSCORE"));
        Assert.Equal("[a, ,1]", c3.Call("ZPOPMIN", "z"));
        Assert.Equal("[[b, ,2]]", c3.Call("ZPOPMIN", "z", "1"));
        Assert.Equal("[[d, ,4], [c, ,3]]", c3.Call("ZPOPMAX", "z", "5"));
        Assert.Equal("[]", c3.Call("ZPOPMAX", "z"));
        Seed();
        Assert.Equal("[z, [[a, ,1], [b, ,2]]]", c3.Call("ZMPOP", "1", "z", "MIN", "COUNT", "2"));
        Assert.Equal("[z, d, ,4]", c3.Call("BZPOPMAX", "z", "0"));
        Assert.Equal("[[c, ,3]]", c3.Call("ZRANDMEMBER", "z", "1", "WITHSCORES"));
        Assert.Equal("[[c, ,3]]", c3.Call("ZUNION", "1", "z", "WITHSCORES"));
        Assert.Equal("[0, [c, 3]]", c3.Call("ZSCAN", "z", "0"));
        Assert.Equal("(null)", c3.Call("ZRANK", "z", "zz", "WITHSCORE"));
    }

    [Fact]
    public void Resp2Shapes()
    {
        Seed();
        Assert.Equal("[a, 1]", C.Call("ZPOPMIN", "z"));
        Assert.Equal("[b, 2, c, 3]", C.Call("ZPOPMIN", "z", "2"));
        Assert.Equal("[]", C.Call("ZPOPMIN", "z", "0"));
        Assert.Equal("[]", C.Call("ZPOPMIN", "nope"));
        Assert.Equal("-ERR value is out of range, must be positive", C.Call("ZPOPMIN", "z", "-1"));
        Assert.Equal("-ERR syntax error", C.Call("ZPOPMIN", "z", "1", "2"));
        Assert.Equal("[z, [[d, 4]]]", C.Call("ZMPOP", "1", "z", "MAX"));
        Assert.Equal("(nilarray)", C.Call("ZMPOP", "1", "z", "MAX"));
        Assert.Equal("-ERR numkeys should be greater than 0", C.Call("ZMPOP", "0", "z", "MAX"));
        Assert.Equal("-ERR syntax error", C.Call("ZMPOP", "1", "z", "MIDDLE"));
        Assert.Equal("-ERR count should be greater than 0", C.Call("ZMPOP", "1", "z", "MAX", "COUNT", "0"));
    }

    [Fact]
    public void RemoveRanges()
    {
        Seed();
        Assert.Equal(":2", C.Call("ZREM", "z", "a", "zz", "b"));
        Assert.Equal(":0", C.Call("ZREM", "nope", "a"));
        Seed();
        Assert.Equal(":2", C.Call("ZREMRANGEBYRANK", "z", "0", "1"));
        Assert.Equal("[c, d]", C.Call("ZRANGE", "z", "0", "-1"));
        Seed();
        Assert.Equal(":2", C.Call("ZREMRANGEBYSCORE", "z", "(1", "3"));
        Assert.Equal("[a, d]", C.Call("ZRANGE", "z", "0", "-1"));
        Assert.Equal("-ERR min or max is not a float", C.Call("ZREMRANGEBYSCORE", "z", "x", "3"));
        C.Call("ZADD", "lex", "0", "a", "0", "b", "0", "c");
        Assert.Equal(":2", C.Call("ZREMRANGEBYLEX", "lex", "[a", "(c"));
        Assert.Equal(":1", C.Call("ZREMRANGEBYLEX", "lex", "-", "+"));
        Assert.Equal(":0", C.Call("EXISTS", "lex"));
        Assert.Equal(":0", C.Call("ZREMRANGEBYRANK", "nope", "0", "-1"));
    }

    [Fact]
    public void SetOperations()
    {
        C.Call("ZADD", "z1", "1", "a", "2", "b", "3", "c");
        C.Call("ZADD", "z2", "10", "b", "20", "c", "30", "d");
        C.Call("SADD", "s", "a", "d");
        Assert.Equal("[a, 1, b, 12, c, 23, d, 30]", C.Call("ZUNION", "2", "z1", "z2", "WITHSCORES"));
        Assert.Equal("[a, 3, b, 14, c, 26, d, 31]", C.Call("ZUNION", "3", "z1", "z2", "s", "WEIGHTS", "2", "1", "1", "WITHSCORES"));
        Assert.Equal("[b, 10, c, 20]", C.Call("ZINTER", "2", "z1", "z2", "AGGREGATE", "MAX", "WITHSCORES"));
        Assert.Equal("[b, 2, c, 3]", C.Call("ZINTER", "2", "z1", "z2", "AGGREGATE", "MIN", "WITHSCORES"));
        Assert.Equal("[a]", C.Call("ZDIFF", "2", "z1", "z2"));
        Assert.Equal("[a, 1]", C.Call("ZDIFF", "2", "z1", "z2", "WITHSCORES"));
        Assert.Equal("[]", C.Call("ZINTER", "2", "z1", "nope"));
        Assert.Equal(":4", C.Call("ZUNIONSTORE", "d", "2", "z1", "z2"));
        Assert.Equal(":2", C.Call("ZINTERSTORE", "d", "2", "z1", "z2", "WEIGHTS", "1", "0"));
        Assert.Equal("[b, 2, c, 3]", C.Call("ZRANGE", "d", "0", "-1", "WITHSCORES"));
        Assert.Equal(":1", C.Call("ZDIFFSTORE", "d", "2", "z1", "z2"));
        Assert.Equal(":0", C.Call("ZINTERSTORE", "d", "2", "z1", "nope"));
        Assert.Equal(":0", C.Call("EXISTS", "d"));
        Assert.Equal(":2", C.Call("ZINTERCARD", "2", "z1", "z2"));
        Assert.Equal(":1", C.Call("ZINTERCARD", "2", "z1", "z2", "LIMIT", "1"));
        Assert.Equal("-ERR at least 1 input key is needed for 'zunionstore' command", C.Call("ZUNIONSTORE", "d", "0", "z1"));
        Assert.Equal("-ERR at least 1 input key is needed for 'zunion' command", C.Call("ZUNION", "0", "z1"));
        Assert.Equal("-ERR syntax error", C.Call("ZUNION", "5", "z1"));
        Assert.Equal("-ERR syntax error", C.Call("ZDIFF", "2", "z1", "z2", "WEIGHTS", "1", "2"));
        Assert.Equal("-ERR syntax error", C.Call("ZUNIONSTORE", "d", "1", "z1", "WITHSCORES"));
        Assert.Equal("-ERR syntax error", C.Call("ZUNION", "1", "z1", "AGGREGATE", "AVG"));
        Assert.Equal("-ERR weight value is not a float", C.Call("ZUNION", "1", "z1", "WEIGHTS", "x"));
        Assert.Equal("-ERR LIMIT can't be negative", C.Call("ZINTERCARD", "1", "z1", "LIMIT", "-1"));
        C.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("ZUNION", "2", "z1", "str"));

        C.Call("ZADD", "inf1", "inf", "x");
        C.Call("ZADD", "inf2", "-inf", "x");
        Assert.Equal("[x, 0]", C.Call("ZUNION", "2", "inf1", "inf2", "WITHSCORES"));
    }

    [Fact]
    public void RandMemberAndScan()
    {
        Seed();
        Assert.Contains(C.Call("ZRANDMEMBER", "z"), new[] { "a", "b", "c", "d" });
        Assert.Equal("(nil)", C.Call("ZRANDMEMBER", "nope"));
        Assert.Equal(4, C.Call("ZRANDMEMBER", "z", "10").Split(',').Length);
        Assert.Equal(6, C.Call("ZRANDMEMBER", "z", "-3", "WITHSCORES").Split(',').Length);
        Assert.Equal("[]", C.Call("ZRANDMEMBER", "nope", "3"));
        Assert.Equal("-ERR syntax error", C.Call("ZRANDMEMBER", "z", "1", "FOO"));
        Assert.Equal("[0, [a, 1, b, 2, c, 3, d, 4]]", C.Call("ZSCAN", "z", "0"));
        Assert.Equal("[0, [b, 2]]", C.Call("ZSCAN", "z", "0", "MATCH", "b"));
    }

    [Fact]
    public void BlockingPops()
    {
        using var c2 = Srv.Client();
        c2.SendOnly("BZPOPMIN", "z1", "z2", "0");
        WaitBlocked();
        TakePropagated();
        C.Call("ZADD", "z2", "5", "m", "6", "n");
        Assert.Equal("[z2, m, 5]", c2.Read());
        Assert.Contains("ZPOPMIN z2", TakePropagated());
        Assert.Equal("(nilarray)", C.Call("BZPOPMAX", "z1", "0.05"));

        c2.SendOnly("BZMPOP", "0", "1", "z3", "MAX", "COUNT", "2");
        WaitBlocked();
        C.Call("ZADD", "z3", "1", "a", "2", "b", "3", "c");
        Assert.Equal("[z3, [[c, 3], [b, 2]]]", c2.Read());
        Assert.Contains("ZPOPMAX z3 2", TakePropagated());

        C.Call("MULTI");
        C.Call("BZPOPMIN", "nope", "0");
        C.Call("BZMPOP", "0", "1", "nope", "MIN");
        Assert.Equal("[(nilarray), (nilarray)]", C.Call("EXEC"));
    }

    [Fact]
    public void Notifications()
    {
        using var sub = EventSubscriber();
        C.Call("ZADD", "z", "1", "a", "2", "b");
        Assert.Equal("zadd z", NextEvent(sub));
        C.Call("ZINCRBY", "z", "1", "a");
        Assert.Equal("zincr z", NextEvent(sub));
        C.Call("ZADD", "z", "NX", "1", "a");
        C.Call("ZREM", "z", "a");
        Assert.Equal("zrem z", NextEvent(sub));
        C.Call("ZPOPMIN", "z");
        Assert.Equal("zpopmin z", NextEvent(sub));
        Assert.Equal("del z", NextEvent(sub));
    }
}
