using FakeRedis.Protocol;
using FakeRedis.Server;

namespace FakeRedis.Commands;

public static class ConnectionCommands
{
    [RedisCommand("ping", -1, "fast", Group = "connection", Summary = "Returns the server's liveliness response.")]
    public static Reply Ping(CommandContext ctx)
    {
        if (ctx.Argc > 2) throw new RedisException(Errors.WrongArgs("ping"));
        if (ctx.Client.InPubSubContext)
            return R.Arr(R.Bulk("pong"), R.Bulk(ctx.Argc == 2 ? ctx.Arg(1) : ""));
        return ctx.Argc == 2 ? R.Bulk(ctx.Arg(1)) : R.Pong;
    }

    [RedisCommand("echo", 2, "fast loading stale", Group = "connection", Summary = "Returns the given string.")]
    public static Reply Echo(CommandContext ctx) => R.Bulk(ctx.Arg(1));

    [RedisCommand("select", 2, "loading stale fast", Group = "connection", Summary = "Changes the selected database.")]
    public static Reply Select(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(1), out var db) || db is < int.MinValue or > int.MaxValue) throw new RedisException(Errors.NotInteger);
        if (db < 0 || db >= ctx.Server.Databases.Length) throw new RedisException("ERR DB index is out of range");
        ctx.Client.DbIndex = (int)db;
        return R.Ok;
    }

    [RedisCommand("quit", -1, "noscript loading stale no_auth allow_busy fast", Group = "connection", Summary = "Closes the connection.", Since = "1.0.0")]
    public static Reply Quit(CommandContext ctx)
    {
        ctx.Client.CloseAfterReply = true;
        return R.Ok;
    }

    [RedisCommand("reset", 1, "noscript loading stale no_auth allow_busy fast", Group = "connection", Summary = "Resets the connection.", Since = "6.2.0")]
    public static Reply Reset(CommandContext ctx)
    {
        var c = ctx.Client;
        c.InMulti = false; c.MultiError = false; c.MultiQueue.Clear();
        ctx.Server.UnwatchAll(c);
        ctx.Server.PubSub.UnsubscribeAll(c);
        ctx.Server.SetMonitor(c, false);
        c.DbIndex = 0;
        c.Protocol = 2;
        c.Name = null;
        c.ReplyMode = ClientReplyMode.On;
        c.NoEvict = false; c.NoTouch = false;
        c.Extensions.Remove("tracking");
        c.User = "default";
        c.Authenticated = ctx.Server.RequiresAuth == null ? ctx.Server.Config.Get("requirepass").Length == 0 : !ctx.Server.RequiresAuth(c);
        return R.Simple("RESET");
    }

    public static bool CheckPassword(RedisServer server, string user, string pass)
    {
        if (server.Authenticator != null) return server.Authenticator(user, pass);
        var rp = server.Config.Get("requirepass");
        return user == "default" && (rp.Length == 0 || rp == pass);
    }

    [RedisCommand("auth", -2, "noscript loading stale fast no_auth allow_busy", Group = "connection", Summary = "Authenticates the connection.")]
    public static Reply Auth(CommandContext ctx)
    {
        if (ctx.Argc > 3) throw new RedisException(Errors.Syntax);
        string user = ctx.Argc == 3 ? ctx.Arg(1) : "default";
        string pass = ctx.Argc == 3 ? ctx.Arg(2) : ctx.Arg(1);
        bool defaultNoPass = ctx.Server.Extensions.TryGetValue("acl-default-nopass", out var dnp) && dnp is Func<bool> f
            ? f() : ctx.Server.Authenticator == null && ctx.Server.Config.Get("requirepass").Length == 0;
        if (ctx.Argc == 2 && defaultNoPass)
            throw new RedisException("ERR AUTH <password> called without any password configured for the default user. Are you sure your configuration is correct?");
        if (!CheckPassword(ctx.Server, user, pass))
        {
            ctx.Server.Extensions.TryGetValue("acl-log-auth", out var logger);
            (logger as Action<Client, string>)?.Invoke(ctx.Client, user);
            throw new RedisException("WRONGPASS invalid username-password pair or user is disabled.");
        }
        ctx.Client.User = user;
        ctx.Client.Authenticated = true;
        return R.Ok;
    }

    [RedisCommand("hello", -1, "no_auth noscript loading stale fast allow_busy", Group = "connection", Summary = "Handshakes with the Redis server.", Since = "6.0.0")]
    public static Reply Hello(CommandContext ctx)
    {
        int proto = ctx.Client.Protocol;
        int i = 1;
        if (ctx.Argc >= 2)
        {
            if (!RStr.TryParseLong(ctx.Arg(1), out var ver)) throw new RedisException("ERR Protocol version is not an integer or out of range");
            if (ver < 2 || ver > 3) throw new RedisException("NOPROTO unsupported protocol version");
            proto = (int)ver;
            i = 2;
        }
        string? setName = null;
        for (; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "AUTH") && i + 2 < ctx.Argc)
            {
                var user = ctx.Arg(i + 1);
                var pass = ctx.Arg(i + 2);
                if (!CheckPassword(ctx.Server, user, pass))
                {
                    ctx.Server.Extensions.TryGetValue("acl-log-auth", out var logger);
                    (logger as Action<Client, string>)?.Invoke(ctx.Client, user);
                    throw new RedisException("WRONGPASS invalid username-password pair or user is disabled.");
                }
                ctx.Client.User = user;
                ctx.Client.Authenticated = true;
                i += 2;
            }
            else if (ctx.ArgIs(i, "SETNAME") && i + 1 < ctx.Argc)
            {
                setName = ctx.Arg(i + 1);
                ValidateClientName(setName);
                i++;
            }
            else throw new RedisException($"ERR Syntax error in HELLO option '{ctx.Arg(i)}'");
        }
        if (!ctx.Client.Authenticated)
            throw new RedisException("NOAUTH HELLO must be called with the client already authenticated, otherwise the HELLO <proto> AUTH <user> <pass> option can be used to authenticate the client and select the RESP protocol version at the same time");
        if (setName != null) ctx.Client.Name = setName.Length == 0 ? null : setName;
        ctx.Client.Protocol = proto;
        return R.Map(
            ("server", R.Bulk("redis")),
            ("version", R.Bulk(RedisServer.RedisVersion)),
            ("proto", R.Int(proto)),
            ("id", R.Int(ctx.Client.Id)),
            ("mode", R.Bulk("standalone")),
            ("role", R.Bulk("master")),
            ("modules", ModuleList()));
    }

    /// <summary>The modules Redis 8 reports as loaded (they are built into FakeRedis).</summary>
    public static readonly (string Name, int Ver, string Path)[] Modules =
    [
        ("vectorset", 1, ""), ("search", 80400, "/usr/local/lib/redis/modules//redisearch.so"),
        ("timeseries", 80400, "/usr/local/lib/redis/modules//redistimeseries.so"),
        ("ReJSON", 80400, "/usr/local/lib/redis/modules//rejson.so"), ("bf", 80400, "/usr/local/lib/redis/modules//redisbloom.so"),
    ];

    public static Reply ModuleList()
        => R.Arr(Modules.Select(m => R.Map(("name", R.Bulk(m.Name)), ("ver", R.Int(m.Ver)), ("path", R.Bulk(m.Path)), ("args", R.EmptyArray))));

    /// <summary>
    /// INFO modules lines in genModulesInfoString format. usedby/using (search uses ReJSON) and options are
    /// assumptions: the docs do not show them.
    /// </summary>
    public static IEnumerable<(string, string)> ModulesInfo(RedisServer _) => Modules.Select(m => ("module",
        $"name={m.Name},ver={m.Ver},api=1,filters=0,usedby=[{(m.Name == "ReJSON" ? "search" : "")}],using=[{(m.Name == "search" ? "ReJSON" : "")}],options=[handle-io-errors]"));

    public static void ValidateClientName(string name)
    {
        foreach (var ch in name)
            if (ch < '!' || ch > '~') throw new RedisException("ERR Client names cannot contain spaces, newlines or special characters.");
    }

    // ---------------- CLIENT ----------------

    [RedisCommand("client|setname", 3, "noscript loading stale", Group = "connection", Summary = "Sets the connection name.", Since = "2.6.9")]
    public static Reply ClientSetName(CommandContext ctx)
    {
        var name = ctx.Arg(2);
        ValidateClientName(name);
        ctx.Client.Name = name.Length == 0 ? null : name;
        return R.Ok;
    }

    [RedisCommand("client|getname", 2, "noscript loading stale", Group = "connection", Summary = "Returns the name of the connection.", Since = "2.6.9")]
    public static Reply ClientGetName(CommandContext ctx) => R.Bulk(ctx.Client.Name);

    [RedisCommand("client|id", 2, "noscript loading stale", Group = "connection", Summary = "Returns the unique client ID of the connection.", Since = "5.0.0")]
    public static Reply ClientId(CommandContext ctx) => R.Int(ctx.Client.Id);

    [RedisCommand("client|setinfo", 4, "noscript loading stale", Group = "connection", Summary = "Sets information specific to the client or connection.", Since = "7.2.0")]
    public static Reply ClientSetInfo(CommandContext ctx)
    {
        var attr = ctx.ArgLower(2);
        var val = ctx.Arg(3);
        foreach (var ch in val)
            if (ch < '!' || ch > '~') throw new RedisException($"ERR {attr}-name cannot contain spaces, newlines or special characters.".Replace("lib-name-name", "lib-name").Replace("lib-ver-name", "lib-ver"));
        switch (attr)
        {
            case "lib-name": ctx.Client.LibName = val; break;
            case "lib-ver": ctx.Client.LibVer = val; break;
            default: throw new RedisException($"ERR Unrecognized option '{ctx.Arg(2)}'");
        }
        return R.Ok;
    }

    public static string ClientInfoLine(RedisServer server, Client c)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cmd = c.LastCommand ?? "NULL";
        return $"id={c.Id} addr={c.Addr} laddr={c.LAddr} fd=8 name={c.Name ?? ""} age={(now - c.CreatedMs) / 1000} idle={(now - c.LastInteractionMs) / 1000} " +
               $"flags={c.FlagsString()} db={c.DbIndex} sub={c.Channels.Count} psub={c.Patterns.Count} ssub={c.ShardChannels.Count} " +
               $"multi={(c.InMulti ? c.MultiQueue.Count : -1)} watch={c.Watched.Count} qbuf=0 qbuf-free=0 argv-mem=0 multi-mem=0 rbs=1024 rbp=0 obl=0 oll=0 omem=0 tot-mem=1024 " +
               $"events=r cmd={cmd} user={c.User} redir={(c.Extensions.TryGetValue("tracking-redirect", out var r) ? r : -1)} resp={c.Protocol} " +
               $"lib-name={c.LibName ?? ""} lib-ver={c.LibVer ?? ""} io-thread=0 tot-net-in={c.NetInputBytes} tot-net-out={c.NetOutputBytes} tot-cmds={c.CommandsProcessed}";
    }

    [RedisCommand("client|info", 2, "noscript loading stale", Group = "connection", Summary = "Returns information about the connection.", Since = "6.2.0")]
    public static Reply ClientInfo(CommandContext ctx) => R.Verbatim(ClientInfoLine(ctx.Server, ctx.Client) + "\n");

    [RedisCommand("client|list", -2, "admin noscript loading stale", Group = "connection", Summary = "Lists open connections.", Since = "2.4.0")]
    public static Reply ClientList(CommandContext ctx)
    {
        IEnumerable<Client> clients = ctx.Server.Clients.Values.OrderBy(c => c.Id);
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "TYPE") && i + 1 < ctx.Argc)
            {
                var t = ctx.ArgLower(++i);
                clients = t switch
                {
                    "normal" => clients.Where(c => c.SubscriptionCount == 0 && !c.IsMonitor),
                    "pubsub" => clients.Where(c => c.SubscriptionCount > 0),
                    "master" or "replica" or "slave" => Enumerable.Empty<Client>(),
                    _ => throw new RedisException($"ERR Unknown client type '{ctx.Arg(i)}'"),
                };
            }
            else if (ctx.ArgIs(i, "ID"))
            {
                var ids = new HashSet<long>();
                for (i++; i < ctx.Argc; i++)
                {
                    if (!RStr.TryParseLong(ctx.Arg(i), out var id) || id <= 0) throw new RedisException("ERR Invalid client ID");
                    ids.Add(id);
                }
                clients = clients.Where(c => ids.Contains(c.Id));
            }
            else throw new RedisException(Errors.Syntax);
        }
        return R.Verbatim(string.Concat(clients.Select(c => ClientInfoLine(ctx.Server, c) + "\n")));
    }

    [RedisCommand("client|kill", -3, "admin noscript loading stale", Group = "connection", Summary = "Terminates open connections.", Since = "2.4.0")]
    public static Reply ClientKill(CommandContext ctx)
    {
        if (ctx.Argc == 3)
        {
            var target = ctx.Server.Clients.Values.FirstOrDefault(c => c.Addr == ctx.Arg(2));
            if (target == null) throw new RedisException("ERR No such client");
            Kill(ctx, target);
            return R.Ok;
        }
        IEnumerable<Client> sel = ctx.Server.Clients.Values;
        bool skipMe = true;
        for (int i = 2; i < ctx.Argc; i += 2)
        {
            if (i + 1 >= ctx.Argc) throw new RedisException(Errors.Syntax);
            var opt = ctx.ArgLower(i);
            var val = ctx.Arg(i + 1);
            switch (opt)
            {
                case "id":
                    if (!RStr.TryParseLong(val, out var id) || id <= 0) throw new RedisException("ERR client-id should be greater than 0");
                    sel = sel.Where(c => c.Id == id); break;
                case "addr": sel = sel.Where(c => c.Addr == val); break;
                case "laddr": sel = sel.Where(c => c.LAddr == val); break;
                case "user": sel = sel.Where(c => c.User == val); break;
                case "type":
                    var t = val.ToLowerInvariant();
                    sel = t switch
                    {
                        "normal" => sel.Where(c => c.SubscriptionCount == 0),
                        "pubsub" => sel.Where(c => c.SubscriptionCount > 0),
                        "master" or "replica" or "slave" => Enumerable.Empty<Client>(),
                        _ => throw new RedisException($"ERR Unknown client type '{val}'"),
                    };
                    break;
                case "skipme":
                    skipMe = val.ToLowerInvariant() switch { "yes" => true, "no" => false, _ => throw new RedisException(Errors.Syntax) };
                    break;
                case "maxage":
                    if (!RStr.TryParseLong(val, out var age)) throw new RedisException(Errors.Syntax);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    sel = sel.Where(c => (now - c.CreatedMs) / 1000 >= age); break;
                default: throw new RedisException(Errors.Syntax);
            }
        }
        var list = sel.Where(c => !skipMe || c != ctx.Client).ToList();
        foreach (var c in list) Kill(ctx, c);
        return R.Int(list.Count);
    }

    private static void Kill(CommandContext ctx, Client c)
    {
        if (c == ctx.Client) c.CloseAfterReply = true;
        else c.Kill();
    }

    [RedisCommand("client|unblock", -3, "admin noscript loading stale", Group = "connection", Summary = "Unblocks a client blocked by a blocking command from a different connection.", Since = "5.0.0")]
    public static Reply ClientUnblock(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(2), out var id)) throw new RedisException(Errors.NotInteger);
        string mode = "timeout";
        if (ctx.Argc == 4)
        {
            mode = ctx.ArgLower(3);
            if (mode is not ("timeout" or "error")) throw new RedisException("ERR CLIENT UNBLOCK reason should be TIMEOUT or ERROR");
        }
        else if (ctx.Argc > 4) throw new RedisException(Errors.Syntax);
        if (!ctx.Server.Clients.TryGetValue(id, out var c) || !c.Blocked) return R.Zero;
        c.UnblockRequest = mode;
        c.BlockSignal?.TrySetResult(false);
        return R.One;
    }

    [RedisCommand("client|reply", 3, "noscript loading stale", Group = "connection", Summary = "Instructs the server whether to reply to commands.", Since = "3.2.0")]
    public static Reply ClientReply(CommandContext ctx)
    {
        switch (ctx.ArgLower(2))
        {
            case "on": ctx.Client.ReplyMode = ClientReplyMode.On; return R.Ok;
            case "off": ctx.Client.ReplyMode = ClientReplyMode.Off; return R.Ok;
            case "skip": ctx.Client.ReplyMode = ClientReplyMode.Skip; return NoReply.Instance;
            default: throw new RedisException(Errors.Syntax);
        }
    }

    [RedisCommand("client|no-evict", 3, "admin noscript loading stale", Group = "connection", Summary = "Sets the client eviction mode of the connection.", Since = "7.0.0")]
    public static Reply ClientNoEvict(CommandContext ctx)
    {
        ctx.Client.NoEvict = ctx.ArgLower(2) switch { "on" => true, "off" => false, _ => throw new RedisException(Errors.Syntax) };
        return R.Ok;
    }

    [RedisCommand("client|no-touch", 3, "noscript loading stale", Group = "connection", Summary = "Controls whether commands sent by the client affect the LRU/LFU of accessed keys.", Since = "7.2.0")]
    public static Reply ClientNoTouch(CommandContext ctx)
    {
        ctx.Client.NoTouch = ctx.ArgLower(2) switch { "on" => true, "off" => false, _ => throw new RedisException(Errors.Syntax) };
        return R.Ok;
    }

    [RedisCommand("client|help", 2, "loading stale", Group = "connection", Summary = "Returns helpful text about the different subcommands.", Since = "5.0.0")]
    public static Reply ClientHelp(CommandContext ctx) => Help("CLIENT",
        "CACHING (YES|NO)", "    Enable/disable tracking of the keys for next command in OPTIN/OPTOUT modes.",
        "GETREDIR", "    Return the client ID we are redirecting to when tracking is enabled.",
        "GETNAME", "    Return the name of the current connection.",
        "ID", "    Return the ID of the current connection.",
        "INFO", "    Return information about the current client connection.",
        "KILL <ip:port>", "    Kill connection made from <ip:port>.",
        "LIST [options ...]", "    Return information about client connections.",
        "UNPAUSE", "    Stop the current client pause, resuming traffic.",
        "PAUSE <timeout> [WRITE|ALL]", "    Suspend all, or just write, clients for <timeout> milliseconds.",
        "REPLY (ON|OFF|SKIP)", "    Control the replies sent to the current connection.",
        "SETNAME <name>", "    Assign the name <name> to the current connection.",
        "SETINFO <option> <value>", "    Set client meta attr.",
        "UNBLOCK <clientid> [TIMEOUT|ERROR]", "    Unblock the specified blocked client.",
        "TRACKING (ON|OFF) [REDIRECT <id>] [BCAST] [PREFIX <prefix> [...]] [OPTIN] [OPTOUT] [NOLOOP]", "    Control server assisted client side caching.",
        "TRACKINGINFO", "    Report tracking status for the current connection.",
        "NO-EVICT (ON|OFF)", "    Protect current client connection from eviction.",
        "NO-TOUCH (ON|OFF)", "    Will not touch LRU/LFU stats when this mode is on.");

    /// <summary>Standard HELP reply: header line, given lines, then "HELP" footer.</summary>
    public static Reply Help(string command, params string[] lines)
    {
        var all = new List<string> { $"{command} <subcommand> [<arg> [value] [opt] ...]. Subcommands are:" };
        all.AddRange(lines);
        all.Add("HELP");
        all.Add("    Print this help.");
        return R.Arr(all.Select(l => (Reply)R.Simple(l)));
    }
}
