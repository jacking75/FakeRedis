using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Commands;

public static class TransactionCommands
{
    [RedisCommand("multi", 1, "noscript loading stale fast allow_busy no_multi", Group = "transactions", Summary = "Starts a transaction.")]
    public static Reply Multi(CommandContext ctx)
    {
        if (ctx.Client.InMulti) throw new RedisException("ERR MULTI calls can not be nested");
        ctx.Client.InMulti = true;
        ctx.Client.MultiError = false;
        ctx.Client.MultiQueue.Clear();
        return R.Ok;
    }

    [RedisCommand("discard", 1, "noscript loading stale fast allow_busy", Group = "transactions", Summary = "Discards a transaction.")]
    public static Reply Discard(CommandContext ctx)
    {
        if (!ctx.Client.InMulti) throw new RedisException("ERR DISCARD without MULTI");
        Clear(ctx);
        return R.Ok;
    }

    private static void Clear(CommandContext ctx)
    {
        ctx.Client.InMulti = false;
        ctx.Client.MultiError = false;
        ctx.Client.MultiQueue = new List<List<string>>();
        ctx.Server.UnwatchAll(ctx.Client);
    }

    [RedisCommand("exec", 1, "noscript loading stale skip_slowlog", Group = "transactions", Summary = "Executes all commands in a transaction.")]
    public static Reply Exec(CommandContext ctx)
    {
        var c = ctx.Client;
        if (!c.InMulti) throw new RedisException("ERR EXEC without MULTI");
        if (c.MultiError)
        {
            Clear(ctx);
            throw new RedisException("EXECABORT Transaction discarded because of previous errors.");
        }
        if (c.DirtyCas)
        {
            Clear(ctx);
            return new NullReply(asNullArrayInResp2: true);
        }
        var queue = c.MultiQueue;
        Clear(ctx);

        bool anyWrite = queue.Any(q => ctx.Server.Resolve(q, out _)?.IsWrite == true);
        if (anyWrite) ctx.Server.Propagate(c.DbIndex, ["MULTI"]);
        var replies = new List<Reply>(queue.Count);
        foreach (var args in queue)
            replies.Add(ctx.Server.Execute(c, args, inMulti: true));
        if (anyWrite) ctx.Server.Propagate(c.DbIndex, ["EXEC"]);
        return R.Arr(replies);
    }

    [RedisCommand("watch", -2, "noscript loading stale fast allow_busy no_multi", 1, -1, 1, Group = "transactions", Summary = "Monitors changes to keys to determine the execution of a transaction.", Since = "2.2.0")]
    public static Reply Watch(CommandContext ctx)
    {
        if (ctx.Client.InMulti) throw new RedisException("ERR WATCH inside MULTI is not allowed");
        for (int i = 1; i < ctx.Argc; i++)
        {
            ctx.Db.ExpireIfNeeded(ctx.Arg(i));
            ctx.Server.Watch(ctx.Client, ctx.Client.DbIndex, ctx.Arg(i));
        }
        return R.Ok;
    }

    [RedisCommand("unwatch", 1, "noscript loading stale fast allow_busy", Group = "transactions", Summary = "Forgets about watched keys of a transaction.", Since = "2.2.0")]
    public static Reply Unwatch(CommandContext ctx)
    {
        ctx.Server.UnwatchAll(ctx.Client);
        return R.Ok;
    }
}
