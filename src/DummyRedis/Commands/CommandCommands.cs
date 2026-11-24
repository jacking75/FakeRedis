using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Commands;

/// <summary>COMMAND and its subcommands (Redis 7+ reply shapes).</summary>
public static class CommandCommands
{
    private static readonly string[] FlagOrder =
    [
        "write", "readonly", "denyoom", "module", "admin", "pubsub", "noscript", "blocking", "loading", "stale", "skip_monitor",
        "skip_slowlog", "asking", "fast", "no_auth", "no_mandatory_keys", "no_async_loading", "no_multi", "movablekeys", "allow_busy",
    ];

    private static readonly string[] CategoryOrder =
    [
        "keyspace", "read", "write", "set", "sortedset", "list", "hash", "string", "bitmap", "hyperloglog", "geo", "stream",
        "pubsub", "admin", "fast", "slow", "blocking", "dangerous", "connection", "transaction", "scripting",
    ];

    public static IEnumerable<string> FlagNames(CommandInfo c)
    {
        var flags = c.Flags.Select(f => f == "no_script" ? "noscript" : f).ToHashSet();
        if (c.KeyExtractor != null) flags.Add("movablekeys");
        return FlagOrder.Where(flags.Contains);
    }

    public static IEnumerable<string> CategoryNames(CommandInfo c)
        => CategoryOrder.Where(c.AclCategories.Contains).Concat(c.AclCategories.Where(x => !CategoryOrder.Contains(x)).Order(StringComparer.Ordinal));

    /// <summary>Key spec flags approximated from the command flags (Redis key specs are not modelled).</summary>
    private static string[] KeySpecFlags(CommandInfo c)
    {
        if (c.Name is "del" or "unlink" or "getdel" or "lpop" or "rpop" or "spop" or "zpopmin" or "zpopmax") return ["RW", "ACCESS", "DELETE"];
        if (c.IsWrite) return c.Name is "set" or "mset" or "setex" or "psetex" or "restore" ? ["OW", "UPDATE"] : ["RW", "UPDATE"];
        return ["RO", "ACCESS"];
    }

    private static Reply KeySpecs(CommandInfo c)
    {
        if (c.KeyExtractor != null)
        {
            return R.Arr(R.Map(
                ("flags", R.Set(KeySpecFlags(c).Select(R.Simple))),
                ("begin_search", R.Map(("type", R.Bulk("unknown")), ("spec", R.Map(Array.Empty<KeyValuePair<Reply, Reply>>())))),
                ("find_keys", R.Map(("type", R.Bulk("unknown")), ("spec", R.Map(Array.Empty<KeyValuePair<Reply, Reply>>()))))));
        }
        if (c.FirstKey <= 0) return R.EmptyArray;
        long last = c.LastKey < 0 ? c.LastKey : c.LastKey - c.FirstKey;
        return R.Arr(R.Map(
            ("flags", R.Set(KeySpecFlags(c).Select(R.Simple))),
            ("begin_search", R.Map(("type", R.Bulk("index")), ("spec", R.Map(("index", R.Int(c.FirstKey)))))),
            ("find_keys", R.Map(("type", R.Bulk("range")), ("spec", R.Map(("lastkey", R.Int(last)), ("keystep", R.Int(Math.Max(1, c.Step))), ("limit", R.Int(0))))))));
    }

    public static Reply Info(CommandInfo? c)
    {
        if (c == null) return R.Null;
        return R.Arr(
            R.Bulk(c.Name),
            R.Int(c.Arity),
            R.Set(FlagNames(c).Select(R.Simple)),
            R.Int(c.KeyExtractor != null ? 0 : c.FirstKey),
            R.Int(c.KeyExtractor != null ? 0 : c.LastKey),
            R.Int(c.KeyExtractor != null || c.FirstKey == 0 ? 0 : Math.Max(1, c.Step)),
            R.Set(CategoryNames(c).Select(x => R.Simple("@" + x))),
            R.Set(Array.Empty<Reply>()),
            KeySpecs(c),
            R.Arr(c.Subcommands.Values.OrderBy(s => s.Name, StringComparer.Ordinal).Select(Info)));
    }

    public static Reply Docs(CommandInfo c)
    {
        var items = new List<(string, Reply)>
        {
            ("summary", R.Text(c.Summary)),
            ("since", R.Bulk(c.Since)),
            ("group", R.Bulk(c.Group)),
            ("complexity", R.Text(string.IsNullOrEmpty(c.Complexity) ? "O(1)" : c.Complexity)),
        };
        if (c.HasFlag("module")) items.Add(("module", R.Bulk(ModuleOf(c) ?? "")));
        if (c.Subcommands.Count > 0)
            items.Add(("subcommands", R.Map(c.Subcommands.Values.OrderBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new KeyValuePair<Reply, Reply>(R.Bulk(s.Name), Docs(s))))));
        return R.Map(items.ToArray());
    }

    /// <summary>Bundled module that owns a command (by name prefix), used by COMMAND LIST FILTERBY MODULE.</summary>
    public static string? ModuleOf(CommandInfo c)
    {
        var n = (c.Parent?.Name ?? c.Name).ToLowerInvariant();
        if (n.StartsWith("json.")) return "ReJSON";
        if (n.StartsWith("ft.") || n.StartsWith("_ft.")) return "search";
        if (n.StartsWith("ts.")) return "timeseries";
        if (n.StartsWith("bf.") || n.StartsWith("cf.") || n.StartsWith("cms.") || n.StartsWith("topk.") || n.StartsWith("tdigest.")) return "bf";
        if (n.Length > 1 && n[0] == 'v' && (n.StartsWith("vadd") || n.StartsWith("vsim") || n.StartsWith("vrem") || n.StartsWith("vcard") || n.StartsWith("vdim")
            || n.StartsWith("vemb") || n.StartsWith("vinfo") || n.StartsWith("vlinks") || n.StartsWith("vrandmember") || n.StartsWith("vsetattr") || n.StartsWith("vgetattr")
            || n.StartsWith("vismember") || n.StartsWith("vrange"))) return "vectorset";
        return null;
    }

    [RedisCommand("command", -1, "loading stale", Group = "server", Since = "2.8.13", Complexity = "O(N) where N is the total number of Redis commands",
        Summary = "Returns detailed information about all commands.", AclCategories = "connection")]
    public static Reply Command(CommandContext ctx)
    {
        if (ctx.Argc > 1) throw new RedisException($"ERR unknown subcommand '{ctx.Arg(1)}'. Try COMMAND HELP.");
        return R.Arr(ctx.Server.Commands.All.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(Info));
    }

    [RedisCommand("command|count", 2, "loading stale", Group = "server", Since = "2.8.13", Summary = "Returns a count of commands.", AclCategories = "connection")]
    public static Reply Count(CommandContext ctx) => R.Int(ctx.Server.Commands.All.Count);

    [RedisCommand("command|list", -2, "loading stale", Group = "server", Since = "7.0.0", Complexity = "O(N) where N is the total number of Redis commands",
        Summary = "Returns a list of command names.", AclCategories = "connection")]
    public static Reply List(CommandContext ctx)
    {
        IEnumerable<CommandInfo> cmds = ctx.Server.Commands.All.Values.OrderBy(c => c.Name, StringComparer.Ordinal)
            .SelectMany(c => c.Subcommands.Values.OrderBy(s => s.Name, StringComparer.Ordinal).Prepend(c));
        if (ctx.Argc > 2)
        {
            if (ctx.Argc != 5 || !ctx.ArgIs(2, "FILTERBY")) throw new RedisException(Errors.Syntax);
            var val = ctx.Arg(4);
            if (ctx.ArgIs(3, "MODULE")) cmds = cmds.Where(c => ModuleOf(c) == val);
            else if (ctx.ArgIs(3, "ACLCAT")) cmds = cmds.Where(c => c.AclCategories.Contains(val.ToLowerInvariant()));
            else if (ctx.ArgIs(3, "PATTERN")) cmds = cmds.Where(c => RStr.GlobMatch(val, c.Name, nocase: true));
            else throw new RedisException(Errors.Syntax);
        }
        return R.BulkArr(cmds.Select(c => c.Name));
    }

    [RedisCommand("command|info", -2, "loading stale", Group = "server", Since = "2.8.13", Complexity = "O(N) where N is the number of commands to look up",
        Summary = "Returns information about one, multiple or all commands.", AclCategories = "connection")]
    public static Reply CmdInfo(CommandContext ctx)
    {
        if (ctx.Argc == 2) return R.Arr(ctx.Server.Commands.All.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(Info));
        return R.Arr(ctx.Args.Skip(2).Select(n => Info(ctx.Server.Commands.FindFull(n))));
    }

    [RedisCommand("command|docs", -2, "loading stale", Group = "server", Since = "7.0.0", Complexity = "O(N) where N is the number of commands to look up",
        Summary = "Returns documentary information about one, multiple or all commands.", AclCategories = "connection")]
    public static Reply CmdDocs(CommandContext ctx)
    {
        IEnumerable<CommandInfo> cmds = ctx.Argc == 2
            ? ctx.Server.Commands.All.Values.OrderBy(c => c.Name, StringComparer.Ordinal)
            : ctx.Args.Skip(2).Select(n => ctx.Server.Commands.FindFull(n)).Where(c => c != null)!;
        return R.Map(cmds.Select(c => new KeyValuePair<Reply, Reply>(R.Bulk(c.Name), Docs(c))));
    }

    private static (CommandInfo cmd, List<string> args, List<int> keys) GetKeysCommon(CommandContext ctx)
    {
        var args = ctx.Args.Skip(2).ToList();
        var cmd = ctx.Server.Commands.Find(args[0]);
        if (cmd != null && cmd.Subcommands.Count > 0 && args.Count >= 2)
        {
            var sub = cmd.Subcommands.GetValueOrDefault(args[1]);
            if (sub != null) cmd = sub;
            else if (cmd.Handler == null) cmd = null;
        }
        if (cmd == null) throw new RedisException("ERR Invalid command specified");
        if (cmd.FirstKey <= 0 && cmd.KeyExtractor == null) throw new RedisException("ERR The command has no key arguments");
        if ((cmd.Arity > 0 && cmd.Arity != args.Count) || args.Count < -cmd.Arity)
            throw new RedisException("ERR Invalid number of arguments specified for command");
        var keys = cmd.GetKeyPositions(args);
        if (keys.Count == 0 && !cmd.HasFlag("no_mandatory_keys")) throw new RedisException("ERR Invalid arguments specified for command");
        return (cmd, args, keys);
    }

    [RedisCommand("command|getkeys", -3, "loading stale", Group = "server", Since = "2.8.13", Complexity = "O(N) where N is the number of arguments to the command",
        Summary = "Extracts the key names from an arbitrary command.", AclCategories = "connection")]
    public static Reply GetKeys(CommandContext ctx)
    {
        var (_, args, keys) = GetKeysCommon(ctx);
        return R.BulkArr(keys.Select(i => args[i]));
    }

    [RedisCommand("command|getkeysandflags", -3, "loading stale", Group = "server", Since = "7.0.0", Complexity = "O(N) where N is the number of arguments to the command",
        Summary = "Extracts the key names and access flags for an arbitrary command.", AclCategories = "connection")]
    public static Reply GetKeysAndFlags(CommandContext ctx)
    {
        var (cmd, args, keys) = GetKeysCommon(ctx);
        var flags = KeySpecFlags(cmd);
        return R.Arr(keys.Select(i => R.Arr(R.Bulk(args[i]), R.Set(flags.Select(R.Simple)))));
    }

    [RedisCommand("command|help", 2, "loading stale", Group = "server", Since = "5.0.0", Summary = "Returns helpful text about the different subcommands.", AclCategories = "connection")]
    public static Reply Help(CommandContext ctx) => ConnectionCommands.Help("COMMAND",
        "(no subcommand)",
        "    Return details about all Redis commands.",
        "COUNT",
        "    Return the total number of commands in this Redis server.",
        "LIST",
        "    Return a list of all commands in this Redis server.",
        "INFO [<command-name> ...]",
        "    Return details about multiple Redis commands.",
        "    If no command names are given, documentation details for all",
        "    commands are returned.",
        "DOCS [<command-name> ...]",
        "    Return documentation details about multiple Redis commands.",
        "    If no command names are given, documentation details for all",
        "    commands are returned.",
        "GETKEYS <full-command>",
        "    Return the keys from a full Redis command.",
        "GETKEYSANDFLAGS <full-command>",
        "    Return the keys and the access flags from a full Redis command.");
}
