namespace DummyRedis.Tests;

/// <summary>Shared helpers for the collection test classes.</summary>
public abstract class CollectionTestBase : IDisposable
{
    protected readonly TestServer Srv = new();
    protected readonly RespClient C;
    protected readonly List<string> Propagated = new();

    protected CollectionTestBase()
    {
        C = Srv.Client();
        Srv.Server.Propagated += (_, args) => { lock (Propagated) Propagated.Add(string.Join(" ", args)); };
    }

    public void Dispose() { C.Dispose(); Srv.Dispose(); }

    protected List<string> TakePropagated()
    {
        lock (Propagated)
        {
            var r = Propagated.ToList();
            Propagated.Clear();
            return r;
        }
    }

    protected void WaitBlocked(int n = 1)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            lock (Srv.Server.Lock) if (Srv.Server.BlockedClientCount >= n) return;
            Thread.Sleep(10);
        }
        throw new TimeoutException("client did not block");
    }

    protected RespClient Resp3Client()
    {
        var c = Srv.Client();
        c.Call("HELLO", "3");
        return c;
    }

    /// <summary>Subscribes to keyevent notifications and returns the subscriber client.</summary>
    protected RespClient EventSubscriber()
    {
        C.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        var sub = Srv.Client();
        sub.Call("PSUBSCRIBE", "__keyevent@0__:*");
        return sub;
    }

    /// <summary>Reads the next keyevent notification as "event key".</summary>
    protected static string NextEvent(RespClient sub)
    {
        var v = (List<object?>)sub.ReadValue()!;
        var channel = (string)v[2]!;
        return channel[(channel.IndexOf("__:", StringComparison.Ordinal) + 3)..] + " " + (string)v[3]!;
    }
}

public class ListTests : CollectionTestBase
{
    [Fact]
    public void PushPopBasics()
    {
        Assert.Equal(":3", C.Call("RPUSH", "l", "a", "b", "c"));
        Assert.Equal(":5", C.Call("LPUSH", "l", "x", "y"));
        Assert.Equal("[y, x, a, b, c]", C.Call("LRANGE", "l", "0", "-1"));
        Assert.Equal(":0", C.Call("LPUSHX", "nope", "a"));
        Assert.Equal(":0", C.Call("RPUSHX", "nope", "a"));
        Assert.Equal(":6", C.Call("RPUSHX", "l", "z"));
        Assert.Equal("y", C.Call("LPOP", "l"));
        Assert.Equal("z", C.Call("RPOP", "l"));
        Assert.Equal("[x, a]", C.Call("LPOP", "l", "2"));
        Assert.Equal("[c, b]", C.Call("RPOP", "l", "10"));
        Assert.Equal(":0", C.Call("EXISTS", "l"));
        Assert.Equal("(nil)", C.Call("LPOP", "l"));
        Assert.Equal("(nilarray)", C.Call("LPOP", "l", "1"));
        Assert.Equal("(nilarray)", C.Call("LPOP", "l", "0"));
        C.Call("RPUSH", "l", "a");
        Assert.Equal("[]", C.Call("LPOP", "l", "0"));
        Assert.Equal("-ERR value is out of range, must be positive", C.Call("LPOP", "l", "-1"));
        Assert.Equal("-ERR value is out of range, must be positive", C.Call("LPOP", "l", "abc"));
        Assert.Equal("-ERR wrong number of arguments for 'lpop' command", C.Call("LPOP", "l", "1", "2"));
        C.Call("SET", "s", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("LPUSH", "s", "a"));
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("LLEN", "s"));
    }

    [Fact]
    public void Resp3NullShapes()
    {
        using var c3 = Resp3Client();
        Assert.Equal("(null)", c3.Call("LPOP", "nope"));
        Assert.Equal("(null)", c3.Call("LPOP", "nope", "2"));
        Assert.Equal("(null)", c3.Call("LMPOP", "1", "nope", "LEFT"));
        Assert.Equal("(null)", c3.Call("BLPOP", "nope", "0.01"));
    }

    [Fact]
    public void RangeIndexSetInsert()
    {
        C.Call("RPUSH", "l", "a", "b", "c", "d");
        Assert.Equal("[b, c]", C.Call("LRANGE", "l", "1", "2"));
        Assert.Equal("[c, d]", C.Call("LRANGE", "l", "-2", "100"));
        Assert.Equal("[]", C.Call("LRANGE", "l", "0", "-10"));
        Assert.Equal("[]", C.Call("LRANGE", "l", "5", "10"));
        Assert.Equal("[]", C.Call("LRANGE", "nope", "0", "-1"));
        Assert.Equal("-ERR value is not an integer or out of range", C.Call("LRANGE", "l", "x", "1"));
        Assert.Equal(":4", C.Call("LLEN", "l"));
        Assert.Equal("d", C.Call("LINDEX", "l", "-1"));
        Assert.Equal("(nil)", C.Call("LINDEX", "l", "10"));
        Assert.Equal("+OK", C.Call("LSET", "l", "0", "A"));
        Assert.Equal("-ERR index out of range", C.Call("LSET", "l", "10", "x"));
        Assert.Equal("-ERR no such key", C.Call("LSET", "nope", "0", "x"));
        Assert.Equal(":5", C.Call("LINSERT", "l", "BEFORE", "b", "ab"));
        Assert.Equal(":6", C.Call("LINSERT", "l", "after", "d", "e"));
        Assert.Equal(":-1", C.Call("LINSERT", "l", "AFTER", "zz", "e"));
        Assert.Equal(":0", C.Call("LINSERT", "nope", "AFTER", "zz", "e"));
        Assert.Equal("-ERR syntax error", C.Call("LINSERT", "l", "MIDDLE", "b", "x"));
        Assert.Equal("[A, ab, b, c, d, e]", C.Call("LRANGE", "l", "0", "-1"));
    }

    [Fact]
    public void RemTrimPos()
    {
        C.Call("RPUSH", "l", "a", "b", "a", "c", "a", "b");
        Assert.Equal(":2", C.Call("LREM", "l", "2", "a"));
        Assert.Equal("[b, c, a, b]", C.Call("LRANGE", "l", "0", "-1"));
        Assert.Equal(":1", C.Call("LREM", "l", "-1", "b"));
        Assert.Equal("[b, c, a]", C.Call("LRANGE", "l", "0", "-1"));
        Assert.Equal(":0", C.Call("LREM", "nope", "0", "a"));
        Assert.Equal("+OK", C.Call("LTRIM", "l", "1", "-1"));
        Assert.Equal("[c, a]", C.Call("LRANGE", "l", "0", "-1"));
        Assert.Equal("+OK", C.Call("LTRIM", "l", "5", "10"));
        Assert.Equal(":0", C.Call("EXISTS", "l"));

        C.Call("RPUSH", "p", "a", "b", "c", "1", "2", "3", "c", "c");
        Assert.Equal(":2", C.Call("LPOS", "p", "c"));
        Assert.Equal(":6", C.Call("LPOS", "p", "c", "RANK", "2"));
        Assert.Equal(":7", C.Call("LPOS", "p", "c", "RANK", "-1"));
        Assert.Equal("[:2, :6]", C.Call("LPOS", "p", "c", "COUNT", "2"));
        Assert.Equal("[:2, :6, :7]", C.Call("LPOS", "p", "c", "COUNT", "0"));
        Assert.Equal("[:7, :6]", C.Call("LPOS", "p", "c", "RANK", "-1", "COUNT", "2"));
        Assert.Equal("[]", C.Call("LPOS", "p", "c", "COUNT", "0", "MAXLEN", "2"));
        Assert.Equal("(nil)", C.Call("LPOS", "p", "zz"));
        Assert.Equal("[]", C.Call("LPOS", "nope", "zz", "COUNT", "1"));
        Assert.Equal("-ERR RANK can't be zero: use 1 to start from the first match, 2 from the second ... or use negative to start from the end of the list", C.Call("LPOS", "p", "c", "RANK", "0"));
        Assert.Equal("-ERR COUNT can't be negative", C.Call("LPOS", "p", "c", "COUNT", "-1"));
        Assert.Equal("-ERR MAXLEN can't be negative", C.Call("LPOS", "p", "c", "MAXLEN", "-1"));
        Assert.Equal("-ERR syntax error", C.Call("LPOS", "p", "c", "FOO"));
    }

    [Fact]
    public void MoveAndMPop()
    {
        C.Call("RPUSH", "a", "1", "2", "3");
        Assert.Equal("1", C.Call("LMOVE", "a", "b", "LEFT", "RIGHT"));
        Assert.Equal("3", C.Call("RPOPLPUSH", "a", "b"));
        Assert.Equal("[3, 1]", C.Call("LRANGE", "b", "0", "-1"));
        Assert.Equal("2", C.Call("LMOVE", "a", "a", "LEFT", "LEFT"));
        Assert.Equal("(nil)", C.Call("LMOVE", "nope", "b", "LEFT", "RIGHT"));
        Assert.Equal("-ERR syntax error", C.Call("LMOVE", "a", "b", "UP", "RIGHT"));
        C.Call("SET", "str", "x");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("LMOVE", "b", "str", "LEFT", "RIGHT"));
        Assert.Equal("(nil)", C.Call("LMOVE", "nope", "str", "LEFT", "RIGHT"));

        C.Call("RPUSH", "m2", "x", "y", "z");
        Assert.Equal("[m2, [x, y]]", C.Call("LMPOP", "2", "m1", "m2", "LEFT", "COUNT", "2"));
        Assert.Equal("[m2, [z]]", C.Call("LMPOP", "2", "m1", "m2", "RIGHT", "COUNT", "5"));
        Assert.Equal("(nilarray)", C.Call("LMPOP", "2", "m1", "m2", "RIGHT"));
        Assert.Equal("-ERR numkeys should be greater than 0", C.Call("LMPOP", "0", "m1", "LEFT"));
        Assert.Equal("-ERR syntax error", C.Call("LMPOP", "5", "m1", "LEFT"));
        Assert.Equal("-ERR syntax error", C.Call("LMPOP", "1", "m1", "MIDDLE"));
        Assert.Equal("-ERR count should be greater than 0", C.Call("LMPOP", "1", "m1", "LEFT", "COUNT", "0"));
        Assert.Equal("-ERR syntax error", C.Call("LMPOP", "1", "m1", "LEFT", "COUNT", "1", "COUNT", "1"));
    }

    [Fact]
    public void BlockingPopIsServedByPush()
    {
        using var c2 = Srv.Client();
        c2.SendOnly("BLPOP", "q1", "q2", "0");
        WaitBlocked();
        TakePropagated();
        Assert.Equal(":2", C.Call("RPUSH", "q2", "a", "b"));
        Assert.Equal("[q2, a]", c2.Read());
        Assert.Equal("[b]", C.Call("LRANGE", "q2", "0", "-1"));
        var prop = TakePropagated();
        Assert.Contains("RPUSH q2 a b", prop);
        Assert.Contains("LPOP q2", prop);

        // immediate
        Assert.Equal("[q2, b]", C.Call("BRPOP", "q1", "q2", "1"));
        // timeout
        Assert.Equal("(nilarray)", C.Call("BLPOP", "q1", "0.05"));
        Assert.Equal("-ERR timeout is negative", C.Call("BLPOP", "q1", "-1"));
        Assert.Equal("-ERR timeout is not a float or out of range", C.Call("BLPOP", "q1", "abc"));
    }

    [Fact]
    public void BlockingIgnoresWrongTypeWrites()
    {
        using var c2 = Srv.Client();
        c2.SendOnly("BLPOP", "q", "0");
        WaitBlocked();
        C.Call("SET", "q", "string");
        C.Call("DEL", "q");
        C.Call("LPUSH", "q", "v");
        Assert.Equal("[q, v]", c2.Read());
    }

    [Fact]
    public void BlockingMoveAndMPop()
    {
        using var c2 = Srv.Client();
        c2.SendOnly("BLMOVE", "src", "dst", "RIGHT", "LEFT", "0");
        WaitBlocked();
        TakePropagated();
        C.Call("RPUSH", "src", "1", "2");
        Assert.Equal("2", c2.Read());
        Assert.Equal("[2]", C.Call("LRANGE", "dst", "0", "-1"));
        Assert.Contains("LMOVE src dst RIGHT LEFT", TakePropagated());

        Assert.Equal("1", C.Call("BRPOPLPUSH", "src", "dst", "0"));
        Assert.Equal("(nilarray)", C.Call("BRPOPLPUSH", "src", "dst", "0.05"));

        c2.SendOnly("BLMPOP", "0", "2", "x", "y", "RIGHT", "COUNT", "2");
        WaitBlocked();
        C.Call("RPUSH", "y", "a", "b", "c");
        Assert.Equal("[y, [c, b]]", c2.Read());
        Assert.Contains("RPOP y 2", TakePropagated());
    }

    [Fact]
    public void BlockingInMultiReturnsImmediately()
    {
        C.Call("MULTI");
        C.Call("BLPOP", "nope", "0");
        C.Call("BLMOVE", "nope", "d", "LEFT", "LEFT", "0");
        Assert.Equal("[(nilarray), (nil)]", C.Call("EXEC"));
    }

    [Fact]
    public void Notifications()
    {
        using var sub = EventSubscriber();
        C.Call("RPUSH", "l", "a", "b");
        Assert.Equal("rpush l", NextEvent(sub));
        C.Call("LPOP", "l");
        Assert.Equal("lpop l", NextEvent(sub));
        C.Call("LSET", "l", "0", "z");
        Assert.Equal("lset l", NextEvent(sub));
        C.Call("RPOP", "l");
        Assert.Equal("rpop l", NextEvent(sub));
        Assert.Equal("del l", NextEvent(sub));
    }

    [Fact]
    public void SortCommand()
    {
        C.Call("RPUSH", "n", "3", "1", "2", "10");
        Assert.Equal("[1, 2, 3, 10]", C.Call("SORT", "n"));
        Assert.Equal("[10, 3, 2, 1]", C.Call("SORT", "n", "DESC"));
        Assert.Equal("[1, 10, 2, 3]", C.Call("SORT", "n", "ALPHA"));
        Assert.Equal("[2, 3]", C.Call("SORT", "n", "LIMIT", "1", "2"));
        Assert.Equal("[3, 1, 2, 10]", C.Call("SORT", "n", "BY", "nosort"));
        Assert.Equal("[10, 2, 1, 3]", C.Call("SORT", "n", "BY", "nosort", "DESC"));
        C.Call("RPUSH", "w", "a", "b");
        Assert.Equal("-ERR One or more scores can't be converted into double", C.Call("SORT", "w"));

        C.Call("MSET", "w_1", "30", "w_2", "10", "w_3", "20", "w_10", "5");
        C.Call("HSET", "h_1", "name", "one");
        C.Call("HSET", "h_2", "name", "two");
        Assert.Equal("[10, 2, 3, 1]", C.Call("SORT", "n", "BY", "w_*"));
        Assert.Equal("[10, 5, (nil), 2, 10, two, 3, 20, (nil), 1, 30, one]", C.Call("SORT", "n", "BY", "w_*", "GET", "#", "GET", "w_*", "GET", "h_*->name"));
        Assert.Equal(":8", C.Call("SORT", "n", "BY", "w_*", "GET", "#", "GET", "h_*->name", "STORE", "g"));
        Assert.Equal("[10, , 2, two, 3, , 1, one]", C.Call("LRANGE", "g", "0", "-1"));
        Assert.Equal("[two, one, (nil), (nil)]", C.Call("SORT", "n", "BY", "h_*->name", "ALPHA", "DESC", "GET", "h_*->name"));
        Assert.Equal(":4", C.Call("SORT", "n", "STORE", "dst"));
        Assert.Equal("[1, 2, 3, 10]", C.Call("LRANGE", "dst", "0", "-1"));
        Assert.Equal(":0", C.Call("SORT", "empty", "STORE", "dst"));
        Assert.Equal(":0", C.Call("EXISTS", "dst"));
        Assert.Equal("-ERR syntax error", C.Call("SORT_RO", "n", "STORE", "dst"));
        Assert.Equal("[1, 2, 3, 10]", C.Call("SORT_RO", "n"));
        C.Call("SET", "str", "x");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", C.Call("SORT", "str"));

        C.Call("SADD", "s", "c", "a", "b");
        Assert.Equal("[a, b, c]", C.Call("SORT", "s", "ALPHA"));
        Assert.Equal(":3", C.Call("SORT", "s", "BY", "nosort", "STORE", "sd"));
        Assert.Equal("[a, b, c]", C.Call("LRANGE", "sd", "0", "-1"));
        C.Call("ZADD", "z", "1", "x", "2", "y", "3", "z");
        Assert.Equal("[z, y, x]", C.Call("SORT", "z", "BY", "nosort", "DESC", "ALPHA"));
        Assert.Equal("[]", C.Call("SORT", "missing"));
    }
}
