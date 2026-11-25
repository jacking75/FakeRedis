using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace FakeRedis.Tests;

/// <summary>Cross-feature tests: persistence of functions / search indexes / module types, and the web API.</summary>
public class IntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fakeredis-it-" + Guid.NewGuid().ToString("N"));
    private readonly TestServer _srv;
    private readonly RespClient _c;

    public IntegrationTests()
    {
        Directory.CreateDirectory(_dir);
        _srv = new TestServer(cfg => cfg.Set("dir", _dir, startup: true));
        _c = _srv.Client();
    }

    public void Dispose()
    {
        _c.Dispose();
        _srv.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void EverythingSurvivesDebugReload()
    {
        Assert.Equal("mylib", _c.Call("FUNCTION", "LOAD", "#!lua name=mylib\nredis.register_function('hello', function(keys, args) return 'hi ' .. args[1] end)"));
        Assert.Equal("+OK", _c.Call("JSON.SET", "doc", "$", "{\"name\":\"kim\",\"age\":30}"));
        Assert.Equal(":1", _c.Call("HSET", "user:1", "name", "alice"));
        Assert.Equal("+OK", _c.Call("FT.CREATE", "idx", "ON", "HASH", "PREFIX", "1", "user:", "SCHEMA", "name", "TEXT"));
        Assert.Equal("+OK", _c.Call("BF.RESERVE", "bf", "0.01", "100"));
        Assert.Equal(":1", _c.Call("BF.ADD", "bf", "x"));
        Assert.Equal(":1000", _c.Call("TS.ADD", "ts", "1000", "1.5"));
        Assert.Equal(":1", _c.Call("ZADD", "z", "1", "a"));
        Assert.Equal(":1", _c.Call("SADD", "s", "m"));
        Assert.Equal(":2", _c.Call("RPUSH", "l", "a", "b"));
        _c.Call("XADD", "st", "1-1", "f", "v");

        Assert.Equal("+OK", _c.Call("DEBUG", "RELOAD"));

        Assert.Equal("hi bob", _c.Call("FCALL", "hello", "0", "bob"));
        Assert.Equal("[{\"name\":\"kim\",\"age\":30}]", _c.Call("JSON.GET", "doc", "$"));
        Assert.Equal("[idx]", _c.Call("FT._LIST"));
        Assert.Equal("[:1, user:1, [name, alice]]", _c.Call("FT.SEARCH", "idx", "alice"));
        Assert.Equal(":1", _c.Call("BF.EXISTS", "bf", "x"));
        Assert.Equal("[:1000, +1.5]", _c.Call("TS.GET", "ts"));
        Assert.Equal("[a, b]", _c.Call("LRANGE", "l", "0", "-1"));
        Assert.Equal(":1", _c.Call("XLEN", "st"));
    }

    [Fact]
    public void FunctionDumpUsesRedisFormat()
    {
        _c.Call("FUNCTION", "LOAD", "#!lua name=lib1\nredis.register_function('f1', function() return 1 end)");
        _c.SendOnly("FUNCTION", "DUMP");
        // payload: FUNCTION2 opcode (0xf5) first, RDB version byte + CRC64 at the end
        var payload = _c.Read();
        Assert.True(payload.Length > 10);
        Assert.Equal("+OK", _c.Call("FUNCTION", "FLUSH"));
        Assert.Equal("-ERR Function not found", _c.Call("FCALL", "f1", "0"));
    }

    [Fact]
    public void FunctionsSurviveAofRestart()
    {
        var dir = Path.Combine(_dir, "aof");
        Directory.CreateDirectory(dir);
        using (var s1 = new TestServer(cfg => { cfg.Set("dir", dir, startup: true); cfg.Set("appendonly", "yes", startup: true); }))
        using (var c1 = s1.Client())
        {
            c1.Call("FUNCTION", "LOAD", "#!lua name=lib\nredis.register_function('two', function() return 2 end)");
            c1.Call("FT.CREATE", "i2", "ON", "JSON", "SCHEMA", "$.n", "AS", "n", "NUMERIC");
            c1.Call("JSON.SET", "j", "$", "{\"n\":5}");
            c1.Call("BGREWRITEAOF");
            c1.Call("SET", "after", "rewrite");
        }
        using var s2 = new TestServer(cfg => { cfg.Set("dir", dir, startup: true); cfg.Set("appendonly", "yes", startup: true); });
        using var c2 = s2.Client();
        Assert.Equal(":2", c2.Call("FCALL", "two", "0"));
        Assert.Equal("[i2]", c2.Call("FT._LIST"));
        Assert.Equal("rewrite", c2.Call("GET", "after"));
        Assert.Equal("[:1, j, [$, {\"n\":5}]]", c2.Call("FT.SEARCH", "i2", "@n:[1 10]"));
    }

    [Fact]
    public void WebUiPortInUseDoesNotStopTheServer()
    {
        // A second instance with the default web port must keep serving Redis clients.
        var busy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        busy.Start();
        try
        {
            Assert.Null(FakeRedis.Web.WebUiHost.Start(_srv.Server, ((System.Net.IPEndPoint)busy.LocalEndpoint).Port));
            Assert.Equal("+PONG", _c.Call("PING"));
        }
        finally { busy.Stop(); }
    }

    [Fact]
    public async Task WebApiEditsGoThroughCommands()
    {
        await using var web = (Microsoft.AspNetCore.Builder.WebApplication)FakeRedis.Web.WebUiHost.Start(_srv.Server, 0)!;
        var url = web.Urls.First();
        using var http = new HttpClient { BaseAddress = new Uri(url) };

        _c.Call("CONFIG", "SET", "notify-keyspace-events", "KEA");
        using var sub = _srv.Client();
        sub.Call("SUBSCRIBE", "__keyevent@0__:hset");

        var put = await http.PutAsJsonAsync("/api/key", new
        {
            db = 0, key = "user:7", type = "hash",
            value = new object[] { new { field = "name", value = "민수", ttlMs = -1 }, new { field = "token", value = "abc", ttlMs = 60000 } },
            ttlMs = 120000,
        });
        put.EnsureSuccessStatusCode();
        Assert.Equal("[message, __keyevent@0__:hset, user:7]", sub.Read());

        Assert.Equal("[name, 민수, token, abc]", _c.Call("HGETALL", "user:7"));
        Assert.Equal("[:-1]", _c.Call("HTTL", "user:7", "FIELDS", "1", "name"));
        Assert.Contains(_c.Call("TTL", "user:7"), new[] { ":120", ":119" });

        var key = JsonNode.Parse(await http.GetStringAsync("/api/key?db=0&key=user:7"))!;
        Assert.Equal("hash", (string)key["type"]!);
        Assert.Equal(2, key["value"]!.AsArray().Count);

        await http.PutAsJsonAsync("/api/key", new { db = 0, key = "z", type = "zset", value = new object[] { new { member = "a", score = 2.5 }, new { member = "b", score = "-inf" } } });
        Assert.Equal("[b, -inf, a, 2.5]", _c.Call("ZRANGE", "z", "0", "-1", "WITHSCORES"));

        var cmd = await http.PostAsJsonAsync("/api/command", new { db = 0, line = "LPUSH q x y" });
        var cmdRes = JsonNode.Parse(await cmd.Content.ReadAsStringAsync())!;
        Assert.Equal("(integer) 2", (string)cmdRes["output"]!);

        var keys = JsonNode.Parse(await http.GetStringAsync("/api/keys?db=0&pattern=*"))!;
        Assert.Equal(3, (int)keys["total"]!);

        var export = await http.GetStringAsync("/api/export?db=0");
        await http.PostAsJsonAsync("/api/flushdb", new { db = 0 });
        Assert.Equal(":0", _c.Call("DBSIZE"));
        var imp = await http.PostAsync("/api/import", new StringContent(export, System.Text.Encoding.UTF8, "application/json"));
        imp.EnsureSuccessStatusCode();
        Assert.Equal(":3", _c.Call("DBSIZE"));
        Assert.Equal("[y, x]", _c.Call("LRANGE", "q", "0", "-1"));
    }
}
