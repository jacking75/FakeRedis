using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

public static class KeyCommands
{
    [RedisCommand("del", -2, "write", 1, -1, 1, Group = "generic", Summary = "Deletes one or more keys.", Complexity = "O(N)")]
    public static Reply Del(CommandContext ctx)
    {
        long n = 0;
        for (int i = 1; i < ctx.Argc; i++)
        {
            if (ctx.Db.Delete(ctx.Arg(i)))
            {
                n++;
                ctx.Notify(NotifyFlags.Generic, "del", ctx.Arg(i));
            }
        }
        return R.Int(n);
    }

    [RedisCommand("unlink", -2, "write fast", 1, -1, 1, Group = "generic", Summary = "Asynchronously deletes one or more keys.", Since = "4.0.0", Complexity = "O(1) for each key removed regardless of its size.")]
    public static Reply Unlink(CommandContext ctx) => Del(ctx);

    [RedisCommand("exists", -2, "readonly fast", 1, -1, 1, Group = "generic", Summary = "Determines whether one or more keys exist.")]
    public static Reply Exists(CommandContext ctx)
    {
        long n = 0;
        for (int i = 1; i < ctx.Argc; i++)
            if (ctx.Db.Lookup(ctx.Arg(i), updateStats: false) != null) n++;
        return R.Int(n);
    }

    [RedisCommand("touch", -2, "readonly fast", 1, -1, 1, Group = "generic", Summary = "Returns the number of existing keys out of those specified after updating the time they were last accessed.", Since = "3.2.1")]
    public static Reply Touch(CommandContext ctx) => Exists(ctx);

    [RedisCommand("type", 2, "readonly fast", 1, 1, 1, Group = "generic", Summary = "Determines the type of value stored at a key.")]
    public static Reply Type(CommandContext ctx)
    {
        var o = ctx.Db.Lookup(ctx.Arg(1), updateStats: false);
        return R.Simple(o?.TypeName ?? "none");
    }

    [RedisCommand("keys", 2, "readonly", Group = "generic", Summary = "Returns all key names that match a pattern.", Complexity = "O(N)", AclCategories = "keyspace dangerous")]
    public static Reply Keys(CommandContext ctx)
    {
        var pattern = ctx.Arg(1);
        bool all = pattern == "*";
        return R.BulkArr(ctx.Db.KeysSnapshot().Where(k => all || RStr.GlobMatch(pattern, k)));
    }

    [RedisCommand("randomkey", 1, "readonly", Group = "generic", Summary = "Returns a random key name from the database.", AclCategories = "keyspace")]
    public static Reply RandomKey(CommandContext ctx) => R.Bulk(ctx.Db.RandomKey());

    [RedisCommand("dbsize", 1, "readonly fast", Group = "server", Summary = "Returns the number of keys in the database.", AclCategories = "keyspace")]
    public static Reply DbSize(CommandContext ctx) => R.Int(ctx.Db.Count);

    /// <summary>Parses "cursor" argument the way Redis does.</summary>
    public static long ParseCursor(string s)
    {
        if (!ulong.TryParse(s, System.Globalization.NumberStyles.None, null, out var c)) throw new RedisException("ERR invalid cursor");
        return (long)Math.Min(c, long.MaxValue);
    }

    [RedisCommand("scan", -2, "readonly", Group = "generic", Summary = "Iterates over the key names in the database.", Since = "2.8.0", Complexity = "O(1) for every call. O(N) for a complete iteration.", AclCategories = "keyspace")]
    public static Reply Scan(CommandContext ctx)
    {
        long cursor = ParseCursor(ctx.Arg(1));
        string? match = null, type = null;
        long count = 10;
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "MATCH") && i + 1 < ctx.Argc) match = ctx.Arg(++i);
            else if (ctx.ArgIs(i, "COUNT") && i + 1 < ctx.Argc)
            {
                count = ctx.ArgLong(++i);
                if (count < 1) throw new RedisException(Errors.Syntax);
            }
            else if (ctx.ArgIs(i, "TYPE") && i + 1 < ctx.Argc) type = ctx.Arg(++i);
            else throw new RedisException(Errors.Syntax);
        }
        var keys = ctx.Db.ScanKeys(cursor, (int)Math.Min(count, int.MaxValue), out var next);
        var result = new List<Reply>();
        foreach (var k in keys)
        {
            if (match != null && match != "*" && !RStr.GlobMatch(match, k)) continue;
            if (type != null)
            {
                var o = ctx.Db.Peek(k);
                if (o == null || !string.Equals(o.TypeName, type, StringComparison.OrdinalIgnoreCase)) continue;
            }
            else if (!ctx.Db.Exists(k)) continue;
            result.Add(R.Bulk(k));
        }
        return R.Arr(R.Bulk(next.ToString()), R.Arr(result));
    }

    [RedisCommand("rename", 3, "write", 1, 2, 1, Group = "generic", Summary = "Renames a key and overwrites the destination.")]
    public static Reply Rename(CommandContext ctx) => RenameGeneric(ctx, nx: false);

    [RedisCommand("renamenx", 3, "write fast", 1, 2, 1, Group = "generic", Summary = "Renames a key only when the target key name doesn't exist.")]
    public static Reply RenameNx(CommandContext ctx) => RenameGeneric(ctx, nx: true);

    private static Reply RenameGeneric(CommandContext ctx, bool nx)
    {
        var db = ctx.Db;
        string src = ctx.Arg(1), dst = ctx.Arg(2);
        var obj = db.Lookup(src, updateStats: false) ?? throw new RedisException(Errors.NoSuchKey);
        if (src == dst) return nx ? R.Zero : R.Ok;
        if (nx && db.Exists(dst)) return R.Zero;
        long expire = db.GetExpire(src);
        db.Delete(src);
        db.Set(dst, obj);
        if (expire >= 0) db.SetExpire(dst, expire);
        ctx.Notify(NotifyFlags.Generic, "rename_from", src);
        ctx.Notify(NotifyFlags.Generic, "rename_to", dst);
        return nx ? R.One : R.Ok;
    }

    [RedisCommand("copy", -3, "write denyoom", 1, 2, 1, Group = "generic", Summary = "Copies the value of a key to a new key.", Since = "6.2.0", Complexity = "O(N) worst case for collections")]
    public static Reply Copy(CommandContext ctx)
    {
        string src = ctx.Arg(1), dst = ctx.Arg(2);
        var dstDb = ctx.Db;
        bool replace = false;
        for (int i = 3; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "REPLACE")) replace = true;
            else if (ctx.ArgIs(i, "DB") && i + 1 < ctx.Argc)
            {
                if (!RStr.TryParseLong(ctx.Arg(++i), out var dbi) || dbi is < int.MinValue or > int.MaxValue) throw new RedisException(Errors.NotInteger);
                if (dbi < 0 || dbi >= ctx.Server.Databases.Length) throw new RedisException("ERR DB index is out of range");
                dstDb = ctx.Server.Databases[dbi];
            }
            else throw new RedisException(Errors.Syntax);
        }
        if (src == dst && dstDb == ctx.Db) throw new RedisException("ERR source and destination objects are the same");
        var obj = ctx.Db.Lookup(src, updateStats: false);
        if (obj == null) return R.Zero;
        if (dstDb.Exists(dst))
        {
            if (!replace) return R.Zero;
            dstDb.Delete(dst);
        }
        long expire = ctx.Db.GetExpire(src);
        dstDb.Set(dst, obj.Clone());
        if (expire >= 0) dstDb.SetExpire(dst, expire);
        ctx.Server.Notify(dstDb, NotifyFlags.Generic, "copy_to", dst);
        return R.One;
    }

    [RedisCommand("move", 3, "write fast", 1, 1, 1, Group = "generic", Summary = "Moves a key to another database.")]
    public static Reply Move(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(2), out var dbi) || dbi is < int.MinValue or > int.MaxValue) throw new RedisException(Errors.NotInteger);
        if (dbi < 0 || dbi >= ctx.Server.Databases.Length) throw new RedisException("ERR DB index is out of range");
        var target = ctx.Server.Databases[dbi];
        if (target == ctx.Db) throw new RedisException("ERR source and destination objects are the same");
        var key = ctx.Arg(1);
        var obj = ctx.Db.Lookup(key, updateStats: false);
        if (obj == null) return R.Zero;
        if (target.Exists(key)) return R.Zero;
        long expire = ctx.Db.GetExpire(key);
        ctx.Db.Delete(key);
        target.Set(key, obj);
        if (expire >= 0) target.SetExpire(key, expire);
        ctx.Notify(NotifyFlags.Generic, "move_from", key);
        ctx.Server.Notify(target, NotifyFlags.Generic, "move_to", key);
        return R.One;
    }

    // ---------------- expiration ----------------

    [RedisCommand("expire", -3, "write fast", 1, 1, 1, Group = "generic", Summary = "Sets the expiration time of a key in seconds.")]
    public static Reply Expire(CommandContext ctx) => ExpireGeneric(ctx, relative: true, unitMs: 1000);

    [RedisCommand("pexpire", -3, "write fast", 1, 1, 1, Group = "generic", Summary = "Sets the expiration time of a key in milliseconds.", Since = "2.6.0")]
    public static Reply PExpire(CommandContext ctx) => ExpireGeneric(ctx, relative: true, unitMs: 1);

    [RedisCommand("expireat", -3, "write fast", 1, 1, 1, Group = "generic", Summary = "Sets the expiration time of a key to a Unix timestamp.", Since = "1.2.0")]
    public static Reply ExpireAt(CommandContext ctx) => ExpireGeneric(ctx, relative: false, unitMs: 1000);

    [RedisCommand("pexpireat", -3, "write fast", 1, 1, 1, Group = "generic", Summary = "Sets the expiration time of a key to a Unix milliseconds timestamp.", Since = "2.6.0")]
    public static Reply PExpireAt(CommandContext ctx) => ExpireGeneric(ctx, relative: false, unitMs: 1);

    private static Reply ExpireGeneric(CommandContext ctx, bool relative, long unitMs)
    {
        var key = ctx.Arg(1);
        long when = ctx.ArgLong(2);
        bool nx = false, xx = false, gt = false, lt = false;
        for (int i = 3; i < ctx.Argc; i++)
        {
            switch (ctx.ArgUpper(i))
            {
                case "NX": nx = true; break;
                case "XX": xx = true; break;
                case "GT": gt = true; break;
                case "LT": lt = true; break;
                default: throw new RedisException($"ERR Unsupported option {ctx.Arg(i)}");
            }
        }
        if (nx && (xx || gt || lt)) throw new RedisException("ERR NX and XX, GT or LT options at the same time are not compatible");
        if (gt && lt) throw new RedisException("ERR GT and LT options at the same time are not compatible");

        string cmdName = ctx.Command.Name;
        long ms;
        try
        {
            ms = checked(when * unitMs);
            if (relative) ms = checked(ms + ctx.NowMs);
        }
        catch (OverflowException) { throw new RedisException($"ERR invalid expire time in '{cmdName}' command"); }
        if (ms > long.MaxValue / 2 && relative) throw new RedisException($"ERR invalid expire time in '{cmdName}' command");

        var db = ctx.Db;
        if (db.Lookup(key, updateStats: false) == null) return R.Zero;
        long current = db.GetExpire(key);
        if (nx && current != -1) return R.Zero;
        if (xx && current == -1) return R.Zero;
        if (gt && (current == -1 || ms <= current)) return R.Zero;
        if (lt && current != -1 && ms >= current) return R.Zero;

        if (ms <= ctx.NowMs)
        {
            db.Delete(key);
            ctx.Notify(NotifyFlags.Generic, "del", key);
            ctx.PropagateAs("DEL", key);
            return R.One;
        }
        db.SetExpire(key, ms);
        ctx.Notify(NotifyFlags.Generic, "expire", key);
        ctx.PropagateAs("PEXPIREAT", key, ms.ToString());
        return R.One;
    }

    private static Reply TtlGeneric(CommandContext ctx, bool ms, bool absolute)
    {
        var key = ctx.Arg(1);
        if (ctx.Db.Lookup(key, updateStats: false) == null) return R.MinusTwo;
        long exp = ctx.Db.GetExpire(key);
        if (exp == -1) return R.MinusOne;
        if (absolute) return R.Int(ms ? exp : (exp + 500) / 1000); // ttlGenericCommand rounds
        long ttl = Math.Max(0, exp - ctx.NowMs);
        return R.Int(ms ? ttl : (ttl + 500) / 1000);
    }

    [RedisCommand("ttl", 2, "readonly fast", 1, 1, 1, Group = "generic", Summary = "Returns the expiration time in seconds of a key.")]
    public static Reply Ttl(CommandContext ctx) => TtlGeneric(ctx, false, false);

    [RedisCommand("pttl", 2, "readonly fast", 1, 1, 1, Group = "generic", Summary = "Returns the expiration time in milliseconds of a key.", Since = "2.6.0")]
    public static Reply PTtl(CommandContext ctx) => TtlGeneric(ctx, true, false);

    [RedisCommand("expiretime", 2, "readonly fast", 1, 1, 1, Group = "generic", Summary = "Returns the expiration time of a key as a Unix timestamp.", Since = "7.0.0")]
    public static Reply ExpireTime(CommandContext ctx) => TtlGeneric(ctx, false, true);

    [RedisCommand("pexpiretime", 2, "readonly fast", 1, 1, 1, Group = "generic", Summary = "Returns the expiration time of a key as a Unix milliseconds timestamp.", Since = "7.0.0")]
    public static Reply PExpireTime(CommandContext ctx) => TtlGeneric(ctx, true, true);

    [RedisCommand("persist", 2, "write fast", 1, 1, 1, Group = "generic", Summary = "Removes the expiration time of a key.", Since = "2.2.0")]
    public static Reply Persist(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        if (ctx.Db.Lookup(key, updateStats: false) == null) return R.Zero;
        if (!ctx.Db.Persist(key)) return R.Zero;
        ctx.Notify(NotifyFlags.Generic, "persist", key);
        return R.One;
    }

    // ---------------- OBJECT ----------------

    [RedisCommand("object|encoding", 3, "readonly", 2, 2, 1, Group = "generic", Summary = "Returns the internal encoding of a Redis object.", Since = "2.2.3")]
    public static Reply ObjectEncoding(CommandContext ctx)
    {
        var o = ctx.Db.Peek(ctx.Arg(2));
        return o == null ? R.Nil : R.Bulk(o.Encoding);
    }

    [RedisCommand("object|refcount", 3, "readonly", 2, 2, 1, Group = "generic", Summary = "Returns the reference count of a value of a key.", Since = "2.2.3")]
    public static Reply ObjectRefCount(CommandContext ctx)
    {
        var o = ctx.Db.Peek(ctx.Arg(2));
        if (o == null) return R.Nil;
        if (o is RString s && RStr.TryParseLong(s.Value, out var n) && n >= 0 && n < 10000) return R.Int(int.MaxValue);
        return R.One;
    }

    [RedisCommand("object|idletime", 3, "readonly", 2, 2, 1, Group = "generic", Summary = "Returns the time since the last access to a Redis object.", Since = "2.2.3")]
    public static Reply ObjectIdleTime(CommandContext ctx)
    {
        var o = ctx.Db.Peek(ctx.Arg(2));
        if (o == null) return R.Nil;
        if (ctx.Server.Config.Get("maxmemory-policy").Contains("lfu"))
            throw new RedisException("ERR An LRU maxmemory policy is not selected, access time not tracked. Please note that when switching between policies at runtime LRU and LFU data will take some time to adjust.");
        return R.Int(Math.Max(0, (ctx.NowMs - o.LastAccessMs) / 1000));
    }

    [RedisCommand("object|freq", 3, "readonly", 2, 2, 1, Group = "generic", Summary = "Returns the logarithmic access frequency counter of a Redis object.", Since = "4.0.0")]
    public static Reply ObjectFreq(CommandContext ctx)
    {
        var o = ctx.Db.Peek(ctx.Arg(2));
        if (o == null) return R.Nil;
        if (!ctx.Server.Config.Get("maxmemory-policy").Contains("lfu"))
            throw new RedisException("ERR An LFU maxmemory policy is not selected, access frequency not tracked. Please note that when switching between policies at runtime LRU and LFU data will take some time to adjust.");
        return R.Int(o.Frequency);
    }

    [RedisCommand("object|help", 2, "loading stale", Group = "generic", AclCategories = "keyspace", Summary = "Returns helpful text about the different subcommands.", Since = "6.2.0")]
    public static Reply ObjectHelp(CommandContext ctx) => ConnectionCommands.Help("OBJECT",
        "ENCODING <key>", "    Return the kind of internal representation used in order to store the value",
        "    associated with a <key>.",
        "FREQ <key>", "    Return the access frequency index of the <key>. The returned integer is",
        "    proportional to the logarithm of the recent access frequency of the key.",
        "IDLETIME <key>", "    Return the idle time of the <key>, that is the approximated number of",
        "    seconds elapsed since the last access to the key.",
        "REFCOUNT <key>", "    Return the number of references of the value associated with the specified",
        "    <key>.");

    // ---------------- databases ----------------

    private static void ParseFlushMode(CommandContext ctx, int idx)
    {
        if (ctx.Argc > idx + 1) throw new RedisException(Errors.Syntax);
        if (ctx.Argc == idx + 1 && !ctx.ArgIs(idx, "ASYNC") && !ctx.ArgIs(idx, "SYNC")) throw new RedisException(Errors.Syntax);
    }

    [RedisCommand("flushdb", -1, "write", Group = "server", Summary = "Removes all keys from the current database.", AclCategories = "keyspace dangerous")]
    public static Reply FlushDb(CommandContext ctx)
    {
        ParseFlushMode(ctx, 1);
        ctx.Db.Clear();
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("flushall", -1, "write", Group = "server", Summary = "Removes all keys from all databases.", AclCategories = "keyspace dangerous")]
    public static Reply FlushAll(CommandContext ctx)
    {
        ParseFlushMode(ctx, 1);
        ctx.Server.FlushAll();
        ctx.Server.Dirty++;
        ctx.Server.Extensions.TryGetValue("on-flushall", out var hook);
        (hook as Action)?.Invoke();
        return R.Ok;
    }

    [RedisCommand("swapdb", 3, "write fast", Group = "server", Summary = "Swaps two Redis databases.", Since = "4.0.0", AclCategories = "keyspace dangerous")]
    public static Reply SwapDb(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(1), out var a)) throw new RedisException("ERR invalid first DB index");
        if (!RStr.TryParseLong(ctx.Arg(2), out var b)) throw new RedisException("ERR invalid second DB index");
        int n = ctx.Server.Databases.Length;
        if (a < 0 || a >= n || b < 0 || b >= n) throw new RedisException("ERR DB index is out of range");
        if (a != b) ctx.Server.SwapDb((int)a, (int)b);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("wait", 3, "blocking", Group = "generic", Summary = "Blocks until the asynchronous replication of all preceding write commands sent by the connection is completed.", Since = "3.0.0", AclCategories = "connection")]
    public static Reply Wait(CommandContext ctx)
    {
        ctx.ArgLong(1);
        var t = ctx.ArgLong(2, "ERR timeout is not an integer or out of range");
        if (t < 0) throw new RedisException(Errors.TimeoutNegative);
        return R.Zero;
    }

    [RedisCommand("waitaof", 4, "blocking", Group = "generic", Summary = "Blocks until all of the preceding write commands sent by the connection are written to the append-only file of the master and/or replicas.", Since = "7.2.0", AclCategories = "connection")]
    public static Reply WaitAof(CommandContext ctx)
    {
        var numLocal = ctx.ArgLong(1);
        ctx.ArgLong(2);
        var t = ctx.ArgLong(3, "ERR timeout is not an integer or out of range");
        if (t < 0) throw new RedisException(Errors.TimeoutNegative);
        bool aof = ctx.Server.Config.GetBool("appendonly");
        if (numLocal > 0 && !aof) throw new RedisException("ERR WAITAOF cannot be used when numlocal is set but appendonly is disabled.");
        return R.Arr(R.Int(aof ? 1 : 0), R.Zero);
    }
}
