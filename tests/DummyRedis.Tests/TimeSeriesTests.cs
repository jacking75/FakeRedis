using System.Text.RegularExpressions;

namespace DummyRedis.Tests;

public class TimeSeriesTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public TimeSeriesTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private static string NoMem(string s) => Regex.Replace(s, @"memoryUsage(, |: ):\d+", "memoryUsage$1:M");

    private void Seed()
    {
        _c.Call("TS.CREATE", "a");
        foreach (var (t, v) in new[] { ("0", "1"), ("5", "2"), ("10", "3"), ("15", "4"), ("20", "5"), ("32", "6") })
            Assert.Equal(":" + t, _c.Call("TS.ADD", "a", t, v));
    }

    [Fact]
    public void CreateAndInfo()
    {
        Assert.Equal("+OK", _c.Call("TS.CREATE", "t", "RETENTION", "0", "LABELS", "type", "temp", "loc", "tlv"));
        Assert.Equal("-ERR TSDB: key already exists", _c.Call("TS.CREATE", "t"));
        Assert.Equal("+TSDB-TYPE", _c.Call("TYPE", "t"));
        Assert.Equal("[totalSamples, :0, memoryUsage, :M, firstTimestamp, :0, lastTimestamp, :0, retentionTime, :0, chunkCount, :1, chunkSize, :4096, chunkType, +compressed, duplicatePolicy, (nil), labels, [[type, temp], [loc, tlv]], sourceKey, (nil), rules, [], ignoreMaxTimeDiff, :0, ignoreMaxValDiff, 0]",
            NoMem(_c.Call("TS.INFO", "t")));
        Assert.Equal("+OK", _c.Call("TS.CREATE", "u", "ENCODING", "UNCOMPRESSED", "CHUNK_SIZE", "128", "DUPLICATE_POLICY", "max", "IGNORE", "5", "0.5"));
        Assert.Equal("[totalSamples, :0, memoryUsage, :M, firstTimestamp, :0, lastTimestamp, :0, retentionTime, :0, chunkCount, :1, chunkSize, :128, chunkType, +uncompressed, duplicatePolicy, +max, labels, [], sourceKey, (nil), rules, [], ignoreMaxTimeDiff, :5, ignoreMaxValDiff, 0.5]",
            NoMem(_c.Call("TS.INFO", "u")));
        Assert.Equal("-ERR TSDB: the key does not exist", _c.Call("TS.INFO", "nokey"));
        Assert.Equal("-ERR TSDB: Couldn't parse RETENTION", _c.Call("TS.CREATE", "x", "RETENTION", "-1"));
        Assert.Equal("-ERR TSDB: CHUNK_SIZE value must be a multiple of 8 in the range [48 .. 1048576]", _c.Call("TS.CREATE", "x", "CHUNK_SIZE", "50"));
        Assert.Equal("-ERR TSDB: unknown ENCODING parameter", _c.Call("TS.CREATE", "x", "ENCODING", "foo"));
        Assert.Equal("-ERR TSDB: Unknown DUPLICATE_POLICY", _c.Call("TS.CREATE", "x", "DUPLICATE_POLICY", "foo"));
        Assert.Equal("-ERR TSDB: Couldn't parse LABELS", _c.Call("TS.CREATE", "x", "LABELS", "a"));
        Assert.Equal("-ERR TSDB: Couldn't parse LABELS", _c.Call("TS.CREATE", "x", "LABELS", "a", "(b)"));
        Assert.Equal("-ERR TSDB: Couldn't parse IGNORE", _c.Call("TS.CREATE", "x", "IGNORE", "1"));
        Assert.Equal("-ERR TSDB: IGNORE arguments cannot be negative", _c.Call("TS.CREATE", "x", "IGNORE", "-1", "1"));
        _c.Call("TS.ADD", "u", "1", "1");
        var dbg = _c.Call("TS.INFO", "u", "DEBUG");
        Assert.Contains("keySelfName, u, Chunks, [[startTimestamp, :1, endTimestamp, :1, samples, :1, size, :128, bytesPerSample, 128]]", dbg);
    }

    [Fact]
    public void InfoResp3()
    {
        _c.Call("TS.CREATE", "src", "LABELS", "type", "temp");
        _c.Call("TS.CREATE", "dst");
        _c.Call("TS.CREATERULE", "src", "dst", "AGGREGATION", "avg", "60000");
        _c.Call("HELLO", "3");
        Assert.Equal("{totalSamples: :0, memoryUsage: :M, firstTimestamp: :0, lastTimestamp: :0, retentionTime: :0, chunkCount: :1, chunkSize: :4096, chunkType: +compressed, duplicatePolicy: (null), labels: {type: temp}, sourceKey: (null), rules: {dst: [:60000, +AVG, :0]}, ignoreMaxTimeDiff: :0, ignoreMaxValDiff: ,0}",
            NoMem(_c.Call("TS.INFO", "src")));
        Assert.Contains("sourceKey: src, rules: {}", _c.Call("TS.INFO", "dst"));
        Assert.Contains("Chunks: [{startTimestamp: :-1, endTimestamp: :-1, samples: :0, size: :4096, bytesPerSample: ,0}]", _c.Call("TS.INFO", "dst", "DEBUG"));
    }

    [Fact]
    public void AddGetAndDuplicates()
    {
        _c.Call("TS.CREATE", "t");
        Assert.Equal("[]", _c.Call("TS.GET", "t"));
        Assert.Equal(":1000", _c.Call("TS.ADD", "t", "1000", "10"));
        Assert.Equal("-ERR TSDB: Error at upsert, update is not supported when DUPLICATE_POLICY is set to BLOCK mode", _c.Call("TS.ADD", "t", "1000", "11"));
        Assert.Equal(":1000", _c.Call("TS.ADD", "t", "1000", "11", "ON_DUPLICATE", "SUM"));
        Assert.Equal("[:1000, +21]", _c.Call("TS.GET", "t"));
        Assert.Equal(":1000", _c.Call("TS.ADD", "t", "1000", "0.5", "ON_DUPLICATE", "LAST"));
        Assert.Equal("[:1000, +0.5]", _c.Call("TS.GET", "t"));
        Assert.Equal("-ERR TSDB: invalid timestamp", _c.Call("TS.ADD", "t", "abc", "1"));
        Assert.Equal("-ERR TSDB: invalid timestamp, must be a nonnegative integer", _c.Call("TS.ADD", "t", "-1", "1"));
        Assert.Equal("-ERR TSDB: invalid value", _c.Call("TS.ADD", "t", "1", "x"));
        Assert.Equal("-ERR TSDB: wrong 3rd argument", _c.Call("TS.GET", "t", "FOO"));
        Assert.Equal("-ERR TSDB: the key does not exist", _c.Call("TS.GET", "nokey"));
        _c.Call("SET", "s", "v");
        Assert.Equal("-ERR TSDB: the key is not a TSDB key", _c.Call("TS.ADD", "s", "1", "1"));
        Assert.Equal("-ERR TSDB: the key is not a TSDB key", _c.Call("TS.RANGE", "s", "-", "+"));
        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long ts = long.Parse(_c.Call("TS.ADD", "t", "*", "5")[1..]);
        Assert.InRange(ts, before - 5, before + 5000);

        _c.Call("TS.CREATE", "d", "DUPLICATE_POLICY", "MAX");
        _c.Call("TS.ADD", "d", "1", "5");
        _c.Call("TS.ADD", "d", "1", "3");
        Assert.Equal("[:1, +5]", _c.Call("TS.GET", "d"));
        _c.Call("TS.ADD", "d", "1", "7");
        Assert.Equal("[:1, +7]", _c.Call("TS.GET", "d"));
        _c.Call("TS.ADD", "d", "1", "1", "ON_DUPLICATE", "FIRST");
        Assert.Equal("[:1, +7]", _c.Call("TS.GET", "d"));
        _c.Call("TS.ADD", "d", "1", "1", "ON_DUPLICATE", "MIN");
        Assert.Equal("[:1, +1]", _c.Call("TS.GET", "d"));

        // auto-create with options
        Assert.Equal(":1", _c.Call("TS.ADD", "auto", "1", "1", "RETENTION", "100", "LABELS", "a", "b"));
        Assert.Contains("retentionTime, :100", _c.Call("TS.INFO", "auto"));
        Assert.Contains("labels, [[a, b]]", _c.Call("TS.INFO", "auto"));
        _c.Call("HELLO", "3");
        Assert.Equal("[:1, ,1]", _c.Call("TS.GET", "d"));
    }

    [Fact]
    public void RetentionAndIgnore()
    {
        _c.Call("TS.CREATE", "r", "RETENTION", "100");
        _c.Call("TS.ADD", "r", "1000", "1");
        _c.Call("TS.ADD", "r", "1050", "2");
        _c.Call("TS.ADD", "r", "1200", "3");
        Assert.Equal("[[:1200, +3]]", _c.Call("TS.RANGE", "r", "-", "+"));
        Assert.Equal("-ERR TSDB: Timestamp is older than retention", _c.Call("TS.ADD", "r", "1000", "1"));
        Assert.Equal(":1150", _c.Call("TS.ADD", "r", "1150", "1"));

        _c.Call("TS.CREATE", "ig", "DUPLICATE_POLICY", "LAST", "IGNORE", "10", "0.5");
        Assert.Equal(":100", _c.Call("TS.ADD", "ig", "100", "1"));
        Assert.Equal(":100", _c.Call("TS.ADD", "ig", "105", "1.2"));
        Assert.Equal(":120", _c.Call("TS.ADD", "ig", "120", "1.2"));
        Assert.Equal(":130", _c.Call("TS.ADD", "ig", "130", "5"));
        Assert.Equal("[[:100, +1], [:120, +1.2], [:130, +5]]", _c.Call("TS.RANGE", "ig", "-", "+"));
    }

    [Fact]
    public void MAddIncrByDel()
    {
        _c.Call("TS.CREATE", "t");
        Assert.Equal("[:2000, -ERR TSDB: the key does not exist, -ERR TSDB: invalid timestamp, :2001]",
            _c.Call("TS.MADD", "t", "2000", "1", "nokey", "1", "1", "t", "abc", "1", "t", "2001", "2"));
        Assert.Equal("-ERR wrong number of arguments for 'ts.madd' command", _c.Call("TS.MADD", "t", "1"));

        Assert.Equal(":10", _c.Call("TS.INCRBY", "c", "5", "TIMESTAMP", "10"));
        Assert.Equal(":10", _c.Call("TS.INCRBY", "c", "2", "TIMESTAMP", "10"));
        Assert.Equal("[:10, +7]", _c.Call("TS.GET", "c"));
        Assert.Equal(":20", _c.Call("TS.DECRBY", "c", "1.5", "TIMESTAMP", "20"));
        Assert.Equal("[:20, +5.5]", _c.Call("TS.GET", "c"));
        Assert.Equal("-ERR TSDB: timestamp must be equal to or higher than the maximum existing timestamp", _c.Call("TS.INCRBY", "c", "1", "TIMESTAMP", "5"));
        Assert.Equal("-ERR TSDB: invalid increase/decrease value", _c.Call("TS.INCRBY", "c", "x"));
        Assert.Equal("[[:10, +7], [:20, +5.5]]", _c.Call("TS.RANGE", "c", "-", "+"));
        Assert.Matches("^:[0-9]{13}$", _c.Call("TS.INCRBY", "c2", "1", "LABELS", "x", "y"));
        Assert.Contains("labels, [[x, y]]", _c.Call("TS.INFO", "c2"));

        Seed();
        Assert.Equal(":3", _c.Call("TS.DEL", "a", "5", "15"));
        Assert.Equal("[[:0, +1], [:20, +5], [:32, +6]]", _c.Call("TS.RANGE", "a", "-", "+"));
        Assert.Equal(":3", _c.Call("TS.DEL", "a", "-", "+"));
        Assert.Equal("-ERR TSDB: the key does not exist", _c.Call("TS.DEL", "nokey", "1", "2"));
    }

    [Fact]
    public void RangeFilters()
    {
        Seed();
        Assert.Equal("[[:0, +1], [:5, +2], [:10, +3], [:15, +4], [:20, +5], [:32, +6]]", _c.Call("TS.RANGE", "a", "-", "+"));
        Assert.Equal("[[:5, +2], [:10, +3], [:15, +4]]", _c.Call("TS.RANGE", "a", "5", "15"));
        Assert.Equal("[[:0, +1], [:5, +2]]", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "2"));
        Assert.Equal("[[:32, +6], [:20, +5]]", _c.Call("TS.REVRANGE", "a", "-", "+", "COUNT", "2"));
        Assert.Equal("[[:5, +2], [:15, +4]]", _c.Call("TS.RANGE", "a", "-", "+", "FILTER_BY_TS", "5", "15", "99"));
        Assert.Equal("[[:5, +2], [:10, +3], [:15, +4]]", _c.Call("TS.RANGE", "a", "-", "+", "FILTER_BY_VALUE", "2", "4"));
        Assert.Equal("[[:15, +4]]", _c.Call("TS.RANGE", "a", "-", "+", "FILTER_BY_TS", "5", "15", "FILTER_BY_VALUE", "3", "4"));
        Assert.Equal("[]", _c.Call("TS.RANGE", "a", "100", "200"));
        Assert.Equal("-ERR TSDB: wrong fromTimestamp", _c.Call("TS.RANGE", "a", "x", "+"));
        Assert.Equal("-ERR TSDB: wrong toTimestamp", _c.Call("TS.RANGE", "a", "-", "y"));
        Assert.Equal("-ERR TSDB: Invalid COUNT value", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "0"));
        Assert.Equal("-ERR TSDB: Couldn't parse COUNT", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "x"));
        Assert.Equal("-ERR TSDB: Couldn't parse MIN", _c.Call("TS.RANGE", "a", "-", "+", "FILTER_BY_VALUE", "x", "1"));
        Assert.Equal("-ERR TSDB: FILTER_BY_TS one or more arguments are missing", _c.Call("TS.RANGE", "a", "-", "+", "FILTER_BY_TS"));
        _c.Call("HELLO", "3");
        Assert.Equal("[[:32, ,6], [:20, ,5]]", _c.Call("TS.REVRANGE", "a", "-", "+", "COUNT", "2"));
    }

    [Fact]
    public void RangeAggregation()
    {
        Seed();
        Assert.Equal("[[:0, +1.5], [:10, +3.5], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "avg", "10"));
        Assert.Equal("[[:0, +3], [:10, +7], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "SUM", "10"));
        Assert.Equal("[[:0, +2], [:10, +2], [:20, +1], [:30, +1]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "count", "10"));
        Assert.Equal("[[:0, +1], [:10, +3], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "min", "10"));
        Assert.Equal("[[:0, +2], [:10, +4], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "max", "10"));
        Assert.Equal("[[:0, +1], [:10, +1], [:20, +0], [:30, +0]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "range", "10"));
        Assert.Equal("[[:0, +1], [:10, +3], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "first", "10"));
        Assert.Equal("[[:0, +2], [:10, +4], [:20, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "last", "10"));
        Assert.Equal("[[:0, +0.5], [:10, +0.5], [:20, +0], [:30, +0]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "std.p", "10"));
        Assert.Equal("[[:0, +0.7071067811865476]]", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "1", "AGGREGATION", "std.s", "10"));
        Assert.Equal("[[:0, +0.25]]", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "1", "AGGREGATION", "var.p", "10"));
        Assert.Equal("[[:0, +0.5]]", _c.Call("TS.RANGE", "a", "-", "+", "COUNT", "1", "AGGREGATION", "var.s", "10"));
        Assert.Equal("[[:10, +3], [:20, +7], [:30, +5], [:40, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "sum", "10", "BUCKETTIMESTAMP", "+"));
        Assert.Equal("[[:5, +3], [:15, +7], [:25, +5], [:35, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "sum", "10", "BUCKETTIMESTAMP", "mid"));
        Assert.Equal("[[:0, +1], [:5, +5], [:15, +9], [:25, +6]]", _c.Call("TS.RANGE", "a", "-", "+", "ALIGN", "5", "AGGREGATION", "sum", "10"));
        Assert.Equal("[[:5, +5], [:15, +9], [:25, +6]]", _c.Call("TS.RANGE", "a", "5", "+", "ALIGN", "start", "AGGREGATION", "sum", "10"));
        Assert.Equal("[[:0, +1], [:5, +2], [:10, +3], [:15, +4], [:20, +5], [:25, +0], [:30, +6]]",
            _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "sum", "5", "EMPTY"));
        Assert.Equal("[[:20, +5], [:25, +nan], [:30, +6]]", _c.Call("TS.RANGE", "a", "20", "+", "AGGREGATION", "max", "5", "EMPTY"));
        Assert.Equal("[[:20, +5], [:25, +5], [:30, +6]]", _c.Call("TS.RANGE", "a", "20", "+", "AGGREGATION", "last", "5", "BUCKETTIMESTAMP", "-", "EMPTY"));
        Assert.Equal("[[:30, +6], [:20, +5], [:10, +7], [:0, +3]]", _c.Call("TS.REVRANGE", "a", "-", "+", "AGGREGATION", "sum", "10"));
        Assert.Equal("[[:30, +6]]", _c.Call("TS.REVRANGE", "a", "-", "+", "COUNT", "1", "AGGREGATION", "sum", "10"));
        _c.Call("TS.CREATE", "w");
        _c.Call("TS.ADD", "w", "0", "1");
        _c.Call("TS.ADD", "w", "10", "3");
        Assert.Equal("[[:0, +2]]", _c.Call("TS.RANGE", "w", "-", "+", "AGGREGATION", "twa", "20"));

        Assert.Equal("-ERR TSDB: Unknown aggregation type", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "foo", "10"));
        Assert.Equal("-ERR TSDB: bucketDuration must be greater than zero", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "avg", "0"));
        Assert.Equal("-ERR TSDB: ALIGN parameter can only be used with AGGREGATION", _c.Call("TS.RANGE", "a", "-", "+", "ALIGN", "5"));
        Assert.Equal("-ERR TSDB: start alignment can only be used with explicit start timestamp", _c.Call("TS.RANGE", "a", "-", "+", "ALIGN", "start", "AGGREGATION", "avg", "10"));
        Assert.Equal("-ERR TSDB: unknown BUCKETTIMESTAMP parameter", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "avg", "10", "BUCKETTIMESTAMP", "x"));
        _c.Call("HELLO", "3");
        Assert.Equal("[[:0, ,1.5], [:10, ,3.5], [:20, ,5], [:30, ,6]]", _c.Call("TS.RANGE", "a", "-", "+", "AGGREGATION", "avg", "10"));
    }

    private void SeedMulti()
    {
        _c.Call("TS.CREATE", "m1", "LABELS", "type", "temp", "loc", "a");
        _c.Call("TS.CREATE", "m2", "LABELS", "type", "temp", "loc", "b");
        _c.Call("TS.CREATE", "m3", "LABELS", "type", "hum", "loc", "a");
        _c.Call("TS.MADD", "m1", "10", "1", "m1", "20", "2", "m2", "10", "5", "m2", "20", "6", "m3", "10", "100");
        _c.Call("SET", "notts", "x");
    }

    [Fact]
    public void QueryIndexAndMGet()
    {
        SeedMulti();
        Assert.Equal("[m1, m2]", _c.Call("TS.QUERYINDEX", "type=temp"));
        Assert.Equal("[m3]", _c.Call("TS.QUERYINDEX", "loc=a", "type!=temp"));
        Assert.Equal("[m1, m2, m3]", _c.Call("TS.QUERYINDEX", "type=(temp,hum)", "loc!="));
        Assert.Equal("[m1, m3]", _c.Call("TS.QUERYINDEX", "loc=a", "nolabel="));
        Assert.Equal("[m2]", _c.Call("TS.QUERYINDEX", "type=temp", "loc!=(a,c)"));
        Assert.Equal("[]", _c.Call("TS.QUERYINDEX", "type=temp", "loc="));
        Assert.Equal("-ERR TSDB: please provide at least one matcher", _c.Call("TS.QUERYINDEX", "loc!=a"));
        Assert.Equal("-ERR TSDB: failed parsing labels", _c.Call("TS.QUERYINDEX", "foo"));

        Assert.Equal("[[m1, [], [:20, +2]], [m2, [], [:20, +6]]]", _c.Call("TS.MGET", "FILTER", "type=temp"));
        Assert.Equal("[[m1, [[type, temp], [loc, a]], [:20, +2]], [m3, [[type, hum], [loc, a]], [:10, +100]]]",
            _c.Call("TS.MGET", "WITHLABELS", "FILTER", "loc=a"));
        Assert.Equal("[[m1, [[loc, a], [nolabel, (nil)]], [:20, +2]], [m2, [[loc, b], [nolabel, (nil)]], [:20, +6]]]",
            _c.Call("TS.MGET", "SELECTED_LABELS", "loc", "nolabel", "FILTER", "type=temp"));
        _c.Call("TS.CREATE", "empty", "LABELS", "type", "none");
        Assert.Equal("[[empty, [], []]]", _c.Call("TS.MGET", "FILTER", "type=none"));
        Assert.Equal("-ERR TSDB: cannot accept WITHLABELS and SELECT_LABELS together", _c.Call("TS.MGET", "WITHLABELS", "SELECTED_LABELS", "a", "FILTER", "type=temp"));
        Assert.Equal("-ERR TSDB: missing FILTER argument", _c.Call("TS.MGET", "WITHLABELS", "x"));
        _c.Call("HELLO", "3");
        Assert.Equal("~[m1, m2]", _c.Call("TS.QUERYINDEX", "type=temp"));
        Assert.Equal("{m3: [{}, [:10, ,100]]}", _c.Call("TS.MGET", "FILTER", "type=hum"));
        Assert.Equal("{m3: [{type: hum, loc: a}, [:10, ,100]]}", _c.Call("TS.MGET", "WITHLABELS", "FILTER", "type=hum"));
    }

    [Fact]
    public void MRangeAndGroupBy()
    {
        SeedMulti();
        Assert.Equal("[[m1, [], [[:10, +1], [:20, +2]]], [m2, [], [[:10, +5], [:20, +6]]]]", _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=temp"));
        Assert.Equal("[[m1, [[type, temp], [loc, a]], [[:0, +3]]], [m2, [[type, temp], [loc, b]], [[:0, +11]]]]",
            _c.Call("TS.MRANGE", "-", "+", "WITHLABELS", "AGGREGATION", "sum", "100", "FILTER", "type=temp"));
        Assert.Equal("[[m1, [], [[:20, +2]]], [m2, [], [[:20, +6]]]]", _c.Call("TS.MREVRANGE", "-", "+", "COUNT", "1", "FILTER", "type=temp"));
        Assert.Equal("[[type=temp, [[type, temp], [__reducer__, max], [__source__, m1,m2]], [[:10, +5], [:20, +6]]]]",
            _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=temp", "GROUPBY", "type", "REDUCE", "max"));
        Assert.Equal("[[loc=a, [[loc, a], [__reducer__, sum], [__source__, m1,m3]], [[:10, +101], [:20, +2]]], [loc=b, [[loc, b], [__reducer__, sum], [__source__, m2]], [[:10, +5], [:20, +6]]]]",
            _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=(temp,hum)", "GROUPBY", "loc", "REDUCE", "sum"));
        Assert.Equal("[[loc=a, [[loc, a], [__reducer__, count], [__source__, m1,m3]], [[:20, +1], [:10, +2]]]]",
            _c.Call("TS.MREVRANGE", "-", "+", "FILTER", "loc=a", "GROUPBY", "loc", "REDUCE", "count"));
        Assert.Equal("-ERR TSDB: Invalid reducer type", _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=temp", "GROUPBY", "type", "REDUCE", "last"));
        Assert.Equal("-ERR wrong number of arguments for 'ts.mrange' command", _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=temp", "GROUPBY", "type"));
        Assert.Equal("-ERR TSDB: missing labels for filter argument", _c.Call("TS.MRANGE", "-", "+", "FILTER"));
        Assert.Equal("-ERR TSDB: missing FILTER argument", _c.Call("TS.MRANGE", "-", "+", "COUNT", "1"));
        _c.Call("HELLO", "3");
        Assert.Equal("{m3: [{}, {aggregators: []}, [[:10, ,100]]]}", _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=hum"));
        Assert.Equal("{m3: [{loc: a}, {aggregators: [avg]}, [[:0, ,100]]]}", _c.Call("TS.MRANGE", "-", "+", "SELECTED_LABELS", "loc", "AGGREGATION", "avg", "1000", "FILTER", "type=hum"));
        Assert.Equal("{type=temp: [{type: temp, __reducer__: max, __source__: m1,m2}, {reducers: [max]}, {sources: [m1, m2]}, [[:10, ,5], [:20, ,6]]]}",
            _c.Call("TS.MRANGE", "-", "+", "FILTER", "type=temp", "GROUPBY", "type", "REDUCE", "max"));
    }

    [Fact]
    public void CompactionRules()
    {
        _c.Call("TS.CREATE", "src");
        _c.Call("TS.CREATE", "dst");
        _c.Call("TS.CREATE", "other");
        Assert.Equal("+OK", _c.Call("TS.CREATERULE", "src", "dst", "AGGREGATION", "sum", "10"));
        Assert.Equal("-ERR TSDB: the source key and destination key should be different", _c.Call("TS.CREATERULE", "src", "src", "AGGREGATION", "sum", "10"));
        Assert.Equal("-ERR TSDB: the destination key already has a src rule", _c.Call("TS.CREATERULE", "src", "dst", "AGGREGATION", "sum", "10"));
        Assert.Equal("-ERR TSDB: the key does not exist", _c.Call("TS.CREATERULE", "src", "nokey", "AGGREGATION", "avg", "10"));
        Assert.Equal("-ERR TSDB: the source key already has a source rule", _c.Call("TS.CREATERULE", "dst", "other", "AGGREGATION", "avg", "10"));
        Assert.Equal("-ERR TSDB: the destination key already has a dst rule", _c.Call("TS.CREATERULE", "other", "src", "AGGREGATION", "avg", "10"));
        Assert.Equal("-ERR TSDB: Unknown aggregation type", _c.Call("TS.CREATERULE", "src", "other", "AGGREGATION", "foo", "10"));
        Assert.Equal("-ERR TSDB: bucketDuration must be greater than zero", _c.Call("TS.CREATERULE", "src", "other", "AGGREGATION", "avg", "-1"));

        _c.Call("TS.ADD", "src", "1", "1");
        _c.Call("TS.ADD", "src", "5", "2");
        Assert.Equal("[]", _c.Call("TS.RANGE", "dst", "-", "+"));
        _c.Call("TS.ADD", "src", "12", "3");
        Assert.Equal("[[:0, +3]]", _c.Call("TS.RANGE", "dst", "-", "+"));
        Assert.Equal("[:0, +3]", _c.Call("TS.GET", "dst"));
        Assert.Equal("[:10, +3]", _c.Call("TS.GET", "dst", "LATEST"));
        Assert.Equal("[[:0, +3], [:10, +3]]", _c.Call("TS.RANGE", "dst", "-", "+", "LATEST"));
        _c.Call("TS.ADD", "src", "25", "4");
        Assert.Equal("[[:0, +3], [:10, +3]]", _c.Call("TS.RANGE", "dst", "-", "+"));
        _c.Call("TS.ADD", "src", "3", "10"); // late sample: bucket 0 recomputed
        Assert.Equal("[[:0, +13], [:10, +3]]", _c.Call("TS.RANGE", "dst", "-", "+"));
        Assert.Equal("[[dst, :10, +SUM, :0]]", Regex.Match(_c.Call("TS.INFO", "src"), @"rules, (\[.*?\]\])").Groups[1].Value);
        Assert.Contains("sourceKey, src", _c.Call("TS.INFO", "dst"));
        Assert.Equal(":3", _c.Call("TS.DEL", "src", "0", "9"));
        Assert.Equal("[[:10, +3]]", _c.Call("TS.RANGE", "dst", "-", "+"));
        ProbabilisticTests.AssertRoundTrip(_srv, "src", "TSDB-TYPE");
        ProbabilisticTests.AssertRoundTrip(_srv, "dst", "TSDB-TYPE");

        Assert.Equal("+OK", _c.Call("TS.DELETERULE", "src", "dst"));
        Assert.Equal("-ERR TSDB: compaction rule does not exist", _c.Call("TS.DELETERULE", "src", "dst"));
        Assert.Contains("rules, []", _c.Call("TS.INFO", "src"));
        Assert.Contains("sourceKey, (nil)", _c.Call("TS.INFO", "dst"));

        // deleting the destination key drops the rule
        Assert.Equal("+OK", _c.Call("TS.CREATERULE", "src", "other", "AGGREGATION", "avg", "100", "5"));
        Assert.Contains("rules, [[other, :100, +AVG, :5]]", _c.Call("TS.INFO", "src"));
        _c.Call("DEL", "other");
        Assert.Contains("rules, []", _c.Call("TS.INFO", "src"));
    }

    [Fact]
    public void Alter()
    {
        _c.Call("TS.CREATE", "t", "LABELS", "a", "1");
        _c.Call("TS.ADD", "t", "1", "1");
        _c.Call("TS.ADD", "t", "100", "2");
        Assert.Equal("+OK", _c.Call("TS.ALTER", "t", "RETENTION", "50", "DUPLICATE_POLICY", "LAST", "LABELS", "x", "y"));
        var info = _c.Call("TS.INFO", "t");
        Assert.Contains("retentionTime, :50", info);
        Assert.Contains("duplicatePolicy, +last", info);
        Assert.Contains("labels, [[x, y]]", info);
        Assert.Contains("totalSamples, :1", info);
        Assert.Equal("+OK", _c.Call("TS.ALTER", "t", "LABELS"));
        Assert.Contains("labels, []", _c.Call("TS.INFO", "t"));
        Assert.Equal(":100", _c.Call("TS.ADD", "t", "100", "9"));
        Assert.Equal("[:100, +9]", _c.Call("TS.GET", "t"));
        Assert.Equal("-ERR TSDB: the key does not exist", _c.Call("TS.ALTER", "nokey", "RETENTION", "1"));
        ProbabilisticTests.AssertRoundTrip(_srv, "t", "TSDB-TYPE");
    }
}
