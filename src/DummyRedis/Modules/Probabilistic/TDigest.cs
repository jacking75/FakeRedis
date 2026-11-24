using System.Text.Json.Nodes;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Probabilistic;

/// <summary>
/// t-digest ("TDIS-TYPE"). Keeps every observation (sorted) and answers exactly. The formulas reproduce what the
/// real t-digest returns when every centroid has unit weight (which is always the case for small data sets).
/// </summary>
public sealed class TDigest : RedisObject, IModuleValue
{
    public const string ModuleType = "TDIS-TYPE";

    public long Compression = 100;
    /// <summary>Observations, kept sorted ascending.</summary>
    public List<double> Values = new();

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 0;

    public long Capacity => 6 * Compression + 10;
    public long MemoryUsage => 16 * Capacity + 8;
    public override long ApproxMemory => MemoryUsage;
    public int N => Values.Count;
    public double Min => N == 0 ? double.NaN : Values[0];
    public double Max => N == 0 ? double.NaN : Values[^1];

    public void Add(double v)
    {
        int idx = Values.BinarySearch(v);
        if (idx < 0) idx = ~idx;
        Values.Insert(idx, v);
    }

    public void AddRange(IEnumerable<double> vs)
    {
        Values.AddRange(vs);
        Values.Sort();
    }

    public double Quantile(double q)
    {
        if (N == 0) return double.NaN;
        double index = q * N;
        if (index < 1) return Values[0];
        if (index > N - 1) return Values[^1];
        return Values[(int)Math.Floor(index)];
    }

    public double Cdf(double x)
    {
        if (N == 0) return double.NaN;
        if (x < Values[0]) return 0;
        if (x > Values[^1]) return 1;
        int less = 0, equal = 0;
        foreach (var v in Values) { if (v < x) less++; else if (v == x) equal++; }
        return (less + equal / 2.0) / N;
    }

    public double TrimmedMean(double low, double high)
    {
        if (N == 0) return double.NaN;
        double left = low * N, right = high * N;
        double sum = 0, weight = 0;
        for (int i = 0; i < N; i++)
        {
            double overlap = Math.Min(i + 1, right) - Math.Max(i, left);
            if (overlap <= 0) continue;
            sum += Values[i] * overlap;
            weight += overlap;
        }
        return weight == 0 ? double.NaN : sum / weight;
    }

    public override RedisObject Clone() => new TDigest { Compression = Compression, Values = new List<double>(Values) };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Long(Compression).Int(Values.Count);
        foreach (var v in Values) w.Double(v);
        return w.ToArray();
    }

    public static TDigest Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var t = new TDigest { Compression = r.Long() };
        int n = r.Int();
        for (int i = 0; i < n; i++) t.Values.Add(r.Double());
        return t;
    }

    public override JsonNode? ToDisplayJson() => new JsonObject
    {
        ["type"] = "tdigest",
        ["compression"] = Compression,
        ["observations"] = N,
        ["min"] = N == 0 ? null : Min,
        ["max"] = N == 0 ? null : Max,
        ["values"] = new JsonArray(Values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
    };
}

public static class TDigestCommands
{
    private const string NoKey = "ERR T-Digest: key does not exist";

    private static TDigest GetTd(CommandContext ctx, string key, bool write = false)
        => (write ? ctx.Db.GetForWrite<TDigest>(key) : ctx.Db.Get<TDigest>(key)) ?? throw new RedisException(NoKey);

    private static long ParseCompression(string s)
    {
        if (!ModuleUtil.TryLong(s, out var c)) throw new RedisException("ERR T-Digest: error parsing compression parameter");
        if (c <= 0) throw new RedisException("ERR T-Digest: compression parameter needs to be a positive integer");
        return c;
    }

    [RedisCommand("tdigest.create", -2, "write denyoom", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Allocates memory and initializes a new t-digest sketch")]
    public static Reply Create(CommandContext ctx)
    {
        if (ctx.Argc != 2 && ctx.Argc != 4) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        if (ctx.Db.Get<TDigest>(ctx.Arg(1)) != null) return R.Err("ERR T-Digest: key already exists");
        long compression = 100;
        if (ctx.Argc == 4)
        {
            if (!ctx.ArgIs(2, "COMPRESSION")) return R.Err("ERR T-Digest: wrong keyword");
            compression = ParseCompression(ctx.Arg(3));
        }
        ctx.Db.Set(ctx.Arg(1), new TDigest { Compression = compression });
        return R.Ok;
    }

    [RedisCommand("tdigest.reset", 2, "write", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Resets a t-digest sketch: empty the sketch and re-initializes it.")]
    public static Reply Reset(CommandContext ctx)
    {
        GetTd(ctx, ctx.Arg(1), true).Values.Clear();
        return R.Ok;
    }

    [RedisCommand("tdigest.add", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Adds one or more observations to a t-digest sketch")]
    public static Reply Add(CommandContext ctx)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        var vals = new List<double>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!ModuleUtil.TryDouble(ctx.Arg(i), out var v)) return R.Err("ERR T-Digest: error parsing val parameter");
            if (double.IsInfinity(v)) return R.Err("ERR T-Digest: val parameter needs to be a finite number");
            vals.Add(v);
        }
        td.AddRange(vals);
        ctx.Db.Touch(ctx.Arg(1));
        return R.Ok;
    }

    public static IEnumerable<int> MergeKeys(IReadOnlyList<string> args)
    {
        yield return 1;
        if (args.Count > 2 && RStr.TryParseLong(args[2], out var n))
            for (int i = 0; i < n && 3 + i < args.Count; i++) yield return 3 + i;
    }

    [RedisCommand("tdigest.merge", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.4.0", KeysMethod = nameof(MergeKeys),
        Summary = "Merges multiple t-digest sketches into a single sketch")]
    public static Reply Merge(CommandContext ctx)
    {
        var destKey = ctx.Arg(1);
        var dest = ctx.Db.Get<TDigest>(destKey);
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var numKeys)) return R.Err("ERR T-Digest: error parsing numkeys");
        if (numKeys <= 0) return R.Err("ERR T-Digest: numkeys needs to be a positive integer");
        if (3 + numKeys > ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        long? compression = null;
        bool overrideDest = false;
        for (int i = 3 + (int)numKeys; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "COMPRESSION"))
            {
                if (i + 1 >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
                compression = ParseCompression(ctx.Arg(++i));
            }
            else if (ctx.ArgIs(i, "OVERRIDE")) overrideDest = true;
            else return R.Err("ERR T-Digest: wrong keyword");
        }
        var sources = new List<TDigest>();
        var keys = new List<string>();
        for (int i = 0; i < numKeys; i++)
        {
            keys.Add(ctx.Arg(3 + i));
            sources.Add(GetTd(ctx, ctx.Arg(3 + i)));
        }
        long comp = compression ?? (dest != null && !overrideDest ? dest.Compression : sources.Max(s => s.Compression));
        var values = new List<double>();
        foreach (var s in sources) values.AddRange(s.Values);
        if (dest != null && !overrideDest && !keys.Contains(destKey, StringComparer.Ordinal)) values.AddRange(dest.Values);
        var result = new TDigest { Compression = comp };
        result.AddRange(values);
        if (dest != null)
        {
            dest.Compression = result.Compression;
            dest.Values = result.Values;
            ctx.Db.Touch(destKey);
        }
        else ctx.Db.Set(destKey, result);
        return R.Ok;
    }

    [RedisCommand("tdigest.min", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns the minimum observation value from a t-digest sketch")]
    public static Reply Min(CommandContext ctx) => R.Dbl(GetTd(ctx, ctx.Arg(1)).Min);

    [RedisCommand("tdigest.max", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns the maximum observation value from a t-digest sketch")]
    public static Reply Max(CommandContext ctx) => R.Dbl(GetTd(ctx, ctx.Arg(1)).Max);

    [RedisCommand("tdigest.quantile", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input fraction, an estimation of the value (floating point) that is smaller than the given fraction of observations")]
    public static Reply Quantile(CommandContext ctx)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        var qs = new List<double>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!ModuleUtil.TryDouble(ctx.Arg(i), out var q)) return R.Err("ERR T-Digest: error parsing quantile");
            if (q < 0 || q > 1) return R.Err("ERR T-Digest: quantile should be in [0,1]");
            qs.Add(q);
        }
        return R.Arr(qs.Select(q => R.Dbl(td.Quantile(q))));
    }

    [RedisCommand("tdigest.cdf", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input value, an estimation of the fraction (floating-point) of (observations smaller than the given value + half the observations equal to the given value)")]
    public static Reply Cdf(CommandContext ctx)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        var xs = new List<double>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!ModuleUtil.TryDouble(ctx.Arg(i), out var x)) return R.Err("ERR T-Digest: error parsing cdf");
            xs.Add(x);
        }
        return R.Arr(xs.Select(x => R.Dbl(td.Cdf(x))));
    }

    private static double HalfRoundDown(double f)
    {
        double ip = Math.Truncate(f);
        double frac = f - ip;
        if (Math.Abs(frac) <= 0.5) return ip;
        return ip >= 0 ? ip + 1 : ip - 1;
    }

    private static Reply Rank(CommandContext ctx, bool reverse)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        var xs = new List<double>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!ModuleUtil.TryDouble(ctx.Arg(i), out var x)) return R.Err("ERR T-Digest: error parsing value");
            xs.Add(x);
        }
        long n = td.N;
        var res = new List<Reply>();
        foreach (var x in xs)
        {
            if (n == 0) { res.Add(R.Int(-2)); continue; }
            if (x < td.Min) { res.Add(R.Int(reverse ? n : -1)); continue; }
            if (x > td.Max) { res.Add(R.Int(reverse ? -1 : n)); continue; }
            double v = td.Cdf(x) * n;
            res.Add(R.Int((long)(reverse ? n - Math.Round(v, MidpointRounding.AwayFromZero) : HalfRoundDown(v))));
        }
        return R.Arr(res);
    }

    [RedisCommand("tdigest.rank", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input value (floating-point), the estimated rank of the value (the number of observations in the sketch that are smaller than the value + half the number of observations that are equal to the value)")]
    public static Reply RankCmd(CommandContext ctx) => Rank(ctx, false);

    [RedisCommand("tdigest.revrank", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input value (floating-point), the estimated reverse rank of the value (the number of observations in the sketch that are larger than the value + half the number of observations that are equal to the value)")]
    public static Reply RevRankCmd(CommandContext ctx) => Rank(ctx, true);

    private static Reply ByRank(CommandContext ctx, bool reverse)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        var ranks = new List<long>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!ModuleUtil.TryLong(ctx.Arg(i), out var r)) return R.Err("ERR T-Digest: error parsing rank");
            if (r < 0) return R.Err("ERR T-Digest: rank needs to be non negative");
            ranks.Add(r);
        }
        int n = td.N;
        var res = new List<Reply>();
        foreach (var r in ranks)
        {
            if (n == 0) res.Add(R.Dbl(double.NaN));
            else if (r >= n) res.Add(R.Dbl(reverse ? double.NegativeInfinity : double.PositiveInfinity));
            else res.Add(R.Dbl(td.Values[reverse ? n - 1 - (int)r : (int)r]));
        }
        return R.Arr(res);
    }

    [RedisCommand("tdigest.byrank", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input rank, an estimation of the value (floating-point) with that rank")]
    public static Reply ByRankCmd(CommandContext ctx) => ByRank(ctx, false);

    [RedisCommand("tdigest.byrevrank", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns, for each input reverse rank, an estimation of the value (floating-point) with that reverse rank")]
    public static Reply ByRevRankCmd(CommandContext ctx) => ByRank(ctx, true);

    [RedisCommand("tdigest.trimmed_mean", 4, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns an estimation of the mean value from the sketch, excluding observation values outside the low and high cutoff quantiles")]
    public static Reply TrimmedMean(CommandContext ctx)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        if (!ModuleUtil.TryDouble(ctx.Arg(2), out var low)) return R.Err("ERR T-Digest: error parsing low_cut_percentile");
        if (!ModuleUtil.TryDouble(ctx.Arg(3), out var high)) return R.Err("ERR T-Digest: error parsing high_cut_percentile");
        if (low < 0 || low > 1 || high < 0 || high > 1)
            return R.Err("ERR T-Digest: low_cut_percentile and high_cut_percentile should be in [0,1]");
        if (low >= high) return R.Err("ERR T-Digest: low_cut_percentile should be lower than high_cut_percentile");
        return R.Dbl(td.TrimmedMean(low, high));
    }

    [RedisCommand("tdigest.info", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.4.0",
        Summary = "Returns information and statistics about a t-digest sketch")]
    public static Reply Info(CommandContext ctx)
    {
        var td = GetTd(ctx, ctx.Arg(1));
        int nodes = td.Values.Distinct().Count();
        return R.Map(
            ("Compression", R.Int(td.Compression)),
            ("Capacity", R.Int(td.Capacity)),
            ("Merged nodes", R.Int(nodes)),
            ("Unmerged nodes", R.Int(0)),
            ("Merged weight", R.Int(td.N)),
            ("Unmerged weight", R.Int(0)),
            ("Observations", R.Int(td.N)),
            ("Total compressions", R.Int(0)),
            ("Memory usage", R.Int(td.MemoryUsage)));
    }
}
