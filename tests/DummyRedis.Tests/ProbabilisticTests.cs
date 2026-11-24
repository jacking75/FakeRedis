using DummyRedis.Storage;
using StackExchange.Redis;

namespace DummyRedis.Tests;

public class ProbabilisticTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    public ProbabilisticTests() => _c = _srv.Client();

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    /// <summary>SaveModule -> registered loader -> SaveModule must give identical bytes, and the clone must too.</summary>
    internal static void AssertRoundTrip(TestServer srv, string key, string moduleType)
    {
        lock (srv.Server.Lock)
        {
            var obj = srv.Server.Databases[0].RawDict[key];
            var mv = Assert.IsAssignableFrom<IModuleValue>(obj);
            Assert.Equal(moduleType, mv.ModuleTypeName);
            Assert.Equal(9, mv.ModuleTypeName.Length);
            Assert.Equal(moduleType, obj.TypeName);
            var bytes = mv.SaveModule();
            Assert.True(ModuleTypeRegistry.TryGet(moduleType, out var loader));
            var loaded = loader(bytes, mv.EncodingVersion);
            Assert.Equal(obj.GetType(), loaded.GetType());
            Assert.Equal(bytes, ((IModuleValue)loaded).SaveModule());
            Assert.Equal(bytes, ((IModuleValue)obj.Clone()).SaveModule());
            Assert.NotNull(obj.ToDisplayJson());
        }
    }

    // ------------------------------------------------------------------ Bloom

    [Fact]
    public void BloomBasics()
    {
        Assert.Equal("+OK", _c.Call("BF.RESERVE", "bf", "0.01", "100"));
        Assert.Equal("-ERR item exists", _c.Call("BF.RESERVE", "bf", "0.01", "100"));
        Assert.Equal("+MBbloom--", _c.Call("TYPE", "bf"));
        Assert.Equal(":1", _c.Call("BF.ADD", "bf", "a"));
        Assert.Equal(":0", _c.Call("BF.ADD", "bf", "a"));
        Assert.Equal(":1", _c.Call("BF.EXISTS", "bf", "a"));
        Assert.Equal(":0", _c.Call("BF.EXISTS", "bf", "zz"));
        Assert.Equal(":0", _c.Call("BF.EXISTS", "nokey", "zz"));
        Assert.Equal("[:0, :1, :1]", _c.Call("BF.MADD", "bf", "a", "b", "c"));
        Assert.Equal("[:1, :0, :1]", _c.Call("BF.MEXISTS", "bf", "a", "x", "c"));
        Assert.Equal(":3", _c.Call("BF.CARD", "bf"));
        Assert.Equal(":0", _c.Call("BF.CARD", "nokey"));
        Assert.Equal("[Capacity, :100, Size, :240, Number of filters, :1, Number of items inserted, :3, Expansion rate, :2]",
            _c.Call("BF.INFO", "bf"));
        Assert.Equal("[Capacity, :100]", _c.Call("BF.INFO", "bf", "CAPACITY"));
        Assert.Equal("[Number of items inserted, :3]", _c.Call("BF.INFO", "bf", "items"));
        Assert.Equal("-Invalid information value", _c.Call("BF.INFO", "bf", "nope"));
        Assert.Equal("-ERR not found", _c.Call("BF.INFO", "nokey"));
        AssertRoundTrip(_srv, "bf", "MBbloom--");
    }

    [Fact]
    public void BloomErrorsAndAutoCreate()
    {
        Assert.Equal("-ERR bad error rate", _c.Call("BF.RESERVE", "x", "abc", "100"));
        Assert.Equal("-ERR error rate must be in the range (0.000000, 1.000000)", _c.Call("BF.RESERVE", "x", "1.5", "100"));
        Assert.Equal("-ERR bad capacity", _c.Call("BF.RESERVE", "x", "0.01", "abc"));
        Assert.Equal("-ERR capacity must be in the range [1, 1073741824]", _c.Call("BF.RESERVE", "x", "0.01", "0"));
        Assert.Equal("-ERR bad expansion", _c.Call("BF.RESERVE", "x", "0.01", "10", "EXPANSION", "z"));
        Assert.Equal("-Nonscaling filters cannot expand", _c.Call("BF.RESERVE", "x", "0.01", "10", "EXPANSION", "2", "NONSCALING"));
        Assert.Equal("-ERR wrong number of arguments for 'bf.reserve' command", _c.Call("BF.RESERVE", "x", "0.01"));
        _c.Call("SET", "str", "v");
        Assert.Equal("-WRONGTYPE Operation against a key holding the wrong kind of value", _c.Call("BF.ADD", "str", "a"));
        Assert.Equal(":0", _c.Call("BF.EXISTS", "str", "a"));
        // auto-create with defaults (100 / 0.01 / 2)
        Assert.Equal(":1", _c.Call("BF.ADD", "auto", "a"));
        Assert.Equal("[Capacity, :100, Size, :240, Number of filters, :1, Number of items inserted, :1, Expansion rate, :2]",
            _c.Call("BF.INFO", "auto"));
    }

    [Fact]
    public void BloomScalingAndNonScaling()
    {
        Assert.Equal("+OK", _c.Call("BF.RESERVE", "ns", "0.01", "2", "NONSCALING"));
        Assert.Equal("[:1, :1, -ERR non scaling filter is full]", _c.Call("BF.MADD", "ns", "a", "b", "c", "d"));
        Assert.Equal("[Expansion rate, (nil)]", _c.Call("BF.INFO", "ns", "EXPANSION"));
        Assert.Equal("+OK", _c.Call("BF.RESERVE", "sc", "0.01", "2", "EXPANSION", "3"));
        _c.Call("BF.MADD", "sc", "1", "2", "3", "4", "5", "6", "7", "8", "9");
        Assert.Equal("[Capacity, :26]", _c.Call("BF.INFO", "sc", "CAPACITY"));
        Assert.Equal("[Number of filters, :3]", _c.Call("BF.INFO", "sc", "FILTERS"));
        Assert.Equal(":9", _c.Call("BF.CARD", "sc"));
    }

    [Fact]
    public void BloomInsert()
    {
        Assert.Equal("-ERR not found", _c.Call("BF.INSERT", "bi", "NOCREATE", "ITEMS", "a"));
        Assert.Equal("[:1, :1, :0]", _c.Call("BF.INSERT", "bi", "CAPACITY", "10", "ERROR", "0.001", "ITEMS", "a", "b", "a"));
        Assert.Equal("[Capacity, :10]", _c.Call("BF.INFO", "bi", "CAPACITY"));
        Assert.Equal("[:1]", _c.Call("BF.INSERT", "bi", "NOCREATE", "ITEMS", "c"));
        Assert.Equal("-ERR wrong number of arguments for 'bf.insert' command", _c.Call("BF.INSERT", "bi", "CAPACITY", "10", "x"));
        Assert.Equal("-Unknown argument received", _c.Call("BF.INSERT", "bi", "FOO", "ITEMS", "x"));
        Assert.Equal("-Bad capacity", _c.Call("BF.INSERT", "bj", "CAPACITY", "x", "ITEMS", "x"));
        Assert.Equal("[:1, :1, -ERR non scaling filter is full]", _c.Call("BF.INSERT", "bk", "CAPACITY", "2", "NONSCALING", "ITEMS", "a", "b", "c"));
    }

    [Fact]
    public void BloomResp3()
    {
        Assert.StartsWith("{", _c.Call("HELLO", "3"));
        Assert.Equal("#t", _c.Call("BF.ADD", "bf", "a"));
        Assert.Equal("#f", _c.Call("BF.ADD", "bf", "a"));
        Assert.Equal("[#f, #t]", _c.Call("BF.MADD", "bf", "a", "b"));
        Assert.Equal("#t", _c.Call("BF.EXISTS", "bf", "a"));
        Assert.Equal("{Capacity: :100, Size: :240, Number of filters: :1, Number of items inserted: :2, Expansion rate: :2}",
            _c.Call("BF.INFO", "bf"));
        Assert.Equal("{Capacity: :100}", _c.Call("BF.INFO", "bf", "capacity"));
    }

    [Fact]
    public void BloomScanDumpLoadChunk()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        db.Execute("BF.RESERVE", "bf", "0.01", "50");
        db.Execute("BF.MADD", "bf", "x", "y", "z");
        var chunks = new List<(long, byte[])>();
        long iter = 0;
        while (true)
        {
            var r = (RedisResult[])db.Execute("BF.SCANDUMP", "bf", iter)!;
            iter = (long)r[0];
            if (iter == 0) break;
            chunks.Add((iter, (byte[])r[1]!));
        }
        foreach (var (it, data) in chunks) Assert.Equal("OK", db.Execute("BF.LOADCHUNK", "bf2", it, data).ToString());
        Assert.Equal(1, (long)db.Execute("BF.EXISTS", "bf2", "y"));
        Assert.Equal(0, (long)db.Execute("BF.EXISTS", "bf2", "w"));
        Assert.Equal(3, (long)db.Execute("BF.CARD", "bf2"));
        Assert.Equal("-ERR not found", _c.Call("BF.SCANDUMP", "nokey", "0"));
    }

    // ------------------------------------------------------------------ Cuckoo

    [Fact]
    public void CuckooBasics()
    {
        Assert.Equal("+OK", _c.Call("CF.RESERVE", "cf", "1000"));
        Assert.Equal("-ERR item exists", _c.Call("CF.RESERVE", "cf", "1000"));
        Assert.Equal("+MBbloomCF", _c.Call("TYPE", "cf"));
        Assert.Equal("[Size, :1080, Number of buckets, :512, Number of filters, :1, Number of items inserted, :0, Number of items deleted, :0, Bucket size, :2, Expansion rate, :1, Max iterations, :20]",
            _c.Call("CF.INFO", "cf"));
        Assert.Equal(":1", _c.Call("CF.ADD", "cf", "a"));
        Assert.Equal(":1", _c.Call("CF.ADD", "cf", "a"));
        Assert.Equal(":0", _c.Call("CF.ADDNX", "cf", "a"));
        Assert.Equal(":1", _c.Call("CF.ADDNX", "cf", "b"));
        Assert.Equal(":2", _c.Call("CF.COUNT", "cf", "a"));
        Assert.Equal(":0", _c.Call("CF.COUNT", "cf", "zz"));
        Assert.Equal(":1", _c.Call("CF.EXISTS", "cf", "b"));
        Assert.Equal("[:1, :0]", _c.Call("CF.MEXISTS", "cf", "a", "q"));
        Assert.Equal(":1", _c.Call("CF.DEL", "cf", "a"));
        Assert.Equal(":1", _c.Call("CF.COUNT", "cf", "a"));
        Assert.Equal(":0", _c.Call("CF.DEL", "cf", "q"));
        Assert.Equal("-Not found", _c.Call("CF.DEL", "nokey", "q"));
        Assert.Equal("[Number of items inserted, :2, Number of items deleted, :1]",
            "[" + string.Join(", ", _c.Call("CF.INFO", "cf").Trim('[', ']').Split(", ").Skip(6).Take(4)) + "]");
        AssertRoundTrip(_srv, "cf", "MBbloomCF");
    }

    [Fact]
    public void CuckooReserveErrorsAndInsert()
    {
        Assert.Equal("-Bad capacity", _c.Call("CF.RESERVE", "c", "x"));
        Assert.Equal("-Capacity must be in the range [2 * BUCKETSIZE, 1073741824]", _c.Call("CF.RESERVE", "c", "3", "BUCKETSIZE", "2"));
        Assert.Equal("-BUCKETSIZE: value must be in the range [1, 255]", _c.Call("CF.RESERVE", "c", "100", "BUCKETSIZE", "300"));
        Assert.Equal("-Couldn't parse MAXITERATIONS", _c.Call("CF.RESERVE", "c", "100", "MAXITERATIONS", "x"));
        Assert.Equal("-ERR wrong number of arguments for 'cf.reserve' command", _c.Call("CF.RESERVE", "c", "100", "BUCKETSIZE"));
        Assert.Equal("+OK", _c.Call("CF.RESERVE", "c", "4", "BUCKETSIZE", "2", "EXPANSION", "0"));
        Assert.Equal("[:1, :1, :1, :1, :-1]", _c.Call("CF.INSERT", "c", "ITEMS", "a", "b", "c", "d", "e"));
        Assert.Equal("[:0, :-1]", _c.Call("CF.INSERTNX", "c", "ITEMS", "a", "zz"));
        Assert.Equal("-Filter is full", _c.Call("CF.ADD", "c", "f"));
        Assert.Equal("-ERR not found", _c.Call("CF.INSERT", "c2", "NOCREATE", "ITEMS", "a"));
        Assert.Equal("[:1, :0]", _c.Call("CF.INSERTNX", "c2", "CAPACITY", "100", "ITEMS", "a", "a"));
        Assert.Equal("+OK", _c.Call("CF.RESERVE", "grow", "4", "BUCKETSIZE", "2", "EXPANSION", "2"));
        _c.Call("CF.INSERT", "grow", "ITEMS", "1", "2", "3", "4", "5");
        var info = _c.Call("CF.INFO", "grow");
        Assert.Contains("Number of filters, :2", info);
        Assert.Contains("Size, :", info);
        _c.Call("HELLO", "3");
        Assert.Equal("[#f, #f]", _c.Call("CF.INSERT", "c", "ITEMS", "a", "b"));
        Assert.Equal("[#t]", _c.Call("CF.INSERT", "c2", "ITEMS", "b"));
        Assert.Equal("#t", _c.Call("CF.EXISTS", "c", "a"));
        Assert.Equal(":1", _c.Call("CF.COUNT", "c", "a"));
    }

    [Fact]
    public void CuckooScanDump()
    {
        using var mux = _srv.Multiplexer();
        var db = mux.GetDatabase();
        db.Execute("CF.ADD", "cf", "x");
        db.Execute("CF.ADD", "cf", "x");
        var r = (RedisResult[])db.Execute("CF.SCANDUMP", "cf", 0)!;
        Assert.Equal(1, (long)r[0]);
        Assert.Equal("OK", db.Execute("CF.LOADCHUNK", "cf2", 1, (byte[])r[1]!).ToString());
        var end = (RedisResult[])db.Execute("CF.SCANDUMP", "cf", 1)!;
        Assert.Equal(0, (long)end[0]);
        Assert.Equal(2, (long)db.Execute("CF.COUNT", "cf2", "x"));
        Assert.Equal("-ERR item exists", _c.Call("CF.LOADCHUNK", "cf2", "1", "abc"));
        Assert.Equal("-Invalid position", _c.Call("CF.LOADCHUNK", "cf2", "0", "abc"));
    }

    // ------------------------------------------------------------------ CMS

    [Fact]
    public void CountMinSketch()
    {
        Assert.Equal("+OK", _c.Call("CMS.INITBYDIM", "cms", "2000", "5"));
        Assert.Equal("-CMS: key already exists", _c.Call("CMS.INITBYDIM", "cms", "2000", "5"));
        Assert.Equal("+CMSk-TYPE", _c.Call("TYPE", "cms"));
        Assert.Equal("[:5, :3]", _c.Call("CMS.INCRBY", "cms", "a", "5", "b", "3"));
        Assert.Equal("[:6]", _c.Call("CMS.INCRBY", "cms", "a", "1"));
        Assert.Equal("[:6, :3, :0]", _c.Call("CMS.QUERY", "cms", "a", "b", "c"));
        Assert.Equal("[width, :2000, depth, :5, count, :9, cell_size, :4]", _c.Call("CMS.INFO", "cms"));
        Assert.Equal("-CMS: key does not exist", _c.Call("CMS.QUERY", "nokey", "a"));
        Assert.Equal("-CMS: key does not exist", _c.Call("CMS.INCRBY", "nokey", "a", "1"));
        Assert.Equal("-CMS: Cannot parse number", _c.Call("CMS.INCRBY", "cms", "a", "x"));
        Assert.Equal("-ERR wrong number of arguments for 'cms.incrby' command", _c.Call("CMS.INCRBY", "cms", "a", "1", "b"));
        Assert.Equal("-CMS: invalid width", _c.Call("CMS.INITBYDIM", "c2", "0", "5"));
        Assert.Equal("-CMS: invalid depth", _c.Call("CMS.INITBYDIM", "c2", "10", "x"));
        Assert.Equal("+OK", _c.Call("CMS.INITBYPROB", "p", "0.001", "0.01"));
        Assert.Equal("[width, :2000, depth, :7, count, :0, cell_size, :4]", _c.Call("CMS.INFO", "p"));
        Assert.Equal("-CMS: invalid overestimation value", _c.Call("CMS.INITBYPROB", "p2", "2", "0.01"));
        Assert.Equal("-CMS: invalid prob value", _c.Call("CMS.INITBYPROB", "p2", "0.1", "0"));
        AssertRoundTrip(_srv, "cms", "CMSk-TYPE");
    }

    [Fact]
    public void CountMinSketchMerge()
    {
        _c.Call("CMS.INITBYDIM", "a", "100", "5");
        _c.Call("CMS.INITBYDIM", "b", "100", "5");
        _c.Call("CMS.INITBYDIM", "dest", "100", "5");
        _c.Call("CMS.INITBYDIM", "other", "50", "5");
        _c.Call("CMS.INCRBY", "a", "x", "2", "y", "1");
        _c.Call("CMS.INCRBY", "b", "x", "3");
        Assert.Equal("+OK", _c.Call("CMS.MERGE", "dest", "2", "a", "b"));
        Assert.Equal("[:5, :1]", _c.Call("CMS.QUERY", "dest", "x", "y"));
        Assert.Equal("+OK", _c.Call("CMS.MERGE", "dest", "2", "a", "b", "WEIGHTS", "2", "3"));
        Assert.Equal("[:13, :2]", _c.Call("CMS.QUERY", "dest", "x", "y"));
        Assert.Equal("[width, :100, depth, :5, count, :15, cell_size, :4]", _c.Call("CMS.INFO", "dest"));
        Assert.Equal("-CMS: width/depth is not equal", _c.Call("CMS.MERGE", "dest", "2", "a", "other"));
        Assert.Equal("-CMS: key does not exist", _c.Call("CMS.MERGE", "nodest", "1", "a"));
        Assert.Equal("-CMS: key does not exist", _c.Call("CMS.MERGE", "dest", "1", "nosrc"));
        Assert.Equal("-CMS: invalid numkeys", _c.Call("CMS.MERGE", "dest", "x", "a"));
        Assert.Equal("-CMS: wrong number of keys", _c.Call("CMS.MERGE", "dest", "3", "a", "b"));
        Assert.Equal("-CMS: invalid weight value", _c.Call("CMS.MERGE", "dest", "1", "a", "WEIGHTS", "x"));
        _c.Call("HELLO", "3");
        Assert.Equal("{width: :100, depth: :5, count: :15, cell_size: :4}", _c.Call("CMS.INFO", "dest"));
    }

    // ------------------------------------------------------------------ TopK

    [Fact]
    public void TopKBasics()
    {
        Assert.Equal("+OK", _c.Call("TOPK.RESERVE", "tk", "2"));
        Assert.Equal("-TopK: key already exists", _c.Call("TOPK.RESERVE", "tk", "2"));
        Assert.Equal("+TopK-TYPE", _c.Call("TYPE", "tk"));
        Assert.Equal("[k, :2, width, :8, depth, :7, decay, 0.9]", _c.Call("TOPK.INFO", "tk"));
        Assert.Equal("[(nil), (nil), (nil)]", _c.Call("TOPK.ADD", "tk", "a", "b", "a"));
        Assert.Equal("[(nil)]", _c.Call("TOPK.ADD", "tk", "c"));
        Assert.Equal("[b]", _c.Call("TOPK.INCRBY", "tk", "c", "2"));
        Assert.Equal("[:1, :0, :1]", _c.Call("TOPK.QUERY", "tk", "a", "b", "c"));
        Assert.Equal("[:2, :1, :3]", _c.Call("TOPK.COUNT", "tk", "a", "b", "c"));
        Assert.Equal("[c, a]", _c.Call("TOPK.LIST", "tk"));
        Assert.Equal("[c, :3, a, :2]", _c.Call("TOPK.LIST", "tk", "WITHCOUNT"));
        Assert.Equal("-WITHCOUNT keyword expected", _c.Call("TOPK.LIST", "tk", "foo"));
        Assert.Equal("-TopK: key does not exist", _c.Call("TOPK.ADD", "nokey", "a"));
        Assert.Equal("-TopK: invalid k", _c.Call("TOPK.RESERVE", "t2", "0"));
        Assert.Equal("-TopK: invalid decay value. must be '<= 1' & '> 0'", _c.Call("TOPK.RESERVE", "t2", "3", "8", "7", "2"));
        Assert.Equal("-ERR wrong number of arguments for 'topk.reserve' command", _c.Call("TOPK.RESERVE", "t2", "3", "8"));
        Assert.StartsWith("-TopK: increment must be an integer greater or equal to 0", _c.Call("TOPK.INCRBY", "tk", "a", "-1"));
        Assert.Equal("+OK", _c.Call("TOPK.RESERVE", "t3", "5", "50", "4", "0.5"));
        Assert.Equal("[k, :5, width, :50, depth, :4, decay, 0.5]", _c.Call("TOPK.INFO", "t3"));
        AssertRoundTrip(_srv, "tk", "TopK-TYPE");
        _c.Call("HELLO", "3");
        Assert.Equal("[#t, #f]", _c.Call("TOPK.QUERY", "tk", "a", "b"));
        Assert.Equal("{k: :2, width: :8, depth: :7, decay: ,0.9}", _c.Call("TOPK.INFO", "tk"));
    }

    // ------------------------------------------------------------------ t-digest

    [Fact]
    public void TDigestBasics()
    {
        Assert.Equal("+OK", _c.Call("TDIGEST.CREATE", "t"));
        Assert.Equal("-ERR T-Digest: key already exists", _c.Call("TDIGEST.CREATE", "t"));
        Assert.Equal("+TDIS-TYPE", _c.Call("TYPE", "t"));
        Assert.Equal("nan", _c.Call("TDIGEST.MIN", "t"));
        Assert.Equal("[nan]", _c.Call("TDIGEST.QUANTILE", "t", "0.5"));
        Assert.Equal("[:-2]", _c.Call("TDIGEST.RANK", "t", "1"));
        Assert.Equal("[nan]", _c.Call("TDIGEST.BYRANK", "t", "1"));
        Assert.Equal("[Compression, :100, Capacity, :610, Merged nodes, :0, Unmerged nodes, :0, Merged weight, :0, Unmerged weight, :0, Observations, :0, Total compressions, :0, Memory usage, :9768]",
            _c.Call("TDIGEST.INFO", "t"));
        Assert.Equal("+OK", _c.Call("TDIGEST.ADD", "t", "1", "2", "2", "3", "3", "3", "4", "4", "4", "4", "5", "5", "5", "5", "5"));
        Assert.Equal("1", _c.Call("TDIGEST.MIN", "t"));
        Assert.Equal("5", _c.Call("TDIGEST.MAX", "t"));
        Assert.Equal("[1, 2, 3, 3, 4, 4, 4, 5, 5, 5, 5]",
            _c.Call("TDIGEST.QUANTILE", "t", "0", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1"));
        Assert.Equal("[0, 0.03333333333333333, 0.13333333333333333, 0.3, 0.5333333333333333, 0.8333333333333334, 1]",
            _c.Call("TDIGEST.CDF", "t", "0", "1", "2", "3", "4", "5", "6"));
        Assert.Equal("-ERR T-Digest: quantile should be in [0,1]", _c.Call("TDIGEST.QUANTILE", "t", "2"));
        Assert.Equal("-ERR T-Digest: error parsing quantile", _c.Call("TDIGEST.QUANTILE", "t", "x"));
        Assert.Equal("-ERR T-Digest: key does not exist", _c.Call("TDIGEST.ADD", "nokey", "1"));
        Assert.Equal("-ERR T-Digest: error parsing val parameter", _c.Call("TDIGEST.ADD", "t", "x"));
        Assert.Equal("-ERR T-Digest: val parameter needs to be a finite number", _c.Call("TDIGEST.ADD", "t", "inf"));
        Assert.Equal("-ERR T-Digest: compression parameter needs to be a positive integer", _c.Call("TDIGEST.CREATE", "t2", "COMPRESSION", "0"));
        Assert.Equal("-ERR T-Digest: wrong keyword", _c.Call("TDIGEST.CREATE", "t2", "FOO", "10"));
        AssertRoundTrip(_srv, "t", "TDIS-TYPE");
        Assert.Equal("+OK", _c.Call("TDIGEST.RESET", "t"));
        Assert.Equal("nan", _c.Call("TDIGEST.MAX", "t"));
    }

    [Fact]
    public void TDigestRanks()
    {
        _c.Call("TDIGEST.CREATE", "s", "COMPRESSION", "1000");
        _c.Call("TDIGEST.ADD", "s", "10", "20", "30", "40", "50", "60");
        Assert.Equal("[:-1, :0, :1, :2, :3, :4, :5, :6]", _c.Call("TDIGEST.RANK", "s", "0", "10", "20", "30", "40", "50", "60", "70"));
        Assert.Equal("[:6, :5, :4, :3, :2, :1, :0, :-1]", _c.Call("TDIGEST.REVRANK", "s", "0", "10", "20", "30", "40", "50", "60", "70"));
        Assert.Equal("[10, 20, 60, inf]", _c.Call("TDIGEST.BYRANK", "s", "0", "1", "5", "6"));
        Assert.Equal("[60, 50, 10, -inf]", _c.Call("TDIGEST.BYREVRANK", "s", "0", "1", "5", "6"));
        Assert.Equal("-ERR T-Digest: rank needs to be non negative", _c.Call("TDIGEST.BYRANK", "s", "-1"));
        _c.Call("TDIGEST.CREATE", "m");
        _c.Call("TDIGEST.ADD", "m", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10");
        Assert.Equal("4", _c.Call("TDIGEST.TRIMMED_MEAN", "m", "0.1", "0.6"));
        Assert.Equal("6.5", _c.Call("TDIGEST.TRIMMED_MEAN", "m", "0.3", "0.9"));
        Assert.Equal("5.5", _c.Call("TDIGEST.TRIMMED_MEAN", "m", "0", "1"));
        Assert.Equal("-ERR T-Digest: low_cut_percentile should be lower than high_cut_percentile", _c.Call("TDIGEST.TRIMMED_MEAN", "m", "0.5", "0.5"));
        Assert.Equal("-ERR T-Digest: low_cut_percentile and high_cut_percentile should be in [0,1]", _c.Call("TDIGEST.TRIMMED_MEAN", "m", "0.5", "2"));
        _c.Call("HELLO", "3");
        Assert.Equal(",1", _c.Call("TDIGEST.MIN", "m"));
        Assert.Equal("[,1, ,10]", _c.Call("TDIGEST.QUANTILE", "m", "0", "1"));
        Assert.Equal("[,inf]", _c.Call("TDIGEST.BYRANK", "m", "100"));
        Assert.StartsWith("{Compression: :100, Capacity: :610", _c.Call("TDIGEST.INFO", "m"));
    }

    [Fact]
    public void TDigestMerge()
    {
        _c.Call("TDIGEST.CREATE", "a", "COMPRESSION", "50");
        _c.Call("TDIGEST.CREATE", "b", "COMPRESSION", "200");
        _c.Call("TDIGEST.ADD", "a", "1", "2");
        _c.Call("TDIGEST.ADD", "b", "3", "4");
        Assert.Equal("+OK", _c.Call("TDIGEST.MERGE", "d", "2", "a", "b"));
        Assert.Contains("Compression, :200", _c.Call("TDIGEST.INFO", "d"));
        Assert.Contains("Observations, :4", _c.Call("TDIGEST.INFO", "d"));
        Assert.Equal("+OK", _c.Call("TDIGEST.MERGE", "d", "1", "a"));
        Assert.Contains("Observations, :6", _c.Call("TDIGEST.INFO", "d"));
        Assert.Equal("+OK", _c.Call("TDIGEST.MERGE", "d", "1", "a", "COMPRESSION", "30", "OVERRIDE"));
        Assert.Contains("Compression, :30", _c.Call("TDIGEST.INFO", "d"));
        Assert.Contains("Observations, :2", _c.Call("TDIGEST.INFO", "d"));
        Assert.Equal("-ERR T-Digest: key does not exist", _c.Call("TDIGEST.MERGE", "d", "1", "nokey"));
        Assert.Equal("-ERR T-Digest: numkeys needs to be a positive integer", _c.Call("TDIGEST.MERGE", "d", "0", "a"));
        Assert.Equal("-ERR T-Digest: wrong keyword", _c.Call("TDIGEST.MERGE", "d", "1", "a", "FOO"));
    }
}
