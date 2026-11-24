using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Modules.VectorSet;

/// <summary>Vector set commands (VADD, VSIM, ...). Brute-force cosine similarity.</summary>
public static class VectorSetCommands
{
    private const string InvalidVector = "ERR invalid vector specification";

    /// <summary>Parses FP32 blob / VALUES n v1..vn at args[i]. Advances i past the vector.</summary>
    private static float[] ParseVector(CommandContext ctx, ref int i)
    {
        if (i >= ctx.Argc) throw new RedisException(InvalidVector);
        if (ctx.ArgIs(i, "FP32"))
        {
            if (i + 1 >= ctx.Argc) throw new RedisException(InvalidVector);
            var blob = RStr.ToBytes(ctx.Arg(i + 1));
            if (blob.Length < 4 || blob.Length % 4 != 0) throw new RedisException(InvalidVector);
            var v = new float[blob.Length / 4];
            for (int k = 0; k < v.Length; k++) v[k] = BitConverter.ToSingle(blob, k * 4);
            i += 2;
            return v;
        }
        if (ctx.ArgIs(i, "VALUES"))
        {
            if (i + 1 >= ctx.Argc || !RStr.TryParseLong(ctx.Arg(i + 1), out var n) || n < 1 || n > 65536 || i + 2 + n > ctx.Argc)
                throw new RedisException(InvalidVector);
            var v = new float[n];
            for (int k = 0; k < n; k++)
            {
                if (!RStr.TryParseDouble(ctx.Arg(i + 2 + k), out var d)) throw new RedisException(InvalidVector);
                v[k] = (float)d;
            }
            i += 2 + (int)n;
            return v;
        }
        throw new RedisException(InvalidVector);
    }

    private static VectorSetObject? Get(CommandContext ctx, string key) => ctx.Db.Get<VectorSetObject>(key);

    // ------------------------------------------------------------------ VADD

    [RedisCommand("vadd", -5, "write denyoom", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Add one or more elements to a vector set, or update its vector if it already exists")]
    public static Reply VAdd(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        int i = 2;
        int reduce = 0;
        if (ctx.ArgIs(i, "REDUCE"))
        {
            if (i + 1 >= ctx.Argc || !RStr.TryParseLong(ctx.Arg(i + 1), out var rd) || rd <= 0 || rd > int.MaxValue)
                return R.Err(InvalidVector);
            reduce = (int)rd;
            i += 2;
        }
        var vec = ParseVector(ctx, ref i);
        if (reduce > vec.Length) return R.Err(InvalidVector);
        if (i >= ctx.Argc) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var element = ctx.Arg(i++);
        string? quant = null, setAttr = null;
        int? m = null;
        for (; i < ctx.Argc; i++)
        {
            var a = ctx.ArgUpper(i);
            switch (a)
            {
                case "CAS": break;
                case "NOQUANT": quant = "f32"; break;
                case "Q8": quant = "int8"; break;
                case "BIN": quant = "bin"; break;
                case "EF":
                    if (i + 1 >= ctx.Argc || !RStr.TryParseLong(ctx.Arg(i + 1), out var ef) || ef < 1 || ef > 1000000) return R.Err("ERR invalid EF");
                    i++;
                    break;
                case "M":
                    if (i + 1 >= ctx.Argc || !RStr.TryParseLong(ctx.Arg(i + 1), out var mv) || mv < 4 || mv > 4096) return R.Err("ERR invalid M");
                    m = (int)mv;
                    i++;
                    break;
                case "SETATTR":
                    if (i + 1 >= ctx.Argc) return R.Err("ERR invalid option after element");
                    setAttr = ctx.Arg(++i);
                    break;
                default:
                    return R.Err("ERR invalid option after element");
            }
        }

        var vs = Get(ctx, key);
        if (vs != null)
        {
            if (quant != null && quant != vs.Quant) return R.Err("ERR asked quantization mismatch with existing vector set");
            if (m != null && m != vs.M) return R.Err("ERR asked M value mismatch with existing vector set");
            if (reduce > 0)
            {
                if (vs.Projection == null) return R.Err("ERR cannot add projection to existing set without projection");
                if (reduce != vs.Dim) return R.Err("ERR projection dimension mismatch with existing set");
            }
            if (vs.Projection != null)
            {
                if (vec.Length != vs.InputDim)
                    return R.Err($"ERR Input dimension mismatch for projection - got {vec.Length} but projection expects {vs.InputDim}");
            }
            else if (vec.Length != vs.Dim)
                return R.Err($"ERR Vector dimension mismatch - got {vec.Length} but set has {vs.Dim}");
            ctx.Db.Touch(key);
        }
        else
        {
            vs = new VectorSetObject { Quant = quant ?? "int8", M = m ?? 16 };
            if (reduce > 0)
            {
                vs.Dim = reduce;
                vs.InputDim = vec.Length;
                vs.Projection = VectorSetObject.MakeProjection(vec.Length, reduce);
            }
            else vs.Dim = vec.Length;
            ctx.Db.Set(key, vs);
        }

        var node = vs.MakeNode(vs.Project(vec));
        bool added;
        if (vs.Nodes.TryGetValue(element, out var old))
        {
            node.Uid = old.Uid;
            node.Attributes = old.Attributes;
            added = false;
        }
        else
        {
            node.Uid = ++vs.MaxNodeUid;
            added = true;
        }
        if (setAttr != null) node.Attributes = setAttr.Length == 0 ? null : setAttr;
        vs.Nodes[element] = node;
        return R.Bool(added);
    }

    [RedisCommand("vrem", 3, "write", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Remove an element from a vector set")]
    public static Reply VRem(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null || !vs.Nodes.Remove(ctx.Arg(2))) return R.Bool(false);
        ctx.Db.Touch(ctx.Arg(1));
        ctx.Db.RemoveIfEmpty(ctx.Arg(1));
        return R.Bool(true);
    }

    // ------------------------------------------------------------------ VSIM

    [RedisCommand("vsim", -4, "readonly", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return elements by vector similarity")]
    public static Reply VSim(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        int i = 2;
        float[]? query = null;
        string? queryEle = null;
        if (ctx.ArgIs(i, "ELE"))
        {
            if (i + 1 >= ctx.Argc) return R.Err(InvalidVector);
            queryEle = ctx.Arg(i + 1);
            i += 2;
        }
        else query = ParseVector(ctx, ref i);

        bool withScores = false, withAttribs = false;
        long count = 10;
        double epsilon = 2.0;
        FilterExpression? filter = null;
        for (; i < ctx.Argc; i++)
        {
            var a = ctx.ArgUpper(i);
            bool hasNext = i + 1 < ctx.Argc;
            switch (a)
            {
                case "WITHSCORES": withScores = true; break;
                case "WITHATTRIBS": withAttribs = true; break;
                case "TRUTH": case "NOTHREAD": break;
                case "COUNT":
                    if (!hasNext || !RStr.TryParseLong(ctx.Arg(i + 1), out count) || count <= 0) return R.Err("ERR invalid COUNT");
                    i++;
                    break;
                case "EPSILON":
                    if (!hasNext || !RStr.TryParseDouble(ctx.Arg(i + 1), out epsilon) || epsilon <= 0) return R.Err("ERR invalid EPSILON");
                    i++;
                    break;
                case "EF":
                    if (!hasNext || !RStr.TryParseLong(ctx.Arg(i + 1), out var ef) || ef < 1 || ef > 1000000) return R.Err("ERR invalid EF");
                    i++;
                    break;
                case "FILTER-EF":
                    if (!hasNext || !RStr.TryParseLong(ctx.Arg(i + 1), out var fef) || fef <= 0) return R.Err("ERR invalid FILTER-EF");
                    i++;
                    break;
                case "FILTER":
                    if (!hasNext) return R.Err("ERR syntax error in VSIM command");
                    filter = FilterExpression.Compile(ctx.Arg(++i));
                    break;
                default:
                    return R.Err("ERR syntax error in VSIM command");
            }
        }
        if (vs == null) return R.EmptyArray;

        float[] target;
        if (queryEle != null)
        {
            if (!vs.Nodes.TryGetValue(queryEle, out var qn)) return R.Err("ERR element not found in set");
            target = qn.Unit;
        }
        else
        {
            if (vs.Projection != null)
            {
                if (query!.Length != vs.InputDim)
                    return R.Err($"ERR Input dimension mismatch for projection - got {query.Length} but projection expects {vs.InputDim}");
            }
            else if (query!.Length != vs.Dim)
                return R.Err($"ERR Vector dimension mismatch - got {query.Length} but set has {vs.Dim}");
            target = vs.MakeNode(vs.Project(query)).Unit;
        }

        var results = vs.Nodes
            .Where(kv => filter == null || filter.Matches(kv.Value.Attributes))
            .Select(kv => (name: kv.Key, node: kv.Value, score: VectorSetObject.Similarity(target, kv.Value.Unit)))
            .Where(x => 1.0 - x.score <= epsilon)
            .OrderByDescending(x => x.score).ThenBy(x => x.name, StringComparer.Ordinal)
            .Take((int)Math.Min(count, int.MaxValue))
            .ToList();

        Reply Attr(VectorSetObject.Node n) => n.Attributes == null ? R.Null : R.Bulk(n.Attributes);
        if (ctx.Client.Protocol >= 3 && (withScores || withAttribs))
        {
            return R.Map(results.Select(x => new KeyValuePair<Reply, Reply>(R.Bulk(x.name),
                withScores && withAttribs ? R.Arr(R.Dbl(x.score), Attr(x.node)) : withScores ? R.Dbl(x.score) : Attr(x.node))));
        }
        var flat = new List<Reply>();
        foreach (var x in results)
        {
            flat.Add(R.Bulk(x.name));
            if (withScores) flat.Add(R.Dbl(x.score));
            if (withAttribs) flat.Add(Attr(x.node));
        }
        return R.Arr(flat);
    }

    // ------------------------------------------------------------------ introspection

    [RedisCommand("vdim", 2, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return the dimension of vectors in the vector set")]
    public static Reply VDim(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        return vs == null ? R.Err("ERR key does not exist") : R.Int(vs.Dim);
    }

    [RedisCommand("vcard", 2, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return the number of elements in a vector set")]
    public static Reply VCard(CommandContext ctx) => R.Int(Get(ctx, ctx.Arg(1))?.Nodes.Count ?? 0);

    [RedisCommand("vemb", -3, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return the vector associated with an element")]
    public static Reply VEmb(CommandContext ctx)
    {
        if (ctx.Argc > 4) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        bool raw = false;
        if (ctx.Argc == 4)
        {
            if (!ctx.ArgIs(3, "RAW")) return R.Err("ERR invalid option");
            raw = true;
        }
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null || !vs.Nodes.TryGetValue(ctx.Arg(2), out var n)) return R.Null;
        if (!raw) return R.Arr(vs.Embedding(n).Select(x => R.Dbl(x)));
        byte[] blob;
        switch (vs.Quant)
        {
            case "int8":
                blob = vs.Q8Bytes(n).Select(b => (byte)b).ToArray();
                return R.Arr(R.Simple("int8"), R.Bulk(RStr.FromBytes(blob)), R.Dbl(n.Norm), R.Dbl(n.Range));
            case "bin":
                blob = new byte[(n.Unit.Length + 7) / 8];
                for (int k = 0; k < n.Unit.Length; k++) if (n.Unit[k] > 0) blob[k / 8] |= (byte)(1 << (k % 8));
                return R.Arr(R.Simple("bin"), R.Bulk(RStr.FromBytes(blob)), R.Dbl(n.Norm));
            default:
                blob = new byte[n.Unit.Length * 4];
                for (int k = 0; k < n.Unit.Length; k++) BitConverter.GetBytes(n.Unit[k]).CopyTo(blob, k * 4);
                return R.Arr(R.Simple("f32"), R.Bulk(RStr.FromBytes(blob)), R.Dbl(n.Norm));
        }
    }

    [RedisCommand("vgetattr", 3, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Retrieve the JSON attributes of elements")]
    public static Reply VGetAttr(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null || !vs.Nodes.TryGetValue(ctx.Arg(2), out var n) || n.Attributes == null) return R.Null;
        return R.Bulk(n.Attributes);
    }

    [RedisCommand("vsetattr", 4, "write fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Associate or remove the JSON attributes of elements")]
    public static Reply VSetAttr(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null || !vs.Nodes.TryGetValue(ctx.Arg(2), out var n)) return R.Int(0);
        n.Attributes = ctx.Arg(3).Length == 0 ? null : ctx.Arg(3);
        ctx.Db.Touch(ctx.Arg(1));
        return R.Int(1);
    }

    [RedisCommand("vinfo", 2, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return information about a vector set")]
    public static Reply VInfo(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null) return R.NilArray;
        return R.Map(
            (R.Simple("quant-type"), R.Simple(vs.Quant)),
            (R.Simple("hnsw-m"), R.Int(vs.M)),
            (R.Simple("vector-dim"), R.Int(vs.Dim)),
            (R.Simple("projection-input-dim"), R.Int(vs.InputDim)),
            (R.Simple("size"), R.Int(vs.Nodes.Count)),
            (R.Simple("max-level"), R.Int(0)),
            (R.Simple("attributes-count"), R.Int(vs.Nodes.Values.Count(n => n.Attributes != null))),
            (R.Simple("vset-uid"), R.Int(vs.Uid)),
            (R.Simple("hnsw-max-node-uid"), R.Int(vs.MaxNodeUid)));
    }

    /// <summary>
    /// There is no real HNSW graph: a single level is reported whose "neighbours" are the M*2 most similar elements.
    /// </summary>
    [RedisCommand("vlinks", -3, "readonly fast", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return the neighbors of an element at each layer in the HNSW graph")]
    public static Reply VLinks(CommandContext ctx)
    {
        if (ctx.Argc > 4 || (ctx.Argc == 4 && !ctx.ArgIs(3, "WITHSCORES"))) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        bool withScores = ctx.Argc == 4;
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null || !vs.Nodes.TryGetValue(ctx.Arg(2), out var node)) return R.Null;
        var neigh = vs.Nodes.Where(kv => kv.Value != node)
            .Select(kv => (name: kv.Key, score: VectorSetObject.Similarity(node.Unit, kv.Value.Unit)))
            .OrderByDescending(x => x.score).ThenBy(x => x.name, StringComparer.Ordinal)
            .Take(vs.M * 2).ToList();
        Reply level = withScores
            ? R.Map(neigh.Select(x => new KeyValuePair<Reply, Reply>(R.Bulk(x.name), R.Dbl(x.score))))
            : R.BulkArr(neigh.Select(x => x.name));
        return R.Arr(level);
    }

    [RedisCommand("vrandmember", -2, "readonly", 1, 1, 1, Group = "module", Since = "8.0.0",
        Summary = "Return one or multiple random members from a vector set")]
    public static Reply VRandMember(CommandContext ctx)
    {
        if (ctx.Argc > 3) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var vs = Get(ctx, ctx.Arg(1));
        if (ctx.Argc == 2)
        {
            if (vs == null || vs.Nodes.Count == 0) return R.Nil;
            return R.Bulk(vs.Nodes.Keys.ElementAt(Random.Shared.Next(vs.Nodes.Count)));
        }
        if (!RStr.TryParseLong(ctx.Arg(2), out var count)) return R.Err("ERR COUNT value is not an integer");
        if (count == long.MinValue) return R.Err("ERR COUNT value is out of range");
        if (vs == null || count == 0) return R.EmptyArray;
        var keys = vs.Nodes.Keys.ToList();
        if (count > 0)
            return R.BulkArr(keys.OrderBy(_ => Random.Shared.Next()).Take((int)Math.Min(count, keys.Count)));
        var res = new List<string>();
        for (long k = 0; k < -count; k++) res.Add(keys[Random.Shared.Next(keys.Count)]);
        return R.BulkArr(res);
    }

    [RedisCommand("vismember", 3, "readonly", 1, 1, 1, Group = "module", Since = "8.2.0",
        Summary = "Check if an element exists in a vector set")]
    public static Reply VIsMember(CommandContext ctx)
    {
        var vs = Get(ctx, ctx.Arg(1));
        return R.Bool(vs != null && vs.Nodes.ContainsKey(ctx.Arg(2)));
    }

    [RedisCommand("vrange", -4, "readonly", 1, 1, 1, Group = "module", Since = "8.4.0",
        Summary = "Return elements in a lexicographical range")]
    public static Reply VRange(CommandContext ctx)
    {
        if (ctx.Argc > 5) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        long count = -1;
        if (ctx.Argc == 5 && !RStr.TryParseLong(ctx.Arg(4), out count)) return R.Err("ERR invalid COUNT value");
        string s = ctx.Arg(2), e = ctx.Arg(3);
        if (s == "+" || e == "-") return R.Err("ERR '-' can only be used as first argument, '+' only as second");
        if (s != "-" && (s.Length == 0 || (s[0] != '[' && s[0] != '('))) return R.Err("ERR invalid start range format");
        if (e != "+" && (e.Length == 0 || (e[0] != '[' && e[0] != '('))) return R.Err("ERR invalid end range format");
        var vs = Get(ctx, ctx.Arg(1));
        if (vs == null) return R.EmptyArray;
        IEnumerable<string> q = vs.Nodes.Keys.OrderBy(k => k, StringComparer.Ordinal);
        if (s != "-")
        {
            var v = s[1..];
            bool incl = s[0] == '[';
            q = q.Where(k => { int c = string.CompareOrdinal(k, v); return incl ? c >= 0 : c > 0; });
        }
        if (e != "+")
        {
            var v = e[1..];
            bool incl = e[0] == '[';
            q = q.Where(k => { int c = string.CompareOrdinal(k, v); return incl ? c <= 0 : c < 0; });
        }
        if (count >= 0) q = q.Take((int)Math.Min(count, int.MaxValue));
        return R.BulkArr(q);
    }
}
