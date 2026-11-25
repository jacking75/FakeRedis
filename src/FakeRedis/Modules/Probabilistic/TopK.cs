using System.Text.Json.Nodes;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Modules.Probabilistic;

/// <summary>
/// Top-K ("TopK-TYPE"). Counts every item exactly; the "heap" is the list of the K items with the highest counts.
/// An item enters a full heap only when its count becomes strictly greater than the smallest count in the heap,
/// in which case the smallest item is expelled (and returned by TOPK.ADD / TOPK.INCRBY).
/// </summary>
public sealed class TopK : RedisObject, IModuleValue
{
    public const string ModuleType = "TopK-TYPE";

    public long K, Width = 8, Depth = 7;
    public double Decay = 0.9;
    public Dictionary<string, long> Counts = new(StringComparer.Ordinal);
    /// <summary>Items currently in the heap, in insertion order.</summary>
    public List<string> Heap = new();

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 1;
    public override long ApproxMemory => 64 + Width * Depth * 8 + K * 24;

    /// <summary>Increments an item; returns the expelled item (or null).</summary>
    public string? Increment(string item, long by)
    {
        long c = Counts.GetValueOrDefault(item) + by;
        if (c > 0) Counts[item] = c;
        if (c <= 0 || Heap.Contains(item)) return null;
        if (Heap.Count < K) { Heap.Add(item); return null; }
        string min = Heap[0];
        foreach (var h in Heap) if (Counts.GetValueOrDefault(h) < Counts.GetValueOrDefault(min)) min = h;
        if (c > Counts.GetValueOrDefault(min))
        {
            Heap.Remove(min);
            Heap.Add(item);
            return min;
        }
        return null;
    }

    public List<string> Sorted()
    {
        var order = Heap.Select((x, i) => (x, i)).ToList();
        return order.OrderByDescending(p => Counts.GetValueOrDefault(p.x)).ThenBy(p => p.i).Select(p => p.x).ToList();
    }

    public override RedisObject Clone() => new TopK
    {
        K = K, Width = Width, Depth = Depth, Decay = Decay,
        Counts = new Dictionary<string, long>(Counts, StringComparer.Ordinal),
        Heap = new List<string>(Heap),
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Long(K).Long(Width).Long(Depth).Double(Decay).Int(Counts.Count);
        foreach (var kv in Counts.OrderBy(x => x.Key, StringComparer.Ordinal)) w.Str(kv.Key).Long(kv.Value);
        w.Int(Heap.Count);
        foreach (var h in Heap) w.Str(h);
        return w.ToArray();
    }

    public static TopK Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var t = new TopK { K = r.Long(), Width = r.Long(), Depth = r.Long(), Decay = r.Double() };
        int n = r.Int();
        for (int i = 0; i < n; i++) { var k = r.Str(); t.Counts[k] = r.Long(); }
        n = r.Int();
        for (int i = 0; i < n; i++) t.Heap.Add(r.Str());
        return t;
    }

    public override JsonNode? ToDisplayJson()
    {
        var top = new JsonArray();
        foreach (var item in Sorted())
            top.Add((JsonNode)new JsonObject { ["item"] = RStr.ToUtf8(item), ["count"] = Counts.GetValueOrDefault(item) });
        return new JsonObject { ["type"] = "topk", ["k"] = K, ["width"] = Width, ["depth"] = Depth, ["decay"] = Decay, ["top"] = top };
    }
}

public static class TopKCommands
{
    private static TopK GetTopK(CommandContext ctx, string key, bool write = false)
        => (write ? ctx.Db.GetForWrite<TopK>(key) : ctx.Db.Get<TopK>(key)) ?? throw new RedisException("TopK: key does not exist");

    [RedisCommand("topk.reserve", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Initializes a TopK with specified parameters")]
    public static Reply Reserve(CommandContext ctx)
    {
        if (ctx.Argc != 3 && ctx.Argc != 6) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        if (ctx.Db.Get<TopK>(ctx.Arg(1)) != null) return R.Err("TopK: key already exists");
        if (!ModuleUtil.TryLong(ctx.Arg(2), out var k) || k < 1 || k > uint.MaxValue) return R.Err("TopK: invalid k");
        long width = 8, depth = 7;
        double decay = 0.9;
        if (ctx.Argc == 6)
        {
            if (!ModuleUtil.TryLong(ctx.Arg(3), out width) || width < 1 || width > uint.MaxValue) return R.Err("TopK: invalid width");
            if (!ModuleUtil.TryLong(ctx.Arg(4), out depth) || depth < 1 || depth > uint.MaxValue) return R.Err("TopK: invalid depth");
            if (!ModuleUtil.TryDouble(ctx.Arg(5), out decay) || decay <= 0 || decay > 1) return R.Err("TopK: invalid decay value. must be '<= 1' & '> 0'");
        }
        ctx.Db.Set(ctx.Arg(1), new TopK { K = k, Width = width, Depth = depth, Decay = decay });
        return R.Ok;
    }

    [RedisCommand("topk.add", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Increases the count of one or more items by increment")]
    public static Reply Add(CommandContext ctx)
    {
        var t = GetTopK(ctx, ctx.Arg(1), true);
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Bulk(t.Increment(ctx.Arg(i), 1)));
        return R.Arr(res);
    }

    [RedisCommand("topk.incrby", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Increases the count of one or more items by increment")]
    public static Reply IncrBy(CommandContext ctx)
    {
        if (ctx.Argc % 2 != 0) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var t = GetTopK(ctx, ctx.Arg(1), true);
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i += 2)
        {
            if (!ModuleUtil.TryLong(ctx.Arg(i + 1), out var inc) || inc < 0 || inc > 100000)
            {
                if (res.Count == 0)
                    return R.Err("TopK: increment must be an integer greater or equal to 0" + new string(' ', 28) + "and smaller or equal to 100,000");
                break;
            }
            res.Add(R.Bulk(t.Increment(ctx.Arg(i), inc)));
        }
        return R.Arr(res);
    }

    [RedisCommand("topk.query", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Checks whether one or more items are one of Top-K items")]
    public static Reply Query(CommandContext ctx)
    {
        var t = GetTopK(ctx, ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Bool(t.Heap.Contains(ctx.Arg(i))));
        return R.Arr(res);
    }

    [RedisCommand("topk.count", -3, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Return the count for one or more items are in a sketch")]
    public static Reply Count(CommandContext ctx)
    {
        var t = GetTopK(ctx, ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Int(t.Counts.GetValueOrDefault(ctx.Arg(i))));
        return R.Arr(res);
    }

    [RedisCommand("topk.list", -2, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Return the full list of items in Top-K list")]
    public static Reply List(CommandContext ctx)
    {
        if (ctx.Argc > 3) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var t = GetTopK(ctx, ctx.Arg(1));
        bool withCount = false;
        if (ctx.Argc == 3)
        {
            var a = ctx.ArgUpper(2);
            if (a.Length == 0 || !"WITHCOUNT".StartsWith(a, StringComparison.Ordinal)) return R.Err("WITHCOUNT keyword expected");
            withCount = true;
        }
        var res = new List<Reply>();
        foreach (var item in t.Sorted())
        {
            long c = t.Counts.GetValueOrDefault(item);
            if (c == 0) break;
            res.Add(R.Bulk(item));
            if (withCount) res.Add(R.Int(c));
        }
        return R.Arr(res);
    }

    [RedisCommand("topk.info", 2, "readonly", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Returns information about a sketch")]
    public static Reply Info(CommandContext ctx)
    {
        var t = GetTopK(ctx, ctx.Arg(1));
        return R.Map(("k", R.Int(t.K)), ("width", R.Int(t.Width)), ("depth", R.Int(t.Depth)), ("decay", R.Dbl(t.Decay)));
    }
}
