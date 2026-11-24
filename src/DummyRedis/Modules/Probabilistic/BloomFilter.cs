using System.Text.Json.Nodes;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Probabilistic;

/// <summary>
/// Scalable Bloom filter ("MBbloom--"). Implemented as an exact set: it never reports false positives.
/// The chain of sub-filters is only simulated (capacity / item counts) so that BF.INFO matches RedisBloom.
/// </summary>
public sealed class BloomFilter : RedisObject, IModuleValue
{
    public const string ModuleType = "MBbloom--";
    public const double ErrorTighteningRatio = 0.5;

    public HashSet<string> Items = new(StringComparer.Ordinal);
    public double ErrorRate;
    /// <summary>Growth factor (0 never used: NonScaling is used instead).</summary>
    public int Expansion;
    public bool NonScaling;
    /// <summary>Per sub-filter capacity and number of items inserted into it.</summary>
    public List<long> Capacities = new();
    public List<long> Counts = new();

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 4;

    public static BloomFilter Create(long capacity, double errorRate, int expansion, bool nonScaling)
    {
        var bf = new BloomFilter { ErrorRate = errorRate, Expansion = expansion, NonScaling = nonScaling };
        bf.Capacities.Add(capacity);
        bf.Counts.Add(0);
        return bf;
    }

    public long Capacity => Capacities.Sum();
    public long ItemCount => Counts.Sum();

    /// <summary>Bytes of a sub filter, as RedisBloom computes them (NOROUND, 64 bit hashes).</summary>
    private long FilterBytes(int index)
    {
        double err = ErrorRate * Math.Pow(ErrorTighteningRatio, index);
        double bpe = -(Math.Log(err) / (Math.Log(2) * Math.Log(2)));
        ulong bits = (ulong)(Capacities[index] * bpe);
        return (long)(bits / 8 + (bits % 8 != 0 ? 1UL : 0UL));
    }

    /// <summary>Memory usage as reported by BF.INFO "Size".</summary>
    public long Size
    {
        get
        {
            long size = 32 + 88L * Capacities.Count;
            for (int i = 0; i < Capacities.Count; i++) size += FilterBytes(i);
            return size;
        }
    }

    public bool Contains(string item) => Items.Contains(item);

    /// <summary>Adds an item. Returns 1 if added, 0 if it already existed; throws when a non scaling filter is full.</summary>
    public int Add(string item)
    {
        if (Items.Contains(item)) return 0;
        int last = Capacities.Count - 1;
        if (Counts[last] >= Capacities[last])
        {
            if (NonScaling) throw new RedisException("ERR non scaling filter is full");
            Capacities.Add(Capacities[last] * Expansion);
            Counts.Add(0);
            last++;
        }
        Items.Add(item);
        Counts[last]++;
        return 1;
    }

    public override bool IsEmpty => false;
    public override long ApproxMemory => Size;

    public override RedisObject Clone() => new BloomFilter
    {
        Items = new HashSet<string>(Items, StringComparer.Ordinal),
        ErrorRate = ErrorRate,
        Expansion = Expansion,
        NonScaling = NonScaling,
        Capacities = new List<long>(Capacities),
        Counts = new List<long>(Counts),
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Double(ErrorRate).Int(Expansion).Bool(NonScaling).Int(Capacities.Count);
        for (int i = 0; i < Capacities.Count; i++) w.Long(Capacities[i]).Long(Counts[i]);
        w.Int(Items.Count);
        foreach (var it in Items.OrderBy(x => x, StringComparer.Ordinal)) w.Str(it);
        return w.ToArray();
    }

    public static BloomFilter Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var bf = new BloomFilter { ErrorRate = r.Double(), Expansion = r.Int(), NonScaling = r.Bool() };
        int n = r.Int();
        for (int i = 0; i < n; i++) { bf.Capacities.Add(r.Long()); bf.Counts.Add(r.Long()); }
        int items = r.Int();
        for (int i = 0; i < items; i++) bf.Items.Add(r.Str());
        return bf;
    }

    public override JsonNode? ToDisplayJson() => new JsonObject
    {
        ["type"] = "bloom",
        ["capacity"] = Capacity,
        ["size"] = Size,
        ["filters"] = Capacities.Count,
        ["itemsInserted"] = ItemCount,
        ["expansionRate"] = NonScaling ? null : Expansion,
        ["errorRate"] = ErrorRate,
        ["items"] = new JsonArray(Items.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)RStr.ToUtf8(x)).ToArray()),
    };
}

public static class BloomCommands
{
    private static BloomFilter CreateDefault(CommandContext ctx)
    {
        var cfg = ctx.Server.Config;
        long cap = Math.Max(1, cfg.GetLong("bf-initial-size"));
        double err = cfg.GetDouble("bf-error-rate");
        if (err <= 0 || err >= 1) err = 0.01;
        int exp = cfg.GetInt("bf-expansion-factor");
        return BloomFilter.Create(cap, err, exp == 0 ? 2 : exp, exp == 0);
    }

    private static int ArgIndex(CommandContext ctx, string keyword, int from = 2)
    {
        for (int i = from; i < ctx.Argc; i++) if (ctx.ArgIs(i, keyword)) return i;
        return -1;
    }

    [RedisCommand("bf.reserve", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Creates a new Bloom Filter")]
    public static Reply Reserve(CommandContext ctx)
    {
        if (ctx.Argc > 7) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        if (!ModuleUtil.TryDouble(ctx.Arg(2), out var err)) return R.Err("ERR bad error rate");
        if (err <= 0 || err >= 1) return R.Err($"ERR error rate must be in the range ({ModuleUtil.F6(0)}, {ModuleUtil.F6(1)})");
        if (err > 0.25) err = 0.25;
        if (!ModuleUtil.TryLong(ctx.Arg(3), out var cap)) return R.Err("ERR bad capacity");
        if (cap < 1 || cap > (1L << 30)) return R.Err($"ERR capacity must be in the range [1, {1L << 30}]");
        long expansion = ctx.Server.Config.GetLong("bf-expansion-factor");
        int ex = ArgIndex(ctx, "EXPANSION", 4);
        bool nonScaling = ArgIndex(ctx, "NONSCALING", 4) >= 0;
        if (ex >= 0)
        {
            if (ex + 1 >= ctx.Argc) return R.Err("ERR no expansion");
            if (!ModuleUtil.TryLong(ctx.Arg(ex + 1), out expansion)) return R.Err("ERR bad expansion");
            if (nonScaling && expansion != 0) return R.Err("Nonscaling filters cannot expand");
            if (expansion < 0 || expansion > 32768) return R.Err("ERR expansion must be in the range [0, 32768]");
        }
        if (expansion == 0) { nonScaling = true; }
        var existing = ctx.Db.Get<BloomFilter>(ctx.Arg(1));
        if (existing != null) return R.Err("ERR item exists");
        ctx.Db.Set(ctx.Arg(1), BloomFilter.Create(cap, err, nonScaling ? 2 : (int)expansion, nonScaling));
        return R.Ok;
    }

    [RedisCommand("bf.add", 3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds an item to a Bloom Filter")]
    public static Reply Add(CommandContext ctx)
    {
        var bf = ctx.Db.GetOrCreate(ctx.Arg(1), () => CreateDefault(ctx));
        return R.Bool(bf.Add(ctx.Arg(2)) == 1);
    }

    [RedisCommand("bf.madd", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds one or more items to a Bloom Filter. A filter will be created if it does not exist")]
    public static Reply MAdd(CommandContext ctx)
    {
        var bf = ctx.Db.GetOrCreate(ctx.Arg(1), () => CreateDefault(ctx));
        return R.Arr(AddItems(bf, ctx, 2));
    }

    private static List<Reply> AddItems(BloomFilter bf, CommandContext ctx, int from)
    {
        var res = new List<Reply>();
        for (int i = from; i < ctx.Argc; i++)
        {
            try { res.Add(R.Bool(bf.Add(ctx.Arg(i)) == 1)); }
            catch (RedisException e) { res.Add(R.Err(e.Message)); break; }
        }
        return res;
    }

    [RedisCommand("bf.insert", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Adds one or more items to a Bloom Filter. A filter will be created if it does not exist")]
    public static Reply Insert(CommandContext ctx)
    {
        var cfg = ctx.Server.Config;
        long cap = cfg.GetLong("bf-initial-size");
        double err = cfg.GetDouble("bf-error-rate");
        long expansion = cfg.GetLong("bf-expansion-factor");
        bool noCreate = false, nonScaling = false;
        int i = 2, itemsAt = -1;
        if (!Enumerable.Range(2, ctx.Argc - 2).Any(k => ctx.ArgIs(k, "ITEMS"))) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        while (i < ctx.Argc)
        {
            var a = ctx.ArgUpper(i);
            if (a == "ITEMS") { itemsAt = i + 1; break; }
            switch (a)
            {
                case "NOCREATE": noCreate = true; i++; break;
                case "NONSCALING": nonScaling = true; i++; break;
                case "CAPACITY":
                    if (i + 1 >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
                    if (!ModuleUtil.TryLong(ctx.Arg(i + 1), out cap) || cap < 1 || cap > (1L << 30)) return R.Err("Bad capacity");
                    i += 2; break;
                case "ERROR":
                    if (i + 1 >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
                    if (!ModuleUtil.TryDouble(ctx.Arg(i + 1), out err) || err <= 0 || err >= 1) return R.Err("Bad error rate");
                    i += 2; break;
                case "EXPANSION":
                    if (i + 1 >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
                    if (!ModuleUtil.TryLong(ctx.Arg(i + 1), out expansion) || expansion < 0 || expansion > 32768) return R.Err("Bad expansion");
                    i += 2; break;
                default:
                    return R.Err("Unknown argument received");
            }
        }
        if (itemsAt < 0 || itemsAt >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var bf = ctx.Db.GetForWrite<BloomFilter>(ctx.Arg(1));
        if (bf == null)
        {
            if (noCreate) return R.Err("ERR not found");
            if (expansion == 0) nonScaling = true;
            if (err > 0.25) err = 0.25;
            bf = BloomFilter.Create(cap, err, nonScaling ? 2 : (int)expansion, nonScaling);
            ctx.Db.Set(ctx.Arg(1), bf);
        }
        return R.Arr(AddItems(bf, ctx, itemsAt));
    }

    [RedisCommand("bf.exists", 3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Checks whether an item exists in a Bloom Filter")]
    public static Reply Exists(CommandContext ctx)
    {
        var bf = ctx.Db.Lookup(ctx.Arg(1)) as BloomFilter;
        return R.Bool(bf != null && bf.Contains(ctx.Arg(2)));
    }

    [RedisCommand("bf.mexists", -3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Checks whether one or more items exist in a Bloom Filter")]
    public static Reply MExists(CommandContext ctx)
    {
        var bf = ctx.Db.Lookup(ctx.Arg(1)) as BloomFilter;
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Bool(bf != null && bf.Contains(ctx.Arg(i))));
        return R.Arr(res);
    }

    [RedisCommand("bf.card", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.4.4",
        Summary = "Returns the cardinality of a Bloom filter")]
    public static Reply Card(CommandContext ctx)
    {
        var bf = ctx.Db.Get<BloomFilter>(ctx.Arg(1));
        return R.Int(bf?.ItemCount ?? 0);
    }

    [RedisCommand("bf.info", -2, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns information about a Bloom Filter")]
    public static Reply Info(CommandContext ctx)
    {
        if (ctx.Argc > 3) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var bf = ctx.Db.Get<BloomFilter>(ctx.Arg(1));
        if (bf == null) return R.Err("ERR not found");
        Reply expansion = bf.NonScaling ? R.Null : R.Int(bf.Expansion);
        if (ctx.Argc == 3)
        {
            return ctx.ArgLower(2) switch
            {
                "capacity" => R.Map(("Capacity", R.Int(bf.Capacity))),
                "size" => R.Map(("Size", R.Int(bf.Size))),
                "filters" => R.Map(("Number of filters", R.Int(bf.Capacities.Count))),
                "items" => R.Map(("Number of items inserted", R.Int(bf.ItemCount))),
                "expansion" => R.Map(("Expansion rate", expansion)),
                _ => R.Err("Invalid information value"),
            };
        }
        return R.Map(
            ("Capacity", R.Int(bf.Capacity)),
            ("Size", R.Int(bf.Size)),
            ("Number of filters", R.Int(bf.Capacities.Count)),
            ("Number of items inserted", R.Int(bf.ItemCount)),
            ("Expansion rate", expansion));
    }

    // SCANDUMP / LOADCHUNK: the whole filter is transferred in a single chunk (iterator 1), then 0 terminates.
    [RedisCommand("bf.scandump", 3, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Begins an incremental save of the bloom filter")]
    public static Reply ScanDump(CommandContext ctx)
    {
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var iter)) return R.Err("Second argument must be numeric");
        var bf = ctx.Db.Get<BloomFilter>(ctx.Arg(1));
        if (bf == null) return R.Err("ERR not found");
        if (iter == 0) return R.Arr(R.Int(1), R.Bulk(RStr.FromBytes(bf.SaveModule())));
        return R.Arr(R.Int(0), R.EmptyBulk);
    }

    [RedisCommand("bf.loadchunk", 4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Restores a filter previously saved using SCANDUMP")]
    public static Reply LoadChunk(CommandContext ctx)
    {
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var iter)) return R.Err("ERR Second argument must be numeric");
        var existing = ctx.Db.Get<BloomFilter>(ctx.Arg(1));
        if (iter != 1)
        {
            if (existing == null) return R.Err("ERR not found");
            if (ctx.Arg(3).Length == 0) return R.Ok;
            return R.Err("ERR received bad data");
        }
        BloomFilter bf;
        try { bf = BloomFilter.Load(RStr.ToBytes(ctx.Arg(3)), 4); }
        catch { return R.Err("ERR received bad data"); }
        ctx.Db.Set(ctx.Arg(1), bf);
        return R.Ok;
    }
}
