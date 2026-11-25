using System.IO.Hashing;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

public static class StringCommands
{
    public const long MaxStringLength = 512L * 1024 * 1024;

    /// <summary>Reads a string value (WRONGTYPE for other types).</summary>
    public static string? GetString(CommandContext ctx, string key) => ctx.Db.Get<RString>(key)?.Value;

    public static void SetString(CommandContext ctx, string key, string value, bool keepTtl = false, bool raw = false)
    {
        var existing = ctx.Db.Peek(key);
        if (existing is RString rs)
        {
            rs.Value = value;
            rs.Raw = raw;
            if (!keepTtl) ctx.Db.Persist(key);
            ctx.Db.Touch(key);
        }
        else ctx.Db.Set(key, new RString(value) { Raw = raw }, keepTtl);
    }

    /// <summary>XXH3-64 digest as 16 lowercase hex chars (DIGEST / IFDEQ).</summary>
    public static string Digest(string value) => XxHash3.HashToUInt64(RStr.ToBytes(value)).ToString("x16");

    [RedisCommand("get", 2, "readonly fast", 1, 1, 1, Group = "string", Summary = "Returns the string value of a key.")]
    public static Reply Get(CommandContext ctx) => R.Bulk(GetString(ctx, ctx.Arg(1)));

    private enum Cond { None, Nx, Xx, IfEq, IfNe, IfDeq, IfDne }

    private sealed class ExpireOpt
    {
        public long? AtMs;
        public bool KeepTtl;
        public bool Persist;
        public bool Any => AtMs != null || KeepTtl || Persist;
    }

    /// <summary>Parses EX/PX/EXAT/PXAT (and KEEPTTL/PERSIST when allowed). Returns true if args[i] was consumed.</summary>
    private static bool TryParseExpire(CommandContext ctx, ref int i, ExpireOpt opt, bool allowKeepTtl, bool allowPersist)
    {
        var a = ctx.ArgUpper(i);
        if (a is "EX" or "PX" or "EXAT" or "PXAT")
        {
            if (opt.Any || i + 1 >= ctx.Argc) throw new RedisException(Errors.Syntax);
            if (!RStr.TryParseLong(ctx.Arg(i + 1), out var v)) throw new RedisException(Errors.NotInteger);
            if (v <= 0) throw new RedisException($"ERR invalid expire time in '{ctx.Command.Name}' command");
            try
            {
                opt.AtMs = a switch
                {
                    "EX" => checked(ctx.NowMs + v * 1000),
                    "PX" => checked(ctx.NowMs + v),
                    "EXAT" => checked(v * 1000),
                    _ => v,
                };
            }
            catch (OverflowException) { throw new RedisException($"ERR invalid expire time in '{ctx.Command.Name}' command"); }
            i++;
            return true;
        }
        if (a == "KEEPTTL" && allowKeepTtl)
        {
            if (opt.Any) throw new RedisException(Errors.Syntax);
            opt.KeepTtl = true;
            return true;
        }
        if (a == "PERSIST" && allowPersist)
        {
            if (opt.Any) throw new RedisException(Errors.Syntax);
            opt.Persist = true;
            return true;
        }
        return false;
    }

    [RedisCommand("set", -3, "write denyoom", 1, 1, 1, Group = "string", Summary = "Sets the string value of a key, ignoring its type. The key is created if it doesn't exist.")]
    public static Reply Set(CommandContext ctx)
    {
        string key = ctx.Arg(1), value = ctx.Arg(2);
        var cond = Cond.None;
        string? condArg = null;
        bool get = false;
        var exp = new ExpireOpt();
        for (int i = 3; i < ctx.Argc; i++)
        {
            var a = ctx.ArgUpper(i);
            if (TryParseExpire(ctx, ref i, exp, allowKeepTtl: true, allowPersist: false)) continue;
            switch (a)
            {
                case "NX": if (cond != Cond.None) throw new RedisException(Errors.Syntax); cond = Cond.Nx; break;
                case "XX": if (cond != Cond.None) throw new RedisException(Errors.Syntax); cond = Cond.Xx; break;
                case "GET": get = true; break;
                case "IFEQ" or "IFNE" or "IFDEQ" or "IFDNE":
                    if (cond != Cond.None || i + 1 >= ctx.Argc) throw new RedisException(Errors.Syntax);
                    cond = a switch { "IFEQ" => Cond.IfEq, "IFNE" => Cond.IfNe, "IFDEQ" => Cond.IfDeq, _ => Cond.IfDne };
                    condArg = ctx.Arg(++i);
                    break;
                default: throw new RedisException(Errors.Syntax);
            }
        }

        var db = ctx.Db;
        var existing = db.Lookup(key, updateStats: get);
        string? old = null;
        if (existing != null)
        {
            if (existing is RString s) old = s.Value;
            else if (get || cond is Cond.IfEq or Cond.IfNe or Cond.IfDeq or Cond.IfDne) throw new RedisException(Errors.WrongType);
        }

        bool ok = cond switch
        {
            Cond.Nx => existing == null,
            Cond.Xx => existing != null,
            Cond.IfEq => old != null && old == condArg,
            Cond.IfNe => old == null || old != condArg,
            Cond.IfDeq => old != null && string.Equals(Digest(old), condArg, StringComparison.OrdinalIgnoreCase),
            Cond.IfDne => old == null || !string.Equals(Digest(old), condArg, StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
        if (!ok) return get ? R.Bulk(old) : R.Nil;

        db.Set(key, new RString(value), keepTtl: exp.KeepTtl);
        ctx.Notify(NotifyFlags.String, "set", key);
        if (exp.AtMs != null)
        {
            db.SetExpire(key, exp.AtMs.Value);
            ctx.Notify(NotifyFlags.Generic, "expire", key);
            var p = new List<string> { "SET", key, value, "PXAT", exp.AtMs.Value.ToString() };
            ctx.PropagateAsList(p);
        }
        else if (cond != Cond.None) ctx.PropagateAsList(exp.KeepTtl ? ["SET", key, value, "KEEPTTL"] : ["SET", key, value]);
        return get ? R.Bulk(old) : R.Ok;
    }

    [RedisCommand("setnx", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Set the string value of a key only when the key doesn't exist.")]
    public static Reply SetNx(CommandContext ctx)
    {
        if (ctx.Db.Exists(ctx.Arg(1))) return R.Zero;
        ctx.Db.Set(ctx.Arg(1), new RString(ctx.Arg(2)));
        ctx.Notify(NotifyFlags.String, "set", ctx.Arg(1));
        return R.One;
    }

    private static Reply SetExGeneric(CommandContext ctx, long unit)
    {
        var key = ctx.Arg(1);
        var t = ctx.ArgLong(2);
        if (t <= 0 || t > long.MaxValue / 1000 / unit * unit) throw new RedisException($"ERR invalid expire time in '{ctx.Command.Name}' command");
        long at = ctx.NowMs + t * unit;
        ctx.Db.Set(key, new RString(ctx.Arg(3)));
        ctx.Db.SetExpire(key, at);
        ctx.Notify(NotifyFlags.String, "set", key);
        ctx.Notify(NotifyFlags.Generic, "expire", key);
        ctx.PropagateAs("SET", key, ctx.Arg(3), "PXAT", at.ToString());
        return R.Ok;
    }

    [RedisCommand("setex", 4, "write denyoom", 1, 1, 1, Group = "string", Summary = "Sets the string value and expiration time of a key. Creates the key if it doesn't exist.", Since = "2.0.0")]
    public static Reply SetEx(CommandContext ctx) => SetExGeneric(ctx, 1000);

    [RedisCommand("psetex", 4, "write denyoom", 1, 1, 1, Group = "string", Summary = "Sets both string value and expiration time in milliseconds of a key. The key is created if it doesn't exist.", Since = "2.6.0")]
    public static Reply PSetEx(CommandContext ctx) => SetExGeneric(ctx, 1);

    [RedisCommand("getset", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Returns the previous string value of a key after setting it to a new value.")]
    public static Reply GetSet(CommandContext ctx)
    {
        var old = GetString(ctx, ctx.Arg(1));
        ctx.Db.Set(ctx.Arg(1), new RString(ctx.Arg(2)));
        ctx.Notify(NotifyFlags.String, "set", ctx.Arg(1));
        return R.Bulk(old);
    }

    [RedisCommand("getdel", 2, "write fast", 1, 1, 1, Group = "string", Summary = "Returns the string value of a key after deleting the key.", Since = "6.2.0")]
    public static Reply GetDel(CommandContext ctx)
    {
        var old = GetString(ctx, ctx.Arg(1));
        if (old != null)
        {
            ctx.Db.Delete(ctx.Arg(1));
            ctx.Notify(NotifyFlags.Generic, "del", ctx.Arg(1));
        }
        return R.Bulk(old);
    }

    [RedisCommand("getex", -2, "write fast", 1, 1, 1, Group = "string", Summary = "Returns the string value of a key after setting its expiration time.", Since = "6.2.0")]
    public static Reply GetEx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var exp = new ExpireOpt();
        for (int i = 2; i < ctx.Argc; i++)
            if (!TryParseExpire(ctx, ref i, exp, allowKeepTtl: false, allowPersist: true)) throw new RedisException(Errors.Syntax);
        var val = GetString(ctx, key);
        if (val == null) return R.Nil;
        if (exp.AtMs != null)
        {
            if (exp.AtMs <= ctx.NowMs)
            {
                ctx.Db.Delete(key);
                ctx.Notify(NotifyFlags.Generic, "del", key);
                ctx.PropagateAs("DEL", key);
            }
            else
            {
                ctx.Db.SetExpire(key, exp.AtMs.Value);
                ctx.Notify(NotifyFlags.Generic, "expire", key);
                ctx.PropagateAs("PEXPIREAT", key, exp.AtMs.Value.ToString());
            }
        }
        else if (exp.Persist && ctx.Db.Persist(key))
        {
            ctx.Notify(NotifyFlags.Generic, "persist", key);
            ctx.PropagateAs("PERSIST", key);
        }
        return R.Bulk(val);
    }

    [RedisCommand("mget", -2, "readonly fast", 1, -1, 1, Group = "string", Summary = "Atomically returns the string values of one or more keys.", Complexity = "O(N)")]
    public static Reply MGet(CommandContext ctx)
    {
        var res = new List<Reply>();
        for (int i = 1; i < ctx.Argc; i++)
            res.Add(ctx.Db.Lookup(ctx.Arg(i)) is RString s ? R.Bulk(s.Value) : R.Nil);
        return R.Arr(res);
    }

    [RedisCommand("mset", -3, "write denyoom", 1, -1, 2, Group = "string", Summary = "Atomically creates or modifies the string values of one or more keys.", Since = "1.0.1", Complexity = "O(N)")]
    public static Reply MSet(CommandContext ctx)
    {
        if (ctx.Argc % 2 != 1) throw new RedisException(Errors.WrongArgs("mset"));
        for (int i = 1; i < ctx.Argc; i += 2)
        {
            ctx.Db.Set(ctx.Arg(i), new RString(ctx.Arg(i + 1)));
            ctx.Notify(NotifyFlags.String, "set", ctx.Arg(i));
        }
        return R.Ok;
    }

    [RedisCommand("msetnx", -3, "write denyoom", 1, -1, 2, Group = "string", Summary = "Atomically modifies the string values of one or more keys only when all keys don't exist.", Since = "1.0.1", Complexity = "O(N)")]
    public static Reply MSetNx(CommandContext ctx)
    {
        if (ctx.Argc % 2 != 1) throw new RedisException(Errors.WrongArgs("msetnx"));
        for (int i = 1; i < ctx.Argc; i += 2)
            if (ctx.Db.Exists(ctx.Arg(i))) return R.Zero;
        for (int i = 1; i < ctx.Argc; i += 2)
        {
            ctx.Db.Set(ctx.Arg(i), new RString(ctx.Arg(i + 1)));
            ctx.Notify(NotifyFlags.String, "set", ctx.Arg(i));
        }
        return R.One;
    }

    public static IEnumerable<int> MSetExKeys(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !RStr.TryParseLong(args[1], out var n)) yield break;
        for (int i = 0; i < n; i++) yield return 2 + i * 2;
    }

    [RedisCommand("msetex", -4, "write denyoom", Group = "string", Summary = "Atomically sets multiple string keys with a shared expiration in a single operation. Supports flexible argument parsing where condition and expiration flags can appear in any order.", Since = "8.4.0", Complexity = "O(N)", KeysMethod = nameof(MSetExKeys))]
    public static Reply MSetEx(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(1), out var numKeys) || numKeys <= 0) throw new RedisException("ERR invalid numkeys value");
        if (2 + numKeys * 2 > ctx.Argc) throw new RedisException("ERR wrong number of key-value pairs");
        var cond = Cond.None;
        var exp = new ExpireOpt();
        for (int i = (int)(2 + numKeys * 2); i < ctx.Argc; i++)
        {
            if (TryParseExpire(ctx, ref i, exp, allowKeepTtl: true, allowPersist: false)) continue;
            switch (ctx.ArgUpper(i))
            {
                case "NX": if (cond != Cond.None) throw new RedisException(Errors.Syntax); cond = Cond.Nx; break;
                case "XX": if (cond != Cond.None) throw new RedisException(Errors.Syntax); cond = Cond.Xx; break;
                default: throw new RedisException(Errors.Syntax);
            }
        }
        var pairs = Enumerable.Range(0, (int)numKeys).Select(k => (key: ctx.Arg(2 + k * 2), val: ctx.Arg(3 + k * 2))).ToList();
        if (cond == Cond.Nx && pairs.Any(p => ctx.Db.Exists(p.key))) return R.Zero;
        if (cond == Cond.Xx && pairs.Any(p => !ctx.Db.Exists(p.key))) return R.Zero;
        foreach (var (key, val) in pairs)
        {
            ctx.Db.Set(key, new RString(val), keepTtl: exp.KeepTtl);
            ctx.Notify(NotifyFlags.String, "set", key);
            if (exp.AtMs != null)
            {
                ctx.Db.SetExpire(key, exp.AtMs.Value);
                ctx.Notify(NotifyFlags.Generic, "expire", key);
                ctx.PropagateAs("SET", key, val, "PXAT", exp.AtMs.Value.ToString());
            }
            else ctx.PropagateAsList(exp.KeepTtl ? ["SET", key, val, "KEEPTTL"] : ["SET", key, val]);
        }
        return R.One;
    }

    [RedisCommand("append", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Appends a string to the value of a key. Creates the key if it doesn't exist.", Since = "2.0.0")]
    public static Reply Append(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = ctx.Db.GetOrCreate(key, () => new RString(""));
        if (s.Value.Length + (long)ctx.Arg(2).Length > MaxStringLength)
            throw new RedisException("ERR string exceeds maximum allowed size (proto-max-bulk-len)");
        s.Value += ctx.Arg(2);
        s.Raw = true;
        ctx.Notify(NotifyFlags.String, "append", key);
        return R.Int(s.Value.Length);
    }

    [RedisCommand("strlen", 2, "readonly fast", 1, 1, 1, Group = "string", Summary = "Returns the length of a string value.", Since = "2.2.0")]
    public static Reply StrLen(CommandContext ctx) => R.Int(GetString(ctx, ctx.Arg(1))?.Length ?? 0);

    private static Reply IncrBy(CommandContext ctx, long delta)
    {
        var key = ctx.Arg(1);
        var cur = GetString(ctx, key);
        long v = 0;
        if (cur != null && !RStr.TryParseLong(cur, out v)) throw new RedisException(Errors.NotInteger);
        long nv;
        try { nv = checked(v + delta); }
        catch (OverflowException) { throw new RedisException(Errors.Overflow); }
        SetString(ctx, key, nv.ToString(), keepTtl: true);
        ctx.Notify(NotifyFlags.String, "incrby", key); // Redis uses "incrby" for INCR/DECR/INCRBY/DECRBY
        return R.Int(nv);
    }

    [RedisCommand("incr", 2, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Increments the integer value of a key by one. Uses 0 as initial value if the key doesn't exist.")]
    public static Reply Incr(CommandContext ctx) => IncrBy(ctx, 1);

    [RedisCommand("decr", 2, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Decrements the integer value of a key by one. Uses 0 as initial value if the key doesn't exist.")]
    public static Reply Decr(CommandContext ctx) => IncrBy(ctx, -1);

    [RedisCommand("incrby", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Increments the integer value of a key by a number. Uses 0 as initial value if the key doesn't exist.")]
    public static Reply IncrByCmd(CommandContext ctx) => IncrBy(ctx, ctx.ArgLong(2));

    [RedisCommand("decrby", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Decrements a number from the integer value of a key. Uses 0 as initial value if the key doesn't exist.")]
    public static Reply DecrByCmd(CommandContext ctx)
    {
        var d = ctx.ArgLong(2);
        if (d == long.MinValue) throw new RedisException("ERR decrement would overflow");
        return IncrBy(ctx, -d);
    }

    [RedisCommand("incrbyfloat", 3, "write denyoom fast", 1, 1, 1, Group = "string", Summary = "Increment the floating point value of a key by a number. Uses 0 as initial value if the key doesn't exist.", Since = "2.6.0")]
    public static Reply IncrByFloat(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var cur = GetString(ctx, key);
        LongDouble v = default;
        if ((cur != null && !LongDouble.TryParse(cur, out v)) || !LongDouble.TryParse(ctx.Arg(2), out var incr))
            throw new RedisException(Errors.NotFloat);
        var nv = v + incr;
        if (!nv.IsFinite) throw new RedisException("ERR increment would produce NaN or Infinity");
        var s = nv.ToHumanString();
        SetString(ctx, key, s, keepTtl: true);
        ctx.Notify(NotifyFlags.String, "incrbyfloat", key);
        ctx.PropagateAs("SET", key, s, "KEEPTTL");
        return R.Bulk(s);
    }

    /// <summary>Normalizes Redis style start/end (negative from end) for a sequence of given length. Returns false if empty.</summary>
    public static bool NormalizeRange(long start, long end, long len, out long s, out long e)
    {
        if (start < 0) start = len + start;
        if (end < 0) end = len + end;
        if (start < 0) start = 0;
        if (end < 0) end = 0;
        if (end >= len) end = len - 1;
        s = start; e = end;
        return len > 0 && start <= end && start < len;
    }

    [RedisCommand("getrange", 4, "readonly", 1, 1, 1, Group = "string", Summary = "Returns a substring of the string stored at a key.", Since = "2.4.0", Complexity = "O(N)")]
    public static Reply GetRange(CommandContext ctx)
    {
        long start = ctx.ArgLong(2), end = ctx.ArgLong(3);
        var v = GetString(ctx, ctx.Arg(1)) ?? "";
        if (start < 0 && end < 0 && start > end) return R.EmptyBulk;
        if (!NormalizeRange(start, end, v.Length, out var s, out var e)) return R.EmptyBulk;
        return R.Bulk(v.Substring((int)s, (int)(e - s + 1)));
    }

    [RedisCommand("substr", 4, "readonly", 1, 1, 1, Group = "string", Summary = "Returns a substring from a string value.", Complexity = "O(N)")]
    public static Reply Substr(CommandContext ctx) => GetRange(ctx);

    [RedisCommand("setrange", 4, "write denyoom", 1, 1, 1, Group = "string", Summary = "Overwrites a part of a string value with another by an offset. Creates the key if it doesn't exist.", Since = "2.2.0")]
    public static Reply SetRange(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var offset = ctx.ArgLong(2);
        var value = ctx.Arg(3);
        if (offset < 0) throw new RedisException("ERR offset is out of range");
        var cur = GetString(ctx, key);
        if (cur == null && value.Length == 0) return R.Zero;
        if (offset + value.Length > MaxStringLength) throw new RedisException("ERR string exceeds maximum allowed size (proto-max-bulk-len)");
        cur ??= "";
        if (value.Length == 0) return R.Int(cur.Length);
        var chars = new char[Math.Max(cur.Length, offset + value.Length)];
        cur.CopyTo(0, chars, 0, cur.Length);
        value.CopyTo(0, chars, (int)offset, value.Length);
        SetString(ctx, key, new string(chars), keepTtl: true, raw: true);
        ctx.Notify(NotifyFlags.String, "setrange", key);
        return R.Int(chars.Length);
    }

    [RedisCommand("lcs", -3, "readonly", 1, 2, 1, Group = "string", Summary = "Finds the longest common substring.", Since = "7.0.0", Complexity = "O(N*M)")]
    public static Reply Lcs(CommandContext ctx)
    {
        var oa = ctx.Db.Lookup(ctx.Arg(1));
        var ob = ctx.Db.Lookup(ctx.Arg(2));
        if ((oa != null && oa is not RString) || (ob != null && ob is not RString))
            throw new RedisException("ERR The specified keys must contain string values");
        var a = (oa as RString)?.Value ?? "";
        var b = (ob as RString)?.Value ?? "";
        bool getLen = false, getIdx = false, withMatchLen = false;
        long minMatchLen = 0;
        for (int i = 3; i < ctx.Argc; i++)
        {
            switch (ctx.ArgUpper(i))
            {
                case "LEN": getLen = true; break;
                case "IDX": getIdx = true; break;
                case "WITHMATCHLEN": withMatchLen = true; break;
                case "MINMATCHLEN" when i + 1 < ctx.Argc:
                    minMatchLen = ctx.ArgLong(++i);
                    if (minMatchLen < 0) minMatchLen = 0;
                    break;
                default: throw new RedisException(Errors.Syntax);
            }
        }
        if (getLen && getIdx) throw new RedisException("ERR If you want both the length and indexes, please just use IDX.");

        int alen = a.Length, blen = b.Length;
        var dp = new int[alen + 1, blen + 1];
        for (int i = 1; i <= alen; i++)
            for (int j = 1; j <= blen; j++)
                dp[i, j] = a[i - 1] == b[j - 1] ? dp[i - 1, j - 1] + 1 : Math.Max(dp[i - 1, j], dp[i, j - 1]);
        int idx = dp[alen, blen];
        if (getLen) return R.Int(idx);

        var result = new char[idx];
        var matches = new List<Reply>();
        int ai = alen, bi = blen, arangeStart = alen, arangeEnd = 0, brangeStart = 0, brangeEnd = 0;
        int k = idx;
        while (ai > 0 && bi > 0)
        {
            bool emitRange = false;
            if (a[ai - 1] == b[bi - 1])
            {
                result[--k] = a[ai - 1];
                if (arangeStart == alen)
                {
                    arangeStart = ai - 1; arangeEnd = ai - 1;
                    brangeStart = bi - 1; brangeEnd = bi - 1;
                }
                else if (arangeStart == ai && brangeStart == bi)
                {
                    arangeStart--; brangeStart--;
                }
                else emitRange = true;
                if (arangeStart == 0 || brangeStart == 0) emitRange = true;
                ai--; bi--;
            }
            else
            {
                if (dp[ai - 1, bi] > dp[ai, bi - 1]) ai--; else bi--;
                if (arangeStart != alen) emitRange = true;
            }
            if (emitRange)
            {
                int matchLen = arangeEnd - arangeStart + 1;
                if (getIdx && (minMatchLen == 0 || matchLen >= minMatchLen))
                {
                    var m = new List<Reply> { R.Arr(R.Int(arangeStart), R.Int(arangeEnd)), R.Arr(R.Int(brangeStart), R.Int(brangeEnd)) };
                    if (withMatchLen) m.Add(R.Int(matchLen));
                    matches.Add(R.Arr(m));
                }
                arangeStart = alen; // restart at the next match (same as Redis)
            }
        }
        if (getIdx) return R.Map(("matches", R.Arr(matches)), ("len", R.Int(idx)));
        return R.Bulk(new string(result));
    }

    [RedisCommand("digest", 2, "readonly fast", 1, 1, 1, Group = "string", Summary = "Returns the XXH3 hash of a string value.", Since = "8.4.0")]
    public static Reply DigestCmd(CommandContext ctx)
    {
        var v = GetString(ctx, ctx.Arg(1));
        return v == null ? R.Nil : R.Bulk(Digest(v));
    }

    [RedisCommand("delex", -2, "write fast", 1, 1, 1, Group = "string", Summary = "Conditionally removes the specified key based on value or digest comparison.", Since = "8.4.0")]
    public static Reply DelEx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        if (ctx.Argc == 2) return KeyCommands.Del(ctx);
        if (ctx.Argc != 4) throw new RedisException(Errors.Syntax);
        var opt = ctx.ArgUpper(2);
        var arg = ctx.Arg(3);
        var obj = ctx.Db.Lookup(key, updateStats: false);
        if (obj == null) return R.Zero;
        if (obj is not RString s) throw new RedisException(Errors.WrongType);
        bool match = opt switch
        {
            "IFEQ" => s.Value == arg,
            "IFNE" => s.Value != arg,
            "IFDEQ" => string.Equals(Digest(s.Value), arg, StringComparison.OrdinalIgnoreCase),
            "IFDNE" => !string.Equals(Digest(s.Value), arg, StringComparison.OrdinalIgnoreCase),
            _ => throw new RedisException(Errors.Syntax),
        };
        if (!match) return R.Zero;
        ctx.Db.Delete(key);
        ctx.Notify(NotifyFlags.Generic, "del", key);
        ctx.PropagateAs("DEL", key);
        return R.One;
    }
}
