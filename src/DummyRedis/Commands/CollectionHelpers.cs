using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Commands;

/// <summary>Small helpers shared by the list / hash / set / sorted set / sort command families.</summary>
internal static class Coll
{
    public const string PositiveErr = "ERR value is out of range, must be positive";

    /// <summary>getPositiveLongFromObjectOrReply: msg (if given) is used for both parse and range errors.</summary>
    public static long PositiveLong(CommandContext ctx, int i, string? msg = null)
    {
        if (!RStr.TryParseLong(ctx.Arg(i), out var v)) throw new RedisException(msg ?? Errors.NotInteger);
        if (v < 0) throw new RedisException(msg ?? PositiveErr);
        return v;
    }

    /// <summary>getRangeLongFromObjectOrReply.</summary>
    public static long RangeLong(CommandContext ctx, int i, long min, long max, string? msg = null)
    {
        if (!RStr.TryParseLong(ctx.Arg(i), out var v)) throw new RedisException(msg ?? Errors.NotInteger);
        if (v < min || v > max) throw new RedisException(msg ?? $"ERR value is out of range, value must between {min} and {max}");
        return v;
    }

    /// <summary>
    /// Typed lookup. When <paramref name="strict"/> is false (blocked command retry) a key of another type is
    /// treated as missing instead of raising WRONGTYPE (Redis keeps such clients blocked).
    /// </summary>
    public static T? Lookup<T>(CommandContext ctx, string key, bool strict = true) where T : RedisObject
    {
        var o = ctx.Db.Lookup(key);
        if (o == null) return null;
        if (o is T t) return t;
        if (strict) throw new RedisException(Errors.WrongType);
        return null;
    }

    /// <summary>Redis list/zset rank range normalization (LRANGE / ZRANGE). Returns false when empty.</summary>
    public static bool Range(long start, long end, long len, out int s, out int e)
    {
        if (start < 0) start = len + start;
        if (end < 0) end = len + end;
        if (start < 0) start = 0;
        s = e = 0;
        if (start > end || start >= len) return false;
        if (end >= len) end = len - 1;
        s = (int)start;
        e = (int)end;
        return true;
    }

    /// <summary>Picks <paramref name="count"/> random distinct indexes out of n (count &lt;= n), in random order.</summary>
    public static List<int> RandomDistinct(int n, int count)
    {
        var idx = Enumerable.Range(0, n).ToList();
        for (int i = idx.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (idx[i], idx[j]) = (idx[j], idx[i]);
        }
        return idx.Take(count).ToList();
    }

    /// <summary>numkeys-style key extractor: numkeys at <paramref name="numkeysIdx"/>, keys follow.</summary>
    public static IEnumerable<int> NumKeys(IReadOnlyList<string> args, int numkeysIdx)
    {
        if (numkeysIdx >= args.Count || !RStr.TryParseLong(args[numkeysIdx], out var n) || n <= 0) yield break;
        for (long i = 0; i < n && numkeysIdx + 1 + i < args.Count; i++) yield return (int)(numkeysIdx + 1 + i);
    }

    /// <summary>The "FIELDS numfields f1 f2 ..." block used by HEXPIRE / HTTL / HPERSIST / HGETDEL.</summary>
    public static List<string> ParseFieldsBlock(CommandContext ctx, int numFieldsAt)
    {
        if (numFieldsAt >= ctx.Argc || !ctx.ArgIs(numFieldsAt - 1, "FIELDS"))
            throw new RedisException("ERR Mandatory argument FIELDS is missing or not at the right position");
        var n = RangeLong(ctx, numFieldsAt, 1, long.MaxValue, "ERR Number of fields must be a positive integer");
        if (n != ctx.Argc - numFieldsAt - 1)
            throw new RedisException("ERR The `numfields` parameter must match the number of arguments");
        var res = new List<string>();
        for (int i = numFieldsAt + 1; i < ctx.Argc; i++) res.Add(ctx.Arg(i));
        return res;
    }

    public static readonly Reply EmptyScan = R.Arr(R.Bulk("0"), R.EmptyArray);

    /// <summary>Generic *SCAN over a small collection: everything is returned in one call with cursor 0.</summary>
    public static Reply Scan(CommandContext ctx, Func<RedisObject?> lookup, Func<RedisObject, IEnumerable<(string Item, string? Value)>> elements)
    {
        long cursor = KeyCommands.ParseCursor(ctx.Arg(2));
        var obj = lookup();
        if (obj == null) return EmptyScan;
        string? match = null;
        bool noValues = false;
        for (int i = 3; i < ctx.Argc;)
        {
            int left = ctx.Argc - i;
            if (ctx.ArgIs(i, "COUNT") && left >= 2)
            {
                if (ctx.ArgLong(i + 1) < 1) throw new RedisException(Errors.Syntax);
                i += 2;
            }
            else if (ctx.ArgIs(i, "MATCH") && left >= 2) { match = ctx.Arg(i + 1); i += 2; }
            else if (ctx.ArgIs(i, "NOVALUES"))
            {
                if (obj is not RHash) throw new RedisException("ERR NOVALUES option can only be used in HSCAN");
                noValues = true;
                i++;
            }
            else throw new RedisException(Errors.Syntax);
        }
        var res = new List<Reply>();
        if (cursor == 0)
        {
            foreach (var (item, value) in elements(obj))
            {
                if (match != null && match != "*" && !RStr.GlobMatch(match, item)) continue;
                res.Add(R.Bulk(item));
                if (value != null && !noValues) res.Add(R.Bulk(value));
            }
        }
        return R.Arr(R.Bulk("0"), R.Arr(res));
    }
}
