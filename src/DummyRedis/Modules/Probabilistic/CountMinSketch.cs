using System.Text.Json.Nodes;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Probabilistic;

/// <summary>Count-Min Sketch ("CMSk-TYPE"). Counts exactly (never over-estimates).</summary>
public sealed class CountMinSketch : RedisObject, IModuleValue
{
    public const string ModuleType = "CMSk-TYPE";
    public const long MaxCell = uint.MaxValue;

    public long Width, Depth;
    public long CellSize = 4;
    public long TotalCount;
    public Dictionary<string, long> Counts = new(StringComparer.Ordinal);

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 0;
    public override long ApproxMemory => 64 + Width * Depth * CellSize;

    public override RedisObject Clone() => new CountMinSketch
    {
        Width = Width, Depth = Depth, CellSize = CellSize, TotalCount = TotalCount,
        Counts = new Dictionary<string, long>(Counts, StringComparer.Ordinal),
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Long(Width).Long(Depth).Long(CellSize).Long(TotalCount).Int(Counts.Count);
        foreach (var kv in Counts.OrderBy(x => x.Key, StringComparer.Ordinal)) w.Str(kv.Key).Long(kv.Value);
        return w.ToArray();
    }

    public static CountMinSketch Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var c = new CountMinSketch { Width = r.Long(), Depth = r.Long(), CellSize = r.Long(), TotalCount = r.Long() };
        int n = r.Int();
        for (int i = 0; i < n; i++) { var k = r.Str(); c.Counts[k] = r.Long(); }
        return c;
    }

    public override JsonNode? ToDisplayJson()
    {
        var counts = new JsonObject();
        foreach (var kv in Counts.OrderBy(x => x.Key, StringComparer.Ordinal)) counts[RStr.ToUtf8(kv.Key)] = kv.Value;
        return new JsonObject { ["type"] = "cms", ["width"] = Width, ["depth"] = Depth, ["count"] = TotalCount, ["counts"] = counts };
    }
}

public static class CmsCommands
{
    private static CountMinSketch GetCms(CommandContext ctx, string key, bool write = false)
        => (write ? ctx.Db.GetForWrite<CountMinSketch>(key) : ctx.Db.Get<CountMinSketch>(key))
           ?? throw new RedisException("CMS: key does not exist");

    private static Reply Init(CommandContext ctx, long width, long depth)
    {
        if (width < 1 || depth < 1 || width > long.MaxValue / depth) return R.Err("CMS: invalid init arguments");
        long cell = 4;
        if (ctx.Argc == 6)
        {
            if (!ctx.ArgIs(4, "CELL_SIZE")) return R.Err("CMS: unknown argument");
            if (!ModuleUtil.TryLong(ctx.Arg(5), out cell) || cell is not (1 or 2 or 4 or 8)) return R.Err("CMS: CELL_SIZE must be 1, 2, 4 or 8");
        }
        ctx.Db.Set(ctx.Arg(1), new CountMinSketch { Width = width, Depth = depth, CellSize = cell });
        return R.Ok;
    }

    private static void CheckArgcAndKey(CommandContext ctx)
    {
        if (ctx.Argc != 4 && ctx.Argc != 6) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
        if (ctx.Db.Get<CountMinSketch>(ctx.Arg(1)) != null) throw new RedisException("CMS: key already exists");
    }

    [RedisCommand("cms.initbydim", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Initializes a Count-Min Sketch to dimensions specified by user")]
    public static Reply InitByDim(CommandContext ctx)
    {
        CheckArgcAndKey(ctx);
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var width) || width < 1) return R.Err("CMS: invalid width");
        if (!ModuleUtil.TryLong(ctx.Arg(3), out var depth) || depth < 1) return R.Err("CMS: invalid depth");
        return Init(ctx, width, depth);
    }

    [RedisCommand("cms.initbyprob", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Initializes a Count-Min Sketch to accommodate requested tolerances.")]
    public static Reply InitByProb(CommandContext ctx)
    {
        CheckArgcAndKey(ctx);
        if (!ModuleUtil.TryDouble(ctx.Arg(2), out var err) || err <= 0 || err >= 1) return R.Err("CMS: invalid overestimation value");
        if (!ModuleUtil.TryDouble(ctx.Arg(3), out var prob) || prob <= 0 || prob >= 1) return R.Err("CMS: invalid prob value");
        long width = (long)Math.Ceiling(2 / err);
        long depth = (long)Math.Ceiling(Math.Log10(prob) / Math.Log10(0.5));
        return Init(ctx, width, depth);
    }

    [RedisCommand("cms.incrby", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Increases the count of one or more items by increment")]
    public static Reply IncrBy(CommandContext ctx)
    {
        if (ctx.Argc % 2 != 0) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var cms = GetCms(ctx, ctx.Arg(1));
        var incs = new List<(string item, long inc)>();
        for (int i = 2; i < ctx.Argc; i += 2)
        {
            if (!ModuleUtil.TryLong(ctx.Arg(i + 1), out var inc)) return R.Err("CMS: Cannot parse number");
            if (inc == long.MinValue) return R.Err("CMS: invalid increment");
            incs.Add((ctx.Arg(i), inc));
        }
        long max = cms.CellSize >= 8 ? long.MaxValue : (1L << (int)(cms.CellSize * 8)) - 1;
        var res = new List<Reply>();
        foreach (var (item, inc) in incs)
        {
            long cur = cms.Counts.GetValueOrDefault(item);
            long next;
            try { next = checked(cur + inc); } catch (OverflowException) { res.Add(R.Err("CMS: INCRBY overflow")); continue; }
            if (next > max) { res.Add(R.Err("CMS: INCRBY overflow")); continue; }
            if (next < 0) { res.Add(R.Err("CMS: INCRBY underflow")); continue; }
            if (next == 0) cms.Counts.Remove(item); else cms.Counts[item] = next;
            cms.TotalCount += inc;
            res.Add(R.Int(next));
        }
        ctx.Db.Touch(ctx.Arg(1));
        return R.Arr(res);
    }

    [RedisCommand("cms.query", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Returns the count for one or more items in a sketch")]
    public static Reply Query(CommandContext ctx)
    {
        var cms = GetCms(ctx, ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Int(cms.Counts.GetValueOrDefault(ctx.Arg(i))));
        return R.Arr(res);
    }

    public static IEnumerable<int> MergeKeys(IReadOnlyList<string> args)
    {
        yield return 1;
        if (args.Count > 2 && RStr.TryParseLong(args[2], out var n))
            for (int i = 0; i < n && 3 + i < args.Count; i++) yield return 3 + i;
    }

    [RedisCommand("cms.merge", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0", KeysMethod = nameof(MergeKeys),
        Summary = "Merges several sketches into one sketch")]
    public static Reply Merge(CommandContext ctx)
    {
        var dest = GetCms(ctx, ctx.Arg(1));
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var numKeys)) return R.Err("CMS: invalid numkeys");
        if (numKeys <= 0) return R.Err("CMS: Number of keys must be positive");
        int weightsAt = -1;
        for (int i = 3; i < ctx.Argc; i++) if (ctx.ArgIs(i, "WEIGHTS")) { weightsAt = i; break; }
        if (weightsAt < 0)
        {
            if (ctx.Argc - 3 != numKeys) return R.Err("CMS: wrong number of keys");
        }
        else if (weightsAt != 3 + numKeys || ctx.Argc != 4 + numKeys * 2) return R.Err("CMS: wrong number of keys/weights");
        var sources = new List<CountMinSketch>();
        var weights = new List<long>();
        for (int i = 0; i < numKeys; i++)
        {
            sources.Add(GetCms(ctx, ctx.Arg(3 + i)));
            if (weightsAt >= 0)
            {
                if (!ModuleUtil.TryLong(ctx.Arg(weightsAt + 1 + i), out var w)) return R.Err("CMS: invalid weight value");
                weights.Add(w);
            }
            else weights.Add(1);
        }
        foreach (var s in sources)
        {
            if (s.Width != dest.Width || s.Depth != dest.Depth) return R.Err("CMS: width/depth is not equal");
            if (s.CellSize != dest.CellSize) return R.Err("CMS: cell size is not equal");
        }
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long total = 0;
        try
        {
            for (int i = 0; i < sources.Count; i++)
            {
                foreach (var kv in sources[i].Counts)
                    counts[kv.Key] = checked(counts.GetValueOrDefault(kv.Key) + kv.Value * weights[i]);
                total = checked(total + sources[i].TotalCount * weights[i]);
            }
        }
        catch (OverflowException) { return R.Err("CMS: MERGE overflow"); }
        dest.Counts = counts.Where(kv => kv.Value != 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        dest.TotalCount = total;
        ctx.Db.Touch(ctx.Arg(1));
        return R.Ok;
    }

    [RedisCommand("cms.info", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Returns information about a sketch")]
    public static Reply Info(CommandContext ctx)
    {
        var cms = GetCms(ctx, ctx.Arg(1));
        return R.Map(("width", R.Int(cms.Width)), ("depth", R.Int(cms.Depth)), ("count", R.Int(cms.TotalCount)),
            ("cell_size", R.Int(cms.CellSize)));
    }
}
