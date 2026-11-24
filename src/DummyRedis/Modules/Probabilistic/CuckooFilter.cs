using System.Text.Json.Nodes;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Probabilistic;

/// <summary>
/// Cuckoo filter ("MBbloomCF"). Implemented as an exact multiset (item -> multiplicity).
/// Sub-filters are simulated (bucket counts) so CF.INFO looks like RedisBloom's.
/// </summary>
public sealed class CuckooFilter : RedisObject, IModuleValue
{
    public const string ModuleType = "MBbloomCF";

    public Dictionary<string, long> Items = new(StringComparer.Ordinal);
    public long BucketSize = 2;
    public long MaxIterations = 20;
    public long Expansion = 1;
    /// <summary>Number of buckets of each sub-filter.</summary>
    public List<long> FilterBuckets = new();
    public long NumItems;
    public long NumDeletes;

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 4;

    public static long NextPow2(long v)
    {
        long p = 1;
        while (p < v) p <<= 1;
        return p;
    }

    public static CuckooFilter Create(long capacity, long bucketSize, long maxIterations, long expansion)
    {
        var cf = new CuckooFilter { BucketSize = bucketSize, MaxIterations = maxIterations, Expansion = expansion };
        long buckets = NextPow2(Math.Max(1, capacity / bucketSize));
        cf.FilterBuckets.Add(buckets);
        return cf;
    }

    public long Slots => FilterBuckets.Sum() * BucketSize;
    public long Size => 40 + 16L * FilterBuckets.Count + FilterBuckets.Sum() * BucketSize;

    /// <summary>1 = added, -1 = filter full. Throws "Maximum expansions reached" when it can't grow any more.</summary>
    public int Insert(string item, int maxExpansions)
    {
        if (NumItems >= Slots)
        {
            if (Expansion == 0) return -1;
            if (FilterBuckets.Count >= maxExpansions) throw new RedisException("Maximum expansions reached");
            FilterBuckets.Add(FilterBuckets[^1] * Expansion);
        }
        Items[item] = Items.GetValueOrDefault(item) + 1;
        NumItems++;
        return 1;
    }

    public bool Contains(string item) => Items.ContainsKey(item);
    public long Count(string item) => Items.GetValueOrDefault(item);

    public bool Delete(string item)
    {
        if (!Items.TryGetValue(item, out var n)) return false;
        if (n <= 1) Items.Remove(item); else Items[item] = n - 1;
        NumItems--;
        NumDeletes++;
        return true;
    }

    public override long ApproxMemory => Size;

    public override RedisObject Clone() => new CuckooFilter
    {
        Items = new Dictionary<string, long>(Items, StringComparer.Ordinal),
        BucketSize = BucketSize, MaxIterations = MaxIterations, Expansion = Expansion,
        FilterBuckets = new List<long>(FilterBuckets), NumItems = NumItems, NumDeletes = NumDeletes,
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Long(BucketSize).Long(MaxIterations).Long(Expansion).Long(NumItems).Long(NumDeletes)
            .Int(FilterBuckets.Count);
        foreach (var b in FilterBuckets) w.Long(b);
        w.Int(Items.Count);
        foreach (var kv in Items.OrderBy(x => x.Key, StringComparer.Ordinal)) w.Str(kv.Key).Long(kv.Value);
        return w.ToArray();
    }

    public static CuckooFilter Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var cf = new CuckooFilter { BucketSize = r.Long(), MaxIterations = r.Long(), Expansion = r.Long(), NumItems = r.Long(), NumDeletes = r.Long() };
        int n = r.Int();
        for (int i = 0; i < n; i++) cf.FilterBuckets.Add(r.Long());
        int items = r.Int();
        for (int i = 0; i < items; i++) { var k = r.Str(); cf.Items[k] = r.Long(); }
        return cf;
    }

    public override JsonNode? ToDisplayJson()
    {
        var items = new JsonObject();
        foreach (var kv in Items.OrderBy(x => x.Key, StringComparer.Ordinal)) items[RStr.ToUtf8(kv.Key)] = kv.Value;
        return new JsonObject
        {
            ["type"] = "cuckoo",
            ["size"] = Size,
            ["buckets"] = FilterBuckets[0],
            ["filters"] = FilterBuckets.Count,
            ["itemsInserted"] = NumItems,
            ["itemsDeleted"] = NumDeletes,
            ["bucketSize"] = BucketSize,
            ["expansionRate"] = Expansion,
            ["maxIterations"] = MaxIterations,
            ["items"] = items,
        };
    }
}

public static class CuckooCommands
{
    private static CuckooFilter CreateDefault(CommandContext ctx, long? capacity = null)
    {
        var cfg = ctx.Server.Config;
        return CuckooFilter.Create(capacity ?? cfg.GetLong("cf-initial-size"), Math.Max(1, cfg.GetLong("cf-bucket-size")),
            cfg.GetLong("cf-max-iterations"), cfg.GetLong("cf-expansion-factor"));
    }

    private static int MaxExpansions(CommandContext ctx) => Math.Max(1, ctx.Server.Config.GetInt("cf-max-expansions"));

    private static int ArgIndex(CommandContext ctx, string keyword, int from)
    {
        for (int i = from; i < ctx.Argc; i++) if (ctx.ArgIs(i, keyword)) return i;
        return -1;
    }

    private static bool TryOpt(CommandContext ctx, string name, long min, long max, ref long value, out Reply? error)
    {
        error = null;
        int at = ArgIndex(ctx, name, 3);
        if (at < 0) return true;
        if (at + 1 >= ctx.Argc || !ModuleUtil.TryLong(ctx.Arg(at + 1), out var v)) { error = R.Err($"Couldn't parse {name}"); return false; }
        if (v < min || v > max) { error = R.Err($"{name}: value must be in the range [{min}, {max}]"); return false; }
        value = v;
        return true;
    }

    [RedisCommand("cf.reserve", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Creates a new Cuckoo Filter")]
    public static Reply Reserve(CommandContext ctx)
    {
        if (ctx.Argc % 2 == 0) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var cfg = ctx.Server.Config;
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var capacity) || capacity <= 0) return R.Err("Bad capacity");
        long maxIter = cfg.GetLong("cf-max-iterations"), bucketSize = cfg.GetLong("cf-bucket-size"), expansion = cfg.GetLong("cf-expansion-factor");
        if (!TryOpt(ctx, "MAXITERATIONS", 1, 65535, ref maxIter, out var e1)) return e1!;
        if (!TryOpt(ctx, "BUCKETSIZE", 1, 255, ref bucketSize, out var e2)) return e2!;
        if (!TryOpt(ctx, "EXPANSION", 0, 32768, ref expansion, out var e3)) return e3!;
        if (bucketSize * 2 > capacity || capacity > (1L << 30))
            return R.Err($"Capacity must be in the range [2 * BUCKETSIZE, {1L << 30}]");
        if (ctx.Db.Get<CuckooFilter>(ctx.Arg(1)) != null) return R.Err("ERR item exists");
        ctx.Db.Set(ctx.Arg(1), CuckooFilter.Create(capacity, bucketSize, maxIter, expansion));
        return R.Ok;
    }

    private static Reply AddOne(CommandContext ctx, bool nx)
    {
        var cf = ctx.Db.GetOrCreate(ctx.Arg(1), () => CreateDefault(ctx));
        if (nx && cf.Contains(ctx.Arg(2))) return R.Bool(false);
        if (cf.Insert(ctx.Arg(2), MaxExpansions(ctx)) < 0) return R.Err("Filter is full");
        return R.Bool(true);
    }

    [RedisCommand("cf.add", 3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds an item to a Cuckoo Filter")]
    public static Reply Add(CommandContext ctx) => AddOne(ctx, false);

    [RedisCommand("cf.addnx", 3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds an item to a Cuckoo Filter if the item did not exist previously.")]
    public static Reply AddNx(CommandContext ctx) => AddOne(ctx, true);

    private static Reply InsertMany(CommandContext ctx, bool nx)
    {
        long? capacity = null;
        bool noCreate = false;
        int i = 2, itemsAt = -1;
        if (!Enumerable.Range(2, ctx.Argc - 2).Any(k => ctx.ArgIs(k, "ITEMS"))) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        while (i < ctx.Argc)
        {
            var a = ctx.ArgUpper(i);
            if (a == "ITEMS") { itemsAt = i + 1; break; }
            if (a == "NOCREATE") { noCreate = true; i++; continue; }
            if (a == "CAPACITY")
            {
                if (i + 1 >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
                if (!ModuleUtil.TryLong(ctx.Arg(i + 1), out var c)) return R.Err("Bad capacity");
                long bs = ctx.Server.Config.GetLong("cf-bucket-size");
                if (c < bs * 2 || c > (1L << 30)) return R.Err($"Capacity must be in the range [cf-bucket-size * 2, {1L << 30}]");
                capacity = c;
                i += 2;
                continue;
            }
            return R.Err("Unknown argument received");
        }
        if (itemsAt < 0 || itemsAt >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var cf = ctx.Db.GetForWrite<CuckooFilter>(ctx.Arg(1));
        if (cf == null)
        {
            if (noCreate) return R.Err("ERR not found");
            cf = CreateDefault(ctx, capacity);
            ctx.Db.Set(ctx.Arg(1), cf);
        }
        bool r3 = ctx.Client.Protocol >= 3;
        var res = new List<Reply>();
        for (int j = itemsAt; j < ctx.Argc; j++)
        {
            var item = ctx.Arg(j);
            if (nx && cf.Contains(item)) { res.Add(R.Int(0)); continue; }
            int r;
            try { r = cf.Insert(item, MaxExpansions(ctx)); }
            catch (RedisException e) { res.Add(R.Err(e.Message)); continue; }
            if (nx) res.Add(R.Int(r));
            else if (r < 0) res.Add(r3 ? R.Bool(false) : R.Int(-1));
            else res.Add(R.Bool(true));
        }
        return R.Arr(res);
    }

    [RedisCommand("cf.insert", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds one or more items to a Cuckoo Filter. A filter will be created if it does not exist")]
    public static Reply Insert(CommandContext ctx) => InsertMany(ctx, false);

    [RedisCommand("cf.insertnx", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds one or more items to a Cuckoo Filter if the items did not exist previously. A filter will be created if it does not exist")]
    public static Reply InsertNx(CommandContext ctx) => InsertMany(ctx, true);

    [RedisCommand("cf.exists", 3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Checks if one item exists in a Cuckoo Filter")]
    public static Reply Exists(CommandContext ctx)
    {
        var cf = ctx.Db.Lookup(ctx.Arg(1)) as CuckooFilter;
        return R.Bool(cf != null && cf.Contains(ctx.Arg(2)));
    }

    [RedisCommand("cf.mexists", -3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Checks if one or more items exist in a Cuckoo Filter")]
    public static Reply MExists(CommandContext ctx)
    {
        var cf = ctx.Db.Lookup(ctx.Arg(1)) as CuckooFilter;
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Bool(cf != null && cf.Contains(ctx.Arg(i))));
        return R.Arr(res);
    }

    [RedisCommand("cf.del", 3, "write", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Deletes an item from a Cuckoo Filter")]
    public static Reply Del(CommandContext ctx)
    {
        if (ctx.Db.Lookup(ctx.Arg(1)) is not CuckooFilter cf) return R.Err("Not found");
        bool deleted = cf.Delete(ctx.Arg(2));
        if (deleted) ctx.Db.Touch(ctx.Arg(1));
        return R.Bool(deleted);
    }

    [RedisCommand("cf.count", 3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Return the number of times an item might be in a Cuckoo Filter")]
    public static Reply Count(CommandContext ctx)
    {
        var cf = ctx.Db.Lookup(ctx.Arg(1)) as CuckooFilter;
        return R.Int(cf?.Count(ctx.Arg(2)) ?? 0);
    }

    [RedisCommand("cf.info", 2, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns information about a Cuckoo Filter")]
    public static Reply Info(CommandContext ctx)
    {
        var cf = ctx.Db.Get<CuckooFilter>(ctx.Arg(1));
        if (cf == null) return R.Err("ERR not found");
        return R.Map(
            ("Size", R.Int(cf.Size)),
            ("Number of buckets", R.Int(cf.FilterBuckets[0])),
            ("Number of filters", R.Int(cf.FilterBuckets.Count)),
            ("Number of items inserted", R.Int(cf.NumItems)),
            ("Number of items deleted", R.Int(cf.NumDeletes)),
            ("Bucket size", R.Int(cf.BucketSize)),
            ("Expansion rate", R.Int(cf.Expansion)),
            ("Max iterations", R.Int(cf.MaxIterations)));
    }

    [RedisCommand("cf.scandump", 3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Begins an incremental save of the bloom filter")]
    public static Reply ScanDump(CommandContext ctx)
    {
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var pos) || pos < 0) return R.Err("Invalid position");
        var cf = ctx.Db.Get<CuckooFilter>(ctx.Arg(1));
        if (cf == null) return R.Err("ERR not found");
        if (pos == 0) return R.Arr(R.Int(1), R.Bulk(RStr.FromBytes(cf.SaveModule())));
        return R.Arr(R.Int(0), R.EmptyBulk);
    }

    [RedisCommand("cf.loadchunk", 4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Restores a filter previously saved using SCANDUMP")]
    public static Reply LoadChunk(CommandContext ctx)
    {
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var pos) || pos == 0) return R.Err("Invalid position");
        var existing = ctx.Db.Get<CuckooFilter>(ctx.Arg(1));
        if (pos == 1)
        {
            if (existing != null) return R.Err("ERR item exists");
            CuckooFilter cf;
            try { cf = CuckooFilter.Load(RStr.ToBytes(ctx.Arg(3)), 4); }
            catch { return R.Err("Invalid header"); }
            ctx.Db.Set(ctx.Arg(1), cf);
            return R.Ok;
        }
        if (existing == null) return R.Err("ERR not found");
        if (ctx.Arg(3).Length == 0) return R.Ok;
        return R.Err("Couldn't load chunk!");
    }
}
