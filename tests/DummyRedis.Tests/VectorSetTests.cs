using System.Globalization;
using StackExchange.Redis;

namespace DummyRedis.Tests;

public class VectorSetTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public VectorSetTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private static double D(object? v) => double.Parse(v is RespClient.Dbl d ? d.V : (string)v!, CultureInfo.InvariantCulture);

    private void SeedNoQuant()
    {
        Assert.Equal(":1", _c.Call("VADD", "n", "VALUES", "2", "1", "0", "a", "NOQUANT"));
        Assert.Equal(":1", _c.Call("VADD", "n", "VALUES", "2", "0", "1", "b"));
        Assert.Equal(":1", _c.Call("VADD", "n", "VALUES", "2", "-1", "0", "c"));
        Assert.Equal(":1", _c.Call("VADD", "n", "VALUES", "2", "1", "1", "d"));
    }

    [Fact]
    public void AddCardDimEmb()
    {
        SeedNoQuant();
        Assert.Equal(":0", _c.Call("VADD", "n", "VALUES", "2", "1", "0", "a"));
        Assert.Equal("+vectorset", _c.Call("TYPE", "n"));
        Assert.Equal(":4", _c.Call("VCARD", "n"));
        Assert.Equal(":0", _c.Call("VCARD", "nokey"));
        Assert.Equal(":2", _c.Call("VDIM", "n"));
        Assert.Equal("-ERR key does not exist", _c.Call("VDIM", "nokey"));
        Assert.Equal("[1, 0]", _c.Call("VEMB", "n", "a"));
        Assert.Equal("[0, 1]", _c.Call("VEMB", "n", "b"));
        Assert.Equal("(nil)", _c.Call("VEMB", "n", "zz"));
        Assert.Equal("(nil)", _c.Call("VEMB", "nokey", "zz"));
        Assert.Equal("-ERR invalid option", _c.Call("VEMB", "n", "a", "FOO"));
        Assert.Matches(@"^\[\+f32, .+, 1\]$", _c.Call("VEMB", "n", "a", "RAW"));
        Assert.Equal(":1", _c.Call("VISMEMBER", "n", "a"));
        Assert.Equal(":0", _c.Call("VISMEMBER", "n", "zz"));
        Assert.Equal(":0", _c.Call("VISMEMBER", "nokey", "zz"));
        Assert.Matches(@"^\[\+quant-type, \+f32, \+hnsw-m, :16, \+vector-dim, :2, \+projection-input-dim, :0, \+size, :4, \+max-level, :0, \+attributes-count, :0, \+vset-uid, :\d+, \+hnsw-max-node-uid, :4\]$",
            _c.Call("VINFO", "n"));
        Assert.Equal("(nilarray)", _c.Call("VINFO", "nokey"));
    }

    [Fact]
    public void AddErrors()
    {
        SeedNoQuant();
        Assert.Equal("-ERR Vector dimension mismatch - got 3 but set has 2", _c.Call("VADD", "n", "VALUES", "3", "1", "2", "3", "x"));
        Assert.Equal("-ERR asked quantization mismatch with existing vector set", _c.Call("VADD", "n", "VALUES", "2", "1", "1", "e", "Q8"));
        Assert.Equal("-ERR asked M value mismatch with existing vector set", _c.Call("VADD", "n", "VALUES", "2", "1", "1", "e", "M", "32"));
        Assert.Equal("-ERR invalid vector specification", _c.Call("VADD", "n", "VALUES", "x", "1", "a"));
        Assert.Equal("-ERR invalid vector specification", _c.Call("VADD", "n", "VALUES", "3", "1", "0", "zz"));
        Assert.Equal("-ERR invalid vector specification", _c.Call("VADD", "n", "FOO", "1", "a", "b"));
        Assert.Equal("-ERR invalid option after element", _c.Call("VADD", "n", "VALUES", "2", "1", "0", "a", "FOO"));
        Assert.Equal("-ERR invalid EF", _c.Call("VADD", "n", "VALUES", "2", "1", "0", "a", "EF", "0"));
        Assert.Equal("-ERR invalid M", _c.Call("VADD", "n", "VALUES", "2", "1", "0", "a", "M", "1"));
        Assert.Equal("-ERR wrong number of arguments for 'vadd' command", _c.Call("VADD", "n", "VALUES", "2"));
        Assert.Equal("-ERR cannot add projection to existing set without projection", _c.Call("VADD", "n", "REDUCE", "1", "VALUES", "2", "1", "0", "z"));
        _c.Call("SET", "s", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("VADD", "s", "VALUES", "2", "1", "0", "a"));
    }

    [Fact]
    public void SimilarityAndScores()
    {
        SeedNoQuant();
        Assert.Equal("[a, d, b, c]", _c.Call("VSIM", "n", "VALUES", "2", "1", "0"));
        Assert.Equal("[a, d]", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "COUNT", "2"));
        Assert.Equal("[b, d, a, c]", _c.Call("VSIM", "n", "ELE", "b", "TRUTH", "NOTHREAD", "EF", "500"));
        Assert.Equal("[a, d, b]", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "EPSILON", "0.6"));
        _c.SendOnly("VSIM", "n", "VALUES", "2", "1", "0", "WITHSCORES");
        var r = (List<object?>)_c.ReadValue()!;
        Assert.Equal(8, r.Count);
        Assert.Equal("a", r[0]);
        Assert.Equal(1.0, D(r[1]), 6);
        Assert.Equal("d", r[2]);
        Assert.Equal(0.8535533905932737, D(r[3]), 5);
        Assert.Equal("b", r[4]);
        Assert.Equal(0.5, D(r[5]), 6);
        Assert.Equal("c", r[6]);
        Assert.Equal(0.0, D(r[7]), 6);
        Assert.Equal("[]", _c.Call("VSIM", "nokey", "VALUES", "2", "1", "0"));
        Assert.Equal("-ERR element not found in set", _c.Call("VSIM", "n", "ELE", "zz"));
        Assert.Equal("-ERR Vector dimension mismatch - got 3 but set has 2", _c.Call("VSIM", "n", "VALUES", "3", "1", "0", "0"));
        Assert.Equal("-ERR invalid COUNT", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "COUNT", "0"));
        Assert.Equal("-ERR invalid EPSILON", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "EPSILON", "x"));
        Assert.Equal("-ERR invalid EF", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "EF", "0"));
        Assert.Equal("-ERR invalid FILTER-EF", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "FILTER-EF", "0"));
        Assert.Equal("-ERR syntax error in VSIM command", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "FOO"));
        // VLINKS: single level with the most similar elements
        Assert.Equal("[[d, b, c]]", _c.Call("VLINKS", "n", "a"));
        Assert.Matches(@"^\[\[d, 0\.85\d*, b, 0\.5, c, 0\]\]$", _c.Call("VLINKS", "n", "a", "WITHSCORES"));
        Assert.Equal("(nil)", _c.Call("VLINKS", "n", "zz"));
    }

    [Fact]
    public void Resp3Replies()
    {
        SeedNoQuant();
        _c.Call("VSETATTR", "n", "a", "{\"x\":1}");
        _c.Call("HELLO", "3");
        Assert.Equal("#t", _c.Call("VADD", "n", "VALUES", "2", "2", "2", "e"));
        Assert.Equal("#f", _c.Call("VADD", "n", "VALUES", "2", "2", "2", "e"));
        Assert.Equal("#t", _c.Call("VISMEMBER", "n", "e"));
        Assert.Equal("#t", _c.Call("VREM", "n", "e"));
        Assert.Equal("#f", _c.Call("VREM", "n", "e"));
        Assert.Equal("[a, d]", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "COUNT", "2"));
        Assert.Matches(@"^\{a: ,1, d: ,0\.85\d*, b: ,0\.5\}$", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "WITHSCORES", "COUNT", "3"));
        Assert.Equal("{a: {\"x\":1}, d: (null)}", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "WITHATTRIBS", "COUNT", "2"));
        Assert.Equal("{a: [,1, {\"x\":1}]}", _c.Call("VSIM", "n", "VALUES", "2", "1", "0", "WITHSCORES", "WITHATTRIBS", "COUNT", "1"));
        Assert.Equal("[,1, ,0]", _c.Call("VEMB", "n", "a"));
        Assert.Equal("(null)", _c.Call("VEMB", "n", "zz"));
        Assert.StartsWith("{+quant-type: +f32, +hnsw-m: :16, +vector-dim: :2,", _c.Call("VINFO", "n"));
        Assert.StartsWith("[{d: ,0.85", _c.Call("VLINKS", "n", "a", "WITHSCORES"));
    }

    [Fact]
    public void Quantization()
    {
        Assert.Equal(":1", _c.Call("VADD", "q", "VALUES", "3", "1", "0.5", "0.25", "x"));
        _c.SendOnly("VEMB", "q", "x");
        var v = ((List<object?>)_c.ReadValue()!).Select(D).ToArray();
        Assert.Equal(1.0, v[0], 3);
        Assert.Equal(0.5, v[1], 2);
        Assert.Equal(0.25, v[2], 2);
        Assert.Matches(@"^\[\+int8, .+, 1\.14564\d*, 0\.8728\d*\]$", _c.Call("VEMB", "q", "x", "RAW"));
        Assert.StartsWith("[+quant-type, +int8,", _c.Call("VINFO", "q"));

        Assert.Equal(":1", _c.Call("VADD", "b", "VALUES", "4", "1", "-1", "1", "-1", "x", "BIN"));
        Assert.Equal(":1", _c.Call("VADD", "b", "VALUES", "4", "1", "1", "1", "-1", "y"));
        Assert.Equal("[1, -1, 1, -1]", _c.Call("VEMB", "b", "x"));
        Assert.Matches(@"^\[\+bin, .+, 2\]$", _c.Call("VEMB", "b", "x", "RAW"));
        Assert.Equal("[x, 1, y, 0.75]", _c.Call("VSIM", "b", "ELE", "x", "WITHSCORES"));
        Assert.StartsWith("[+quant-type, +bin,", _c.Call("VINFO", "b"));
    }

    [Fact]
    public void AttributesAndFilter()
    {
        Assert.Equal(":1", _c.Call("VADD", "f", "VALUES", "2", "1", "0", "m1", "SETATTR", "{\"year\":1940,\"genre\":\"drama\",\"rating\":8.5,\"tags\":[\"a\",\"b\"]}"));
        Assert.Equal(":1", _c.Call("VADD", "f", "VALUES", "2", "0.9", "0.1", "m2", "SETATTR", "{\"year\":1960,\"genre\":\"action\",\"rating\":7}"));
        Assert.Equal(":1", _c.Call("VADD", "f", "VALUES", "2", "0.8", "0.2", "m3", "SETATTR", "{\"year\":1980,\"genre\":\"action\",\"rating\":9,\"good\":true}"));
        Assert.Equal(":1", _c.Call("VADD", "f", "VALUES", "2", "0.7", "0.3", "m4"));
        Assert.Equal("{\"year\":1960,\"genre\":\"action\",\"rating\":7}", _c.Call("VGETATTR", "f", "m2"));
        Assert.Equal("(nil)", _c.Call("VGETATTR", "f", "m4"));
        Assert.Equal("(nil)", _c.Call("VGETATTR", "nokey", "m4"));
        string Q(string filter) => _c.Call("VSIM", "f", "VALUES", "2", "1", "0", "FILTER", filter);
        Assert.Equal("[m1, m2, m3, m4]", _c.Call("VSIM", "f", "VALUES", "2", "1", "0"));
        Assert.Equal("[m2, m3]", Q(".year > 1950"));
        Assert.Equal("[m3]", Q(".year > 1950 and .genre == \"action\" and .rating > 8"));
        Assert.Equal("[m3]", Q(".year >= 1980 && .genre == 'action'"));
        Assert.Equal("[m1, m3]", Q(".year < 1950 || .rating >= 9"));
        Assert.Equal("[m1]", Q(".genre in [\"drama\", \"comedy\"]"));
        Assert.Equal("[m1]", Q("\"a\" in .tags"));
        Assert.Equal("[m2, m3]", Q("\"act\" in .genre"));
        Assert.Equal("[m2, m3]", Q("(.year - 1900) ** 2 > 3000"));
        Assert.Equal("[m1, m3]", Q(".rating / 2 > 4 and .year % 20 == 0"));
        Assert.Equal("[m1]", Q("not (.year > 1950)"));
        Assert.Equal("[m1]", Q("!(.year > 1950)"));
        Assert.Equal("[m3]", Q(".good"));
        Assert.Equal("[m3]", Q(".good == true"));
        Assert.Equal("[]", Q(".missing == 1"));
        Assert.Equal("[m2]", Q(".year == 1960 and .rating != 8"));
        Assert.StartsWith("-ERR syntax error in FILTER expression near:", Q(".year >"));
        Assert.Equal("-ERR syntax error in FILTER expression near: @ 3", Q(".year == @ 3"));
        Assert.Equal("[m1, {\"year\":1940,\"genre\":\"drama\",\"rating\":8.5,\"tags\":[\"a\",\"b\"]}]",
            _c.Call("VSIM", "f", "VALUES", "2", "1", "0", "WITHATTRIBS", "COUNT", "1"));
        Assert.Equal("[m4, (nil)]", _c.Call("VSIM", "f", "ELE", "m4", "WITHATTRIBS", "COUNT", "1"));
        Assert.Equal("[m2]", _c.Call("VSIM", "f", "VALUES", "2", "1", "0", "COUNT", "1", "FILTER", ".year > 1950", "FILTER-EF", "10"));

        Assert.Equal(":1", _c.Call("VSETATTR", "f", "m4", "{\"year\":2000}"));
        Assert.Equal("[m4]", Q(".year == 2000"));
        Assert.Equal(":1", _c.Call("VSETATTR", "f", "m4", ""));
        Assert.Equal("(nil)", _c.Call("VGETATTR", "f", "m4"));
        Assert.Equal(":0", _c.Call("VSETATTR", "f", "zz", "{}"));
        Assert.Equal(":0", _c.Call("VSETATTR", "nokey", "zz", "{}"));
        // update keeps attributes unless SETATTR is given
        Assert.Equal(":0", _c.Call("VADD", "f", "VALUES", "2", "1", "1", "m2"));
        Assert.Contains("1960", _c.Call("VGETATTR", "f", "m2"));
        Assert.Contains(":3, +vset-uid", _c.Call("VINFO", "f"));
        ProbabilisticTests.AssertRoundTrip(_srv, "f", "vectorset");
    }

    [Fact]
    public void RemoveRandRange()
    {
        SeedNoQuant();
        Assert.Matches("^[abcd]$", _c.Call("VRANDMEMBER", "n"));
        var two = _c.Call("VRANDMEMBER", "n", "2").Trim('[', ']').Split(", ");
        Assert.Equal(2, two.Distinct().Count());
        Assert.Equal(4, _c.Call("VRANDMEMBER", "n", "10").Split(", ").Length);
        Assert.Equal(6, _c.Call("VRANDMEMBER", "n", "-6").Split(", ").Length);
        Assert.Equal("[]", _c.Call("VRANDMEMBER", "n", "0"));
        Assert.Equal("(nil)", _c.Call("VRANDMEMBER", "nokey"));
        Assert.Equal("[]", _c.Call("VRANDMEMBER", "nokey", "3"));
        Assert.Equal("-ERR COUNT value is not an integer", _c.Call("VRANDMEMBER", "n", "x"));

        Assert.Equal("[a, b, c, d]", _c.Call("VRANGE", "n", "-", "+"));
        Assert.Equal("[b, c]", _c.Call("VRANGE", "n", "(a", "+", "2"));
        Assert.Equal("[b, c]", _c.Call("VRANGE", "n", "[b", "[c", "10"));
        Assert.Equal("[a, b, c]", _c.Call("VRANGE", "n", "-", "(d", "-1"));
        Assert.Equal("[]", _c.Call("VRANGE", "nokey", "-", "+", "5"));
        Assert.Equal("-ERR '-' can only be used as first argument, '+' only as second", _c.Call("VRANGE", "n", "+", "-"));
        Assert.Equal("-ERR invalid start range format", _c.Call("VRANGE", "n", "a", "+"));
        Assert.Equal("-ERR invalid end range format", _c.Call("VRANGE", "n", "-", "b"));
        Assert.Equal("-ERR invalid COUNT value", _c.Call("VRANGE", "n", "-", "+", "x"));

        Assert.Equal(":1", _c.Call("VREM", "n", "a"));
        Assert.Equal(":0", _c.Call("VREM", "n", "a"));
        Assert.Equal(":0", _c.Call("VREM", "nokey", "a"));
        _c.Call("VREM", "n", "b");
        _c.Call("VREM", "n", "c");
        Assert.Equal(":1", _c.Call("EXISTS", "n"));
        _c.Call("VREM", "n", "d");
        Assert.Equal(":0", _c.Call("EXISTS", "n"));
    }

    [Fact]
    public void Reduce()
    {
        Assert.Equal(":1", _c.Call("VADD", "r", "REDUCE", "2", "VALUES", "4", "1", "0", "0", "0", "x"));
        Assert.Equal(":1", _c.Call("VADD", "r", "VALUES", "4", "0", "1", "0", "0", "y"));
        Assert.Equal(":1", _c.Call("VADD", "r", "REDUCE", "2", "VALUES", "4", "0.9", "0.1", "0", "0", "z"));
        Assert.Equal(":2", _c.Call("VDIM", "r"));
        Assert.Contains("+vector-dim, :2, +projection-input-dim, :4", _c.Call("VINFO", "r"));
        Assert.Equal("-ERR Input dimension mismatch for projection - got 3 but projection expects 4", _c.Call("VADD", "r", "VALUES", "3", "1", "0", "0", "w"));
        Assert.Equal("-ERR projection dimension mismatch with existing set", _c.Call("VADD", "r", "REDUCE", "3", "VALUES", "4", "1", "0", "0", "0", "w"));
        Assert.Equal("-ERR invalid vector specification", _c.Call("VADD", "r2", "REDUCE", "5", "VALUES", "4", "1", "0", "0", "0", "w"));
        Assert.StartsWith("[x, ", _c.Call("VSIM", "r", "VALUES", "4", "1", "0", "0", "0"));
        Assert.Equal(2, _c.Call("VEMB", "r", "x").Split(", ").Length);
        ProbabilisticTests.AssertRoundTrip(_srv, "r", "vectorset");
    }

    [Fact]
    public void Fp32Blobs()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        byte[] Blob(params float[] f) => f.SelectMany(BitConverter.GetBytes).ToArray();
        Assert.Equal(1, (long)db.Execute("VADD", "fp", "FP32", Blob(1f, 2f, 3f), "e1", "NOQUANT"));
        Assert.Equal(1, (long)db.Execute("VADD", "fp", "FP32", Blob(-1f, 0f, 0f), "e2"));
        var emb = (RedisResult[])db.Execute("VEMB", "fp", "e1")!;
        Assert.Equal(new[] { 1.0, 2.0, 3.0 }, emb.Select(x => Math.Round((double)x, 5)).ToArray());
        var sim = (RedisResult[])db.Execute("VSIM", "fp", "FP32", Blob(1f, 2f, 3f))!;
        Assert.Equal(new[] { "e1", "e2" }, sim.Select(x => x.ToString()).ToArray());
        var raw = (RedisResult[])db.Execute("VEMB", "fp", "e1", "RAW")!;
        Assert.Equal("f32", raw[0].ToString());
        Assert.Equal(12, ((byte[])raw[1]!).Length);
        Assert.Equal("-ERR invalid vector specification", _c.Call("VADD", "fp", "FP32", "abc", "e3"));
    }
}
