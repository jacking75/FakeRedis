using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Json;

/// <summary>RedisJSON commands (JSON.*). Legacy paths (".a") reply with single values, JSONPath ("$..") with arrays.</summary>
public static class JsonCommands
{
    public const string NoKey = "ERR could not perform this operation on a key that doesn't exist";
    public const string NotRoot = "ERR new objects must be created at the root";

    // ------------------------------------------------------------------ helpers

    public static JsonPath ParsePath(string bin)
    {
        try { return JsonPath.Parse(RStr.ToUtf8(bin)); }
        catch (JsonPathException e) { throw new RedisException("ERR " + RStr.FromUtf8(e.Message)); }
    }

    public static JNode ParseJson(string bin)
    {
        try { return JsonParser.Parse(RStr.ToUtf8(bin)); }
        catch (JsonParseException e) { throw new RedisException("ERR " + e.Message); }
    }

    /// <summary>Serializes to a binary (UTF-8) string.</summary>
    public static string Ser(JNode n, string indent = "", string newline = "", string space = "")
        => RStr.FromUtf8(n.ToJson(indent, newline, space));

    private static string PathMissing(JsonPath p) => $"ERR Path '{RStr.FromUtf8(p.Original)}' does not exist";
    private static string PathMissingOr(JsonPath p, string or) => $"ERR Path '{RStr.FromUtf8(p.Original)}' does not exist or {or}";

    private static void Changed(CommandContext ctx, string key, string evt)
    {
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Module, evt, key);
    }

    /// <summary>Replaces the value at a match (root when Parent is null).</summary>
    private static void Replace(RJson doc, JMatch m, JNode value)
    {
        switch (m.Parent)
        {
            case null: doc.Root = value; break;
            case JObject o: o.Set(m.Key!, value); break;
            case JArray a:
                int i = a.Items.FindIndex(x => ReferenceEquals(x, m.Value));
                if (i >= 0) a.Items[i] = value;
                break;
        }
    }

    private static bool Remove(JMatch m)
    {
        switch (m.Parent)
        {
            case JObject o:
                int k = o.Props.FindIndex(kv => ReferenceEquals(kv.Value, m.Value));
                if (k < 0) return false;
                o.Props.RemoveAt(k);
                return true;
            case JArray a:
                int i = a.Items.FindIndex(x => ReferenceEquals(x, m.Value));
                if (i < 0) return false;
                a.Items.RemoveAt(i);
                return true;
        }
        return false;
    }

    public static long MemoryOf(JNode n) => n switch
    {
        JObject o => 48 + o.Props.Sum(kv => 16 + kv.Key.Length + MemoryOf(kv.Value)),
        JArray a => 32 + a.Items.Sum(MemoryOf),
        JString s => 16 + System.Text.Encoding.UTF8.GetByteCount(s.Value),
        _ => 8,
    };

    private static JArray Wrap(IEnumerable<JNode> nodes)
    {
        var a = new JArray();
        a.Items.AddRange(nodes);
        return a;
    }

    private static bool IsResp3(CommandContext ctx) => ctx.Client.Protocol >= 3;

    /// <summary>
    /// Sets value at path. Returns false when nothing was set (NX/XX condition or unreachable path).
    /// </summary>
    private static bool SetAt(CommandContext ctx, string key, JsonPath path, JNode value, bool nx, bool xx)
    {
        var obj = ctx.Db.Lookup(key);
        if (obj != null && obj is not RJson) throw new RedisException(Errors.WrongType);
        var doc = (RJson?)obj;
        if (doc == null)
        {
            if (!path.IsRoot) throw new RedisException(NotRoot);
            if (xx) return false;
            ctx.Db.Set(key, new RJson(value));
            return true;
        }
        var matches = path.Evaluate(doc.Root);
        if (matches.Count > 0)
        {
            if (nx) return false;
            bool first = true;
            foreach (var m in matches)
            {
                Replace(doc, m, first ? value : value.DeepClone());
                first = false;
            }
            return true;
        }
        if (xx) return false;
        if (!path.TrySplitLastKey(out var parentSegs, out var newKey)) return false;
        var parents = JsonPath.EvaluateSegments(parentSegs, doc.Root).Where(p => p.Value is JObject).ToList();
        if (parents.Count == 0) return false;
        bool f = true;
        foreach (var p in parents)
        {
            ((JObject)p.Value).Set(newKey, f ? value : value.DeepClone());
            f = false;
        }
        return true;
    }

    // ------------------------------------------------------------------ JSON.SET / GET / MGET / MSET / MERGE

    [RedisCommand("json.set", -4, "write denyoom module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Sets or updates the JSON value at a path")]
    public static Reply Set(CommandContext ctx)
    {
        string key = ctx.Arg(1);
        var path = ParsePath(ctx.Arg(2));
        var value = ParseJson(ctx.Arg(3));
        bool nx = false, xx = false;
        for (int i = 4; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "NX") && !xx) nx = true;
            else if (ctx.ArgIs(i, "XX") && !nx) xx = true;
            else throw new RedisException(Errors.Syntax);
        }
        if (!SetAt(ctx, key, path, value, nx, xx)) return R.Nil;
        Changed(ctx, key, "json.set");
        return R.Ok;
    }

    [RedisCommand("json.get", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Gets the value at one or more paths in JSON serialized form")]
    public static Reply Get(CommandContext ctx)
    {
        string indent = "", newline = "", space = "";
        var paths = new List<JsonPath>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (i + 1 < ctx.Argc && ctx.ArgIs(i, "INDENT")) { indent = RStr.ToUtf8(ctx.Arg(++i)); continue; }
            if (i + 1 < ctx.Argc && ctx.ArgIs(i, "NEWLINE")) { newline = RStr.ToUtf8(ctx.Arg(++i)); continue; }
            if (i + 1 < ctx.Argc && ctx.ArgIs(i, "SPACE")) { space = RStr.ToUtf8(ctx.Arg(++i)); continue; }
            if (ctx.ArgIs(i, "NOESCAPE")) continue;
            paths.Add(ParsePath(ctx.Arg(i)));
        }
        var doc = ctx.Db.Get<RJson>(ctx.Arg(1));
        if (doc == null) return R.Nil;
        if (paths.Count == 0) paths.Add(JsonPath.Parse("."));
        if (paths.Count == 1)
        {
            var p = paths[0];
            var matches = p.Evaluate(doc.Root);
            if (p.IsLegacy)
            {
                if (matches.Count == 0) throw new RedisException(PathMissing(p));
                return R.Bulk(Ser(matches[0].Value, indent, newline, space));
            }
            return R.Bulk(Ser(Wrap(matches.Select(m => m.Value)), indent, newline, space));
        }
        bool anyNew = paths.Any(p => !p.IsLegacy);
        var result = new JObject();
        foreach (var p in paths)
        {
            var matches = p.Evaluate(doc.Root);
            if (anyNew) result.Set(p.Original, Wrap(matches.Select(m => m.Value)));
            else
            {
                if (matches.Count == 0) throw new RedisException(PathMissing(p));
                result.Set(p.Original, matches[0].Value);
            }
        }
        return R.Bulk(Ser(result, indent, newline, space));
    }

    [RedisCommand("json.mget", -3, "readonly module", 1, -2, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the values at a path from one or more keys")]
    public static Reply MGet(CommandContext ctx)
    {
        var path = ParsePath(ctx.Arg(ctx.Argc - 1));
        var res = new List<Reply>();
        for (int i = 1; i < ctx.Argc - 1; i++)
        {
            if (ctx.Db.Lookup(ctx.Arg(i)) is not RJson doc) { res.Add(R.Nil); continue; }
            var matches = path.Evaluate(doc.Root);
            if (path.IsLegacy) res.Add(matches.Count == 0 ? R.Nil : R.Bulk(Ser(matches[0].Value)));
            else res.Add(R.Bulk(Ser(Wrap(matches.Select(m => m.Value)))));
        }
        return R.Arr(res);
    }

    [RedisCommand("json.mset", -4, "write denyoom module", 1, -1, 3, Group = "module", Since = "2.6.0",
        Summary = "Sets or updates the JSON value of one or more keys")]
    public static Reply MSet(CommandContext ctx)
    {
        if ((ctx.Argc - 1) % 3 != 0) throw new RedisException(Errors.WrongArgs("json.mset"));
        var items = new List<(string key, JsonPath path, JNode value)>();
        for (int i = 1; i < ctx.Argc; i += 3)
        {
            var path = ParsePath(ctx.Arg(i + 1));
            var value = ParseJson(ctx.Arg(i + 2));
            var existing = ctx.Db.Peek(ctx.Arg(i));
            if (existing != null && existing is not RJson) throw new RedisException(Errors.WrongType);
            if (existing == null && !path.IsRoot && !items.Any(x => x.key == ctx.Arg(i))) throw new RedisException(NotRoot);
            items.Add((ctx.Arg(i), path, value));
        }
        foreach (var (key, path, value) in items)
        {
            if (SetAt(ctx, key, path, value, false, false)) Changed(ctx, key, "json.set");
        }
        return R.Ok;
    }

    private static JNode MergePatch(JNode? target, JNode patch)
    {
        if (patch is not JObject po) return patch.DeepClone();
        var t = target as JObject ?? new JObject();
        foreach (var kv in po.Props)
        {
            if (kv.Value is JNull) t.Remove(kv.Key);
            else t.Set(kv.Key, MergePatch(t.Get(kv.Key), kv.Value));
        }
        return t;
    }

    [RedisCommand("json.merge", 4, "write denyoom module", 1, 1, 1, Group = "module", Since = "2.6.0",
        Summary = "Merges a given JSON value into matching paths (RFC 7396)")]
    public static Reply Merge(CommandContext ctx)
    {
        string key = ctx.Arg(1);
        var path = ParsePath(ctx.Arg(2));
        var patch = ParseJson(ctx.Arg(3));
        var obj = ctx.Db.Lookup(key);
        if (obj != null && obj is not RJson) throw new RedisException(Errors.WrongType);
        var doc = (RJson?)obj;
        if (doc == null)
        {
            if (!path.IsRoot) throw new RedisException(NotRoot);
            ctx.Db.Set(key, new RJson(MergePatch(null, patch)));
            ctx.Notify(NotifyFlags.Module, "json.merge", key);
            return R.Ok;
        }
        var matches = path.Evaluate(doc.Root);
        if (matches.Count == 0)
        {
            if (patch is JNull || !path.TrySplitLastKey(out var parentSegs, out var newKey)) return R.Ok;
            foreach (var p in JsonPath.EvaluateSegments(parentSegs, doc.Root))
                if (p.Value is JObject po) po.Set(newKey, MergePatch(null, patch));
            Changed(ctx, key, "json.merge");
            return R.Ok;
        }
        foreach (var m in matches)
        {
            if (patch is JNull && m.Parent != null) Remove(m);
            else Replace(doc, m, MergePatch(m.Value, patch));
        }
        Changed(ctx, key, "json.merge");
        return R.Ok;
    }

    // ------------------------------------------------------------------ JSON.DEL / FORGET / TYPE / CLEAR / TOGGLE

    [RedisCommand("json.del", -2, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Deletes a value")]
    [RedisCommand("json.forget", -2, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Deletes a value")]
    public static Reply Del(CommandContext ctx)
    {
        string key = ctx.Arg(1);
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        var doc = ctx.Db.Get<RJson>(key);
        if (doc == null) return R.Zero;
        if (path.IsRoot)
        {
            ctx.Db.Delete(key);
            ctx.Notify(NotifyFlags.Module, "json.del", key);
            return R.One;
        }
        int n = 0;
        foreach (var m in path.Evaluate(doc.Root)) if (Remove(m)) n++;
        if (n > 0) Changed(ctx, key, "json.del");
        return R.Int(n);
    }

    private static Reply TypeReply(JNode n) => R.Bulk(n.TypeName);

    [RedisCommand("json.type", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the type of the JSON value at path")]
    public static Reply Type(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        var doc = ctx.Db.Get<RJson>(ctx.Arg(1));
        if (doc == null) return R.Nil;
        var matches = path.Evaluate(doc.Root);
        if (path.IsLegacy) return matches.Count == 0 ? R.Nil : TypeReply(matches[0].Value);
        var arr = R.Arr(matches.Select(m => TypeReply(m.Value)));
        return IsResp3(ctx) ? R.Arr(arr) : arr;
    }

    [RedisCommand("json.clear", -2, "write module", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Clears all values from an array or an object and sets numeric values to 0")]
    public static Reply Clear(CommandContext ctx)
    {
        string key = ctx.Arg(1);
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse("$");
        var doc = ctx.Db.Get<RJson>(key) ?? throw new RedisException(NoKey);
        int n = 0;
        foreach (var m in path.Evaluate(doc.Root))
        {
            switch (m.Value)
            {
                case JObject o: o.Props.Clear(); n++; break;
                case JArray a: a.Items.Clear(); n++; break;
                case JNumber num:
                    Replace(doc, m, new JNumber(0L)); n++; break;
            }
        }
        if (n > 0) Changed(ctx, key, "json.clear");
        return R.Int(n);
    }

    [RedisCommand("json.toggle", 3, "write module", 1, 1, 1, Group = "module", Since = "2.0.0",
        Summary = "Toggles a boolean value")]
    public static Reply Toggle(CommandContext ctx)
    {
        string key = ctx.Arg(1);
        var path = ParsePath(ctx.Arg(2));
        var doc = ctx.Db.Get<RJson>(key) ?? throw new RedisException(NoKey);
        var matches = path.Evaluate(doc.Root);
        var res = new List<Reply>();
        bool any = false, last = false;
        foreach (var m in matches)
        {
            if (m.Value is JBool b)
            {
                b.Value = !b.Value;
                any = true; last = b.Value;
                res.Add(R.Int(b.Value));
            }
            else res.Add(R.Nil);
        }
        if (any) Changed(ctx, key, "json.toggle");
        if (path.IsLegacy)
        {
            if (!any) throw new RedisException(PathMissingOr(path, "not a bool"));
            return R.Bulk(last ? "true" : "false");
        }
        return R.Arr(res);
    }

    // ------------------------------------------------------------------ numbers

    private static Reply NumOp(CommandContext ctx, bool mult)
    {
        string key = ctx.Arg(1);
        var path = ParsePath(ctx.Arg(2));
        var arg = ParseJson(ctx.Arg(3));
        if (arg is not JNumber by) throw new RedisException("ERR expected value at line 1 column 1");
        var doc = ctx.Db.Get<RJson>(key) ?? throw new RedisException(NoKey);
        var matches = path.Evaluate(doc.Root);
        var results = new List<JNumber?>();
        foreach (var m in matches)
        {
            if (m.Value is not JNumber cur) { results.Add(null); continue; }
            JNumber nv;
            if (cur.IsInt && by.IsInt)
            {
                try { nv = new JNumber(mult ? checked(cur.L * by.L) : checked(cur.L + by.L)); }
                catch (OverflowException) { nv = new JNumber(mult ? (double)cur.L * by.L : (double)cur.L + by.L); }
            }
            else
            {
                double d = mult ? cur.Value * by.Value : cur.Value + by.Value;
                if (double.IsNaN(d) || double.IsInfinity(d)) throw new RedisException("ERR result is not a number");
                nv = new JNumber(d);
            }
            results.Add(nv);
        }
        foreach (var (m, r) in matches.Zip(results)) if (r != null) Replace(doc, m, r);
        bool any = results.Any(r => r != null);
        if (any) Changed(ctx, key, mult ? "json.nummultby" : "json.numincrby");
        if (path.IsLegacy)
        {
            if (!any) throw new RedisException(PathMissingOr(path, "does not contains a number"));
            return R.Bulk(Ser(results.Last(r => r != null)!));
        }
        if (IsResp3(ctx))
            return R.Arr(results.Select(r => r == null ? R.Nil : r.IsInt ? R.Int(r.L) : R.Dbl(r.D)));
        return R.Bulk(Ser(Wrap(results.Select(r => (JNode?)r ?? new JNull()))));
    }

    [RedisCommand("json.numincrby", 4, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Increments the numeric value at path by a value")]
    public static Reply NumIncrBy(CommandContext ctx) => NumOp(ctx, false);

    [RedisCommand("json.nummultby", 4, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Multiplies the numeric value at path by a value")]
    public static Reply NumMultBy(CommandContext ctx) => NumOp(ctx, true);

    // ------------------------------------------------------------------ generic per-match operation

    /// <summary>
    /// Applies <paramref name="op"/> to every match. op returns null when the value has the wrong type.
    /// Legacy paths return the last result (error if no match), JSONPath returns an array with nil for non-matching types.
    /// </summary>
    private static Reply ForEach(CommandContext ctx, string key, JsonPath path, bool write, bool missingKeyIsError,
        string legacyOr, Func<RJson, JMatch, Reply?> op, string evt)
    {
        var doc = write ? ctx.Db.Get<RJson>(key) : ctx.Db.Get<RJson>(key);
        if (doc == null)
        {
            if (missingKeyIsError) throw new RedisException(NoKey);
            return R.Nil;
        }
        var res = new List<Reply>();
        Reply? last = null;
        foreach (var m in path.Evaluate(doc.Root))
        {
            var r = op(doc, m);
            if (r != null) last = r;
            res.Add(r ?? R.Nil);
        }
        if (write && last != null) Changed(ctx, key, evt);
        if (path.IsLegacy)
        {
            if (last == null) throw new RedisException(PathMissingOr(path, legacyOr));
            return last;
        }
        return R.Arr(res);
    }

    private static int Utf8Len(string s) => System.Text.Encoding.UTF8.GetByteCount(s);

    // ------------------------------------------------------------------ strings

    [RedisCommand("json.strappend", -3, "write denyoom module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Appends a string to a JSON string value at path")]
    public static Reply StrAppend(CommandContext ctx)
    {
        if (ctx.Argc > 4) throw new RedisException(Errors.WrongArgs("json.strappend"));
        var path = ctx.Argc == 4 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        var v = ParseJson(ctx.Arg(ctx.Argc - 1));
        if (v is not JString add) throw new RedisException("ERR wrong type of value - expected a string");
        return ForEach(ctx, ctx.Arg(1), path, true, true, "not a string", (_, m) =>
        {
            if (m.Value is not JString s) return null;
            s.Value += add.Value;
            return R.Int(Utf8Len(s.Value));
        }, "json.strappend");
    }

    [RedisCommand("json.strlen", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the length of the JSON String at path in key")]
    public static Reply StrLen(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        return ForEach(ctx, ctx.Arg(1), path, false, false, "not a string",
            (_, m) => m.Value is JString s ? R.Int(Utf8Len(s.Value)) : null, "");
    }

    // ------------------------------------------------------------------ arrays

    [RedisCommand("json.arrappend", -4, "write denyoom module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Append one or more json values into the array at path after the last element in it")]
    public static Reply ArrAppend(CommandContext ctx)
    {
        var path = ParsePath(ctx.Arg(2));
        var values = new List<JNode>();
        for (int i = 3; i < ctx.Argc; i++) values.Add(ParseJson(ctx.Arg(i)));
        return ForEach(ctx, ctx.Arg(1), path, true, true, "not an array", (_, m) =>
        {
            if (m.Value is not JArray a) return null;
            foreach (var v in values) a.Items.Add(v.DeepClone());
            return R.Int(a.Items.Count);
        }, "json.arrappend");
    }

    [RedisCommand("json.arrindex", -4, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the index of the first occurrence of a JSON scalar value in the array at path")]
    public static Reply ArrIndex(CommandContext ctx)
    {
        if (ctx.Argc > 6) throw new RedisException(Errors.WrongArgs("json.arrindex"));
        var path = ParsePath(ctx.Arg(2));
        var value = ParseJson(ctx.Arg(3));
        long start = ctx.Argc > 4 ? ctx.ArgLong(4) : 0;
        long stop = ctx.Argc > 5 ? ctx.ArgLong(5) : 0;
        return ForEach(ctx, ctx.Arg(1), path, false, true, "not an array", (_, m) =>
        {
            if (m.Value is not JArray a) return null;
            long len = a.Items.Count;
            long s = start < 0 ? Math.Max(0, len + start) : start;
            long e = stop == 0 ? len : stop < 0 ? len + stop : Math.Min(stop, len);
            for (long i = s; i < e && i < len; i++)
                if (JsonPath.JsonEquals(a.Items[(int)i], value)) return R.Int(i);
            return R.MinusOne;
        }, "");
    }

    [RedisCommand("json.arrinsert", -5, "write denyoom module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Inserts the JSON scalar(s) value at the specified index in the array at path")]
    public static Reply ArrInsert(CommandContext ctx)
    {
        var path = ParsePath(ctx.Arg(2));
        long index = ctx.ArgLong(3);
        var values = new List<JNode>();
        for (int i = 4; i < ctx.Argc; i++) values.Add(ParseJson(ctx.Arg(i)));
        return ForEach(ctx, ctx.Arg(1), path, true, true, "not an array", (_, m) =>
        {
            if (m.Value is not JArray a) return null;
            long idx = index < 0 ? a.Items.Count + index : index;
            if (idx < 0 || idx > a.Items.Count) throw new RedisException("ERR index out of bounds");
            a.Items.InsertRange((int)idx, values.Select(v => v.DeepClone()));
            return R.Int(a.Items.Count);
        }, "json.arrinsert");
    }

    [RedisCommand("json.arrlen", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the length of the array at path")]
    public static Reply ArrLen(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        return ForEach(ctx, ctx.Arg(1), path, false, false, "not an array",
            (_, m) => m.Value is JArray a ? R.Int(a.Items.Count) : null, "");
    }

    [RedisCommand("json.arrpop", -2, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Removes and returns the element at the specified index in the array at path")]
    public static Reply ArrPop(CommandContext ctx)
    {
        if (ctx.Argc > 4) throw new RedisException(Errors.WrongArgs("json.arrpop"));
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        long index = ctx.Argc > 3 ? ctx.ArgLong(3) : -1;
        var doc = ctx.Db.Get<RJson>(ctx.Arg(1)) ?? throw new RedisException(NoKey);
        var res = new List<Reply>();
        bool anyArray = false, changed = false;
        Reply? last = null;
        foreach (var m in path.Evaluate(doc.Root))
        {
            if (m.Value is not JArray a) { res.Add(R.Nil); continue; }
            anyArray = true;
            if (a.Items.Count == 0) { res.Add(R.Nil); last = R.Nil; continue; }
            long idx = index < 0 ? a.Items.Count + index : index;
            idx = Math.Clamp(idx, 0, a.Items.Count - 1);
            var v = a.Items[(int)idx];
            a.Items.RemoveAt((int)idx);
            changed = true;
            last = R.Bulk(Ser(v));
            res.Add(last);
        }
        if (changed) Changed(ctx, ctx.Arg(1), "json.arrpop");
        if (path.IsLegacy)
        {
            if (!anyArray) throw new RedisException(PathMissingOr(path, "not an array"));
            return last ?? R.Nil;
        }
        return R.Arr(res);
    }

    [RedisCommand("json.arrtrim", 5, "write module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Trims the array at path to contain only the specified inclusive range of indices from start to stop")]
    public static Reply ArrTrim(CommandContext ctx)
    {
        var path = ParsePath(ctx.Arg(2));
        long start = ctx.ArgLong(3), stop = ctx.ArgLong(4);
        return ForEach(ctx, ctx.Arg(1), path, true, true, "not an array", (_, m) =>
        {
            if (m.Value is not JArray a) return null;
            long len = a.Items.Count;
            long s = start < 0 ? Math.Max(0, len + start) : start;
            long e = stop < 0 ? len + stop : Math.Min(stop, len - 1);
            if (s >= len || s > e || len == 0) a.Items.Clear();
            else
            {
                var keep = a.Items.GetRange((int)s, (int)(e - s + 1));
                a.Items.Clear();
                a.Items.AddRange(keep);
            }
            return R.Int(a.Items.Count);
        }, "json.arrtrim");
    }

    // ------------------------------------------------------------------ objects

    [RedisCommand("json.objkeys", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the JSON keys of the object at path")]
    public static Reply ObjKeys(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        return ForEach(ctx, ctx.Arg(1), path, false, false, "not an object",
            (_, m) => m.Value is JObject o ? R.BulkArr(o.Props.Select(kv => RStr.FromUtf8(kv.Key))) : null, "");
    }

    [RedisCommand("json.objlen", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the number of keys in the object at path")]
    public static Reply ObjLen(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        return ForEach(ctx, ctx.Arg(1), path, false, false, "not an object",
            (_, m) => m.Value is JObject o ? R.Int(o.Props.Count) : null, "");
    }

    // ------------------------------------------------------------------ RESP / DEBUG

    public static Reply ToResp(JNode n) => n switch
    {
        JNull => R.Nil,
        JBool b => R.Simple(b.Value ? "true" : "false"),
        JNumber num => num.IsInt ? R.Int(num.L) : R.Bulk(JsonFormat.FormatDouble(num.D)),
        JString s => R.Bulk(RStr.FromUtf8(s.Value)),
        JArray a => R.Arr(new[] { R.Simple("[") }.Concat(a.Items.Select(ToResp))),
        JObject o => R.Arr(new[] { R.Simple("{") }.Concat(o.Props.SelectMany(kv => new[] { R.Bulk(RStr.FromUtf8(kv.Key)), ToResp(kv.Value) }))),
        _ => R.Nil,
    };

    [RedisCommand("json.resp", -2, "readonly module", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns the JSON value at path in Redis Serialization Protocol (RESP)")]
    public static Reply Resp(CommandContext ctx)
    {
        var path = ctx.Argc > 2 ? ParsePath(ctx.Arg(2)) : JsonPath.Parse(".");
        var doc = ctx.Db.Get<RJson>(ctx.Arg(1));
        if (doc == null) return R.Nil;
        var matches = path.Evaluate(doc.Root);
        if (path.IsLegacy)
        {
            if (matches.Count == 0) throw new RedisException(PathMissing(path));
            return ToResp(matches[0].Value);
        }
        return R.Arr(matches.Select(m => ToResp(m.Value)));
    }

    [RedisCommand("json.debug", -2, "readonly module", 0, 0, 0, Group = "module", Since = "1.0.0",
        Summary = "Debugging container command")]
    public static Reply Debug(CommandContext ctx)
    {
        var sub = ctx.ArgUpper(1);
        if (sub == "HELP" && ctx.Argc == 2)
            return R.BulkArr(new[]
            {
                "MEMORY <key> [path] - reports memory usage",
                "HELP                - this message",
            });
        if (sub == "MEMORY" && ctx.Argc is 3 or 4)
        {
            var path = ctx.Argc > 3 ? ParsePath(ctx.Arg(3)) : JsonPath.Parse(".");
            var doc = ctx.Db.Get<RJson>(ctx.Arg(2));
            if (doc == null) return path.IsLegacy ? R.Zero : R.EmptyArray;
            var matches = path.Evaluate(doc.Root);
            if (path.IsLegacy) return R.Int(matches.Count == 0 ? 0 : MemoryOf(matches[0].Value));
            return R.Arr(matches.Select(m => R.Int(MemoryOf(m.Value))));
        }
        if (sub is "MEMORY" or "HELP") throw new RedisException(Errors.WrongArgs("json.debug"));
        throw new RedisException("ERR unknown subcommand - try `JSON.DEBUG HELP`");
    }
}
