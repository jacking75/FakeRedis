using System.Security.Cryptography;
using System.Text;
using DummyRedis.Scripting;

namespace DummyRedis.Tests;

public class ScriptingTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public ScriptingTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private string Eval(string script, params string[] keysThenArgs) => _c.Call(["EVAL", script, .. keysThenArgs]);
    private string Eval0(string script) => _c.Call("EVAL", script, "0");

    private static string Sha(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // ------------------------------------------------------------------ basics / conversions Lua -> Redis

    [Fact]
    public void LuaToRedisConversions()
    {
        Assert.Equal("hello", Eval0("return 'hello'"));
        Assert.Equal(":3", Eval0("return 3.99"));
        Assert.Equal(":-3", Eval0("return -3.99"));
        Assert.Equal(":1", Eval0("return true"));
        Assert.Equal("(nil)", Eval0("return false"));
        Assert.Equal("(nil)", Eval0("return nil"));
        Assert.Equal("(nil)", Eval0("return"));
        Assert.Equal("[:1, :2, :3, foo]", Eval0("return {1,2,3,'foo'}"));
        Assert.Equal("[:1, :2]", Eval0("return {1,2,nil,4}"));
        Assert.Equal("[:1, [:2, x]]", Eval0("return {1,{2,'x'}}"));
        Assert.Equal("[]", Eval0("return {}"));
        Assert.Equal("+FINE", Eval0("return {ok='FINE'}"));
        Assert.Equal("-MY error", Eval0("return {err='MY error'}"));
        Assert.Equal("+OK", Eval0("return redis.status_reply('OK')"));
        Assert.Equal("-My Error", Eval0("return redis.error_reply('My Error')"));
        Assert.Equal("-ERR FOO", Eval0("return redis.error_reply('FOO')"));
        Assert.Equal("-CODE x", Eval0("return redis.error_reply('-CODE x')"));
        Assert.Equal("[:1, (nil), :0]", Eval0("return {1, false, 0}"));
        Assert.Equal("(nil)", Eval0("return cjson.null"));
    }

    [Fact]
    public void KeysAndArgv()
    {
        Assert.Equal("[k1, k2, a1, a2]", Eval("return {KEYS[1],KEYS[2],ARGV[1],ARGV[2]}", "2", "k1", "k2", "a1", "a2"));
        Assert.Equal(":0", Eval("return #KEYS", "0", "x"));
        Assert.Equal(":1", Eval("return #ARGV", "0", "x"));
        Assert.Equal("-ERR Number of keys can't be greater than number of args", Eval("return 1", "3", "a"));
        Assert.Equal("-ERR Number of keys can't be negative", Eval("return 1", "-1"));
        Assert.Equal("-ERR value is not an integer or out of range", Eval("return 1", "x"));
        Assert.Equal("-ERR wrong number of arguments for 'eval' command", _c.Call("EVAL", "return 1"));
    }

    // ------------------------------------------------------------------ conversions Redis -> Lua

    [Fact]
    public void RedisToLuaConversionsResp2()
    {
        _c.Call("SET", "s", "val");
        Assert.Equal("string", Eval0("return type(redis.call('GET','s'))"));
        Assert.Equal("boolean", Eval0("return type(redis.call('GET','missing'))"));
        Assert.Equal("false", Eval0("return tostring(redis.call('GET','missing'))"));
        Assert.Equal("number", Eval0("return type(redis.call('INCR','n'))"));
        Assert.Equal("OK", Eval0("return redis.call('SET','a','1').ok"));
        Assert.Equal("+OK", Eval0("return redis.call('SET','a','1')"));
        Assert.Equal("[val, (nil)]", Eval0("return redis.call('MGET','s','missing')"));
        Assert.Equal("table", Eval0("return type(redis.call('MGET','s','missing'))"));
        Assert.Equal(":2", Eval0("local t = redis.call('MGET','s','missing') return #t"));
        Assert.Equal("boolean", Eval0("local t = redis.call('MGET','s','missing') return type(t[2])"));
        Assert.Equal(":2", Eval0("return redis.call('INCR','n')"));
        // doubles come back as strings in RESP2
        Assert.Equal("string", Eval0("return type(redis.call('INCRBYFLOAT','f','1.5'))"));
    }

    [Fact]
    public void Resp3ConversionsInsideScript()
    {
        _c.Call("SET", "s", "val");
        Assert.Equal("nil", Eval0("redis.setresp(3) return type(redis.call('GET','missing'))"));
        Assert.Equal("(nil)", Eval0("redis.setresp(3) return redis.call('GET','missing')"));
        Assert.Equal("-ERR RESP version must be 2 or 3. script: " + Sha("redis.setresp(4)") + ", on @user_script:1.", Eval0("redis.setresp(4)"));
        Assert.Equal("-ERR redis.setresp() requires one argument. script: " + Sha("redis.setresp()") + ", on @user_script:1.", Eval0("redis.setresp()"));
    }

    /// <summary>Direct tests of the Reply &lt;-&gt; Lua conversion rules (core has few RESP3-typed commands allowed in scripts).</summary>
    [Fact]
    public void ReplyLuaConversionUnit()
    {
        lock (_srv.Server.Lock)
        {
            var e = ScriptingState.Get(_srv.Server).EvalEngine;
            var map = new DummyRedis.Protocol.MapReply([new(DummyRedis.Protocol.R.Bulk("k"), DummyRedis.Protocol.R.Int(1))]);
            var set = DummyRedis.Protocol.R.BulkSet(["a"]);
            var dbl = DummyRedis.Protocol.R.Dbl(1.5);
            var all = DummyRedis.Protocol.R.Arr(map, set, dbl, DummyRedis.Protocol.R.Bool(true), DummyRedis.Protocol.R.Null,
                DummyRedis.Protocol.R.Verbatim("txt!"), new DummyRedis.Protocol.BigNumberReply("123"), DummyRedis.Protocol.R.Err("ERR x"), DummyRedis.Protocol.R.Simple("OK"));

            // RESP2: map flattened, set -> array, double -> string, bool -> 1, null -> false
            var l2 = e.ReplyToLua(all, 2).Table;
            Assert.Equal("k", l2.Get(1).Table.Get(1).String);
            Assert.Equal(1, l2.Get(1).Table.Get(2).Number);
            Assert.Equal("a", l2.Get(2).Table.Get(1).String);
            Assert.Equal("1.5", l2.Get(3).String);
            Assert.Equal(1, l2.Get(4).Number);
            Assert.False(l2.Get(5).Boolean);
            Assert.Equal("txt!", l2.Get(6).String);
            Assert.Equal("123", l2.Get(7).String);
            Assert.Equal("ERR x", l2.Get(8).Table.Get("err").String);
            Assert.Equal("OK", l2.Get(9).Table.Get("ok").String);

            // RESP3: typed tables, null -> nil (truncates the Lua array)
            var l3 = e.ReplyToLua(all, 3).Table;
            Assert.Equal(1, l3.Get(1).Table.Get("map").Table.Get("k").Number);
            Assert.True(l3.Get(2).Table.Get("set").Table.Get("a").Boolean);
            Assert.Equal(1.5, l3.Get(3).Table.Get("double").Number);
            Assert.True(l3.Get(4).Boolean);
            Assert.True(l3.Get(5).IsNil());
            Assert.Equal("txt", l3.Get(6).Table.Get("verbatim_string").Table.Get("format").String);
            Assert.Equal("123", l3.Get(7).Table.Get("big_number").String);

            // and back
            var back = e.LuaToReply(e.ReplyToLua(map, 3), 3, 0);
            Assert.IsType<DummyRedis.Protocol.MapReply>(back);
            Assert.IsType<DummyRedis.Protocol.SetReply>(e.LuaToReply(e.ReplyToLua(set, 3), 3, 0));
            Assert.IsType<DummyRedis.Protocol.DoubleReply>(e.LuaToReply(e.ReplyToLua(dbl, 3), 3, 0));
            Assert.IsType<DummyRedis.Protocol.BigNumberReply>(e.LuaToReply(e.ReplyToLua(new DummyRedis.Protocol.BigNumberReply("1"), 3), 3, 0));
            Assert.IsType<DummyRedis.Protocol.VerbatimReply>(e.LuaToReply(e.ReplyToLua(DummyRedis.Protocol.R.Verbatim("v"), 3), 3, 0));
            Assert.IsType<DummyRedis.Protocol.BulkReply>(e.LuaToReply(e.ReplyToLua(DummyRedis.Protocol.R.Verbatim("v"), 2), 2, 0));
        }
    }

    [Fact]
    public void Resp3ReplyTypesFromLua()
    {
        // RESP2 caller
        Assert.Equal(",3.5".TrimStart(','), Eval0("return {double=3.5}"));
        Assert.Equal("[a, :1]", Eval0("return {map={a=1}}"));
        Assert.Equal("[x]", Eval0("return {set={x=true}}"));
        Assert.Equal("1234567890123456789", Eval0("return {big_number='1234567890123456789'}"));
        Assert.Equal("hi", Eval0("return {verbatim_string={format='txt', string='hi'}}"));
        // booleans with setresp(3) for a RESP2 caller
        Assert.Equal(":1", Eval0("redis.setresp(3) return true"));
        Assert.Equal(":0", Eval0("redis.setresp(3) return false"));

        using var c3 = _srv.Client();
        c3.Call("HELLO", "3");
        Assert.Equal(",3.5", c3.Call("EVAL", "return {double=3.5}", "0"));
        Assert.Equal("{a: :1}", c3.Call("EVAL", "return {map={a=1}}", "0"));
        Assert.Equal("~[x]", c3.Call("EVAL", "return {set={x=true}}", "0"));
        Assert.Equal("+(1234567890123456789", c3.Call("EVAL", "return {big_number='1234567890123456789'}", "0"));
        Assert.Equal("hi", c3.Call("EVAL", "return {verbatim_string={format='txt', string='hi'}}", "0"));
        Assert.Equal("#t", c3.Call("EVAL", "redis.setresp(3) return true", "0"));
        Assert.Equal("#f", c3.Call("EVAL", "redis.setresp(3) return false", "0"));
        Assert.Equal(":1", c3.Call("EVAL", "return true", "0"));
        Assert.Equal("(null)", c3.Call("EVAL", "return false", "0"));
        Assert.Equal("(null)", c3.Call("EVAL", "return nil", "0"));
        Assert.Equal("[:1, ,2.5, #t]", c3.Call("EVAL", "redis.setresp(3) return {1, {double=2.5}, true}", "0"));
    }

    [Fact]
    public void BusyScriptTiming()
    {
        _c.Call("CONFIG", "SET", "busy-reply-threshold", "100");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("done", Eval0("local i = 0 while i < 3000000 do i = i + 1 end return 'done'"));
        Assert.True(sw.ElapsedMilliseconds < 8000, "took " + sw.ElapsedMilliseconds);
    }

    // ------------------------------------------------------------------ errors

    [Fact]
    public void ErrorFormats()
    {
        var s1 = "return foo";
        Assert.Equal($"-ERR user_script:1: Script attempted to access nonexistent global variable 'foo' script: {Sha(s1)}, on @user_script:1.", Eval0(s1));
        var s2 = "local a = 1\nfoo = 5";
        Assert.Equal($"-ERR user_script:2: Attempt to modify a readonly table script: {Sha(s2)}, on @user_script:2.", Eval0(s2));
        var s3 = "error('boom')";
        Assert.Equal($"-ERR user_script:1: boom script: {Sha(s3)}, on @user_script:1.", Eval0(s3));
        var s4 = "error({err='MYERR custom'})";
        Assert.Equal($"-MYERR custom script: {Sha(s4)}, on @user_script:1.", Eval0(s4));
        var s5 = "\nreturn redis.call('INCR', KEYS[1])";
        _c.Call("SET", "str", "abc");
        Assert.Equal($"-ERR value is not an integer or out of range script: {Sha(s5)}, on @user_script:2.", Eval(s5, "1", "str"));
        var s6 = "return redis.call('nosuchcommand')";
        Assert.Equal($"-ERR Unknown Redis command called from script script: {Sha(s6)}, on @user_script:1.", Eval0(s6));
        var s7 = "return redis.call('GET')";
        Assert.Equal($"-ERR Wrong number of args calling Redis command from script script: {Sha(s7)}, on @user_script:1.", Eval0(s7));
        var s8 = "return redis.call('MULTI')";
        Assert.Equal($"-ERR This Redis command is not allowed from script script: {Sha(s8)}, on @user_script:1.", Eval0(s8));
        var s9 = "return redis.call('GET', {})";
        Assert.Equal($"-ERR Lua redis lib command arguments must be strings or integers script: {Sha(s9)}, on @user_script:1.", Eval0(s9));
        var s10 = "return redis.call()";
        Assert.Equal($"-ERR Please specify at least one argument for this redis lib call script: {Sha(s10)}, on @user_script:1.", Eval0(s10));
        _c.Call("LPUSH", "list", "x"); // may not exist in core; ignore result
        Assert.StartsWith("-ERR Error compiling script (new function): user_script:1:", Eval0("return 1 +"));
        var s11 = "return redis.call('EVAL', 'return 1', '0')";
        Assert.Equal($"-ERR This Redis command is not allowed from script script: {Sha(s11)}, on @user_script:1.", Eval0(s11));
    }

    [Fact]
    public void PcallAndErrorTables()
    {
        _c.Call("SET", "str", "abc");
        Assert.Equal("-ERR value is not an integer or out of range", Eval0("return redis.pcall('INCR', 'str')"));
        Assert.Equal("ERR value is not an integer or out of range", Eval0("return redis.pcall('INCR', 'str').err"));
        // Lua pcall catching redis.call errors gets the error table
        Assert.Equal("table ERR value is not an integer or out of range", Eval0("local ok, e = pcall(function() return redis.call('INCR','str') end) return type(e) .. ' ' .. e.err"));
        Assert.Equal("-ERR value is not an integer or out of range", Eval0("local ok, e = pcall(redis.call, 'INCR', 'str') return e"));
        // pcall with string errors: Lua 5.1 style position
        Assert.Equal("false user_script:1: oops", Eval0("local ok, e = pcall(function() error('oops') end) return tostring(ok) .. ' ' .. e"));
        Assert.Equal("nopos", Eval0("local ok, e = pcall(function() error('nopos', 0) end) return e"));
        Assert.Equal("t", Eval0("local ok, e = pcall(error, {x='t'}) return e.x"));
        Assert.Equal("handled: user_script:1: bad", Eval0("return select(2, xpcall(function() error('bad') end, function(e) return 'handled: ' .. e end))"));
        Assert.Equal("user_script:1: Script attempted to access nonexistent global variable 'nope'", Eval0("local ok, e = pcall(function() return nope end) return e"));
        Assert.Equal("-ERR Unknown Redis command called from script", Eval0("return redis.pcall('nosuch')"));
    }

    [Fact]
    public void MiscErrorsAndEdgeCases()
    {
        Assert.Equal("-ERR my error", Eval0("return {err='ERR my error'}"));
        Assert.Equal("[:1, -ERR nested, :3]", Eval0("return {1, {err='ERR nested'}, 3}"));
        Assert.Equal("+PONG", Eval0("return redis.call('PING')"));
        var rec = "local function f(n) return f(n + 1) + 1 end return f(1)";
        Assert.Equal($"-ERR user_script:1: stack overflow script: {Sha(rec)}, on @user_script:1.", Eval0(rec));
        Assert.Equal("still works", Eval0("return 'still works'"));
        var nilArith = "local x\nreturn x + 1";
        Assert.Equal($"-ERR user_script:2: attempt to perform arithmetic on a nil value script: {Sha(nilArith)}, on @user_script:2.", Eval0(nilArith));
        Assert.StartsWith("-ERR attempt to yield across a C-call boundary", Eval0("return coroutine.yield(1)"));
        // numbers that are not integers are rejected by commands expecting integers
        Assert.StartsWith("-ERR value is not an integer or out of range script:", Eval0("return redis.call('SET', 'k', 'v', 'EX', 10.5)"));
    }

    [Fact]
    public void AclDenialInsideScript()
    {
        lock (_srv.Server.Lock)
            _srv.Server.AclCheck = (c, cmd, args) => cmd.Name == "set" ? "NOPERM User default has no permissions to run the 'set' command" : null;
        try
        {
            var s = "return redis.call('SET', 'k', 'v')";
            Assert.Equal($"-ERR ACL failure in script: User default has no permissions to run the 'set' command script: {Sha(s)}, on @user_script:1.", Eval0(s));
            Assert.Equal("(nil)", Eval0("return redis.acl_check_cmd('set', 'k', 'v')")); // false -> nil
            Assert.Equal(":1", Eval0("return redis.acl_check_cmd('get', 'k')"));
        }
        finally
        {
            lock (_srv.Server.Lock) _srv.Server.AclCheck = null;
        }
    }

    // ------------------------------------------------------------------ sandbox

    [Fact]
    public void GlobalProtectionAndRemovedFunctions()
    {
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'print'", Eval0("print('x')"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'loadfile'", Eval0("return loadfile"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'dofile'", Eval0("return dofile"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'require'", Eval0("return require"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'io'", Eval0("return io"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'debug'", Eval0("return debug"));
        Assert.StartsWith("-ERR user_script:1: Attempt to modify a readonly table", Eval0("function f() end"));
        Assert.StartsWith("-ERR user_script:1: Attempt to modify a readonly table", Eval0("redis.call = nil"));
        Assert.StartsWith("-ERR user_script:1: Attempt to modify a readonly table", Eval0("string.foo = 1"));
        Assert.StartsWith("-ERR user_script:1: Attempt to modify a readonly table", Eval0("_G.x = 1"));
        Assert.StartsWith("-ERR user_script:1: Script attempted to access nonexistent global variable 'execute'", Eval0("return execute"));
        Assert.StartsWith("-ERR user_script:1: attempt to call", Eval0("return os.execute('ls')"));
        Assert.Equal("number", Eval0("return type(os.clock())"));
        Assert.Equal("Lua 5.1", Eval0("return _VERSION"));
        // locals and KEYS modifications are fine
        Assert.Equal("y", Eval("KEYS[1] = 'y' return KEYS[1]", "1", "x"));
        Assert.Equal(":3", Eval0("local function add(a, b) return a + b end return add(1, 2)"));
        // no state leaks between scripts
        Assert.StartsWith("-ERR", Eval0("return foo"));
    }

    [Fact]
    public void Lua51Compat()
    {
        Assert.Equal(":3", Eval0("return select('#', unpack({1,2,3}))"));
        Assert.Equal(":3", Eval0("return table.getn({1,2,3})"));
        Assert.Equal(":1", Eval0("return math.mod(7, 3)"));
        Assert.Equal(":5", Eval0("return loadstring('return 2 + 3')()"));
        Assert.Equal(":16", Eval0("return tonumber('0x10')"));
        Assert.Equal(":255", Eval0("return tonumber('ff', 16)"));
        Assert.Equal("3.3333333333333", Eval0("return tostring(10/3)"));
        Assert.Equal("1e+20", Eval0("return tostring(1e20)"));
        Assert.Equal("ABC", Eval0("return string.upper('abc')"));
        Assert.Equal("[:255, :0, :200]", Eval0("return {string.byte(string.char(255, 0, 200), 1, 3)}"));
        Assert.Equal(":1", Eval0("return math.huge > 1e308 and 1 or 0"));
        Assert.Equal("a,b", Eval0("return table.concat({'a','b'}, ',')"));
        Assert.Equal(":4", Eval0("local s = 0 for k, v in pairs({a=1, b=3}) do s = s + v end return s"));
        Assert.Equal(":6", Eval0("local co = coroutine.wrap(function(a) local b = coroutine.yield(a + 1) return b * 2 end) local x = co(1) return co(3)"));
    }

    [Fact]
    public void RedisApiHelpers()
    {
        Assert.Equal(Sha("abc"), Eval0("return redis.sha1hex('abc')"));
        Assert.Equal(Sha(""), Eval0("return redis.sha1hex('')"));
        Assert.Equal("8.4.0", Eval0("return redis.REDIS_VERSION"));
        Assert.Equal(":525312", Eval0("return redis.REDIS_VERSION_NUM"));
        Assert.Equal(":1", Eval0("return redis.replicate_commands()"));
        Assert.Equal("(nil)", Eval0("redis.log(redis.LOG_WARNING, 'hello', 'world') return nil"));
        Assert.StartsWith("-ERR redis.log() requires two arguments or more.", Eval0("redis.log(redis.LOG_WARNING)"));
        Assert.StartsWith("-ERR Invalid debug level.", Eval0("redis.log(9, 'x')"));
        Assert.Equal("[:0, :1, :2, :3]", Eval0("return {redis.REPL_NONE, redis.REPL_AOF, redis.REPL_REPLICA, redis.REPL_ALL}"));
        Assert.Equal("(nil)", Eval0("redis.set_repl(redis.REPL_ALL) return nil"));
        Assert.StartsWith("-ERR Invalid replication flags. Use REPL_AOF, REPL_REPLICA, REPL_ALL or REPL_NONE.", Eval0("redis.set_repl(12)"));
        Assert.Equal(":1", Eval0("return redis.acl_check_cmd('set', 'k', 'v')"));
        Assert.StartsWith("-ERR Invalid command passed to redis.acl_check_cmd()", Eval0("return redis.acl_check_cmd('nosuch')"));
        Assert.Equal("(nil)", Eval0("redis.breakpoint() redis.debug('x') return nil"));
    }

    [Fact]
    public void NumberArgumentsAndBinary()
    {
        Eval0("redis.call('SET', 'n', 42) redis.call('SET', 'f', 3.5) redis.call('SET', 'big', 1e20)");
        Assert.Equal("42", _c.Call("GET", "n"));
        Assert.Equal("3.5", _c.Call("GET", "f"));
        Assert.Equal("1e+20", _c.Call("GET", "big"));
        Assert.Equal(":6", Eval0("redis.call('SET', 'bin', 'a\\0b\\255\\1x') return redis.call('STRLEN', 'bin')"));
        Assert.Equal(":255", Eval0("return string.byte(redis.call('GET', 'bin'), 4)"));
    }

    // ------------------------------------------------------------------ libraries

    [Fact]
    public void Cjson()
    {
        Assert.Equal("{\"a\":1}", Eval0("return cjson.encode({a=1})"));
        Assert.Equal("[1,2,\"x\"]", Eval0("return cjson.encode({1,2,'x'})"));
        Assert.Equal("{}", Eval0("return cjson.encode({})"));
        Assert.Equal("[1,null,3]", Eval0("return cjson.encode({1,cjson.null,3})"));
        Assert.Equal("\"a\\/b\\n\"", Eval0("return cjson.encode('a/b\\n')"));
        Assert.Equal("3.14", Eval0("return cjson.encode(3.14)"));
        Assert.Equal("true", Eval0("return cjson.encode(true)"));
        Assert.Equal(":2", Eval0("return cjson.decode('[1,2,3]')[2]"));
        Assert.Equal("v", Eval0("return cjson.decode('{\"k\":\"v\"}').k"));
        Assert.Equal(":1", Eval0("return cjson.decode('{\"k\":null}').k == cjson.null and 1 or 0"));
        Assert.Equal("userdata", Eval0("return type(cjson.null)"));
        Assert.Equal("é", Eval0("return cjson.decode('\"\\\\u00e9\"')"));
        Assert.Equal(":3", Eval0("local t = cjson.decode('{\"a\":[1,2,{\"b\":3}]}') return t.a[3].b"));
        Assert.StartsWith("-ERR user_script:1: Expected", Eval0("return cjson.decode('{bad')"));
        Assert.StartsWith("-ERR user_script:1: Cannot serialise function: type not supported", Eval0("return cjson.encode(function() end)"));
        Assert.Equal("{\"x\":[1,2]}", Eval0("return cjson.encode(cjson.decode('{\"x\":[1,2]}'))"));
    }

    [Fact]
    public void Cmsgpack()
    {
        Assert.Equal(":1", Eval0("return cmsgpack.pack(1) == string.char(1) and 1 or 0"));
        Assert.Equal(":1", Eval0("return cmsgpack.pack('abc') == string.char(0xa3) .. 'abc' and 1 or 0"));
        Assert.Equal(":1", Eval0("return cmsgpack.pack({1,2}) == string.char(0x92, 1, 2) and 1 or 0"));
        Assert.Equal(":1", Eval0("return cmsgpack.pack(-1) == string.char(0xff) and 1 or 0"));
        Assert.Equal(":1", Eval0("return cmsgpack.pack(300) == string.char(0xcd, 1, 44) and 1 or 0"));
        Assert.Equal("[:1, two, :3]", Eval0("return cmsgpack.unpack(cmsgpack.pack({1,'two',3}))"));
        Assert.Equal("v", Eval0("return cmsgpack.unpack(cmsgpack.pack({k='v'})).k"));
        Assert.Equal(":3", Eval0("return select('#', cmsgpack.unpack(cmsgpack.pack(1, 2, 3)))"));
        Assert.Equal("1.5", Eval0("return tostring(cmsgpack.unpack(cmsgpack.pack(1.5)))"));
        Assert.Equal("0.1", Eval0("return tostring(cmsgpack.unpack(cmsgpack.pack(0.1)))"));
        Assert.Equal(":-100000", Eval0("return cmsgpack.unpack(cmsgpack.pack(-100000))"));
    }

    [Fact]
    public void BitLibrary()
    {
        Assert.Equal(":1", Eval0("return bit.band(5, 3)"));
        Assert.Equal(":7", Eval0("return bit.bor(5, 3)"));
        Assert.Equal(":6", Eval0("return bit.bxor(5, 3)"));
        Assert.Equal(":-1", Eval0("return bit.bnot(0)"));
        Assert.Equal(":256", Eval0("return bit.lshift(1, 8)"));
        Assert.Equal(":2147483647", Eval0("return bit.rshift(-1, 1)"));
        Assert.Equal(":-1", Eval0("return bit.arshift(-1, 1)"));
        Assert.Equal(":-1", Eval0("return bit.tobit(0xffffffff)"));
        Assert.Equal("000000ff", Eval0("return bit.tohex(255)"));
        Assert.Equal("FF", Eval0("return bit.tohex(255, -2)"));
        Assert.Equal(":-2147483648", Eval0("return bit.lshift(1, 31)"));
    }

    [Fact]
    public void StructLibrary()
    {
        Assert.Equal(":1", Eval0("return struct.pack('>I2', 258) == string.char(1, 2) and 1 or 0"));
        Assert.Equal(":1", Eval0("return struct.pack('<I2', 258) == string.char(2, 1) and 1 or 0"));
        Assert.Equal("[:258, :3]", Eval0("return {struct.unpack('>I2', string.char(1, 2))}"));
        Assert.Equal("[:-1, :2]", Eval0("return {struct.unpack('b', string.char(255))}"));
        Assert.Equal("[hi, :1, :5]", Eval0("return {struct.unpack('sB', 'hi' .. string.char(0, 1))}"));
        Assert.Equal(":7", Eval0("return struct.size('>iHb')"));
        Assert.Equal("[abc, :4]", Eval0("return {struct.unpack('c3', 'abcdef')}"));
        Assert.Equal("1.5", Eval0("return tostring(struct.unpack('d', struct.pack('d', 1.5)))"));
        Assert.Equal("[xy, :4]", Eval0("return {struct.unpack('Bc0', struct.pack('Bc0', 2, 'xy'))}"));
    }

    // ------------------------------------------------------------------ script cache

    [Fact]
    public void ScriptCacheCommands()
    {
        var body = "return 'cached'";
        var sha = Sha(body);
        Assert.Equal("-NOSCRIPT No matching script. Please use EVAL.", _c.Call("EVALSHA", sha, "0"));
        Assert.Equal(sha, _c.Call("SCRIPT", "LOAD", body));
        Assert.Equal("cached", _c.Call("EVALSHA", sha, "0"));
        Assert.Equal("cached", _c.Call("EVALSHA", sha.ToUpperInvariant(), "0"));
        Assert.Equal("[:1, :0]", _c.Call("SCRIPT", "EXISTS", sha, "ffffffffffffffffffffffffffffffffffffffff"));
        Assert.Equal("+OK", _c.Call("SCRIPT", "FLUSH"));
        Assert.Equal("[:0]", _c.Call("SCRIPT", "EXISTS", sha));
        Assert.Equal("+OK", _c.Call("SCRIPT", "FLUSH", "ASYNC"));
        Assert.Equal("+OK", _c.Call("SCRIPT", "FLUSH", "sync"));
        Assert.Equal("-ERR SCRIPT FLUSH only support SYNC|ASYNC option", _c.Call("SCRIPT", "FLUSH", "x"));
        // EVAL caches the script
        Assert.Equal(":1", _c.Call("EVAL", "return 1", "0"));
        Assert.Equal(":1", _c.Call("EVALSHA", Sha("return 1"), "0"));
        Assert.Equal("-NOTBUSY No scripts in execution right now.", _c.Call("SCRIPT", "KILL"));
        Assert.Equal("-NOTBUSY No scripts in execution right now.", _c.Call("FUNCTION", "KILL"));
        Assert.Equal("+OK", _c.Call("SCRIPT", "DEBUG", "NO"));
        Assert.Equal("-ERR Use SCRIPT DEBUG YES/SYNC/NO", _c.Call("SCRIPT", "DEBUG", "MAYBE"));
        Assert.StartsWith("[+SCRIPT <subcommand>", _c.Call("SCRIPT", "HELP"));
        Assert.StartsWith("-ERR Error compiling script (new function): user_script:1:", _c.Call("SCRIPT", "LOAD", "return +"));
        Assert.Contains("number_of_cached_scripts:1", _c.Call("INFO", "memory"));
    }

    [Fact]
    public void ReadOnlyScriptsAndShebang()
    {
        _c.Call("SET", "k", "v");
        Assert.Equal("v", _c.Call("EVAL_RO", "return redis.call('GET', KEYS[1])", "1", "k"));
        var s = "return redis.call('SET', KEYS[1], 'x')";
        Assert.Equal($"-ERR Write commands are not allowed from read-only scripts. script: {Sha(s)}, on @user_script:1.", _c.Call("EVAL_RO", s, "1", "k"));
        _c.Call("SCRIPT", "LOAD", s);
        Assert.StartsWith("-ERR Write commands are not allowed from read-only scripts.", _c.Call("EVALSHA_RO", Sha(s), "1", "k"));
        Assert.Equal("+OK", _c.Call("EVALSHA", Sha(s), "1", "k"));

        var nw = "#!lua flags=no-writes\nreturn redis.call('SET', 'k', 'y')";
        Assert.Equal($"-ERR Write commands are not allowed from read-only scripts. script: {Sha(nw)}, on @user_script:2.", _c.Call("EVAL", nw, "0"));
        var w = "#!lua\nreturn redis.call('GET', 'k')";
        Assert.Equal("-ERR Can not execute a script with write flag using *_ro command.", _c.Call("EVAL_RO", w, "0"));
        Assert.Equal("x", _c.Call("EVAL", w, "0"));
        Assert.Equal("x", _c.Call("EVAL_RO", "#!lua flags=no-writes\nreturn redis.call('GET', 'k')", "0"));
        Assert.Equal("-ERR Unexpected engine in script shebang: #!python", _c.Call("EVAL", "#!python\nreturn 1", "0"));
        Assert.Equal("-ERR Unknown lua shebang option: name=x", _c.Call("EVAL", "#!lua name=x\nreturn 1", "0"));
        Assert.Equal("-ERR Unexpected flag in script shebang: bad", _c.Call("EVAL", "#!lua flags=bad\nreturn 1", "0"));
        Assert.Equal(":1", _c.Call("EVAL", "#!lua flags=allow-oom,allow-stale,no-cluster,allow-cross-slot-keys\nreturn 1", "0"));
    }

    [Fact]
    public void SelectInsideScriptDoesNotAffectCaller()
    {
        _c.Call("SET", "k", "db0");
        Assert.Equal("db1", Eval0("redis.call('SELECT', 1) redis.call('SET', 'k', 'db1') return redis.call('GET', 'k')"));
        Assert.Equal("db0", _c.Call("GET", "k"));
        _c.Call("SELECT", "1");
        Assert.Equal("db1", Eval0("return redis.call('GET', 'k')"));
        Assert.Equal("db1", _c.Call("GET", "k"));
    }

    [Fact]
    public void ScriptInsideMultiAndPropagation()
    {
        var propagated = new List<string>();
        lock (_srv.Server.Lock) _srv.Server.Propagated += (db, args) => propagated.Add(string.Join(" ", args));
        Assert.Equal("+OK", _c.Call("MULTI"));
        Assert.Equal("+QUEUED", _c.Call("EVAL", "return redis.call('INCR', KEYS[1])", "1", "cnt"));
        Assert.Equal("[:1]", _c.Call("EXEC"));
        propagated.Clear();
        Eval0("redis.call('SET','a','1') redis.call('SET','b','2') return 1");
        Assert.Equal(["MULTI", "SET a 1", "SET b 2", "EXEC"], propagated);
        propagated.Clear();
        Eval0("return redis.call('GET','a')");
        Assert.Empty(propagated);
        propagated.Clear();
        _c.Call("FUNCTION", "LOAD", "#!lua name=plib\nredis.register_function('f', function() return 1 end)");
        Assert.Equal(["FUNCTION LOAD #!lua name=plib\nredis.register_function('f', function() return 1 end)"], propagated);
    }

    [Fact]
    public void StackExchangeClientScripting()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        var r = db.ScriptEvaluate("return redis.call('SET', KEYS[1], ARGV[1])", [new StackExchange.Redis.RedisKey("sek")], ["val"]);
        Assert.Equal("OK", r.ToString());
        Assert.Equal("val", db.StringGet("sek").ToString());
        var prepared = StackExchange.Redis.LuaScript.Prepare("return redis.call('GET', @key)");
        Assert.Equal("val", db.ScriptEvaluate(prepared, new { key = new StackExchange.Redis.RedisKey("sek") }).ToString());
    }

    // ------------------------------------------------------------------ functions

    private const string Lib1 = "#!lua name=mylib\n" +
                                "local function my_hset(keys, args) return redis.call('SET', keys[1], args[1]) end\n" +
                                "redis.register_function('my_set', my_hset)\n" +
                                "redis.register_function{function_name='my_get', callback=function(keys, args) return redis.call('GET', keys[1]) end, flags={'no-writes'}, description='gets a key'}\n";

    [Fact]
    public void FunctionLifecycle()
    {
        Assert.Equal("mylib", _c.Call("FUNCTION", "LOAD", Lib1));
        Assert.Equal("-ERR Library 'mylib' already exists", _c.Call("FUNCTION", "LOAD", Lib1));
        Assert.Equal("mylib", _c.Call("FUNCTION", "LOAD", "REPLACE", Lib1));
        Assert.Equal("+OK", _c.Call("FCALL", "my_set", "1", "fk", "fv"));
        Assert.Equal("fv", _c.Call("FCALL", "my_get", "1", "fk"));
        Assert.Equal("fv", _c.Call("FCALL_RO", "my_get", "1", "fk"));
        Assert.Equal("-ERR Can not execute a script with write flag using *_ro command.", _c.Call("FCALL_RO", "my_set", "1", "fk", "x"));
        Assert.Equal("-ERR Function not found", _c.Call("FCALL", "nope", "0"));
        Assert.Equal("-ERR Bad number of keys provided", _c.Call("FCALL", "my_get", "x"));
        Assert.Equal("-ERR Number of keys can't be greater than number of args", _c.Call("FCALL", "my_get", "5", "a"));
        Assert.Equal("-ERR Number of keys can't be negative", _c.Call("FCALL", "my_get", "-1"));

        Assert.Equal("[[library_name, mylib, engine, LUA, functions, [[name, my_set, description, (nil), flags, []], [name, my_get, description, gets a key, flags, [no-writes]]]]]",
            _c.Call("FUNCTION", "LIST"));
        Assert.Equal("[]", _c.Call("FUNCTION", "LIST", "LIBRARYNAME", "other*"));
        Assert.Contains("library_code", _c.Call("FUNCTION", "LIST", "LIBRARYNAME", "my*", "WITHCODE"));
        Assert.Equal("-ERR library name argument was not given", _c.Call("FUNCTION", "LIST", "LIBRARYNAME"));
        Assert.Equal("-ERR Unknown argument foo", _c.Call("FUNCTION", "LIST", "foo"));
        Assert.Equal("[running_script, (nil), engines, [LUA, [libraries_count, :1, functions_count, :2]]]", _c.Call("FUNCTION", "STATS"));
        Assert.Contains("number_of_functions:2", _c.Call("INFO", "memory"));

        // The payload is binary (same format as Redis), so use a binary-safe client for DUMP/RESTORE.
        using var mux = _srv.Multiplexer();
        var sdb = mux.GetDatabase();
        var dump = (byte[])sdb.Execute("FUNCTION", "DUMP")!;
        string Restore(params object[] extra)
        {
            try { return "+" + (string?)sdb.Execute("FUNCTION", new object[] { "RESTORE", dump }.Concat(extra).ToArray()); }
            catch (StackExchange.Redis.RedisServerException e) { return "-" + e.Message; }
        }
        Assert.Equal("+OK", _c.Call("FUNCTION", "DELETE", "mylib"));
        Assert.Equal("-ERR Library not found", _c.Call("FUNCTION", "DELETE", "mylib"));
        Assert.Equal("-ERR Function not found", _c.Call("FCALL", "my_get", "1", "fk"));
        Assert.Equal("[]", _c.Call("FUNCTION", "LIST"));

        Assert.Equal("+OK", Restore());
        Assert.Equal("fv", _c.Call("FCALL", "my_get", "1", "fk"));
        Assert.Equal("-ERR Library mylib already exists", Restore());
        Assert.Equal("-ERR Library mylib already exists", Restore("APPEND"));
        Assert.Equal("+OK", Restore("REPLACE"));
        Assert.Equal("+OK", Restore("FLUSH"));
        Assert.Equal("-ERR Wrong restore policy given, value should be either FLUSH, APPEND or REPLACE.", Restore("BAD"));
        Assert.Equal("-ERR payload version or checksum are wrong", _c.Call("FUNCTION", "RESTORE", "garbage"));
        Assert.Equal("+OK", _c.Call("FUNCTION", "FLUSH"));
        Assert.Equal("+OK", _c.Call("FUNCTION", "FLUSH", "ASYNC"));
        Assert.Equal("-ERR FUNCTION FLUSH only supports SYNC|ASYNC option", _c.Call("FUNCTION", "FLUSH", "bad"));
        Assert.Equal("-ERR Function not found", _c.Call("FCALL", "my_get", "1", "fk"));
        Assert.StartsWith("[+FUNCTION <subcommand>", _c.Call("FUNCTION", "HELP"));
    }

    [Fact]
    public void FunctionLoadErrors()
    {
        Assert.Equal("-ERR Missing library metadata", _c.Call("FUNCTION", "LOAD", "return 1"));
        Assert.Equal("-ERR Library name was not given", _c.Call("FUNCTION", "LOAD", "#!lua\nreturn 1"));
        Assert.Equal("-ERR Engine 'python' not found", _c.Call("FUNCTION", "LOAD", "#!python name=x\nreturn 1"));
        Assert.Equal("-ERR Invalid metadata value given: foo=bar", _c.Call("FUNCTION", "LOAD", "#!lua name=x foo=bar\nreturn 1"));
        Assert.Equal("-ERR Library names can only contain letters, numbers, or underscores(_) and must be at least one character long", _c.Call("FUNCTION", "LOAD", "#!lua name=a-b\nreturn 1"));
        Assert.Equal("-ERR No functions registered", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nlocal a = 1"));
        Assert.StartsWith("-ERR Error compiling function: user_function:2:", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nlocal = 1"));
        Assert.Contains("Attempt to modify a readonly table", _c.Call("FUNCTION", "LOAD", "#!lua name=x\na = 1"));
        Assert.Contains("Function names can only contain letters, numbers, or underscores(_) and must be at least one character long",
            _c.Call("FUNCTION", "LOAD", "#!lua name=x\nredis.register_function('a-b', function() end)"));
        Assert.Contains("unknown flag given", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nredis.register_function{function_name='a', callback=function() end, flags={'bad'}}"));
        Assert.Contains("wrong number of arguments to redis.register_function", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nredis.register_function('a')"));
        Assert.Contains("Function already exists in the library", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nredis.register_function('a', function() end)\nredis.register_function('a', function() end)"));
        Assert.Contains("attempt to call", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nredis.call('set', 'a', 'b')\nredis.register_function('a', function() end)"));
        Assert.Contains("FUNCTION LOAD timeout", _c.Call("FUNCTION", "LOAD", "#!lua name=x\nlocal a = 0 while true do a = a + 1 end"));
        Assert.Equal("-ERR Missing library metadata", _c.Call("FUNCTION", "LOAD", "REPLACE")); // same as Redis: REPLACE is taken as code
        Assert.Equal("-ERR Unknown option given: FOO", _c.Call("FUNCTION", "LOAD", "FOO", "#!lua name=x\nredis.register_function('a', function() end)"));

        Assert.Equal("lib1", _c.Call("FUNCTION", "LOAD", "#!lua name=lib1\nredis.register_function('shared', function() return 1 end)"));
        Assert.Equal("-ERR Function shared already exists", _c.Call("FUNCTION", "LOAD", "#!lua name=lib2\nredis.register_function('shared', function() return 2 end)"));
        Assert.Equal(":1", _c.Call("FCALL", "shared", "0"));
        Assert.Equal("[]", _c.Call("FUNCTION", "LIST", "LIBRARYNAME", "lib2"));
    }

    [Fact]
    public void FunctionRuntimeBehaviour()
    {
        _c.Call("FUNCTION", "LOAD", "#!lua name=rt\n" +
            "redis.register_function('noglobal', function(keys, args) return undefinedvar end)\n" +
            "redis.register_function{function_name='ro', callback=function(keys, args) return redis.call('SET', 'a', 'b') end, flags={'no-writes'}}\n" +
            "redis.register_function('args', function(keys, args) return {#keys, #args, keys[1], args[1]} end)\n" +
            "redis.register_function('reg', function() redis.register_function('z', function() end) end)\n" +
            "local counter = 0\n" +
            "redis.register_function('count', function() counter = counter + 1 return counter end)\n");
        Assert.Equal("-ERR user_function:2: Script attempted to access nonexistent global variable 'undefinedvar' script: noglobal, on @user_function:2.", _c.Call("FCALL", "noglobal", "0"));
        Assert.Equal("-ERR Write commands are not allowed from read-only scripts. script: ro, on @user_function:3.", _c.Call("FCALL", "ro", "0"));
        Assert.Equal("[:1, :2, k, a1]", _c.Call("FCALL", "args", "1", "k", "a1", "a2"));
        Assert.Contains("attempt to call", _c.Call("FCALL", "reg", "0"));
        Assert.Equal(":1", _c.Call("FCALL", "count", "0"));
        Assert.Equal(":2", _c.Call("FCALL", "count", "0"));
    }

    [Fact]
    public void FunctionRegistryApiRoundTrip()
    {
        lock (_srv.Server.Lock)
        {
            FunctionRegistry.LoadLibrary(_srv.Server, "#!lua name=api\nredis.register_function('apif', function() return 'api' end)");
            var libs = FunctionRegistry.GetLibraries(_srv.Server);
            Assert.Single(libs);
            Assert.Equal("api", libs[0].Name);
            Assert.StartsWith("#!lua name=api", libs[0].Code);
            Assert.Throws<DummyRedis.Server.RedisException>(() => FunctionRegistry.LoadLibrary(_srv.Server, libs[0].Code));
            FunctionRegistry.Flush(_srv.Server);
            Assert.Empty(FunctionRegistry.GetLibraries(_srv.Server));
            FunctionRegistry.LoadLibrary(_srv.Server, libs[0].Code);
        }
        Assert.Equal("api", _c.Call("FCALL", "apif", "0"));
    }

    // ------------------------------------------------------------------ busy / kill

    [Fact]
    public void BusyScriptAndScriptKill()
    {
        _c.Call("CONFIG", "SET", "busy-reply-threshold", "100");
        _c.SendOnly("EVAL", "local i = 0 while true do i = i + 1 end", "0");
        Thread.Sleep(400);
        using var other = _srv.Client();
        Assert.Equal("-BUSY Redis is busy running a script. You can only call SCRIPT KILL or SHUTDOWN NOSAVE.", other.Call("GET", "x"));
        Assert.Equal("-BUSY Redis is busy running a script. You can only call SCRIPT KILL or SHUTDOWN NOSAVE.", other.Call("FUNCTION", "KILL"));
        Assert.Equal("+OK", other.Call("SCRIPT", "KILL"));
        var r = _c.Read();
        Assert.StartsWith("-ERR Script killed by user with SCRIPT KILL... script:", r);
        Assert.Equal("(nil)", other.Call("GET", "x"));
        Assert.Equal("+PONG", _c.Call("PING"));
    }

    [Fact]
    public void BusyScriptUnkillableAfterWrite()
    {
        _c.Call("CONFIG", "SET", "busy-reply-threshold", "100");
        _c.SendOnly("EVAL", "redis.call('SET','w','1') local t = redis.call('TIME') local s = tonumber(t[1]) local i = 0 while i < 3000000 do i = i + 1 end return 'done'", "0");
        Thread.Sleep(300);
        using var other = _srv.Client();
        var kill = other.Call("SCRIPT", "KILL");
        Assert.True(kill.StartsWith("-UNKILLABLE Sorry the script already executed write commands") || kill.StartsWith("-NOTBUSY"), kill);
        Assert.Equal("done", _c.Read());
    }

    [Fact]
    public void BusyFunctionAndFunctionKill()
    {
        _c.Call("CONFIG", "SET", "busy-reply-threshold", "100");
        _c.Call("FUNCTION", "LOAD", "#!lua name=slow\nredis.register_function{function_name='spin', callback=function() local i = 0 while true do i = i + 1 end end, flags={'no-writes'}}");
        _c.SendOnly("FCALL", "spin", "0");
        Thread.Sleep(400);
        using var other = _srv.Client();
        Assert.Equal("-BUSY Redis is busy running a script. You can only call FUNCTION KILL or SHUTDOWN NOSAVE.", other.Call("SET", "x", "1"));
        var stats = other.Call("FUNCTION", "STATS");
        Assert.StartsWith("[running_script, [name, spin, command, [FCALL, spin, 0], duration_ms, :", stats);
        Assert.Equal("-BUSY Redis is busy running a script. You can only call FUNCTION KILL or SHUTDOWN NOSAVE.", other.Call("SCRIPT", "KILL"));
        Assert.Equal("+OK", other.Call("FUNCTION", "KILL"));
        Assert.StartsWith("-ERR Script killed by user with SCRIPT KILL... script: spin, on @user_function:", _c.Read());
    }

    [Fact]
    public void CommandKeysAndFlags()
    {
        var cmds = _srv.Server.Commands;
        Assert.Equal(["k1", "k2"], cmds.Find("eval")!.GetKeys(["EVAL", "return 1", "2", "k1", "k2", "a"]));
        Assert.Equal(["k1"], cmds.Find("fcall_ro")!.GetKeys(["FCALL_RO", "f", "1", "k1", "a"]));
        Assert.Empty(cmds.Find("evalsha")!.GetKeys(["EVALSHA", "x", "0", "a"]));
        Assert.True(cmds.Find("eval_ro")!.HasFlag("readonly"));
        Assert.True(cmds.FindFull("script|kill")!.HasFlag("allow_busy"));
        Assert.True(cmds.FindFull("function|load")!.IsWrite);
    }
}
