using System.Globalization;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Commands;

/// <summary>SORT / SORT_RO (sort.c).</summary>
public static class SortCommands
{
    private static IEnumerable<int> SortKeys(IReadOnlyList<string> args)
    {
        yield return 1;
        // STORE destination (same scan as Redis' sortGetKeys: skip known options with arguments)
        for (int i = 2; i < args.Count; i++)
        {
            var a = args[i].ToUpperInvariant();
            if (a == "LIMIT") i += 2;
            else if (a is "GET" or "BY") i += 1;
            else if (a == "STORE" && i + 1 < args.Count) { yield return i + 1; i++; }
        }
    }

    [RedisCommand("sort", -2, "write denyoom", 1, 1, 1, Group = "generic", Since = "1.0.0", KeysMethod = nameof(SortKeys), Summary = "Sorts the elements in a list, a set, or a sorted set, optionally storing the result.", Complexity = "O(N+M*log(M))", AclCategories = "set sortedset list dangerous")]
    public static Reply Sort(CommandContext ctx) => SortGeneric(ctx, readOnly: false);

    [RedisCommand("sort_ro", -2, "readonly", 1, 1, 1, Group = "generic", Since = "7.0.0", Summary = "Returns the sorted elements of a list, a set, or a sorted set.", Complexity = "O(N+M*log(M))", AclCategories = "set sortedset list dangerous")]
    public static Reply SortRo(CommandContext ctx) => SortGeneric(ctx, readOnly: true);

    /// <summary>lookupKeyByPattern of sort.c.</summary>
    private static string? LookupByPattern(CommandContext ctx, string pattern, string subst)
    {
        if (pattern == "#") return subst;
        int star = pattern.IndexOf('*');
        if (star < 0) return null;
        string? field = null;
        int arrow = pattern.IndexOf("->", star + 1, StringComparison.Ordinal);
        string keyPattern = pattern;
        if (arrow >= 0 && arrow + 2 < pattern.Length)
        {
            field = pattern[(arrow + 2)..];
            keyPattern = pattern[..arrow];
        }
        var key = keyPattern[..star] + subst + keyPattern[(star + 1)..];
        var o = ctx.Db.Lookup(key);
        if (o == null) return null;
        if (field != null)
        {
            if (o is not RHash h) return null;
            ctx.Server.ExpireHashFields(ctx.Db, key, h);
            return h.Fields.TryGetValue(field, out var v) ? v : null;
        }
        return o is RString s ? s.Value : null;
    }

    /// <summary>strtod-like parsing: leading spaces allowed, the whole remaining string must be consumed.</summary>
    private static bool TryStrtod(string s, out double v)
    {
        var t = s.TrimStart(' ', '\t', '\n', '\r', '\f', '\v');
        if (t.Length == 0) { v = 0; return s.Length == 0; }
        if (RStr.TryParseDouble(t, out v)) return true;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v);
    }

    private sealed class Item
    {
        public required string Obj;
        public double Score;
        public string? CmpObj;
    }

    private static Reply SortGeneric(CommandContext ctx, bool readOnly)
    {
        bool desc = false, alpha = false, dontsort = false;
        long limitStart = 0, limitCount = -1;
        string? storeKey = null, sortBy = null;
        var gets = new List<string>();
        for (int j = 2; j < ctx.Argc; j++)
        {
            int left = ctx.Argc - j - 1;
            if (ctx.ArgIs(j, "ASC")) desc = false;
            else if (ctx.ArgIs(j, "DESC")) desc = true;
            else if (ctx.ArgIs(j, "ALPHA")) alpha = true;
            else if (ctx.ArgIs(j, "LIMIT") && left >= 2)
            {
                limitStart = ctx.ArgLong(j + 1);
                limitCount = ctx.ArgLong(j + 2);
                j += 2;
            }
            else if (!readOnly && ctx.ArgIs(j, "STORE") && left >= 1) storeKey = ctx.Arg(++j);
            else if (ctx.ArgIs(j, "BY") && left >= 1)
            {
                sortBy = ctx.Arg(++j);
                if (!sortBy.Contains('*')) dontsort = true;
            }
            else if (ctx.ArgIs(j, "GET") && left >= 1) gets.Add(ctx.Arg(++j));
            else throw new RedisException(Errors.Syntax);
        }

        var obj = ctx.Db.Lookup(ctx.Arg(1));
        if (obj != null && obj is not (RList or RSet or RZSet)) throw new RedisException(Errors.WrongType);

        if (dontsort && obj is RSet && (storeKey != null || ctx.InScript))
        {
            dontsort = false;
            alpha = true;
            sortBy = null;
        }

        List<string> elements = obj switch
        {
            RList l => new List<string>(l.Items),
            RSet s => s.Members.ToList(),
            RZSet z => z.Sorted.Select(e => e.Member).ToList(),
            _ => new List<string>(),
        };
        int vectorLen = elements.Count;
        long start = Math.Min(Math.Max(limitStart, 0), vectorLen);
        long count = Math.Min(Math.Max(limitCount, -1), vectorLen);
        long end = count < 0 ? vectorLen : start + count;
        if (end > vectorLen) end = vectorLen;

        if (dontsort && desc && obj is RList or RZSet) elements.Reverse();
        var vector = elements.Select(e => new Item { Obj = e }).ToList();

        bool conversionError = false;
        if (!dontsort)
        {
            foreach (var it in vector)
            {
                string? byval;
                if (sortBy != null)
                {
                    byval = LookupByPattern(ctx, sortBy, it.Obj);
                    if (byval == null) continue;
                }
                else byval = it.Obj;
                if (alpha)
                {
                    if (sortBy != null) it.CmpObj = byval;
                }
                else if (!TryStrtod(byval, out it.Score)) conversionError = true;
            }
            vector.Sort((a, b) =>
            {
                int cmp;
                if (!alpha)
                {
                    cmp = a.Score > b.Score ? 1 : a.Score < b.Score ? -1 : string.CompareOrdinal(a.Obj, b.Obj);
                }
                else if (sortBy != null)
                {
                    if (a.CmpObj == null || b.CmpObj == null)
                        cmp = a.CmpObj == b.CmpObj ? 0 : a.CmpObj == null ? -1 : 1;
                    else cmp = string.CompareOrdinal(a.CmpObj, b.CmpObj);
                }
                else cmp = string.CompareOrdinal(a.Obj, b.Obj);
                cmp = Math.Sign(cmp);
                return desc ? -cmp : cmp;
            });
        }

        if (conversionError) throw new RedisException("ERR One or more scores can't be converted into double");

        var output = new List<string?>();
        for (long j = start; j < end; j++)
        {
            var it = vector[(int)j];
            if (gets.Count == 0) output.Add(it.Obj);
            foreach (var g in gets) output.Add(LookupByPattern(ctx, g, it.Obj));
        }

        if (storeKey == null)
        {
            ctx.PreventPropagation(); // only lazily expired hash fields may have changed (already propagated)
            return R.BulkArr(output);
        }

        if (output.Count > 0)
        {
            var list = new RList();
            list.Items.AddRange(output.Select(x => x ?? ""));
            ctx.Db.Set(storeKey, list);
            ctx.Notify(NotifyFlags.List, "sortstore", storeKey);
        }
        else if (ctx.Db.Delete(storeKey))
        {
            ctx.Notify(NotifyFlags.Generic, "del", storeKey);
        }
        return R.Int(output.Count);
    }
}
