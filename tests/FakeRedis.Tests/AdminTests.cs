using System.Diagnostics;
using System.Text.RegularExpressions;
using FakeRedis.Commands;

namespace FakeRedis.Tests;

public class AdminTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public AdminTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    // ---------------- COMMAND ----------------

    [Fact]
    public void CommandInfo()
    {
        Assert.Equal("[[get, :2, [+readonly, +fast], :1, :1, :1, [+@read, +@string, +@fast], [], " +
                     "[[flags, [+RO, +access], begin_search, [type, index, spec, [index, :1]], find_keys, [type, range, spec, [lastkey, :0, keystep, :1, limit, :0]]]], []]]",
            _c.Call("COMMAND", "INFO", "get"));
        Assert.Equal("[(nil)]", _c.Call("COMMAND", "INFO", "nosuch"));
        Assert.StartsWith("[[mset, :-3, [+write, +denyoom], :1, :-1, :2, [+@write, +@string, +@slow], [request_policy:multi_shard, response_policy:all_succeeded], [[flags, [+OW, +update], begin_search, [type, index, spec, [index, :1]], find_keys, [type, range, spec, [lastkey, :-1, keystep, :2, limit, :0]]]], []]]",
            _c.Call("COMMAND", "INFO", "MSET"));
        Assert.Equal("[[config|get, :-3, [+admin, +noscript, +loading, +stale], :0, :0, :0, [+@admin, +@slow, +@dangerous], [], [], []]]",
            _c.Call("COMMAND", "INFO", "config|get"));
        var config = _c.Call("COMMAND", "INFO", "config");
        Assert.StartsWith("[[config, :-2, [], :0, :0, :0, [+@slow], [], [], [[config|get, :-3,", config);
        Assert.Contains("[+@keyspace, +@write, +@slow]", _c.Call("COMMAND", "INFO", "del"));

        _c.Call("HELLO", "3");
        Assert.StartsWith("[[get, :2, ~[+readonly, +fast], :1, :1, :1, ~[+@read, +@string, +@fast], ~[], ~[{flags: ~[+RO, +access], begin_search: {type: index, spec: {index: :1}}",
            _c.Call("COMMAND", "INFO", "get"));
        Assert.Equal("[(null)]", _c.Call("COMMAND", "INFO", "nosuch"));
    }

    [Fact]
    public void CommandCountListDocs()
    {
        var count = long.Parse(_c.Call("COMMAND", "COUNT")[1..]);
        Assert.True(count > 50);
        var all = _c.Call("COMMAND");
        Assert.StartsWith("[[", all);
        var names = _c.Call("COMMAND", "LIST")[1..^1].Split(", ");
        Assert.Equal(count, names.Count(n => !n.Contains('|')));
        Assert.Contains("config|get", names);
        var cfg = _c.Call("COMMAND", "LIST", "FILTERBY", "PATTERN", "config*");
        Assert.Contains("config|get", cfg);
        Assert.StartsWith("[config, config|", cfg);
        Assert.Contains("config|set", _c.Call("COMMAND", "LIST", "FILTERBY", "ACLCAT", "admin"));
        Assert.DoesNotContain("get", _c.Call("COMMAND", "LIST", "FILTERBY", "ACLCAT", "admin")[1..^1].Split(", "));
        Assert.Equal("[]", _c.Call("COMMAND", "LIST", "FILTERBY", "MODULE", "nosuchmodule"));
        Assert.Equal("-ERR syntax error", _c.Call("COMMAND", "LIST", "FILTERBY", "FOO", "x"));
        Assert.Equal("[get, [summary, Returns the string value of a key., since, 1.0.0, group, string, complexity, O(1)]]", _c.Call("COMMAND", "DOCS", "get"));
        Assert.Equal("[]", _c.Call("COMMAND", "DOCS", "nosuch"));
        Assert.StartsWith("[config, [summary, ", _c.Call("COMMAND", "DOCS", "config"));
        Assert.Contains("subcommands, [config|get, [summary, Returns the effective values of configuration parameters.", _c.Call("COMMAND", "DOCS", "config"));
        Assert.Equal("-ERR unknown subcommand 'FOO'. Try COMMAND HELP.", _c.Call("COMMAND", "FOO"));
        Assert.StartsWith("[+COMMAND <subcommand> [<arg> [value] [opt] ...]. Subcommands are:, +(no subcommand)", _c.Call("COMMAND", "HELP"));
    }

    [Fact]
    public void CommandGetKeys()
    {
        Assert.Equal("[a]", _c.Call("COMMAND", "GETKEYS", "SET", "a", "b"));
        Assert.Equal("[a, c]", _c.Call("COMMAND", "GETKEYS", "MSET", "a", "b", "c", "d"));
        Assert.Equal("[k]", _c.Call("COMMAND", "GETKEYS", "OBJECT", "ENCODING", "k"));
        Assert.Equal("-ERR The command has no key arguments", _c.Call("COMMAND", "GETKEYS", "PING"));
        Assert.Equal("-ERR Invalid number of arguments specified for command", _c.Call("COMMAND", "GETKEYS", "GET"));
        Assert.Equal("-ERR Invalid command specified", _c.Call("COMMAND", "GETKEYS", "NOSUCH", "x"));
        Assert.Equal("[[a, [+OW, +update]]]", _c.Call("COMMAND", "GETKEYSANDFLAGS", "SET", "a", "b"));
        Assert.Equal("[[a, [+RO, +access]], [b, [+RO, +access]]]", _c.Call("COMMAND", "GETKEYSANDFLAGS", "MGET", "a", "b"));
    }

    // ---------------- MONITOR ----------------

    [Fact]
    public void Monitor()
    {
        using var m = _srv.Client();
        Assert.Equal("+OK", m.Call("MONITOR"));
        _c.Call("SET", "k", "v w");
        Assert.Matches(@"^\+\d{10}\.\d{6} \[0 127\.0\.0\.1:\d+\] ""SET"" ""k"" ""v w""$", m.Read());
        _c.Call("CONFIG", "GET", "maxmemory"); // admin commands are not shown
        _c.Call("SELECT", "2");
        _c.Call("AUTH", "secret");
        _c.Call("GET", "a\"b\n");
        Assert.Matches(@"^\+\d+\.\d{6} \[0 127\.0\.0\.1:\d+\] ""SELECT"" ""2""$", m.Read());
        Assert.Matches(@"^\+\d+\.\d{6} \[2 127\.0\.0\.1:\d+\] ""AUTH"" ""\(redacted\)""$", m.Read());
        Assert.Matches(@"^\+\d+\.\d{6} \[2 127\.0\.0\.1:\d+\] ""GET"" ""a\\""b\\n""$", m.Read());
        Assert.Contains("flags=O", _c.Call("CLIENT", "LIST"));
    }

    // ---------------- SLOWLOG ----------------

    [Fact]
    public void Slowlog()
    {
        Assert.Equal("+OK", _c.Call("CONFIG", "SET", "slowlog-log-slower-than", "0"));
        _c.Call("CLIENT", "SETNAME", "me");
        _c.Call("SET", "a", "b");
        var e = _c.ReadValueOf("SLOWLOG", "GET", "1");
        var entry = (List<object?>)((List<object?>)e!)[1 - 1]!;
        Assert.Equal(6, entry.Count);
        Assert.Equal("[SET, a, b]", RespClient.Render(entry[3]));
        Assert.Matches(@"^127\.0\.0\.1:\d+$", (string)entry[4]!);
        Assert.Equal("me", entry[5]);
        Assert.IsType<long>(entry[0]);
        Assert.True((long)entry[1]! > 1700000000);

        Assert.Equal("+OK", _c.Call("SLOWLOG", "RESET"));
        Assert.Equal(":1", _c.Call("SLOWLOG", "LEN")); // the RESET itself is logged afterwards
        var args = new[] { "DEL", "l" }.Concat(Enumerable.Range(0, 40).Select(i => i.ToString())).ToArray();
        _c.Call("DEL", new string('x', 200));
        _c.Call(args);
        var two = _c.Call("SLOWLOG", "GET", "2");
        Assert.Contains("[DEL, l, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, ... (11 more arguments)]", two);
        Assert.Contains($"[DEL, {new string('x', 128)}... (72 more bytes)]", two);
        Assert.Equal("-ERR count should be greater than or equal to -1", _c.Call("SLOWLOG", "GET", "-2"));
        Assert.Equal("-ERR count should be greater than or equal to -1", _c.Call("SLOWLOG", "GET", "x"));

        _c.Call("CONFIG", "SET", "slowlog-max-len", "2");
        Assert.Equal(":2", _c.Call("SLOWLOG", "LEN"));
        _c.Call("CONFIG", "SET", "slowlog-log-slower-than", "-1");
        _c.Call("SLOWLOG", "RESET");
        _c.Call("SET", "a", "b");
        Assert.Equal(":0", _c.Call("SLOWLOG", "LEN"));
        Assert.StartsWith("[+SLOWLOG <subcommand> [<arg> [value] [opt] ...]. Subcommands are:, +GET [<count>]", _c.Call("SLOWLOG", "HELP"));
    }

    // ---------------- LATENCY ----------------

    [Fact]
    public void Latency()
    {
        Assert.Equal("[]", _c.Call("LATENCY", "LATEST"));
        Assert.Equal("[]", _c.Call("LATENCY", "HISTORY", "command"));
        Assert.Equal(":0", _c.Call("LATENCY", "RESET"));
        Assert.Equal("-ERR No samples available for event 'command'", _c.Call("LATENCY", "GRAPH", "command"));
        Assert.StartsWith("I'm sorry, Dave, I can't do that.", _c.Call("LATENCY", "DOCTOR"));

        _c.Call("SET", "a", "b");
        _c.Call("HELLO", "3");
        Assert.Matches(@"^\{set: \{calls: :1, histogram_usec: \{:\d+: :1\}\}\}$", _c.Call("LATENCY", "HISTOGRAM", "set", "nosuch"));
        Assert.Equal("{}", _c.Call("LATENCY", "HISTOGRAM", "nosuch"));
        Assert.Contains("hello: {calls: :1", _c.Call("LATENCY", "HISTOGRAM"));
        Assert.Matches(@"latency_percentiles_usec_set:p50=\d+\.000,p99=\d+\.000,p99\.9=\d+\.000", _c.Call("INFO", "latencystats"));

        _c.Call("CONFIG", "SET", "latency-monitor-threshold", "1");
        _c.Call("DEBUG", "SLEEP", "0.02");
        Assert.Matches(@"^\[\[command, :\d+, :\d+, :\d+\]\]$", _c.Call("LATENCY", "LATEST"));
        Assert.Matches(@"^\[\[:\d+, :\d+\]\]$", _c.Call("LATENCY", "HISTORY", "command"));
        Assert.StartsWith("command - high ", _c.Call("LATENCY", "GRAPH", "command"));
        Assert.StartsWith("Dave, I have observed latency spikes", _c.Call("LATENCY", "DOCTOR"));
        Assert.Equal(":1", _c.Call("LATENCY", "RESET", "command", "nosuch"));
        Assert.Equal("[]", _c.Call("LATENCY", "LATEST"));
    }

    // ---------------- MEMORY ----------------

    [Fact]
    public void Memory()
    {
        _c.Call("SET", "k", "hello");
        Assert.Matches(@"^:\d+$", _c.Call("MEMORY", "USAGE", "k"));
        Assert.Matches(@"^:\d+$", _c.Call("MEMORY", "USAGE", "k", "SAMPLES", "0"));
        Assert.Equal("(nil)", _c.Call("MEMORY", "USAGE", "nokey"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("MEMORY", "USAGE", "k", "SAMPLES", "x"));
        Assert.Equal("-ERR syntax error", _c.Call("MEMORY", "USAGE", "k", "FOO"));
        Assert.StartsWith("Hi Sam, this instance is empty", _c.Call("MEMORY", "DOCTOR"));
        Assert.StartsWith("[peak.allocated, :", _c.Call("MEMORY", "STATS"));
        Assert.Contains("keys.count, :1", _c.Call("MEMORY", "STATS"));
        Assert.Contains("db.0, [overhead.hashtable.main, :", _c.Call("MEMORY", "STATS"));
        Assert.Equal("Stats not supported for the current allocator", _c.Call("MEMORY", "MALLOC-STATS"));
        Assert.Equal("+OK", _c.Call("MEMORY", "PURGE"));
        Assert.StartsWith("[+MEMORY <subcommand>", _c.Call("MEMORY", "HELP"));
    }

    // ---------------- LOLWUT / MODULE / replication / cluster ----------------

    [Fact]
    public void LolwutAndModules()
    {
        Assert.EndsWith("Redis ver. 8.4.0\n", _c.Call("LOLWUT"));
        Assert.EndsWith("Redis ver. 8.4.0\n", _c.Call("LOLWUT", "VERSION", "5"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("LOLWUT", "VERSION", "x"));

        Assert.StartsWith("[[name, vectorset, ver, :1, path, , args, []], [name, search, ver, :80400", _c.Call("MODULE", "LIST"));
        Assert.StartsWith("-ERR MODULE command not allowed.", _c.Call("MODULE", "LOAD", "/tmp/x.so"));
        using var srv = new TestServer(cfg => cfg.Set("enable-module-command", "yes", startup: true));
        using var c = srv.Client();
        Assert.Equal("-ERR Error loading the extension. Please check the server logs.", c.Call("MODULE", "LOAD", "/tmp/x.so"));
        Assert.Equal("-ERR Error loading the extension. Please check the server logs.", c.Call("MODULE", "LOADEX", "/tmp/x.so", "CONFIG", "a", "b", "ARGS", "x"));
        Assert.Equal("-ERR Error unloading module: no such module with that name", c.Call("MODULE", "UNLOAD", "nosuch"));
        Assert.Equal("-ERR Error unloading module: the module exports one or more module-side data types, can't unload", c.Call("MODULE", "UNLOAD", "ReJSON"));
    }

    [Fact]
    public void ReplicationAndCluster()
    {
        Assert.Equal("[master, :0, []]", _c.Call("ROLE"));
        Assert.Equal("+OK", _c.Call("REPLICAOF", "NO", "ONE"));
        Assert.Equal("+OK", _c.Call("SLAVEOF", "no", "one"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("REPLICAOF", "host", "port"));
        Assert.Equal("-ERR Invalid master port", _c.Call("REPLICAOF", "host", "70000"));
        Assert.Equal("+OK", _c.Call("REPLICAOF", "localhost", "6380"));
        Assert.Equal("[master, :0, []]", _c.Call("ROLE"));
        Assert.Equal("+OK", _c.Call("REPLCONF", "listening-port", "6380"));
        Assert.Equal("-ERR syntax error", _c.Call("REPLCONF", "listening-port"));
        Assert.Equal("-ERR FAILOVER requires connected replicas.", _c.Call("FAILOVER"));
        Assert.Equal("-ERR No failover in progress.", _c.Call("FAILOVER", "ABORT"));
        Assert.Equal("-ERR This instance has cluster support disabled", _c.Call("CLUSTER", "INFO"));
        Assert.Equal("-ERR This instance has cluster support disabled", _c.Call("CLUSTER", "HELP"));
        Assert.Equal("-ERR This instance has cluster support disabled", _c.Call("READONLY"));
        Assert.Equal("-ERR This instance has cluster support disabled", _c.Call("READWRITE"));
        Assert.Equal("-ERR This instance has cluster support disabled", _c.Call("ASKING"));
        Assert.StartsWith("-ERR", _c.Call("PSYNC", "?", "-1"));
    }

    // ---------------- DEBUG ----------------

    [Fact]
    public void Debug()
    {
        _c.Call("SET", "k", "hello");
        Assert.Matches(@"^\+Value at:0x[0-9a-f]+ refcount:1 encoding:embstr serializedlength:\d+ lru:\d+ lru_seconds_idle:\d+$", _c.Call("DEBUG", "OBJECT", "k"));
        Assert.Equal("-ERR no such key", _c.Call("DEBUG", "OBJECT", "nokey"));
        Assert.Equal("+OK", _c.Call("DEBUG", "SLEEP", "0"));
        Assert.Equal("+OK", _c.Call("DEBUG", "JMAP"));
        Assert.Equal("+OK", _c.Call("DEBUG", "LOG", "hello"));
        Assert.Equal("+OK", _c.Call("DEBUG", "QUICKLIST-PACKED-THRESHOLD", "100"));
        Assert.Equal("+OK", _c.Call("DEBUG", "CHANGE-REPL-ID"));
        Assert.Equal("-ERR unknown subcommand or wrong number of arguments for 'nosuch'. Try DEBUG HELP.", _c.Call("DEBUG", "nosuch"));
        Assert.StartsWith("[+DEBUG <subcommand> [<arg> [value] [opt] ...]. Subcommands are:", _c.Call("DEBUG", "HELP"));

        var d1 = _c.Call("DEBUG", "DIGEST");
        Assert.Matches("^\\+[0-9a-f]{40}$", d1);
        _c.Call("SET", "k", "other");
        Assert.NotEqual(d1, _c.Call("DEBUG", "DIGEST"));
        _c.Call("SET", "k", "hello");
        Assert.Equal(d1, _c.Call("DEBUG", "DIGEST"));
        Assert.Equal($"[+{new string('0', 40)}]", _c.Call("DEBUG", "DIGEST-VALUE", "nokey"));
        _c.Call("FLUSHALL");
        Assert.Equal("+" + new string('0', 40), _c.Call("DEBUG", "DIGEST"));

        Assert.Equal("+OK", _c.Call("DEBUG", "POPULATE", "10"));
        Assert.Equal(":10", _c.Call("DBSIZE"));
        Assert.Equal("value:3", _c.Call("GET", "key:3"));
        Assert.Equal("+OK", _c.Call("DEBUG", "POPULATE", "2", "p", "3"));
        Assert.Equal("val", _c.Call("GET", "p:1"));
        Assert.Equal("-ERR The value stored at the specified key is not represented using an listpack", _c.Call("DEBUG", "LISTPACK", "key:1"));
    }

    [Fact]
    public void DebugProtocol()
    {
        Assert.Equal("Hello World", _c.Call("DEBUG", "PROTOCOL", "string"));
        Assert.Equal("3.141", _c.Call("DEBUG", "PROTOCOL", "double"));
        Assert.Equal("[:0, :0, :1, :1, :2, :0]", _c.Call("DEBUG", "PROTOCOL", "map"));
        Assert.Equal("Some real reply following the attribute", _c.Call("DEBUG", "PROTOCOL", "attrib"));
        Assert.Equal("-ERR RESP2 is not supported by this command", _c.Call("DEBUG", "PROTOCOL", "push"));
        Assert.Equal("(nil)", _c.Call("DEBUG", "PROTOCOL", "null"));
        _c.Call("HELLO", "3");
        Assert.Equal(":12345", _c.Call("DEBUG", "PROTOCOL", "integer"));
        Assert.Equal(",3.141", _c.Call("DEBUG", "PROTOCOL", "double"));
        Assert.Equal("+(1234567999999999999999999999999999999", _c.Call("DEBUG", "PROTOCOL", "bignum"));
        Assert.Equal("(null)", _c.Call("DEBUG", "PROTOCOL", "null"));
        Assert.Equal("[:0, :1, :2]", _c.Call("DEBUG", "PROTOCOL", "array"));
        Assert.Equal("~[:0, :1, :2]", _c.Call("DEBUG", "PROTOCOL", "set"));
        Assert.Equal("{:0: #f, :1: #t, :2: #f}", _c.Call("DEBUG", "PROTOCOL", "map"));
        Assert.Equal("#t", _c.Call("DEBUG", "PROTOCOL", "true"));
        Assert.Equal("#f", _c.Call("DEBUG", "PROTOCOL", "false"));
        Assert.Equal("This is a verbatim\nstring", _c.Call("DEBUG", "PROTOCOL", "verbatim"));
        Assert.Equal(">[server-cpu-usage, :42]", _c.Call("DEBUG", "PROTOCOL", "push"));
        Assert.Equal("Some real reply following the push reply", _c.Read());
        Assert.Equal("-ERR Wrong protocol type name. Please use one of the following: string|integer|double|bignum|null|array|set|map|attrib|push|verbatim|true|false",
            _c.Call("DEBUG", "PROTOCOL", "nope"));
    }

    [Fact]
    public void DebugActiveExpireAndReload()
    {
        Assert.Equal("+OK", _c.Call("DEBUG", "SET-ACTIVE-EXPIRE", "0"));
        _c.Call("SET", "k", "v", "PX", "1");
        Thread.Sleep(300);
        lock (_srv.Server.Lock) Assert.True(_srv.Server.Databases[0].RawDict.ContainsKey("k"));
        Assert.Equal("(nil)", _c.Call("GET", "k"));
        Assert.Equal("+OK", _c.Call("DEBUG", "SET-ACTIVE-EXPIRE", "1"));

        var old = DebugCommands.ReloadHook;
        try
        {
            int calls = 0;
            DebugCommands.ReloadHook = _ => { calls++; return null; };
            Assert.Equal("+OK", _c.Call("DEBUG", "RELOAD"));
            Assert.Equal(1, calls);
            DebugCommands.ReloadHook = _ => "boom";
            Assert.Equal("-ERR Error trying to load the RDB dump, check server logs.", _c.Call("DEBUG", "RELOAD"));
        }
        finally { DebugCommands.ReloadHook = old; }
    }

    [Fact]
    public void DebugDisabled()
    {
        using var srv = new TestServer(cfg => cfg.Set("enable-debug-command", "no", startup: true));
        using var c = srv.Client();
        Assert.StartsWith("-ERR DEBUG command not allowed.", c.Call("DEBUG", "OBJECT", "x"));
    }

    [Fact]
    public void StackExchangeRedisSmoke()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        db.StringSet("se", "1");
        Assert.Equal("1", (string?)db.StringGet("se"));
        var server = mux.GetServer(mux.GetEndPoints()[0]);
        Assert.Equal(StackExchange.Redis.ServerType.Standalone, server.ServerType);
        Assert.Equal("master", server.Role().Value);
        Assert.Equal("default", (string?)db.Execute("ACL", "WHOAMI"));
    }

    // ---------------- CLIENT PAUSE ----------------

    [Fact]
    public void ClientPause()
    {
        using var w = _srv.Client();
        Assert.Equal("+OK", _c.Call("CLIENT", "PAUSE", "300", "WRITE"));
        var sw = Stopwatch.StartNew();
        Assert.Equal("(nil)", w.Call("GET", "k"));
        Assert.True(sw.ElapsedMilliseconds < 200);
        Assert.Equal("+OK", w.Call("SET", "k", "v"));
        Assert.True(sw.ElapsedMilliseconds >= 250, $"elapsed {sw.ElapsedMilliseconds}");

        Assert.Equal("+OK", _c.Call("CLIENT", "PAUSE", "100000", "WRITE"));
        w.SendOnly("SET", "k", "v2");
        Thread.Sleep(100);
        Assert.Equal("v", _c.Call("GET", "k"));
        Assert.Equal("+OK", _c.Call("CLIENT", "UNPAUSE"));
        Assert.Equal("+OK", w.Read());
        Assert.Equal("v2", _c.Call("GET", "k"));

        Assert.Equal("+OK", _c.Call("CLIENT", "PAUSE", "200"));
        sw.Restart();
        Assert.Equal("v2", w.Call("GET", "k"));
        Assert.True(sw.ElapsedMilliseconds >= 150, $"elapsed {sw.ElapsedMilliseconds}");

        Assert.Equal("-ERR timeout is not an integer or out of range", _c.Call("CLIENT", "PAUSE", "abc"));
        Assert.Equal("-ERR timeout is negative", _c.Call("CLIENT", "PAUSE", "-1"));
        Assert.Equal("-ERR CLIENT PAUSE mode must be WRITE or ALL", _c.Call("CLIENT", "PAUSE", "10", "FOO"));
    }
}

internal static class RespClientExtensions
{
    public static object? ReadValueOf(this RespClient c, params string[] args)
    {
        c.SendOnly(args);
        return c.ReadValue();
    }
}
