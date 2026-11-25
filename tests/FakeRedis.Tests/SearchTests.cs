using FakeRedis.Modules.Search;
using FakeRedis.Storage;

namespace FakeRedis.Tests;

public class SearchTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public SearchTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    /// <summary>Creates a hash directly (HSET lives in another module).</summary>
    private void Hash(string key, params string[] fv)
    {
        lock (_srv.Server.Lock)
        {
            var h = new RHash();
            for (int i = 0; i < fv.Length; i += 2) h.Fields[RStr.FromUtf8(fv[i])] = RStr.FromUtf8(fv[i + 1]);
            _srv.Server.Databases[0].Set(RStr.FromUtf8(key), h);
        }
    }

    private void HashRaw(string key, string field, byte[] value)
    {
        lock (_srv.Server.Lock)
        {
            var h = new RHash();
            h.Fields[field] = RStr.FromBytes(value);
            _srv.Server.Databases[0].Set(key, h);
        }
    }

    private void Movies()
    {
        Assert.Equal("+OK", _c.Call("FT.CREATE", "idx", "ON", "HASH", "PREFIX", "1", "movie:", "SCHEMA",
            "title", "TEXT", "WEIGHT", "5.0", "SORTABLE", "genre", "TAG", "year", "NUMERIC", "SORTABLE", "loc", "GEO"));
        Hash("movie:1", "title", "Star Wars", "genre", "scifi,action", "year", "1977", "loc", "-122.41,37.77");
        Hash("movie:2", "title", "The Empire Strikes Back", "genre", "SciFi", "year", "1980", "loc", "2.35,48.85");
        Hash("movie:3", "title", "Raiders of the Lost Ark", "genre", "action,adventure", "year", "1981", "loc", "-122.27,37.80");
        Hash("movie:4", "title", "Running wars", "genre", "drama", "year", "notanumber");
        Hash("other:1", "title", "Star Trek", "genre", "scifi", "year", "1979");
    }

    [Fact]
    public void CreateListInfoDrop()
    {
        Movies();
        Assert.Equal("-Index already exists", _c.Call("FT.CREATE", "idx", "SCHEMA", "t", "TEXT"));
        Assert.Equal("-Invalid field type for field `t`", _c.Call("FT.CREATE", "idx2", "SCHEMA", "t", "BOGUS"));
        Assert.Equal("-Duplicate field in schema - t", _c.Call("FT.CREATE", "idx2", "SCHEMA", "t", "TEXT", "t", "TAG"));
        Assert.Equal("[idx]", _c.Call("FT._LIST"));
        var info = _c.Call("FT.INFO", "idx");
        Assert.StartsWith("[index_name, idx, index_options, [], index_definition, [key_type, HASH, prefixes, [movie:], default_score, 1, indexes_all, false], attributes, [[identifier, title, attribute, title, type, TEXT, WEIGHT, 5, SORTABLE], [identifier, genre, attribute, genre, type, TAG, SEPARATOR, ,], [identifier, year, attribute, year, type, NUMERIC, SORTABLE, UNF], [identifier, loc, attribute, loc, type, GEO]], num_docs, 3,", info);
        Assert.Contains("hash_indexing_failures, 1,", info);
        Assert.Equal("-Unknown Index name", _c.Call("FT.INFO", "nope"));
        Assert.Equal("-No such index nope", _c.Call("FT.SEARCH", "nope", "*"));
        Assert.Equal("+OK", _c.Call("FT.ALIASADD", "al", "idx"));
        Assert.Equal("-Alias already exists", _c.Call("FT.ALIASADD", "al", "idx"));
        Assert.Equal("[:3, movie:1, movie:2, movie:3]", _c.Call("FT.SEARCH", "al", "*", "NOCONTENT"));
        Assert.Equal("+OK", _c.Call("FT.ALIASDEL", "al"));
        Assert.Equal("-Alias does not exist", _c.Call("FT.ALIASDEL", "al"));
        Assert.Equal("+OK", _c.Call("FT.DROPINDEX", "idx", "DD"));
        Assert.Equal(":0", _c.Call("EXISTS", "movie:1"));
        Assert.Equal(":1", _c.Call("EXISTS", "movie:4"));
        Assert.Equal(":1", _c.Call("EXISTS", "other:1"));
        Assert.Equal("[]", _c.Call("FT._LIST"));
    }

    [Fact]
    public void SearchQueries()
    {
        Movies();
        Assert.Equal("[:1, movie:1, [title, Star Wars, genre, scifi,action, year, 1977, loc, -122.41,37.77]]", _c.Call("FT.SEARCH", "idx", "star"));
        Assert.Equal("[:2, movie:1, movie:2]", _c.Call("FT.SEARCH", "idx", "@genre:{scifi}", "NOCONTENT", "SORTBY", "year"));
        Assert.Equal("[:2, movie:3, movie:2]", _c.Call("FT.SEARCH", "idx", "@year:[(1977 +inf]", "NOCONTENT", "SORTBY", "year", "DESC"));
        Assert.Equal("[:1, movie:2]", _c.Call("FT.SEARCH", "idx", "@genre:{scifi} -wars", "NOCONTENT"));
        Assert.Equal("[:2, movie:1, movie:3]", _c.Call("FT.SEARCH", "idx", "star | raiders", "NOCONTENT", "SORTBY", "year"));
        Assert.Equal("[:1, movie:2]", _c.Call("FT.SEARCH", "idx", "\"empire strikes\"", "NOCONTENT"));
        Assert.Equal("[:0]", _c.Call("FT.SEARCH", "idx", "\"strikes empire\"", "NOCONTENT"));
        Assert.Equal("[:1, movie:2]", _c.Call("FT.SEARCH", "idx", "strike", "NOCONTENT"));
        Assert.Equal("[:0]", _c.Call("FT.SEARCH", "idx", "strike", "NOCONTENT", "VERBATIM"));
        Assert.Equal("[:1, movie:3]", _c.Call("FT.SEARCH", "idx", "rai*", "NOCONTENT"));
        Assert.Equal("[:1, movie:3]", _c.Call("FT.SEARCH", "idx", "%raidrs%", "NOCONTENT"));
        Assert.Equal("[:2, movie:1, movie:3]", _c.Call("FT.SEARCH", "idx", "@loc:[-122.4 37.8 20 km]", "NOCONTENT", "SORTBY", "year"));
        Assert.Equal("[:2, movie:1, movie:3]", _c.Call("FT.SEARCH", "idx", "*", "NOCONTENT", "GEOFILTER", "loc", "-122.4", "37.8", "20", "km", "SORTBY", "year"));
        Assert.Equal("[:1, movie:3]", _c.Call("FT.SEARCH", "idx", "@title:(lost ark) @genre:{adventure | drama}", "NOCONTENT"));
        Assert.Equal("[:3, movie:1, [year, 1977, t, Star Wars]]", _c.Call("FT.SEARCH", "idx", "*", "RETURN", "4", "year", "title", "AS", "t", "SORTBY", "year", "LIMIT", "0", "1"));
        Assert.Equal("[:3]", _c.Call("FT.SEARCH", "idx", "*", "LIMIT", "0", "0"));
        Assert.Equal("[:1, movie:1]", _c.Call("FT.SEARCH", "idx", "*", "NOCONTENT", "FILTER", "year", "1970", "(1980"));
        Assert.Equal("[:1, movie:2]", _c.Call("FT.SEARCH", "idx", "*", "NOCONTENT", "INKEYS", "1", "movie:2"));
        Assert.Equal("[:1, movie:1]", _c.Call("FT.SEARCH", "idx", "@year:[$lo $hi]", "NOCONTENT", "PARAMS", "4", "lo", "1970", "hi", "1978", "DIALECT", "2"));
        Assert.Equal("[:1, movie:1, [title, <b>Star</b> Wars]]", _c.Call("FT.SEARCH", "idx", "star", "RETURN", "1", "title", "HIGHLIGHT"));
        Assert.StartsWith("-Syntax error at offset", _c.Call("FT.SEARCH", "idx", "(star"));
        Assert.Equal("[:0]", _c.Call("FT.SEARCH", "idx", "the", "NOCONTENT"));
        Assert.Equal("[:2, movie:1, movie:2]", _c.Call("FT.SEARCH", "idx", "@genre:{SCI*}", "NOCONTENT", "SORTBY", "title"));
        Assert.StartsWith("[:1, movie:1, ", _c.Call("FT.SEARCH", "idx", "star", "WITHSCORES", "NOCONTENT"));
    }

    [Fact]
    public void Resp3SearchShape()
    {
        Movies();
        _c.Call("HELLO", "3");
        Assert.Equal("{attributes: [], warning: [], total_results: :1, format: +STRING, results: [{id: movie:1, extra_attributes: {title: Star Wars, year: 1977}, values: []}]}",
            _c.Call("FT.SEARCH", "idx", "star", "RETURN", "2", "title", "year"));
        Assert.Equal("{attributes: [], warning: [], total_results: :2, format: +STRING, results: [{id: movie:1}, {id: movie:2}]}",
            _c.Call("FT.SEARCH", "idx", "@genre:{scifi}", "NOCONTENT", "SORTBY", "year"));
        Assert.Equal("~[idx]", _c.Call("FT._LIST"));
        var info = _c.Call("FT.INFO", "idx");
        Assert.Contains("attributes: [{identifier: title, attribute: title, type: TEXT, WEIGHT: ,5, flags: [SORTABLE]}", info);
        Assert.Contains("num_docs: ,3", info);
    }

    [Fact]
    public void Aggregate()
    {
        Movies();
        Hash("movie:5", "title", "Another one", "genre", "drama", "year", "1980");
        Assert.Equal("[:3, [year, 1980, count, 2], [year, 1977, count, 1], [year, 1981, count, 1]]",
            _c.Call("FT.AGGREGATE", "idx", "*", "GROUPBY", "1", "@year", "REDUCE", "COUNT", "0", "AS", "count", "SORTBY", "4", "@count", "DESC", "@year", "ASC"));
        Assert.Equal("[:1, [n, 4, total, 7918, avg, 1979.5, mx, 1981, years, [1977, 1980, 1981]]]",
            _c.Call("FT.AGGREGATE", "idx", "*", "GROUPBY", "0",
                "REDUCE", "COUNT", "0", "AS", "n",
                "REDUCE", "SUM", "1", "@year", "AS", "total",
                "REDUCE", "AVG", "1", "@year", "AS", "avg",
                "REDUCE", "MAX", "1", "@year", "AS", "mx",
                "REDUCE", "TOLIST", "1", "@year", "AS", "years").Replace("[:1977, 1980, 1981]", "[:1977, 1980, 1981]"));
        Assert.Equal("[:2, [title, Star Wars, decade, 1970, up, STAR WARS], [title, The Empire Strikes Back, decade, 1980, up, THE EMPIRE STRIKES BACK]]",
            _c.Call("FT.AGGREGATE", "idx", "@genre:{scifi}", "LOAD", "1", "@title",
                "APPLY", "floor(@year / 10) * 10", "AS", "decade",
                "APPLY", "upper(@title)", "AS", "up", "SORTBY", "2", "@title", "ASC"));
        Assert.Equal("[:1, [title, Raiders of the Lost Ark, year, 1981]]",
            _c.Call("FT.AGGREGATE", "idx", "*", "LOAD", "2", "@title", "@year", "FILTER", "@year > 1980"));
        Assert.Equal("[:1, [__generated_aliascount, 4]]", _c.Call("FT.AGGREGATE", "idx", "*", "GROUPBY", "0", "REDUCE", "COUNT", "0"));
        Assert.Equal("[:2, [g, Star Wars], [g, The Empire Strikes Back]]",
            _c.Call("FT.AGGREGATE", "idx", "*", "LOAD", "3", "@title", "AS", "g", "FILTER", "contains(@g, \"S\")", "SORTBY", "2", "@g", "ASC", "LIMIT", "0", "2"));
        // cursor
        var first = _c.Call("FT.AGGREGATE", "idx", "*", "LOAD", "1", "@year", "SORTBY", "2", "@year", "ASC", "WITHCURSOR", "COUNT", "2");
        Assert.Equal("[[:4, [year, 1977], [year, 1980]], :1]", first);
        Assert.Equal("[[:4, [year, 1980], [year, 1981]], :0]", _c.Call("FT.CURSOR", "READ", "idx", "1"));
        Assert.StartsWith("-Cursor not found", _c.Call("FT.CURSOR", "READ", "idx", "1"));
    }

    [Fact]
    public void JsonIndexAndVectors()
    {
        Assert.Equal("+OK", _c.Call("FT.CREATE", "jidx", "ON", "JSON", "PREFIX", "1", "u:", "SCHEMA",
            "$.name", "AS", "name", "TEXT", "$.tags[*]", "AS", "tags", "TAG", "$.age", "AS", "age", "NUMERIC",
            "$.vec", "AS", "vec", "VECTOR", "FLAT", "6", "TYPE", "FLOAT32", "DIM", "2", "DISTANCE_METRIC", "L2"));
        _c.Call("JSON.SET", "u:1", "$", "{\"name\":\"Alice Smith\",\"tags\":[\"a\",\"b\"],\"age\":30,\"vec\":[0,0]}");
        _c.Call("JSON.SET", "u:2", "$", "{\"name\":\"Bob Jones\",\"tags\":[\"b\"],\"age\":40,\"vec\":[1,1]}");
        _c.Call("JSON.SET", "u:3", "$", "{\"name\":\"Carol\",\"tags\":[\"c\"],\"age\":50,\"vec\":[3,0]}");
        Assert.Equal("[:1, u:1, [$, {\"name\":\"Alice Smith\",\"tags\":[\"a\",\"b\"],\"age\":30,\"vec\":[0,0]}]]", _c.Call("FT.SEARCH", "jidx", "alice"));
        Assert.Equal("[:2, u:1, [name, Alice Smith], u:2, [name, Bob Jones]]", _c.Call("FT.SEARCH", "jidx", "@tags:{b}", "RETURN", "1", "name", "SORTBY", "age"));
        Assert.Equal("[:1, u:2, [$.age, 40]]", _c.Call("FT.SEARCH", "jidx", "@age:[35 45]", "RETURN", "1", "$.age"));
        Assert.Equal("[a, b, c]", _c.Call("FT.TAGVALS", "jidx", "tags"));

        var blob = Floats(2, 0);
        var r = RawCall("FT.SEARCH", "jidx", "*=>[KNN 2 @vec $B AS dist]", "PARAMS", "2", "B", blob, "RETURN", "1", "dist", "DIALECT", "2");
        Assert.Equal("[:2, u:3, [dist, 1], u:2, [dist, 2]]", r);
        r = RawCall("FT.SEARCH", "jidx", "(@age:[45 +inf])=>[KNN 1 @vec $B]", "PARAMS", "2", "B", blob, "DIALECT", "2");
        Assert.Equal("[:1, u:3, [__vec_score, 1, $, {\"name\":\"Carol\",\"tags\":[\"c\"],\"age\":50,\"vec\":[3,0]}]]", r);
    }

    [Fact]
    public void HashVectors()
    {
        Assert.Equal("+OK", _c.Call("FT.CREATE", "v", "SCHEMA", "e", "VECTOR", "HNSW", "6", "TYPE", "FLOAT32", "DIM", "2", "DISTANCE_METRIC", "COSINE"));
        HashRaw("d1", "e", Floats(1, 0));
        HashRaw("d2", "e", Floats(0, 1));
        HashRaw("d3", "e", Floats(1, 1));
        var r = RawCall("FT.SEARCH", "v", "*=>[KNN 2 @e $q AS s]", "PARAMS", "2", "q", Floats(2, 0), "RETURN", "1", "s", "DIALECT", "2");
        Assert.Equal("[:2, d1, [s, 0], d3, [s, 0.292893230915]]", r);
        Assert.StartsWith("-Missing mandatory parameter", _c.Call("FT.CREATE", "v2", "SCHEMA", "e", "VECTOR", "FLAT", "4", "TYPE", "FLOAT32", "DIM", "2"));
    }

    [Fact]
    public void ExplainSpellcheckDictSynonyms()
    {
        Movies();
        Assert.Equal("INTERSECT {\n  @title:star\n  TAG:@genre {\n    scifi\n  }\n}\n", _c.Call("FT.EXPLAIN", "idx", "@title:star @genre:{scifi}"));
        Assert.Equal("[TAG:@genre {,   scifi, }, ]", _c.Call("FT.EXPLAINCLI", "idx", "@genre:{scifi}"));
        Assert.Equal("[[TERM, strr, [[0.333333333333, star]]]]", _c.Call("FT.SPELLCHECK", "idx", "strr"));
        Assert.Equal(":2", _c.Call("FT.DICTADD", "d", "foo", "bar"));
        Assert.Equal(":1", _c.Call("FT.DICTADD", "d", "foo", "baz"));
        Assert.Equal("[bar, baz, foo]", _c.Call("FT.DICTDUMP", "d"));
        Assert.Equal(":1", _c.Call("FT.DICTDEL", "d", "foo"));
        Assert.Equal("+OK", _c.Call("FT.SYNUPDATE", "idx", "g1", "galaxy", "star"));
        Assert.Equal("[galaxy, [g1], star, [g1]]", _c.Call("FT.SYNDUMP", "idx"));
        Assert.Equal("[:1, movie:1]", _c.Call("FT.SEARCH", "idx", "galaxy", "NOCONTENT"));
        Assert.Equal("+OK", _c.Call("FT.ALTER", "idx", "SCHEMA", "ADD", "extra", "TEXT"));
        Hash("movie:9", "extra", "zebra");
        Assert.Equal("[:1, movie:9]", _c.Call("FT.SEARCH", "idx", "@extra:zebra", "NOCONTENT"));
        Assert.Equal("[[TIMEOUT, 500]]", _c.Call("FT.CONFIG", "GET", "TIMEOUT"));
        Assert.Equal("+OK", _c.Call("FT.CONFIG", "SET", "TIMEOUT", "100"));
        Assert.Equal("[[TIMEOUT, 100]]", _c.Call("FT.CONFIG", "GET", "TIMEOUT"));
        var prof = _c.Call("FT.PROFILE", "idx", "SEARCH", "QUERY", "star", "NOCONTENT");
        Assert.StartsWith("[[:1, movie:1], [Shards,", prof);
    }

    [Fact]
    public void Resp3AggregateFilterAndErrors()
    {
        Movies();
        Assert.Equal("+OK", _c.Call("FT.CREATE", "recent", "PREFIX", "1", "movie:", "FILTER", "@year > 1979", "SCHEMA", "title", "TEXT", "year", "NUMERIC"));
        Assert.Equal("[:2, movie:2, movie:3]", _c.Call("FT.SEARCH", "recent", "*", "NOCONTENT", "SORTBY", "year"));
        Assert.Equal("-Property `nope` not loaded nor in schema", _c.Call("FT.SEARCH", "idx", "*", "SORTBY", "nope"));
        Assert.StartsWith("-Unknown argument `BOGUS`", _c.Call("FT.SEARCH", "idx", "*", "BOGUS"));
        Assert.Equal("-Bad arguments for REDUCE: No such reducer `NOPE`", _c.Call("FT.AGGREGATE", "idx", "*", "GROUPBY", "0", "REDUCE", "NOPE", "0"));
        _c.Call("HELLO", "3");
        Assert.Equal("{attributes: [], warning: [], total_results: :1, format: +STRING, results: [{extra_attributes: {n: 3}, values: []}]}",
            _c.Call("FT.AGGREGATE", "idx", "*", "GROUPBY", "0", "REDUCE", "COUNT", "0", "AS", "n"));
        Assert.Equal("{results: {strr: [{star: ,0.3333333333333333}]}}", _c.Call("FT.SPELLCHECK", "idx", "strr"));
    }

    [Fact]
    public void Suggestions()
    {
        Assert.Equal(":1", _c.Call("FT.SUGADD", "ac", "hello world", "1"));
        Assert.Equal(":2", _c.Call("FT.SUGADD", "ac", "help", "3"));
        Assert.Equal(":2", _c.Call("FT.SUGADD", "ac", "help", "1", "INCR"));
        Assert.Equal("[help, hello world]", _c.Call("FT.SUGGET", "ac", "hel"));
        Assert.Equal("[help, 4, hello world, 1]", _c.Call("FT.SUGGET", "ac", "hel", "WITHSCORES"));
        Assert.Equal(":2", _c.Call("FT.SUGLEN", "ac"));
        Assert.Equal(":2", _c.Call("FT.SUGADD", "ac", "help", "0", "INCR", "PAYLOAD", "pl"));
        ProbabilisticTests.AssertRoundTrip(_srv, "ac", "trietype0"); // RDB payload: one entry with, one without payload
        Assert.Equal(":1", _c.Call("FT.SUGDEL", "ac", "help"));
        Assert.Equal(":0", _c.Call("FT.SUGDEL", "ac", "help"));
        Assert.Equal("[]", _c.Call("FT.SUGGET", "nokey", "x"));
    }

    [Fact]
    public void PersistenceHookRoundTrip()
    {
        Movies();
        _c.Call("FT.ALIASADD", "al", "idx");
        _c.Call("FT.DICTADD", "dict", "w");
        byte[] blob;
        lock (_srv.Server.Lock) blob = ((Func<byte[]>)_srv.Server.Extensions["search.aux.save"])();
        _c.Call("FT.DROPINDEX", "idx");
        lock (_srv.Server.Lock) ((Action<byte[]>)_srv.Server.Extensions["search.aux.load"])(blob);
        Assert.Equal("[:3, movie:1, movie:2, movie:3]", _c.Call("FT.SEARCH", "al", "*", "NOCONTENT"));
        Assert.Equal("[w]", _c.Call("FT.DICTDUMP", "dict"));
        _ = SearchPersistence.AuxName;
    }

    private static byte[] Floats(params float[] v)
    {
        var b = new byte[v.Length * 4];
        for (int i = 0; i < v.Length; i++) BitConverter.GetBytes(v[i]).CopyTo(b, i * 4);
        return b;
    }

    /// <summary>
    /// Sends a command with binary arguments (byte[]). RespClient encodes UTF-8, so blobs must only contain
    /// bytes &lt; 0x80 (vectors made of 0, 0.5, 2, 3... satisfy that).
    /// </summary>
    private string RawCall(params object[] args)
    {
        var strs = args.Select(a =>
        {
            if (a is not byte[] b) return (string)a;
            Assert.True(b.All(x => x < 0x80), "blob must be ASCII-safe");
            return System.Text.Encoding.Latin1.GetString(b);
        }).ToArray();
        return _c.Call(strs);
    }
}
