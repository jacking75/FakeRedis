namespace DummyRedis.Tests;

public class SetTests : CollectionTestBase
{
    private static string Sorted(string arr) =>
        "[" + string.Join(", ", arr.Trim('~', '[', ']').Split(", ", StringSplitOptions.RemoveEmptyEntries).OrderBy(x => x, StringComparer.Ordinal)) + "]";

    [Fact]
    public void Basics()
    {
        Assert.Equal(":3", C.Call("SADD", "s", "a", "b", "c"));
        Assert.Equal(":1", C.Call("SADD", "s", "a", "d"));
        Assert.Equal(":4", C.Call("SCARD", "s"));
        Assert.Equal(":0", C.Call("SCARD", "nope"));
        Assert.Equal("[a, b, c, d]", Sorted(C.Call("SMEMBERS", "s")));
        Assert.Equal("[]", C.Call("SMEMBERS", "nope"));
        Assert.Equal(":1", C.Call("SISMEMBER", "s", "a"));
        Assert.Equal(":0", C.Call("SISMEMBER", "s", "z"));
        Assert.Equal("[:1, :0, :1]", C.Call("SMISMEMBER", "s", "a", "z", "b"));
        Assert.Equal("[:0]", C.Call("SMISMEMBER", "nope", "a"));
        Assert.Equal(":2", C.Call("SREM", "s", "a", "b", "z"));
        Assert.Equal(":0", C.Call("SREM", "nope", "a"));
        Assert.Equal(":2", C.Call("SREM", "s", "c", "d"));
        Assert.Equal(":0", C.Call("EXISTS", "s"));
        C.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("SADD", "str", "a"));
    }

    [Fact]
    public void Resp3Shapes()
    {
        C.Call("SADD", "s", "a", "b");
        C.Call("SADD", "t", "b", "c");
        using var c3 = Resp3Client();
        Assert.StartsWith("~[", c3.Call("SMEMBERS", "s"));
        Assert.Equal("~[]", c3.Call("SMEMBERS", "nope"));
        Assert.Equal("~[b]", c3.Call("SINTER", "s", "t"));
        Assert.StartsWith("~[", c3.Call("SUNION", "s", "t"));
        Assert.Equal("~[a]", c3.Call("SDIFF", "s", "t"));
        Assert.StartsWith("[", c3.Call("SRANDMEMBER", "s", "2"));
        Assert.StartsWith("~[", c3.Call("SPOP", "s", "1"));
        Assert.Equal("~[]", c3.Call("SPOP", "nope", "1"));
        Assert.Equal("(null)", c3.Call("SPOP", "nope"));
    }

    [Fact]
    public void PopAndRandom()
    {
        C.Call("SADD", "s", "a", "b", "c", "d");
        var m = C.Call("SPOP", "s");
        Assert.Contains(m, new[] { "a", "b", "c", "d" });
        Assert.Equal(":3", C.Call("SCARD", "s"));
        Assert.Equal(2, C.Call("SPOP", "s", "2").Split(',').Length);
        Assert.Equal("[]", C.Call("SPOP", "s", "0"));
        Assert.Equal("-ERR value is out of range, must be positive", C.Call("SPOP", "s", "-1"));
        Assert.Equal("-ERR syntax error", C.Call("SPOP", "s", "1", "2"));
        Assert.Equal("(nil)", C.Call("SPOP", "nope"));
        Assert.Equal("[]", C.Call("SPOP", "nope", "3"));

        C.Call("SADD", "r", "a", "b", "c");
        Assert.Contains(C.Call("SRANDMEMBER", "r"), new[] { "a", "b", "c" });
        Assert.Equal("[a, b, c]", Sorted(C.Call("SRANDMEMBER", "r", "10")));
        Assert.Equal(6, C.Call("SRANDMEMBER", "r", "-6").Split(',').Length);
        Assert.Equal("[]", C.Call("SRANDMEMBER", "r", "0"));
        Assert.Equal("[]", C.Call("SRANDMEMBER", "nope", "5"));
        Assert.Equal("(nil)", C.Call("SRANDMEMBER", "nope"));
        Assert.Equal("-ERR syntax error", C.Call("SRANDMEMBER", "r", "1", "2"));
    }

    [Fact]
    public void PopPropagation()
    {
        C.Call("SADD", "s", "a", "b", "c");
        TakePropagated();
        var m = C.Call("SPOP", "s");
        Assert.Equal(new[] { "SREM s " + m }, TakePropagated());
        C.Call("SPOP", "s", "1");
        Assert.StartsWith("SREM s ", TakePropagated().Single());
        C.Call("SPOP", "s", "5");
        Assert.Equal(new[] { "DEL s" }, TakePropagated());
    }

    [Fact]
    public void Move()
    {
        C.Call("SADD", "a", "x", "y");
        Assert.Equal(":1", C.Call("SMOVE", "a", "b", "x"));
        Assert.Equal(":0", C.Call("SMOVE", "a", "b", "zz"));
        Assert.Equal(":0", C.Call("SMOVE", "nope", "b", "x"));
        Assert.Equal(":1", C.Call("SMOVE", "a", "a", "y"));
        Assert.Equal("[x]", C.Call("SMEMBERS", "b"));
        Assert.Equal(":1", C.Call("SMOVE", "a", "b", "y"));
        Assert.Equal(":0", C.Call("EXISTS", "a"));
        C.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("SMOVE", "b", "str", "x"));
        Assert.Equal(":0", C.Call("SMOVE", "nope", "str", "x"));
    }

    [Fact]
    public void Algebra()
    {
        C.Call("SADD", "a", "1", "2", "3", "4");
        C.Call("SADD", "b", "3", "4", "5");
        C.Call("SADD", "c", "4", "6");
        Assert.Equal("[4]", Sorted(C.Call("SINTER", "a", "b", "c")));
        Assert.Equal("[]", C.Call("SINTER", "a", "nope"));
        Assert.Equal("[1, 2, 3, 4, 5, 6]", Sorted(C.Call("SUNION", "a", "b", "c")));
        Assert.Equal("[1, 2]", Sorted(C.Call("SDIFF", "a", "b", "c")));
        Assert.Equal("[]", C.Call("SDIFF", "nope", "a"));
        Assert.Equal(":2", C.Call("SINTERSTORE", "d", "a", "b"));
        Assert.Equal("[3, 4]", Sorted(C.Call("SMEMBERS", "d")));
        Assert.Equal(":6", C.Call("SUNIONSTORE", "d", "a", "b", "c"));
        Assert.Equal(":2", C.Call("SDIFFSTORE", "d", "a", "b"));
        Assert.Equal(":0", C.Call("SINTERSTORE", "d", "a", "nope"));
        Assert.Equal(":0", C.Call("EXISTS", "d"));
        C.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("SINTER", "nope", "str"));
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("SUNION", "a", "str"));

        Assert.Equal(":2", C.Call("SINTERCARD", "2", "a", "b"));
        Assert.Equal(":1", C.Call("SINTERCARD", "2", "a", "b", "LIMIT", "1"));
        Assert.Equal(":2", C.Call("SINTERCARD", "2", "a", "b", "LIMIT", "0"));
        Assert.Equal("-ERR numkeys should be greater than 0", C.Call("SINTERCARD", "0", "a"));
        Assert.Equal("-ERR Number of keys can't be greater than number of args", C.Call("SINTERCARD", "3", "a", "b"));
        Assert.Equal("-ERR LIMIT can't be negative", C.Call("SINTERCARD", "1", "a", "LIMIT", "-1"));
        Assert.Equal("-ERR syntax error", C.Call("SINTERCARD", "1", "a", "FOO"));
    }

    [Fact]
    public void Scan()
    {
        C.Call("SADD", "s", "apple", "banana", "avocado");
        Assert.Equal("[apple, avocado, banana]", Sorted(C.Call("SSCAN", "s", "0").Replace("[0, [", "[").Replace("]]", "]")));
        Assert.Equal("[apple, avocado]", Sorted(C.Call("SSCAN", "s", "0", "MATCH", "a*").Replace("[0, [", "[").Replace("]]", "]")));
        Assert.Equal("[0, []]", C.Call("SSCAN", "nope", "0"));
    }

    [Fact]
    public void Notifications()
    {
        using var sub = EventSubscriber();
        C.Call("SADD", "s", "a", "b");
        Assert.Equal("sadd s", NextEvent(sub));
        C.Call("SREM", "s", "a");
        Assert.Equal("srem s", NextEvent(sub));
        C.Call("SINTERSTORE", "d", "s");
        Assert.Equal("sinterstore d", NextEvent(sub));
        C.Call("SPOP", "s");
        Assert.Equal("spop s", NextEvent(sub));
        Assert.Equal("del s", NextEvent(sub));
    }
}
