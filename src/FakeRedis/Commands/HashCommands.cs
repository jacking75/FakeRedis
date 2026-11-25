using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>Hash commands (t_hash.c), including per-field expiration (Redis 7.4+) and HGETDEL/HGETEX/HSETEX (8.0).</summary>
public static class HashCommands
{
    /// <summary>EB_EXPIRE_TIME_MAX: max absolute field expiration time in ms.</summary>
    private const long MaxAbsTimeMs = (1L << 48) - 1;

    /// <summary>Reads a hash after lazily expiring its fields. Returns null if missing (or emptied by expiration).</summary>
    internal static RHash? GetHash(CommandContext ctx, string key, bool write = false)
    {
        var h = ctx.Db.Get<RHash>(key);
        if (h == null) return null;
        if (h.FieldExpires.Count > 0)
        {
            long dirty = ctx.Server.Dirty;
            ctx.Server.ExpireHashFields(ctx.Db, key, h);
            // field expiration already propagated HDEL; a read-only command must not be propagated because of it
            if (!write && ctx.Server.Dirty != dirty) ctx.PreventPropagation();
        }
        return h.IsEmpty ? null : h;
    }

    private static RHash GetOrCreateHash(CommandContext ctx, string key)
    {
        var h = GetHash(ctx, key, true);
        if (h != null) { ctx.Db.Touch(key); return h; }
        return ctx.Db.GetOrCreate(key, () => new RHash());
    }

    private static void SetField(RHash h, string field, string value, bool keepTtl = false)
    {
        h.Fields[field] = value;
        if (!keepTtl) h.FieldExpires.Remove(field);
    }

    private static bool DeleteField(RHash h, string field)
    {
        h.FieldExpires.Remove(field);
        return h.Fields.Remove(field);
    }

    private static bool Resp3(CommandContext ctx) => ctx.Client.Protocol >= 3;

    // ---------------- set ----------------

    [RedisCommand("hset", -4, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Creates or modifies the value of a field in a hash.", Complexity = "O(1) for each field/value pair added")]
    public static Reply HSet(CommandContext ctx)
    {
        if (ctx.Argc % 2 == 1) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
        var key = ctx.Arg(1);
        var h = GetOrCreateHash(ctx, key);
        long created = 0;
        for (int i = 2; i < ctx.Argc; i += 2)
        {
            if (!h.Fields.ContainsKey(ctx.Arg(i))) created++;
            SetField(h, ctx.Arg(i), ctx.Arg(i + 1));
        }
        ctx.Notify(NotifyFlags.Hash, "hset", key);
        return R.Int(created);
    }

    [RedisCommand("hmset", -4, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Sets the values of multiple fields.", Complexity = "O(N)")]
    public static Reply HMSet(CommandContext ctx)
    {
        HSet(ctx);
        return R.Ok;
    }

    [RedisCommand("hsetnx", 4, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Sets the value of a field in a hash only when the field doesn't exist.")]
    public static Reply HSetNx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var h = GetHash(ctx, key, true);
        if (h != null && h.Fields.ContainsKey(ctx.Arg(2))) return R.Zero;
        h = GetOrCreateHash(ctx, key);
        SetField(h, ctx.Arg(2), ctx.Arg(3));
        ctx.Notify(NotifyFlags.Hash, "hset", key);
        return R.One;
    }

    // ---------------- read ----------------

    [RedisCommand("hget", 3, "readonly fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns the value of a field in a hash.")]
    public static Reply HGet(CommandContext ctx)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        return R.Bulk(h != null && h.Fields.TryGetValue(ctx.Arg(2), out var v) ? v : null);
    }

    [RedisCommand("hmget", -3, "readonly fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns the values of all fields in a hash.", Complexity = "O(N)")]
    public static Reply HMGet(CommandContext ctx)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
            res.Add(R.Bulk(h != null && h.Fields.TryGetValue(ctx.Arg(i), out var v) ? v : null));
        return R.Arr(res);
    }

    [RedisCommand("hgetall", 2, "readonly", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns all fields and values in a hash.", Complexity = "O(N)")]
    public static Reply HGetAll(CommandContext ctx)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        if (h == null) return R.Map(Array.Empty<KeyValuePair<Reply, Reply>>());
        return R.Map(h.Fields.Select(kv => new KeyValuePair<Reply, Reply>(R.Bulk(kv.Key), R.Bulk(kv.Value))));
    }

    [RedisCommand("hkeys", 2, "readonly", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns all fields in a hash.", Complexity = "O(N)")]
    public static Reply HKeys(CommandContext ctx) => R.BulkArr(GetHash(ctx, ctx.Arg(1))?.Fields.Keys.ToList() ?? []);

    [RedisCommand("hvals", 2, "readonly", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns all values in a hash.", Complexity = "O(N)")]
    public static Reply HVals(CommandContext ctx) => R.BulkArr(GetHash(ctx, ctx.Arg(1))?.Fields.Values.ToList() ?? []);

    [RedisCommand("hlen", 2, "readonly fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Returns the number of fields in a hash.")]
    public static Reply HLen(CommandContext ctx) => R.Int(GetHash(ctx, ctx.Arg(1))?.Fields.Count ?? 0);

    [RedisCommand("hstrlen", 3, "readonly fast", 1, 1, 1, Group = "hash", Since = "3.2.0", Summary = "Returns the length of the value of a field.")]
    public static Reply HStrLen(CommandContext ctx)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        return R.Int(h != null && h.Fields.TryGetValue(ctx.Arg(2), out var v) ? v.Length : 0);
    }

    [RedisCommand("hexists", 3, "readonly fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Determines whether a field exists in a hash.")]
    public static Reply HExists(CommandContext ctx)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        return R.Int(h != null && h.Fields.ContainsKey(ctx.Arg(2)));
    }

    [RedisCommand("hdel", -3, "write fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Deletes one or more fields and their values from a hash. Deletes the hash if no fields remain.", Complexity = "O(N)")]
    public static Reply HDel(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var h = GetHash(ctx, key, true);
        if (h == null) return R.Zero;
        long n = 0;
        for (int i = 2; i < ctx.Argc; i++)
            if (DeleteField(h, ctx.Arg(i))) n++;
        if (n > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Hash, "hdel", key);
            ctx.Db.RemoveIfEmpty(key);
        }
        return R.Int(n);
    }

    // ---------------- increments ----------------

    [RedisCommand("hincrby", 4, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "2.0.0", Summary = "Increments the integer value of a field in a hash by a number. Uses 0 as initial value if the field doesn't exist.")]
    public static Reply HIncrBy(CommandContext ctx)
    {
        long incr = ctx.ArgLong(3);
        var key = ctx.Arg(1);
        var field = ctx.Arg(2);
        var existing = GetHash(ctx, key, true);
        long cur = 0;
        if (existing != null && existing.Fields.TryGetValue(field, out var s) && !RStr.TryParseLong(s, out cur))
            throw new RedisException("ERR hash value is not an integer");
        if ((incr < 0 && cur < 0 && incr < long.MinValue - cur) || (incr > 0 && cur > 0 && incr > long.MaxValue - cur))
            throw new RedisException(Errors.Overflow);
        long nv = cur + incr;
        var h = GetOrCreateHash(ctx, key);
        SetField(h, field, RStr.FormatLong(nv), keepTtl: true);
        ctx.Notify(NotifyFlags.Hash, "hincrby", key);
        return R.Int(nv);
    }

    [RedisCommand("hincrbyfloat", 4, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "2.6.0", Summary = "Increments the floating point value of a field by a number. Uses 0 as initial value if the field doesn't exist.")]
    public static Reply HIncrByFloat(CommandContext ctx)
    {
        if (!LongDouble.TryParse(ctx.Arg(3), out var incr)) throw new RedisException(Errors.NotFloat);
        if (!incr.IsFinite) throw new RedisException("ERR value is NaN or Infinity");
        var key = ctx.Arg(1);
        var field = ctx.Arg(2);
        var existing = GetHash(ctx, key, true);
        LongDouble cur = default;
        if (existing != null && existing.Fields.TryGetValue(field, out var s) && !LongDouble.TryParse(s, out cur))
            throw new RedisException("ERR hash value is not a float");
        var nv = cur + incr;
        if (!nv.IsFinite) throw new RedisException("ERR increment would produce NaN or Infinity");
        var str = nv.ToHumanString();
        var h = GetOrCreateHash(ctx, key);
        SetField(h, field, str, keepTtl: true);
        ctx.Notify(NotifyFlags.Hash, "hincrbyfloat", key);
        ctx.PropagateAs("HSET", key, field, str);
        return R.Bulk(str);
    }

    // ---------------- random / scan ----------------

    [RedisCommand("hrandfield", -2, "readonly", 1, 1, 1, Group = "hash", Since = "6.2.0", Summary = "Returns one or more random fields from a hash.", Complexity = "O(N) where N is the number of fields returned")]
    public static Reply HRandField(CommandContext ctx)
    {
        if (ctx.Argc == 2)
        {
            var h1 = GetHash(ctx, ctx.Arg(1));
            if (h1 == null) return R.Nil;
            return R.Bulk(h1.Fields.Keys.ElementAt(Random.Shared.Next(h1.Fields.Count)));
        }
        long count = Coll.RangeLong(ctx, 2, -long.MaxValue, long.MaxValue);
        bool withValues = false;
        if (ctx.Argc > 4 || (ctx.Argc == 4 && !ctx.ArgIs(3, "WITHVALUES"))) throw new RedisException(Errors.Syntax);
        if (ctx.Argc == 4)
        {
            withValues = true;
            if (count < -long.MaxValue / 2 || count > long.MaxValue / 2) throw new RedisException("ERR value is out of range");
        }
        var h = GetHash(ctx, ctx.Arg(1));
        if (h == null || count == 0) return R.EmptyArray;
        var fields = h.Fields.ToList();
        var picked = new List<KeyValuePair<string, string>>();
        if (count < 0)
            for (long i = 0; i < -count; i++) picked.Add(fields[Random.Shared.Next(fields.Count)]);
        else
            foreach (var i in Coll.RandomDistinct(fields.Count, (int)Math.Min(count, fields.Count))) picked.Add(fields[i]);
        return PairsReply(ctx, picked.Select(kv => (kv.Key, (Reply)R.Bulk(kv.Value))), withValues);
    }

    /// <summary>member [value] list: flat in RESP2, nested pairs in RESP3 when values are included.</summary>
    internal static Reply PairsReply(CommandContext ctx, IEnumerable<(string Item, Reply Value)> items, bool withValues)
    {
        var res = new List<Reply>();
        foreach (var (item, value) in items)
        {
            if (!withValues) res.Add(R.Bulk(item));
            else if (Resp3(ctx)) res.Add(R.Arr(R.Bulk(item), value));
            else { res.Add(R.Bulk(item)); res.Add(value); }
        }
        return R.Arr(res);
    }

    [RedisCommand("hscan", -3, "readonly", 1, 1, 1, Group = "hash", Since = "2.8.0", Summary = "Iterates over fields and values of a hash.", Complexity = "O(1) for every call. O(N) for a complete iteration.")]
    public static Reply HScan(CommandContext ctx) =>
        Coll.Scan(ctx, () => GetHash(ctx, ctx.Arg(1)), o => ((RHash)o).Fields.Select(kv => (kv.Key, (string?)kv.Value)).ToList());

    // ---------------- field expiration ----------------

    private static RedisException ExpireTimeError(CommandContext ctx) => new($"ERR invalid expire time in '{ctx.Command.Name}' command");

    /// <summary>parseExpireTime of t_hash.c: returns absolute unix ms.</summary>
    private static long ParseExpireTime(CommandContext ctx, int i, bool seconds, long basetime)
    {
        long v = ctx.ArgLong(i);
        if (v < 0) throw new RedisException("ERR invalid expire time, must be >= 0");
        if (seconds)
        {
            if (v > MaxAbsTimeMs / 1000) throw ExpireTimeError(ctx);
            v *= 1000;
        }
        if (v > MaxAbsTimeMs - basetime) throw ExpireTimeError(ctx);
        return v + basetime;
    }

    private enum Cond { None, Nx, Xx, Gt, Lt }

    private static Reply HExpireGeneric(CommandContext ctx, bool relative, bool seconds)
    {
        var key = ctx.Arg(1);
        var h = GetHash(ctx, key, true);
        long at = ParseExpireTime(ctx, 2, seconds, relative ? ctx.NowMs : 0);
        int numFieldsAt = 4;
        var cond = Cond.None;
        switch (ctx.ArgUpper(3))
        {
            case "NX": cond = Cond.Nx; numFieldsAt++; break;
            case "XX": cond = Cond.Xx; numFieldsAt++; break;
            case "GT": cond = Cond.Gt; numFieldsAt++; break;
            case "LT": cond = Cond.Lt; numFieldsAt++; break;
        }
        var fields = Coll.ParseFieldsBlock(ctx, numFieldsAt);
        if (h == null) return R.Arr(fields.Select(_ => R.MinusTwo));

        var res = new List<Reply>();
        var updated = new List<string>();
        var deleted = new List<string>();
        foreach (var f in fields)
        {
            if (!h.Fields.ContainsKey(f)) { res.Add(R.MinusTwo); continue; }
            bool hasTtl = h.FieldExpires.TryGetValue(f, out var cur);
            bool ok = cond switch
            {
                Cond.Nx => !hasTtl,
                Cond.Xx => hasTtl,
                Cond.Gt => hasTtl && at > cur,
                Cond.Lt => !hasTtl || at < cur,
                _ => true,
            };
            if (!ok) { res.Add(R.Zero); continue; }
            if (at <= ctx.NowMs)
            {
                DeleteField(h, f);
                deleted.Add(f);
                res.Add(R.Int(2));
                continue;
            }
            h.FieldExpires[f] = at; h.UsedFieldTtl = true;
            updated.Add(f);
            res.Add(R.One);
        }

        if (updated.Count == 0 && deleted.Count == 0) { ctx.PreventPropagation(); return R.Arr(res); }
        ctx.Db.Touch(key);
        ctx.PreventPropagation();
        if (deleted.Count > 0)
        {
            ctx.PropagateAsList(["HDEL", key, .. deleted]);
            ctx.Notify(NotifyFlags.Hash, "hdel", key);
        }
        if (updated.Count > 0)
        {
            ctx.Db.TrackFieldTtl(key);
            var p = new List<string> { "HPEXPIREAT", key, at.ToString() };
            if (cond != Cond.None) p.Add(cond.ToString().ToUpperInvariant());
            p.Add("FIELDS");
            p.Add(updated.Count.ToString());
            p.AddRange(updated);
            ctx.PropagateAsList(p);
            ctx.Notify(NotifyFlags.Hash, "hexpire", key);
        }
        ctx.Db.RemoveIfEmpty(key);
        return R.Arr(res);
    }

    [RedisCommand("hexpire", -6, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Set expiry for hash field using relative time to expire (seconds)", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HExpire(CommandContext ctx) => HExpireGeneric(ctx, true, true);

    [RedisCommand("hpexpire", -6, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Set expiry for hash field using relative time to expire (milliseconds)", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HPExpire(CommandContext ctx) => HExpireGeneric(ctx, true, false);

    [RedisCommand("hexpireat", -6, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Set expiry for hash field using an absolute Unix timestamp (seconds)", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HExpireAt(CommandContext ctx) => HExpireGeneric(ctx, false, true);

    [RedisCommand("hpexpireat", -6, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Set expiry for hash field using an absolute Unix timestamp (milliseconds)", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HPExpireAt(CommandContext ctx) => HExpireGeneric(ctx, false, false);

    private static Reply HTtlGeneric(CommandContext ctx, bool seconds, bool absolute)
    {
        var h = GetHash(ctx, ctx.Arg(1));
        var fields = Coll.ParseFieldsBlock(ctx, 3);
        var res = new List<Reply>();
        foreach (var f in fields)
        {
            if (h == null || !h.Fields.ContainsKey(f)) { res.Add(R.MinusTwo); continue; }
            if (!h.FieldExpires.TryGetValue(f, out var at)) { res.Add(R.MinusOne); continue; }
            long basetime = absolute ? 0 : ctx.NowMs;
            res.Add(R.Int(seconds ? (at + 999 - basetime) / 1000 : at - basetime));
        }
        return R.Arr(res);
    }

    [RedisCommand("httl", -5, "readonly fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Returns the TTL in seconds of a hash field.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HTtl(CommandContext ctx) => HTtlGeneric(ctx, true, false);

    [RedisCommand("hpttl", -5, "readonly fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Returns the TTL in milliseconds of a hash field.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HPTtl(CommandContext ctx) => HTtlGeneric(ctx, false, false);

    [RedisCommand("hexpiretime", -5, "readonly fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Returns the expiration time of a hash field as a Unix timestamp, in seconds.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HExpireTime(CommandContext ctx) => HTtlGeneric(ctx, true, true);

    [RedisCommand("hpexpiretime", -5, "readonly fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Returns the expiration time of a hash field as a Unix timestamp, in msec.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HPExpireTime(CommandContext ctx) => HTtlGeneric(ctx, false, true);

    [RedisCommand("hpersist", -5, "write fast", 1, 1, 1, Group = "hash", Since = "7.4.0", Summary = "Removes the expiration time for each specified field", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HPersist(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var h = GetHash(ctx, key, true);
        var fields = Coll.ParseFieldsBlock(ctx, 3);
        var res = new List<Reply>();
        bool changed = false;
        foreach (var f in fields)
        {
            if (h == null || !h.Fields.ContainsKey(f)) { res.Add(R.MinusTwo); continue; }
            if (!h.FieldExpires.Remove(f)) { res.Add(R.MinusOne); continue; }
            changed = true;
            res.Add(R.One);
        }
        if (changed)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Hash, "hpersist", key);
        }
        return R.Arr(res);
    }

    // ---------------- Redis 8.0: HGETDEL / HGETEX / HSETEX ----------------

    [RedisCommand("hgetdel", -5, "write fast", 1, 1, 1, Group = "hash", Since = "8.0.0", Summary = "Returns the value of a field and deletes it from the hash.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HGetDel(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var fields = Coll.ParseFieldsBlock(ctx, 3);
        var h = GetHash(ctx, key, true);
        var res = new List<Reply>();
        var deleted = new List<string>();
        foreach (var f in fields)
        {
            if (h != null && h.Fields.TryGetValue(f, out var v))
            {
                res.Add(R.Bulk(v));
                DeleteField(h, f);
                deleted.Add(f);
            }
            else res.Add(R.Nil);
        }
        if (deleted.Count > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Hash, "hdel", key);
            ctx.Db.RemoveIfEmpty(key);
            ctx.PropagateAsList(["HDEL", key, .. deleted]);
        }
        return R.Arr(res);
    }

    [RedisCommand("hgetex", -5, "write fast", 1, 1, 1, Group = "hash", Since = "8.0.0", Summary = "Get the value of one or more fields of a given hash key, and optionally set their expiration.", Complexity = "O(N) where N is the number of specified fields")]
    public static Reply HGetEx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        long? at = null;
        bool persist = false;
        int firstField = -1, numFields = 0;
        for (int i = 2; i < ctx.Argc; i++)
        {
            var a = ctx.ArgUpper(i);
            if (a == "FIELDS")
            {
                if (firstField != -1) throw new RedisException("ERR FIELDS argument specified multiple times");
                if (i + 1 >= ctx.Argc) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                numFields = (int)Coll.RangeLong(ctx, i + 1, 1, int.MaxValue, "ERR Number of fields must be a positive integer");
                firstField = i + 2;
                if ((long)firstField + numFields > ctx.Argc) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                i = firstField + numFields - 1;
            }
            else if (a is "EX" or "PX" or "EXAT" or "PXAT" or "PERSIST")
            {
                if (at != null || persist) throw new RedisException("ERR Only one of EX, PX, EXAT, PXAT or PERSIST arguments can be specified");
                if (a == "PERSIST") { persist = true; continue; }
                if (i + 1 >= ctx.Argc) throw new RedisException("ERR missing expire time");
                at = ParseExpireTime(ctx, ++i, a is "EX" or "EXAT", a is "EX" or "PX" ? ctx.NowMs : 0);
            }
            else throw new RedisException("ERR unknown argument");
        }
        if (firstField == -1) throw new RedisException("ERR missing FIELDS argument");
        var fields = Enumerable.Range(firstField, numFields).Select(ctx.Arg).ToList();

        var h = GetHash(ctx, key, true);
        var res = new List<Reply>();
        var expired = new List<string>();
        var deleted = new List<string>();
        var persisted = new List<string>();
        foreach (var f in fields)
        {
            if (h == null || !h.Fields.TryGetValue(f, out var v)) { res.Add(R.Nil); continue; }
            res.Add(R.Bulk(v));
            if (at != null)
            {
                if (at.Value <= ctx.NowMs) { DeleteField(h, f); deleted.Add(f); }
                else { h.FieldExpires[f] = at.Value; h.UsedFieldTtl = true; expired.Add(f); }
            }
            else if (persist && h.FieldExpires.Remove(f)) persisted.Add(f);
        }
        ctx.PreventPropagation();
        if (expired.Count + deleted.Count + persisted.Count > 0)
        {
            ctx.Db.Touch(key);
            if (expired.Count > 0)
            {
                ctx.Db.TrackFieldTtl(key);
                ctx.Notify(NotifyFlags.Hash, "hexpire", key);
                ctx.PropagateAsList(["HPEXPIREAT", key, at!.Value.ToString(), "FIELDS", expired.Count.ToString(), .. expired]);
            }
            if (persisted.Count > 0)
            {
                ctx.Notify(NotifyFlags.Hash, "hpersist", key);
                ctx.PropagateAsList(["HPERSIST", key, "FIELDS", persisted.Count.ToString(), .. persisted]);
            }
            if (deleted.Count > 0)
            {
                ctx.Notify(NotifyFlags.Hash, "hdel", key);
                ctx.PropagateAsList(["HDEL", key, .. deleted]);
                ctx.Db.RemoveIfEmpty(key);
            }
        }
        return R.Arr(res);
    }

    [RedisCommand("hsetex", -6, "write denyoom fast", 1, 1, 1, Group = "hash", Since = "8.0.0", Summary = "Set the value of one or more fields of a given hash key, and optionally set their expiration.", Complexity = "O(N) where N is the number of fields being set.")]
    public static Reply HSetEx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        long? at = null;
        bool keepTtl = false, fnx = false, fxx = false;
        int firstField = -1, numFields = 0;
        for (int i = 2; i < ctx.Argc; i++)
        {
            var a = ctx.ArgUpper(i);
            if (a == "FIELDS")
            {
                if (firstField != -1) throw new RedisException("ERR FIELDS argument specified multiple times");
                if (i + 1 >= ctx.Argc) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                numFields = (int)Coll.RangeLong(ctx, i + 1, 1, int.MaxValue, "ERR invalid number of fields");
                firstField = i + 2;
                if ((long)firstField + numFields * 2L > ctx.Argc) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                i = firstField + numFields * 2 - 1;
            }
            else if (a is "EX" or "PX" or "EXAT" or "PXAT" or "KEEPTTL")
            {
                if (at != null || keepTtl) throw new RedisException("ERR Only one of EX, PX, EXAT, PXAT or KEEPTTL arguments can be specified");
                if (a == "KEEPTTL") { keepTtl = true; continue; }
                if (i + 1 >= ctx.Argc) throw new RedisException("ERR missing expire time");
                at = ParseExpireTime(ctx, ++i, a is "EX" or "EXAT", a is "EX" or "PX" ? ctx.NowMs : 0);
            }
            else if (a is "FNX" or "FXX")
            {
                if (fnx || fxx) throw new RedisException("ERR Only one of FXX or FNX arguments can be specified");
                if (a == "FNX") fnx = true; else fxx = true;
            }
            else throw new RedisException("ERR unknown argument");
        }
        if (firstField == -1) throw new RedisException("ERR missing FIELDS argument");

        var h = GetHash(ctx, key, true);
        var fields = new List<string>();
        for (int i = 0; i < numFields; i++) fields.Add(ctx.Arg(firstField + i * 2));
        if (fnx && h != null && fields.Any(h.Fields.ContainsKey)) return R.Zero;
        if (fxx && (h == null || !fields.All(h.Fields.ContainsKey))) return R.Zero;

        h = GetOrCreateHash(ctx, key);
        for (int i = 0; i < numFields; i++)
            SetField(h, ctx.Arg(firstField + i * 2), ctx.Arg(firstField + i * 2 + 1), keepTtl);
        ctx.Notify(NotifyFlags.Hash, "hset", key);
        if (at != null)
        {
            if (at.Value <= ctx.NowMs)
            {
                foreach (var f in fields) DeleteField(h, f);
                ctx.Notify(NotifyFlags.Hash, "hdel", key);
                ctx.PropagateAsList(["HDEL", key, .. fields.Distinct()]);
                ctx.Db.RemoveIfEmpty(key);
            }
            else
            {
                foreach (var f in fields) h.FieldExpires[f] = at.Value;
                h.UsedFieldTtl = true;
                ctx.Db.TrackFieldTtl(key);
                ctx.Notify(NotifyFlags.Hash, "hexpire", key);
                var p = new List<string> { "HSETEX", key };
                if (fnx) p.Add("FNX");
                if (fxx) p.Add("FXX");
                p.AddRange(["PXAT", at.Value.ToString(), "FIELDS", numFields.ToString()]);
                for (int i = firstField; i < firstField + numFields * 2; i++) p.Add(ctx.Arg(i));
                ctx.PropagateAsList(p);
            }
        }
        return R.One;
    }
}
