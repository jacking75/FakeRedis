using System.Security.Cryptography;
using FakeRedis.Protocol;
using FakeRedis.Security;
using FakeRedis.Server;

namespace FakeRedis.Commands;

/// <summary>
/// Installs the ACL system: users (default user, "user" config directives, aclfile), authentication hooks,
/// permission checks (<see cref="RedisServer.AclCheck"/>), ACL LOG and requirepass integration.
/// </summary>
public sealed class AclFeature : IServerFeature
{
    public int Order => -10;

    public void Initialize(RedisServer server)
    {
        var store = new AclStore(server);
        server.Extensions["acl"] = store;

        // users declared in redis.conf
        foreach (var d in server.Config.ExtraDirectives.Where(d => d.Count > 0 && d[0].Equals("user", StringComparison.OrdinalIgnoreCase)))
        {
            var err = store.ParseUserLine(d, out var u);
            if (err != null) { server.Log("warning", "Error in user declaration: " + err); continue; }
            store.Users[u!.Name] = u;
        }
        var aclfile = server.Config.Get("aclfile");
        if (aclfile.Length > 0)
        {
            var err = AclCommands.LoadFile(store, aclfile, killClients: false);
            if (err != null) server.Log("warning", "Aborting Redis startup because of ACL errors: " + err);
        }
        var rp = server.Config.Get("requirepass");
        if (rp.Length > 0) UpdateDefaultPassword(store, rp);

        server.Authenticator = store.CheckPassword;
        server.RequiresAuth = _ => !(store.DefaultUser.NoPass && store.DefaultUser.Enabled);
        server.Extensions["acl-default-nopass"] = (Func<bool>)(() => store.DefaultUser.NoPass);
        server.Extensions["acl-log-auth"] = (Action<Client, string>)((c, user) => store.AddLog(c, "auth", "toplevel", "AUTH", user));
        server.AclCheck = (client, cmd, args) => Check(store, client, cmd, args);
        server.CommandExecuted += (client, cmd, _, _, _) =>
        {
            if (cmd.Name == "exec") client.Extensions.Remove("acl-in-exec");
        };
        server.Config.Changed += (name, value) =>
        {
            lock (server.Lock)
            {
                if (name == "requirepass") UpdateDefaultPassword(store, value);
                else if (name == "acllog-max-len") store.TrimLog();
            }
        };
        InfoPatches.Patch("stats", (s, field) =>
        {
            if (!s.Extensions.TryGetValue("acl", out var o) || o is not AclStore st) return null;
            return field switch
            {
                "acl_access_denied_auth" => st.DeniedAuth.ToString(),
                "acl_access_denied_cmd" => st.DeniedCmd.ToString(),
                "acl_access_denied_key" => st.DeniedKey.ToString(),
                "acl_access_denied_channel" => st.DeniedChannel.ToString(),
                _ => null,
            };
        });
    }

    /// <summary>Redis ACLUpdateDefaultUserPassword: requirepass sets (or clears with nopass) the default user password.</summary>
    public static void UpdateDefaultPassword(AclStore store, string password)
    {
        var u = store.DefaultUser;
        store.SetUser(u, "resetpass");
        store.SetUser(u, password.Length > 0 ? ">" + password : "nopass");
    }

    private static string? Check(AclStore store, Client client, CommandInfo cmd, IReadOnlyList<string> args)
    {
        bool inExec = client.Extensions.ContainsKey("acl-in-exec");
        string context = client.IsFake ? "lua" : inExec ? "multi" : "toplevel";
        if (!store.Users.TryGetValue(client.User, out var u))
            return $"NOPERM User {client.User} has no permissions to run the '{cmd.Name}' command";
        var res = store.Check(u, cmd, args, out var obj);
        if (res == AclDenial.Ok)
        {
            if (cmd.Name == "exec" && !client.IsFake) client.Extensions["acl-in-exec"] = true;
            return null;
        }
        var reason = res switch { AclDenial.Key => "key", AclDenial.Channel => "channel", _ => "command" };
        store.AddLog(client, reason, context, res == AclDenial.Command ? cmd.Name : obj ?? "", u.Name);
        if (inExec) return "NOPERM ACLs rules changed between the moment the transaction was accumulated and its execution";
        return "NOPERM " + AclStore.ErrorMessage(res, u, cmd, obj, verbose: false);
    }
}

public static class AclCommands
{
    public static AclStore Store(CommandContext ctx) => (AclStore)ctx.Server.Extensions["acl"];

    private static RedisException SubSyntax(string sub) => new($"ERR unknown subcommand or wrong number of arguments for '{sub}'. Try ACL HELP.");

    [RedisCommand("acl|setuser", -3, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of rules provided.",
        Summary = "Creates and modifies an ACL user and its rules.")]
    public static Reply SetUser(CommandContext ctx)
    {
        var store = Store(ctx);
        var name = ctx.Arg(2);
        if (name.Contains(' ') || name.Contains('\0')) throw new RedisException("ERR Usernames can't contain spaces or null characters");
        var rules = AclStore.MergeSelectorArgs(ctx.Args.Skip(3).ToList(), out var mergeErr)
                    ?? throw new RedisException("ERR " + mergeErr);
        var u = store.Users.TryGetValue(name, out var existing) ? existing.Clone() : store.NewUser(name);
        foreach (var r in rules)
        {
            var err = store.SetUser(u, r);
            if (err != null) throw new RedisException($"ERR Error in ACL SETUSER modifier '{r}': {err}");
        }
        store.Users[name] = u;
        KillPubSubClientsIfNeeded(ctx, u);
        return R.Ok;
    }

    private static void KillPubSubClientsIfNeeded(CommandContext ctx, AclUser u)
    {
        foreach (var c in ctx.Server.Clients.Values.Where(c => c.User == u.Name && c.SubscriptionCount > 0).ToList())
        {
            bool ok = c.Channels.All(ch => AclStore.UserChannelAllowed(u, ch, false))
                      && c.ShardChannels.All(ch => AclStore.UserChannelAllowed(u, ch, false))
                      && c.Patterns.All(p => AclStore.UserChannelAllowed(u, p, true));
            if (!ok) KillClient(ctx, c);
        }
    }

    private static void KillClient(CommandContext ctx, Client c)
    {
        if (c == ctx.Client) c.CloseAfterReply = true;
        else c.Kill();
    }

    [RedisCommand("acl|getuser", 3, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of password, command and pattern rules that the user has.",
        Summary = "Lists the ACL rules of a user.")]
    public static Reply GetUser(CommandContext ctx)
    {
        if (!Store(ctx).Users.TryGetValue(ctx.Arg(2), out var u)) return R.Null;
        var items = new List<(string, Reply)>
        {
            ("flags", R.BulkSet(u.FlagNames())),
            ("passwords", R.BulkArr(u.Passwords)),
        };
        items.AddRange(SelectorFields(u.Root));
        items.Add(("selectors", R.Arr(u.Selectors.Select(s => R.Map(SelectorFields(s).ToArray())))));
        return R.Map(items.ToArray());
    }

    private static IEnumerable<(string, Reply)> SelectorFields(AclSelector s) =>
    [
        ("commands", R.Bulk(AclStore.DescribeCommands(s))),
        ("keys", R.Bulk(AclStore.DescribeKeys(s))),
        ("channels", R.Bulk(AclStore.DescribeChannels(s))),
    ];

    [RedisCommand("acl|deluser", -3, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(1) amortized time considering the typical user.",
        Summary = "Deletes ACL users, and terminates their connections.")]
    public static Reply DelUser(CommandContext ctx)
    {
        var store = Store(ctx);
        int n = 0;
        for (int i = 2; i < ctx.Argc; i++)
        {
            var name = ctx.Arg(i);
            if (name == "default") throw new RedisException("ERR The 'default' user cannot be removed");
        }
        for (int i = 2; i < ctx.Argc; i++)
        {
            var name = ctx.Arg(i);
            if (!store.Users.Remove(name)) continue;
            n++;
            foreach (var c in ctx.Server.Clients.Values.Where(c => c.User == name).ToList()) KillClient(ctx, c);
        }
        return R.Int(n);
    }

    [RedisCommand("acl|users", 2, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of configured users.",
        Summary = "Lists all ACL users.")]
    public static Reply Users(CommandContext ctx) => R.BulkArr(Store(ctx).Users.Keys);

    [RedisCommand("acl|list", 2, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of configured users.",
        Summary = "Dumps the effective rules in ACL file format.")]
    public static Reply List(CommandContext ctx) => R.BulkArr(ListLines(Store(ctx)));

    public static IEnumerable<string> ListLines(AclStore store) => store.Users.Values.Select(u => $"user {u.Name} {AclStore.Describe(u)}");

    [RedisCommand("acl|whoami", 2, "noscript loading stale", Group = "server", Since = "6.0.0", Summary = "Returns the authenticated username of the current connection.")]
    public static Reply WhoAmI(CommandContext ctx) => R.Bulk(ctx.Client.User);

    [RedisCommand("acl|cat", -2, "noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(1) since the categories and commands are a fixed set.",
        Summary = "Lists the ACL categories, or the commands inside a category.")]
    public static Reply Cat(CommandContext ctx)
    {
        if (ctx.Argc > 3) throw SubSyntax("cat");
        if (ctx.Argc == 2) return R.BulkArr(AclStore.Categories);
        var cat = ctx.ArgLower(2);
        if (!AclStore.Categories.Contains(cat)) throw new RedisException($"ERR Unknown category '{ctx.Arg(2)}'");
        return R.BulkArr(ctx.Server.Commands.AllIncludingSubcommands().Where(c => c.AclCategories.Contains(cat)).Select(c => c.Name));
    }

    [RedisCommand("acl|genpass", -2, "noscript loading stale", Group = "server", Since = "6.0.0", Summary = "Generates a pseudorandom, secure password that can be used to identify ACL users.")]
    public static Reply GenPass(CommandContext ctx)
    {
        if (ctx.Argc > 3) throw SubSyntax("genpass");
        long bits = 256;
        if (ctx.Argc == 3) bits = ctx.ArgLong(2);
        if (bits <= 0 || bits > 4096)
            throw new RedisException("ERR ACL GENPASS argument must be the number of bits for the output password, a positive number up to 4096");
        int chars = (int)((bits + 3) / 4);
        var hex = Convert.ToHexString(RandomNumberGenerator.GetBytes((chars + 1) / 2)).ToLowerInvariant();
        return R.Bulk(hex[..chars]);
    }

    [RedisCommand("acl|log", -2, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N) with N being the number of entries shown.",
        Summary = "Lists recent security events generated due to ACL rules.")]
    public static Reply Log(CommandContext ctx)
    {
        var store = Store(ctx);
        if (ctx.Argc > 3) throw SubSyntax("log");
        long count = 10;
        if (ctx.Argc == 3)
        {
            if (ctx.ArgIs(2, "RESET")) { store.Log.Clear(); return R.Ok; }
            if (!RStr.TryParseLong(ctx.Arg(2), out count)) throw new RedisException(Errors.NotInteger);
            if (count < 0) throw new RedisException("ERR value is out of range, must be positive");
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return R.Arr(store.Log.Take((int)Math.Min(count, int.MaxValue)).Select(e => R.Map(
            ("count", R.Int(e.Count)),
            ("reason", R.Bulk(e.Reason)),
            ("context", R.Bulk(e.Context)),
            ("object", R.Bulk(e.Object)),
            ("username", R.Bulk(e.Username)),
            ("age-seconds", R.Dbl((now - e.UpdatedMs) / 1000.0)),
            ("client-info", R.Bulk(e.ClientInfo)),
            ("entry-id", R.Int(e.EntryId)),
            ("timestamp-created", R.Int(e.CreatedMs)),
            ("timestamp-last-updated", R.Int(e.UpdatedMs)))));
    }

    [RedisCommand("acl|dryrun", -4, "admin noscript loading stale", Group = "server", Since = "7.0.0",
        Summary = "Simulates the execution of a command by a user, without executing the command.")]
    public static Reply DryRun(CommandContext ctx)
    {
        var store = Store(ctx);
        if (!store.Users.TryGetValue(ctx.Arg(2), out var u)) throw new RedisException($"ERR User '{ctx.Arg(2)}' not found");
        var cmdArgs = ctx.Args.Skip(3).ToList();
        var cmd = ctx.Server.Commands.Find(cmdArgs[0]);
        if (cmd != null && cmd.Subcommands.Count > 0 && cmdArgs.Count >= 2)
        {
            var sub = cmd.Subcommands.GetValueOrDefault(cmdArgs[1]);
            if (sub != null) cmd = sub;
            else if (cmd.Handler == null) cmd = null;
        }
        if (cmd == null) throw new RedisException($"ERR Command '{cmdArgs[0]}' not found");
        if ((cmd.Arity > 0 && cmd.Arity != cmdArgs.Count) || cmdArgs.Count < -cmd.Arity)
            throw new RedisException($"ERR wrong number of arguments for '{cmd.Name}' command");
        var res = store.Check(u, cmd, cmdArgs, out var obj);
        if (res == AclDenial.Ok) return R.Ok;
        return R.Bulk(AclStore.ErrorMessage(res, u, cmd, obj, verbose: true));
    }

    private const string NoAclFile = "ERR This Redis instance is not configured to use an ACL file. You may want to specify users via the ACL SETUSER command and then issue a CONFIG REWRITE (assuming you have a Redis configuration file set) in order to store users in the Redis configuration.";

    [RedisCommand("acl|load", 2, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of configured users.",
        Summary = "Reloads the rules from the configured ACL file.")]
    public static Reply Load(CommandContext ctx)
    {
        var file = ctx.Server.Config.Get("aclfile");
        if (file.Length == 0) throw new RedisException(NoAclFile);
        var err = LoadFile(Store(ctx), file, killClients: true, current: ctx.Client);
        if (err != null) throw new RedisException("ERR " + err);
        return R.Ok;
    }

    /// <summary>Loads users from an ACL file (all or nothing). Returns an error message or null.</summary>
    public static string? LoadFile(AclStore store, string path, bool killClients, Client? current = null)
    {
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (Exception ex) { return $"Error loading ACLs, opening file '{path}': {ex.Message}"; }
        var users = new SortedDictionary<string, AclUser>(StringComparer.Ordinal);
        var errors = new System.Text.StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = RespReader.SplitArgs(line);
            if (parts == null) { errors.Append($"{path}:{i + 1}: unbalanced quotes in acl line. "); continue; }
            if (parts.Count >= 2 && users.ContainsKey(parts[1])) { errors.Append($"{path}:{i + 1}: Duplicate user '{parts[1]}' found. "); continue; }
            var err = store.ParseUserLine(parts, out var u);
            if (err != null) { errors.Append($"{path}:{i + 1}: {err}. "); continue; }
            users[u!.Name] = u;
        }
        if (errors.Length > 0) return errors.ToString().TrimEnd();
        if (!users.ContainsKey("default")) users["default"] = store.CreateDefaultUser();
        store.Users.Clear();
        foreach (var kv in users) store.Users[kv.Key] = kv.Value;
        if (killClients)
        {
            foreach (var c in store.Server.Clients.Values.Where(c => c.User != "default").ToList())
            {
                if (c == current) c.CloseAfterReply = true;
                else c.Kill();
            }
        }
        return null;
    }

    [RedisCommand("acl|save", 2, "admin noscript loading stale", Group = "server", Since = "6.0.0", Complexity = "O(N). Where N is the number of configured users.",
        Summary = "Saves the effective ACL rules in the configured ACL file.")]
    public static Reply Save(CommandContext ctx)
    {
        var file = ctx.Server.Config.Get("aclfile");
        if (file.Length == 0) throw new RedisException(NoAclFile);
        try { File.WriteAllLines(file, ListLines(Store(ctx))); }
        catch (Exception ex)
        {
            ctx.Server.Log("warning", $"Opening ACL file for saving: {ex.Message}");
            throw new RedisException("ERR There was an error trying to save the ACLs. Please check the server logs for more information");
        }
        return R.Ok;
    }

    [RedisCommand("acl|help", 2, "loading stale", Group = "server", Since = "6.0.0", Summary = "Returns helpful text about the different subcommands.")]
    public static Reply Help(CommandContext ctx) => ConnectionCommands.Help("ACL",
        "CAT [<category>]",
        "    List all commands that belong to <category>, or all command categories",
        "    when no category is specified.",
        "DELUSER <username> [<username> ...]",
        "    Delete a list of users.",
        "DRYRUN <username> <command> [<arg> ...]",
        "    Returns whether the user can execute the given command without executing the command.",
        "GETUSER <username>",
        "    Get the user's details.",
        "GENPASS [<bits>]",
        "    Generate a secure 256-bit user password. The optional `bits` argument can",
        "    be used to specify a different size.",
        "LIST",
        "    Show users details in config file format.",
        "LOAD",
        "    Reload users from the ACL file.",
        "LOG [<count> | RESET]",
        "    Show the ACL log entries.",
        "SAVE",
        "    Save the current config to the ACL file.",
        "SETUSER <username> <attribute> [<attribute> ...]",
        "    Create or modify a user with the specified attributes.",
        "USERS",
        "    List all the registered usernames.",
        "WHOAMI",
        "    Return the current connection username.");
}
