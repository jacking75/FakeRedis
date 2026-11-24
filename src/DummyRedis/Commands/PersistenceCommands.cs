using DummyRedis.Persistence;
using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Commands;

/// <summary>SAVE, BGSAVE, LASTSAVE, BGREWRITEAOF, DUMP, RESTORE, RESTORE-ASKING.</summary>
public static class PersistenceCommands
{
    [RedisCommand("save", 1, "admin noscript no_async_loading no_multi", Group = "server", Since = "1.0.0", Complexity = "O(N) where N is the total number of keys in all databases",
        Summary = "Synchronously saves the database(s) to disk.")]
    public static Reply Save(CommandContext ctx)
    {
        ctx.PreventPropagation();
        if (!RdbPersistence.Save(ctx.Server)) throw new RedisException("ERR");
        return R.Ok;
    }

    [RedisCommand("bgsave", -1, "admin noscript no_async_loading", Group = "server", Since = "1.0.0", Complexity = "O(1)",
        Summary = "Asynchronously saves the database(s) to disk.")]
    public static Reply BgSave(CommandContext ctx)
    {
        if (ctx.Argc > 1 && !(ctx.Argc == 2 && ctx.ArgIs(1, "SCHEDULE"))) throw new RedisException(Errors.Syntax);
        ctx.PreventPropagation();
        // DummyRedis saves synchronously (no fork); the reply is the same as Redis'.
        RdbPersistence.Save(ctx.Server);
        return R.Simple("Background saving started");
    }

    [RedisCommand("lastsave", 1, "loading stale fast", Group = "server", Since = "1.0.0", AclCategories = "admin dangerous",
        Summary = "Returns the Unix timestamp of the last successful save to disk.")]
    public static Reply LastSave(CommandContext ctx) => R.Int(ctx.Server.LastSaveUnix);

    [RedisCommand("bgrewriteaof", 1, "admin noscript no_async_loading", Group = "server", Since = "1.0.0", Complexity = "O(1)",
        Summary = "Asynchronously rewrites the append-only file to disk.")]
    public static Reply BgRewriteAof(CommandContext ctx)
    {
        ctx.PreventPropagation();
        var aof = PersistenceState.Of(ctx.Server).Aof ?? throw new RedisException("ERR AOF is not available");
        aof.Rewrite();
        return R.Simple("Background append only file rewriting started");
    }

    [RedisCommand("dump", 2, "readonly", 1, 1, 1, Group = "generic", Since = "2.6.0", Complexity = "O(1) to access the key and additional O(N*M) to serialize it",
        Summary = "Returns a serialized representation of the value stored at a key.", AclCategories = "keyspace")]
    public static Reply Dump(CommandContext ctx)
    {
        var obj = ctx.Db.Lookup(ctx.Arg(1));
        if (obj == null) return R.Nil;
        if (obj is Storage.RHash h) ctx.Server.ExpireHashFields(ctx.Db, ctx.Arg(1), h);
        obj = ctx.Db.Peek(ctx.Arg(1));
        if (obj == null) return R.Nil;
        return R.Bulk(RdbPersistence.CreateDumpPayload(obj, ctx.Server.Config.GetBool("rdbcompression")));
    }

    [RedisCommand("restore", -4, "write denyoom", 1, 1, 1, Group = "generic", Since = "2.6.0", Complexity = "O(1) to create the new key and additional O(N*M) to reconstruct the serialized value",
        Summary = "Creates a key from the serialized representation of a value.", AclCategories = "keyspace dangerous")]
    public static Reply Restore(CommandContext ctx) => DoRestore(ctx);

    [RedisCommand("restore-asking", -4, "write denyoom asking", 1, 1, 1, Group = "server", Since = "3.0.0", Complexity = "O(1) to create the new key and additional O(N*M) to reconstruct the serialized value",
        Summary = "An internal command for migrating keys in a cluster.", AclCategories = "keyspace dangerous")]
    public static Reply RestoreAsking(CommandContext ctx) => DoRestore(ctx);

    private static Reply DoRestore(CommandContext ctx)
    {
        bool replace = false, absttl = false;
        long lruIdle = -1, lfuFreq = -1;
        for (int j = 4; j < ctx.Argc; j++)
        {
            int additional = ctx.Argc - j - 1;
            if (ctx.ArgIs(j, "REPLACE")) replace = true;
            else if (ctx.ArgIs(j, "ABSTTL")) absttl = true;
            else if (ctx.ArgIs(j, "IDLETIME") && additional >= 1 && lfuFreq == -1)
            {
                lruIdle = ctx.ArgLong(j + 1);
                if (lruIdle < 0) throw new RedisException("ERR Invalid IDLETIME value, must be >= 0");
                j++;
            }
            else if (ctx.ArgIs(j, "FREQ") && additional >= 1 && lruIdle == -1)
            {
                lfuFreq = ctx.ArgLong(j + 1);
                if (lfuFreq < 0 || lfuFreq > 255) throw new RedisException("ERR Invalid FREQ value, must be >= 0 and <= 255");
                j++;
            }
            else throw new RedisException(Errors.Syntax);
        }

        var key = ctx.Arg(1);
        if (!replace && ctx.Db.Exists(key)) throw new RedisException("BUSYKEY Target key name already exists.");

        long ttl = ctx.ArgLong(2);
        if (ttl < 0) throw new RedisException("ERR Invalid TTL value, must be >= 0");

        var obj = RdbPersistence.ParseDumpPayload(ctx.Arg(3), ctx.NowMs);

        bool deleted = replace && ctx.Db.Delete(key);
        if (ttl > 0 && !absttl) ttl += ctx.NowMs;
        if (ttl > 0 && ttl <= ctx.NowMs && !ctx.Server.Loading)
        {
            // already expired: behave like Redis (the key is just deleted, if it existed)
            if (deleted)
            {
                ctx.PropagateAs("DEL", key);
                ctx.Notify(NotifyFlags.Generic, "del", key);
            }
            else ctx.PreventPropagation();
            return R.Ok;
        }

        ctx.Db.Set(key, obj);
        if (ttl > 0)
        {
            ctx.Db.SetExpire(key, ttl);
            if (!absttl)
            {
                var args = ctx.Args.ToList();
                args[2] = ttl.ToString(System.Globalization.CultureInfo.InvariantCulture);
                args.Add("ABSTTL");
                ctx.PropagateAsList(args);
            }
        }
        long now = ctx.NowMs;
        if (lruIdle >= 0) obj.LastAccessMs = now - lruIdle * 1000;
        if (lfuFreq >= 0) obj.Frequency = (int)lfuFreq;
        ctx.Notify(NotifyFlags.Generic, "restore", key);
        return R.Ok;
    }
}
