using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Commands;

public static class PubSubCommands
{
    private static Reply SubscribeGeneric(CommandContext ctx, string kind, Func<Client, string, bool> op)
    {
        for (int i = 1; i < ctx.Argc; i++)
        {
            op(ctx.Client, ctx.Arg(i));
            ctx.Client.SendPush(R.Bulk(kind), R.Bulk(ctx.Arg(i)), R.Int(kind == "ssubscribe" ? ctx.Client.ShardChannels.Count : ctx.Client.SubscriptionCount - ctx.Client.ShardChannels.Count));
        }
        return NoReply.Instance;
    }

    private static Reply UnsubscribeGeneric(CommandContext ctx, string kind, HashSet<string> current, Func<Client, string, bool> op)
    {
        var targets = ctx.Argc > 1 ? ctx.Args.Skip(1).ToList() : current.ToList();
        Func<int> count = kind == "sunsubscribe"
            ? () => ctx.Client.ShardChannels.Count
            : () => ctx.Client.Channels.Count + ctx.Client.Patterns.Count;
        if (targets.Count == 0)
        {
            ctx.Client.SendPush(R.Bulk(kind), R.Nil, R.Int(count()));
            return NoReply.Instance;
        }
        foreach (var t in targets)
        {
            op(ctx.Client, t);
            ctx.Client.SendPush(R.Bulk(kind), R.Bulk(t), R.Int(count()));
        }
        return NoReply.Instance;
    }

    [RedisCommand("subscribe", -2, "pubsub noscript loading stale", Group = "pubsub", Summary = "Listens for messages published to channels.", Since = "2.0.0")]
    public static Reply Subscribe(CommandContext ctx)
    {
        if (ctx.InMulti) throw new RedisException("ERR Command not allowed inside a transaction");
        return SubscribeGeneric(ctx, "subscribe", ctx.Server.PubSub.Subscribe);
    }

    [RedisCommand("psubscribe", -2, "pubsub noscript loading stale", Group = "pubsub", Summary = "Listens for messages published to channels that match one or more patterns.", Since = "2.0.0")]
    public static Reply PSubscribe(CommandContext ctx)
    {
        if (ctx.InMulti) throw new RedisException("ERR Command not allowed inside a transaction");
        return SubscribeGeneric(ctx, "psubscribe", ctx.Server.PubSub.PSubscribe);
    }

    [RedisCommand("ssubscribe", -2, "pubsub noscript loading stale", 1, -1, 1, Group = "pubsub", Summary = "Listens for messages published to shard channels.", Since = "7.0.0")]
    public static Reply SSubscribe(CommandContext ctx)
    {
        if (ctx.InMulti) throw new RedisException("ERR Command not allowed inside a transaction");
        return SubscribeGeneric(ctx, "ssubscribe", ctx.Server.PubSub.SSubscribe);
    }

    [RedisCommand("unsubscribe", -1, "pubsub noscript loading stale", Group = "pubsub", Summary = "Stops listening to messages posted to channels.", Since = "2.0.0")]
    public static Reply Unsubscribe(CommandContext ctx) => UnsubscribeGeneric(ctx, "unsubscribe", ctx.Client.Channels, ctx.Server.PubSub.Unsubscribe);

    [RedisCommand("punsubscribe", -1, "pubsub noscript loading stale", Group = "pubsub", Summary = "Stops listening to messages published to channels that match one or more patterns.", Since = "2.0.0")]
    public static Reply PUnsubscribe(CommandContext ctx) => UnsubscribeGeneric(ctx, "punsubscribe", ctx.Client.Patterns, ctx.Server.PubSub.PUnsubscribe);

    [RedisCommand("sunsubscribe", -1, "pubsub noscript loading stale", 1, -1, 1, Group = "pubsub", Summary = "Stops listening to messages posted to shard channels.", Since = "7.0.0")]
    public static Reply SUnsubscribe(CommandContext ctx) => UnsubscribeGeneric(ctx, "sunsubscribe", ctx.Client.ShardChannels, ctx.Server.PubSub.SUnsubscribe);

    [RedisCommand("publish", 3, "pubsub loading stale fast may_replicate", Group = "pubsub", Summary = "Posts a message to a channel.", Since = "2.0.0")]
    public static Reply Publish(CommandContext ctx) => R.Int(ctx.Server.PubSub.Publish(ctx.Arg(1), ctx.Arg(2)));

    [RedisCommand("spublish", 3, "pubsub loading stale fast may_replicate", 1, 1, 1, Group = "pubsub", Summary = "Post a message to a shard channel", Since = "7.0.0")]
    public static Reply SPublish(CommandContext ctx) => R.Int(ctx.Server.PubSub.SPublish(ctx.Arg(1), ctx.Arg(2)));

    [RedisCommand("pubsub|channels", -2, "pubsub loading stale", Group = "pubsub", Summary = "Returns the active channels.", Since = "2.8.0")]
    public static Reply Channels(CommandContext ctx)
    {
        var pattern = ctx.Argc > 2 ? ctx.Arg(2) : null;
        return R.BulkArr(ctx.Server.PubSub.Channels.Keys.Where(c => pattern == null || RStr.GlobMatch(pattern, c)));
    }

    [RedisCommand("pubsub|shardchannels", -2, "pubsub loading stale", Group = "pubsub", Summary = "Returns the active shard channels.", Since = "7.0.0")]
    public static Reply ShardChannels(CommandContext ctx)
    {
        var pattern = ctx.Argc > 2 ? ctx.Arg(2) : null;
        return R.BulkArr(ctx.Server.PubSub.ShardChannels.Keys.Where(c => pattern == null || RStr.GlobMatch(pattern, c)));
    }

    [RedisCommand("pubsub|numsub", -2, "pubsub loading stale", Group = "pubsub", Summary = "Returns a count of subscribers to channels.", Since = "2.8.0")]
    public static Reply NumSub(CommandContext ctx)
    {
        var items = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            items.Add(R.Bulk(ctx.Arg(i)));
            items.Add(R.Int(ctx.Server.PubSub.Channels.TryGetValue(ctx.Arg(i), out var s) ? s.Count : 0));
        }
        return R.Arr(items);
    }

    [RedisCommand("pubsub|shardnumsub", -2, "pubsub loading stale", Group = "pubsub", Summary = "Returns the count of subscribers of shard channels.", Since = "7.0.0")]
    public static Reply ShardNumSub(CommandContext ctx)
    {
        var items = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            items.Add(R.Bulk(ctx.Arg(i)));
            items.Add(R.Int(ctx.Server.PubSub.ShardChannels.TryGetValue(ctx.Arg(i), out var s) ? s.Count : 0));
        }
        return R.Arr(items);
    }

    [RedisCommand("pubsub|numpat", 2, "pubsub loading stale", Group = "pubsub", Summary = "Returns a count of unique pattern subscriptions.", Since = "2.8.0")]
    public static Reply NumPat(CommandContext ctx) => R.Int(ctx.Server.PubSub.Patterns.Count);

    [RedisCommand("pubsub|help", 2, "loading stale", Group = "pubsub", Summary = "Returns helpful text about the different subcommands.", Since = "6.2.0")]
    public static Reply Help(CommandContext ctx) => ConnectionCommands.Help("PUBSUB",
        "CHANNELS [<pattern>]", "    Return the currently active channels matching a <pattern> (default: '*').",
        "NUMPAT", "    Return number of subscriptions to patterns.",
        "NUMSUB [<channel> ...]", "    Return the number of subscribers for the specified channels, excluding",
        "    pattern subscriptions(default: no channels).",
        "SHARDCHANNELS [<pattern>]", "    Return the currently active shard level channels matching a <pattern> (default: '*').",
        "SHARDNUMSUB [<shardchannel> ...]", "    Return the number of subscribers for the specified shard level channel(s)");
}
