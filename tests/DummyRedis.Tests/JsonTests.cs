using DummyRedis.Modules.Json;

namespace DummyRedis.Tests;

public class JsonTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public JsonTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    [Fact]
    public void SetGetBasics()
    {
        Assert.Equal("+OK", _c.Call("JSON.SET", "doc", "$", "{\"a\":1,\"b\":[1,2,{\"c\":\"x\"}],\"f\":1.0}"));
        Assert.Equal("{\"a\":1,\"b\":[1,2,{\"c\":\"x\"}],\"f\":1.0}", _c.Call("JSON.GET", "doc"));
        Assert.Equal("ReJSON-RL", _c.Call("TYPE", "doc").TrimStart('+'));
        Assert.Equal("1", _c.Call("JSON.GET", "doc", ".a"));
        Assert.Equal("[1]", _c.Call("JSON.GET", "doc", "$.a"));
        Assert.Equal("[\"x\"]", _c.Call("JSON.GET", "doc", "$..c"));
        Assert.Equal("[]", _c.Call("JSON.GET", "doc", "$.nope"));
        Assert.Equal("-ERR Path '.nope' does not exist", _c.Call("JSON.GET", "doc", ".nope"));
        Assert.Equal("(nil)", _c.Call("JSON.GET", "missing"));
        Assert.Equal("{\"$.a\":[1],\".f\":[1.0]}", _c.Call("JSON.GET", "doc", "$.a", ".f"));
        Assert.Equal("{\".a\":1,\"b[0]\":1}", _c.Call("JSON.GET", "doc", ".a", "b[0]"));
        Assert.Equal("-ERR new objects must be created at the root", _c.Call("JSON.SET", "other", "$.x", "1"));
        Assert.Equal("(nil)", _c.Call("JSON.SET", "doc", "$", "{}", "NX"));
        Assert.Equal("(nil)", _c.Call("JSON.SET", "doc", "$.zz", "1", "XX"));
        Assert.Equal("+OK", _c.Call("JSON.SET", "doc", "$.zz", "\"new\""));
        Assert.Equal("\"new\"", _c.Call("JSON.GET", "doc", "zz"));
        Assert.Equal("(nil)", _c.Call("JSON.SET", "doc", "$.no.such", "1"));
        Assert.Equal("-ERR expected value at line 1 column 1", _c.Call("JSON.SET", "doc", "$", "xyz"));
        Assert.Equal("-ERR trailing characters at line 1 column 3", _c.Call("JSON.SET", "doc", "$", "1 2"));
        _c.Call("SET", "str", "x");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("JSON.GET", "str"));
    }

    [Fact]
    public void Formatting()
    {
        _c.Call("JSON.SET", "d", "$", "{\"a\":[1,2],\"b\":{},\"c\":\"\\u0001\\\"é\"}");
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ],\n  \"b\": {},\n  \"c\": \"\\u0001\\\"é\"\n}",
            _c.Call("JSON.GET", "d", "INDENT", "  ", "NEWLINE", "\n", "SPACE", " "));
        _c.Call("JSON.SET", "n", "$", "[1.5e300, 0.0001, 1e-7, 100.0, -0.5, 12345678901234567890]");
        Assert.Equal("[1.5e300,0.0001,1e-7,100.0,-0.5,1.2345678901234567e19]", _c.Call("JSON.GET", "n"));
    }

    [Fact]
    public void JsonPathFeatures()
    {
        _c.Call("JSON.SET", "s", "$", "{\"store\":{\"book\":[{\"t\":\"a\",\"p\":8.95,\"c\":\"ref\"},{\"t\":\"b\",\"p\":12,\"c\":\"fic\"},{\"t\":\"c\",\"p\":22.99,\"c\":\"fic\"}],\"bike\":{\"p\":19.95}}}");
        Assert.Equal("[\"b\",\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[?(@.p > 10)].t"));
        Assert.Equal("[\"b\"]", _c.Call("JSON.GET", "s", "$.store.book[?(@.p > 10 && @.c == \"fic\" && @.p < 20)].t"));
        Assert.Equal("[\"a\",\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[?(@.p < 9 || @.p > 20)].t"));
        Assert.Equal("[\"a\"]", _c.Call("JSON.GET", "s", "$.store.book[?(@.c =~ \"^r\")].t"));
        Assert.Equal("[8.95,12,22.99,19.95]", _c.Call("JSON.GET", "s", "$..p"));
        Assert.Equal("[\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[-1].t"));
        Assert.Equal("[\"a\",\"b\"]", _c.Call("JSON.GET", "s", "$.store.book[0:2].t"));
        Assert.Equal("[\"a\",\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[0,2].t"));
        Assert.Equal("[\"a\",\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[::2].t"));
        Assert.Equal("[\"a\",\"b\",\"c\"]", _c.Call("JSON.GET", "s", "$.store.book[*].t"));
        Assert.Equal("[19.95]", _c.Call("JSON.GET", "s", "$['store']['bike'].p"));
        Assert.Equal("8.95", _c.Call("JSON.GET", "s", "store.book[0].p"));
    }

    [Fact]
    public void DelTypeClearToggleMerge()
    {
        _c.Call("JSON.SET", "d", "$", "{\"a\":1,\"b\":{\"a\":2},\"t\":true,\"s\":\"x\",\"arr\":[1,2],\"f\":1.5}");
        Assert.Equal("object", _c.Call("JSON.TYPE", "d"));
        Assert.Equal("[integer, integer]", _c.Call("JSON.TYPE", "d", "$..a"));
        Assert.Equal("[number]", _c.Call("JSON.TYPE", "d", "$.f"));
        Assert.Equal("(nil)", _c.Call("JSON.TYPE", "d", "nope"));
        Assert.Equal("false", _c.Call("JSON.TOGGLE", "d", ".t"));
        Assert.Equal("[:1, (nil)]", _c.Call("JSON.TOGGLE", "d", "$[\"t\",\"s\"]"));
        Assert.Equal(":2", _c.Call("JSON.DEL", "d", "$..a"));
        Assert.Equal("{\"b\":{},\"t\":true,\"s\":\"x\",\"arr\":[1,2],\"f\":1.5}", _c.Call("JSON.GET", "d"));
        Assert.Equal(":3", _c.Call("JSON.CLEAR", "d", "$.*"));
        Assert.Equal("{\"b\":{},\"t\":true,\"s\":\"x\",\"arr\":[],\"f\":0}", _c.Call("JSON.GET", "d"));
        Assert.Equal("+OK", _c.Call("JSON.MERGE", "d", "$", "{\"s\":null,\"b\":{\"x\":[1]},\"new\":2}"));
        Assert.Equal("{\"b\":{\"x\":[1]},\"t\":true,\"arr\":[],\"f\":0,\"new\":2}", _c.Call("JSON.GET", "d"));
        Assert.Equal(":1", _c.Call("JSON.FORGET", "d"));
        Assert.Equal(":0", _c.Call("EXISTS", "d"));
        Assert.Equal(":0", _c.Call("JSON.DEL", "d"));
    }

    [Fact]
    public void NumbersAndStrings()
    {
        _c.Call("JSON.SET", "d", "$", "{\"i\":1,\"f\":1.5,\"s\":\"ab\",\"o\":{\"i\":\"no\"}}");
        Assert.Equal("3", _c.Call("JSON.NUMINCRBY", "d", ".i", "2"));
        Assert.Equal("[4.5]", _c.Call("JSON.NUMINCRBY", "d", "$.i", "1.5"));
        Assert.Equal("[3.0]", _c.Call("JSON.NUMMULTBY", "d", "$.f", "2"));
        Assert.Equal("[9.0,null]", _c.Call("JSON.NUMMULTBY", "d", "$..i", "2"));
        Assert.Equal("-ERR Path '.s' does not exist or does not contains a number", _c.Call("JSON.NUMINCRBY", "d", ".s", "1"));
        Assert.Equal("-ERR could not perform this operation on a key that doesn't exist", _c.Call("JSON.NUMINCRBY", "x", ".s", "1"));
        Assert.Equal(":4", _c.Call("JSON.STRAPPEND", "d", ".s", "\"cd\""));
        Assert.Equal("[:6, (nil)]", _c.Call("JSON.STRAPPEND", "d", "$['s','i']", "\"ef\""));
        Assert.Equal(":6", _c.Call("JSON.STRLEN", "d", ".s"));
        Assert.Equal("[:2]", _c.Call("JSON.STRLEN", "d", "$.o.i"));
        Assert.Equal("(nil)", _c.Call("JSON.STRLEN", "nokey", ".s"));

        _c.Call("HELLO", "3");
        Assert.Equal("[,10]", _c.Call("JSON.NUMINCRBY", "d", "$.i", "1"));
        Assert.Equal("[[string]]", _c.Call("JSON.TYPE", "d", "$.o.i"));
    }

    [Fact]
    public void Arrays()
    {
        _c.Call("JSON.SET", "a", "$", "{\"x\":[1,2,3],\"y\":{\"x\":\"no\"}}");
        Assert.Equal(":5", _c.Call("JSON.ARRAPPEND", "a", ".x", "4", "\"five\""));
        Assert.Equal("[:6, (nil)]", _c.Call("JSON.ARRAPPEND", "a", "$..x", "null"));
        Assert.Equal(":6", _c.Call("JSON.ARRLEN", "a", ".x"));
        Assert.Equal("[:4]", _c.Call("JSON.ARRINDEX", "a", "$.x", "\"five\""));
        Assert.Equal(":-1", _c.Call("JSON.ARRINDEX", "a", ".x", "1", "1"));
        Assert.Equal(":8", _c.Call("JSON.ARRINSERT", "a", ".x", "0", "-1", "0"));
        Assert.Equal("[-1,0,1,2,3,4,\"five\",null]", _c.Call("JSON.GET", "a", ".x"));
        Assert.Equal("-ERR index out of bounds", _c.Call("JSON.ARRINSERT", "a", ".x", "20", "1"));
        Assert.Equal("null", _c.Call("JSON.ARRPOP", "a", ".x"));
        Assert.Equal("[-1]", _c.Call("JSON.ARRPOP", "a", "$.x", "0"));
        Assert.Equal("[:3]", _c.Call("JSON.ARRTRIM", "a", "$.x", "1", "3"));
        Assert.Equal("[1,2,3]", _c.Call("JSON.GET", "a", ".x"));
        Assert.Equal(":0", _c.Call("JSON.ARRTRIM", "a", ".x", "5", "9"));
        Assert.Equal("(nil)", _c.Call("JSON.ARRPOP", "a", ".x"));
        Assert.Equal("-ERR Path '.y' does not exist or not an array", _c.Call("JSON.ARRLEN", "a", ".y"));
        Assert.Equal("[[x, y]]", _c.Call("JSON.OBJKEYS", "a", "$"));
        Assert.Equal(":2", _c.Call("JSON.OBJLEN", "a"));
        Assert.Equal("[(nil), :1]", _c.Call("JSON.OBJLEN", "a", "$.*"));
    }

    [Fact]
    public void MGetMSetRespDebug()
    {
        Assert.Equal("+OK", _c.Call("JSON.MSET", "k1", "$", "{\"a\":1}", "k2", "$", "{\"a\":[true,null,2.5,\"s\",{\"b\":1}]}"));
        Assert.Equal("[[1], [[true,null,2.5,\"s\",{\"b\":1}]], (nil)]", _c.Call("JSON.MGET", "k1", "k2", "k3", "$.a"));
        Assert.Equal("[1, (nil)]", _c.Call("JSON.MGET", "k1", "k3", ".a"));
        Assert.Equal("-ERR wrong number of arguments for 'json.mset' command", _c.Call("JSON.MSET", "k1", "$", "1", "k2"));
        Assert.Equal("[[+[, +true, (nil), 2.5, s, [+{, b, :1]]]", _c.Call("JSON.RESP", "k2", "$.a"));
        Assert.Equal("[+{, a, :1]", _c.Call("JSON.RESP", "k1"));
        Assert.StartsWith(":", _c.Call("JSON.DEBUG", "MEMORY", "k1"));
        Assert.StartsWith("[MEMORY", _c.Call("JSON.DEBUG", "HELP"));
    }

    [Fact]
    public void MergeAndNestedSetEdgeCases()
    {
        Assert.Equal("-ERR new objects must be created at the root", _c.Call("JSON.MERGE", "m", "$.a", "1"));
        Assert.Equal("+OK", _c.Call("JSON.MERGE", "m", "$", "{\"a\":{\"b\":1,\"c\":null}}"));
        Assert.Equal("{\"a\":{\"b\":1}}", _c.Call("JSON.GET", "m"));
        Assert.Equal("+OK", _c.Call("JSON.MERGE", "m", "$.a.d", "[1,2]"));
        Assert.Equal("+OK", _c.Call("JSON.MERGE", "m", "$.a.b", "null"));
        Assert.Equal("{\"a\":{\"d\":[1,2]}}", _c.Call("JSON.GET", "m"));
        Assert.Equal("+OK", _c.Call("JSON.SET", "m", ".a.e", "{\"x\":true}"));
        Assert.Equal("+OK", _c.Call("JSON.SET", "m", "$..x", "false"));
        Assert.Equal("{\"a\":{\"d\":[1,2],\"e\":{\"x\":false}}}", _c.Call("JSON.GET", "m"));
        Assert.Equal("+OK", _c.Call("JSON.SET", "m", "$.a.d[0]", "\"z\""));
        Assert.Equal("[\"z\",2]", _c.Call("JSON.GET", "m", ".a.d"));
        Assert.Equal("-ERR Path '.nope' does not exist", _c.Call("JSON.GET", "m", ".a", ".nope"));
        Assert.Equal("ReJSON-RL", _c.Call("TYPE", "m").TrimStart('+'));
    }

    [Fact]
    public void ModulePayloadRoundTrip()
    {
        var doc = new RJson(JsonParser.Parse("{\"a\":[1,2.5,\"x\"]}"));
        Assert.True(Storage.ModuleTypeRegistry.TryGet("ReJSON-RL", out var loader));
        var copy = (RJson)loader(doc.SaveModule(), doc.EncodingVersion);
        Assert.Equal("{\"a\":[1,2.5,\"x\"]}", copy.Root.ToJson());
        Assert.NotNull(doc.ToDisplayJson());
    }
}
