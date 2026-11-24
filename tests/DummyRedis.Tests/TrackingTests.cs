namespace DummyRedis.Tests;

public class TrackingTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;
    private readonly RespClient _w;

    public TrackingTests()
    {
        _c = _srv.Client();
        _w = _srv.Client();
    }

    public void Dispose() { _c.Dispose(); _w.Dispose(); _srv.Dispose(); }

    private void Resp3() => Assert.StartsWith("{server: redis", _c.Call("HELLO", "3"));

    [Fact]
    public void DefaultModeResp3()
    {
        Resp3();
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON"));
        Assert.Equal("(null)", _c.Call("GET", "k"));
        Assert.Equal("+OK", _w.Call("SET", "k", "v"));
        Assert.Equal(">[invalidate, [k]]", _c.Read());
        // invalidation is one-shot until the key is read again
        Assert.Equal("+OK", _w.Call("SET", "k", "v2"));
        Assert.Equal("+PONG", _c.Call("PING"));
        Assert.Equal("v2", _c.Call("GET", "k"));
        Assert.Equal(":1", _w.Call("DEL", "k"));
        Assert.Equal(">[invalidate, [k]]", _c.Read());
        // multi-key reads
        Assert.Equal("[(null), (null)]", _c.Call("MGET", "a", "b"));
        Assert.Equal("+OK", _w.Call("MSET", "a", "1", "b", "2"));
        Assert.Equal(">[invalidate, [a]]", _c.Read());
        Assert.Equal(">[invalidate, [b]]", _c.Read());
        // write commands do not track keys
        Assert.Equal(":1", _c.Call("INCR", "n"));
        Assert.Equal(":2", _w.Call("INCR", "n"));
        Assert.Equal("+PONG", _c.Call("PING"));
    }

    [Fact]
    public void OwnWritesInvalidateAfterReplyAndNoLoop()
    {
        Resp3();
        _c.Call("CLIENT", "TRACKING", "ON");
        _c.Call("GET", "k");
        Assert.Equal("+OK", _c.Call("SET", "k", "v"));
        Assert.Equal(">[invalidate, [k]]", _c.Read());

        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "NOLOOP"));
        _c.Call("GET", "k");
        Assert.Equal("+OK", _c.Call("SET", "k", "v"));
        Assert.Equal("+PONG", _c.Call("PING"));
    }

    [Fact]
    public void Resp2Redirect()
    {
        var rid = _w.Call("CLIENT", "ID")[1..];
        Assert.Equal("[subscribe, __redis__:invalidate, :1]", _w.Call("SUBSCRIBE", "__redis__:invalidate"));
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "REDIRECT", rid));
        Assert.Equal(":" + rid, _c.Call("CLIENT", "GETREDIR"));
        Assert.Contains($"redir={rid}", _c.Call("CLIENT", "INFO"));
        Assert.Contains("flags=t", _c.Call("CLIENT", "INFO"));
        _c.Call("GET", "k");
        Assert.Equal("+OK", _c.Call("SET", "k", "1"));
        Assert.Equal("[message, __redis__:invalidate, [k]]", _w.Read());
        _c.Call("GET", "k");
        Assert.Equal("+OK", _c.Call("FLUSHALL"));
        Assert.Equal("[message, __redis__:invalidate, (nil)]", _w.Read());
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "OFF"));
        Assert.Equal(":-1", _c.Call("CLIENT", "GETREDIR"));
        Assert.Contains("redir=-1", _c.Call("CLIENT", "INFO"));
    }

    [Fact]
    public void BroadcastMode()
    {
        Resp3();
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "BCAST", "PREFIX", "user:", "PREFIX", "obj:"));
        _w.Call("SET", "other", "x");
        _w.Call("SET", "user:1", "x");
        Assert.Equal(">[invalidate, [user:1]]", _c.Read());
        _w.Call("MSET", "user:2", "x", "obj:1", "y", "user:3", "z");
        Assert.Equal(">[invalidate, [user:2, user:3]]", _c.Read());
        Assert.Equal(">[invalidate, [obj:1]]", _c.Read());
        Assert.Equal("+PONG", _c.Call("PING"));
        Assert.Equal("{flags: ~[on, bcast], redirect: :0, prefixes: [user:, obj:]}", _c.Call("CLIENT", "TRACKINGINFO"));
        Assert.Equal("-ERR Prefix 'user:x' overlaps with an existing prefix 'user:'. Prefixes for a single client must not overlap.",
            _c.Call("CLIENT", "TRACKING", "ON", "BCAST", "PREFIX", "user:x"));
        Assert.Equal("-ERR You can't switch BCAST mode on/off before disabling tracking for this client, and then re-enabling it with a different mode.",
            _c.Call("CLIENT", "TRACKING", "ON"));
        Assert.Contains("tracking_total_prefixes:2", _w.Call("INFO", "stats"));
    }

    [Fact]
    public void BroadcastAllKeys()
    {
        Resp3();
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "BCAST"));
        _w.Call("SET", "anything", "x");
        Assert.Equal(">[invalidate, [anything]]", _c.Read());
    }

    [Fact]
    public void FlushAllSendsNullInvalidation()
    {
        Resp3();
        _c.Call("CLIENT", "TRACKING", "ON");
        _c.Call("GET", "k");
        _w.Call("SET", "x", "1");
        Assert.Equal("+OK", _w.Call("FLUSHALL"));
        Assert.Equal(">[invalidate, (null)]", _c.Read());
        Assert.Equal("+OK", _c.Call("FLUSHDB"));
        Assert.Equal(">[invalidate, (null)]", _c.Read());
    }

    [Fact]
    public void OptInOptOut()
    {
        Resp3();
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "OPTIN"));
        _c.Call("GET", "a");
        Assert.Equal("+OK", _c.Call("CLIENT", "CACHING", "YES"));
        Assert.Equal("{flags: ~[on, optin, caching-yes], redirect: :0, prefixes: []}", _c.Call("CLIENT", "TRACKINGINFO"));
        Assert.Equal("+OK", _c.Call("CLIENT", "CACHING", "YES"));
        _c.Call("GET", "b");
        _c.Call("GET", "c");
        _w.Call("SET", "a", "1");
        _w.Call("SET", "b", "1");
        _w.Call("SET", "c", "1");
        Assert.Equal(">[invalidate, [b]]", _c.Read());
        Assert.Equal("+PONG", _c.Call("PING"));
        Assert.Equal("-ERR CLIENT CACHING NO is only valid when tracking is enabled in OPTOUT mode.", _c.Call("CLIENT", "CACHING", "NO"));
        Assert.Equal("-ERR You can't switch OPTIN/OPTOUT mode before disabling tracking for this client, and then re-enabling it with a different mode.",
            _c.Call("CLIENT", "TRACKING", "ON", "OPTOUT"));

        _c.Call("CLIENT", "TRACKING", "OFF");
        Assert.Equal("+OK", _c.Call("CLIENT", "TRACKING", "ON", "OPTOUT"));
        Assert.Equal("+OK", _c.Call("CLIENT", "CACHING", "NO"));
        _c.Call("GET", "a");
        _c.Call("GET", "b");
        _w.Call("SET", "a", "2");
        _w.Call("SET", "b", "2");
        Assert.Equal(">[invalidate, [b]]", _c.Read());
        Assert.Equal("+PONG", _c.Call("PING"));
    }

    [Fact]
    public void Errors()
    {
        Assert.Equal("-ERR PREFIX option requires BCAST mode to be enabled", _c.Call("CLIENT", "TRACKING", "ON", "PREFIX", "x"));
        Assert.Equal("-ERR You can't use both OPTIN and OPTOUT", _c.Call("CLIENT", "TRACKING", "ON", "OPTIN", "OPTOUT"));
        Assert.Equal("-ERR OPTIN and OPTOUT are not compatible with BCAST", _c.Call("CLIENT", "TRACKING", "ON", "BCAST", "OPTIN"));
        Assert.Equal("-ERR The client ID you want redirect to does not exist", _c.Call("CLIENT", "TRACKING", "ON", "REDIRECT", "999999"));
        Assert.Equal("-ERR Prefix 'a' overlaps with another provided prefix 'ab'. Prefixes for a single client must not overlap.",
            _c.Call("CLIENT", "TRACKING", "ON", "BCAST", "PREFIX", "a", "PREFIX", "ab"));
        Assert.Equal("-ERR syntax error", _c.Call("CLIENT", "TRACKING", "MAYBE"));
        Assert.Equal("-ERR syntax error", _c.Call("CLIENT", "TRACKING", "ON", "FOO"));
        Assert.Equal("-ERR CLIENT CACHING can be called only when the client is in tracking mode with OPTIN or OPTOUT mode enabled", _c.Call("CLIENT", "CACHING", "YES"));
        _c.Call("CLIENT", "TRACKING", "ON");
        Assert.Equal("-ERR CLIENT CACHING YES is only valid when tracking is enabled in OPTIN mode.", _c.Call("CLIENT", "CACHING", "YES"));
        Assert.Equal("-ERR syntax error", _c.Call("CLIENT", "CACHING", "MAYBE"));
    }

    [Fact]
    public void TrackingInfoAndStats()
    {
        Assert.Equal("[flags, [off], redirect, :-1, prefixes, []]", _c.Call("CLIENT", "TRACKINGINFO"));
        Assert.Equal(":-1", _c.Call("CLIENT", "GETREDIR"));
        _c.Call("CLIENT", "TRACKING", "ON", "NOLOOP");
        Assert.Equal("[flags, [on, noloop], redirect, :0, prefixes, []]", _c.Call("CLIENT", "TRACKINGINFO"));
        Assert.Equal(":0", _c.Call("CLIENT", "GETREDIR"));
        _c.Call("GET", "k1");
        _c.Call("GET", "k2");
        Assert.Contains("tracking_clients:1", _w.Call("INFO", "clients"));
        var stats = _w.Call("INFO", "stats");
        Assert.Contains("tracking_total_keys:2", stats);
        Assert.Contains("tracking_total_items:2", stats);
        Assert.Equal("+RESET", _c.Call("RESET"));
        Assert.Equal("[flags, [off], redirect, :-1, prefixes, []]", _c.Call("CLIENT", "TRACKINGINFO"));
        Assert.Contains("redir=-1", _c.Call("CLIENT", "INFO"));
    }

    [Fact]
    public void BrokenRedirect()
    {
        Resp3();
        var other = _srv.Client();
        var rid = other.Call("CLIENT", "ID")[1..];
        _c.Call("CLIENT", "TRACKING", "ON", "REDIRECT", rid);
        _c.Call("GET", "k");
        other.Dispose();
        for (int i = 0; i < 100 && _w.Call("CLIENT", "LIST", "ID", rid).Length > 0; i++) Thread.Sleep(20);
        _w.Call("SET", "k", "v");
        Assert.Equal($">[tracking-redir-broken, :{rid}]", _c.Read());
        Assert.Equal($"{{flags: ~[on, broken_redirect], redirect: :{rid}, prefixes: []}}", _c.Call("CLIENT", "TRACKINGINFO"));
    }
}
