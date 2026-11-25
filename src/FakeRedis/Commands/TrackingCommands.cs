using FakeRedis.Protocol;
using FakeRedis.Server;

namespace FakeRedis.Commands;

/// <summary>Per-client tracking state, stored in <c>client.Extensions["tracking"]</c> (presence = tracking on).</summary>
public sealed class TrackingState
{
    public bool Bcast, OptIn, OptOut, NoLoop, BrokenRedirect;
    public long Redirect;
    public List<string> Prefixes = new();
    /// <summary>CLIENT CACHING yes/no given for the next command.</summary>
    public bool Caching;
    /// <summary>Set by CLIENT CACHING so the flag survives until the following command completes.</summary>
    public bool CachingArmed;
}

/// <summary>
/// Server assisted client side caching (CLIENT TRACKING). Keys read by readonly commands of tracking clients are
/// remembered (key name only, like Redis, regardless of the database); modifications produce invalidation messages
/// after the command that caused them. Invalidations of the executing client itself are sent after its reply.
/// </summary>
public sealed class TrackingManager
{
    public const string InvalidateChannel = "__redis__:invalidate";
    private readonly RedisServer _server;
    /// <summary>key -> ids of clients that may have cached it.</summary>
    public readonly Dictionary<string, HashSet<long>> Table = new(StringComparer.Ordinal);
    private readonly List<string> _pending = new();
    /// <summary>Clients that turned BCAST tracking on (superset: entries whose tracking is off again are pruned in Flush).</summary>
    public readonly HashSet<Client> BcastClients = new();

    public TrackingManager(RedisServer server) => _server = server;

    public static TrackingState? State(Client c) => c.Extensions.GetValueOrDefault("tracking") as TrackingState;

    public void OnKeyModified(string key) => _pending.Add(key);

    /// <summary>Per top-level command bookkeeping for CLIENT CACHING (called before the command executes).</summary>
    public void BeforeCommand(Client c)
    {
        var st = State(c);
        if (st == null) return;
        if (st.CachingArmed) st.CachingArmed = false;
        else if (!c.InMulti) st.Caching = false;
    }

    public void OnCommandExecuted(Client client, CommandInfo cmd, IReadOnlyList<string> args)
    {
        if (cmd.Name is "flushall" or "flushdb")
        {
            _pending.Clear();
            Table.Clear();
            foreach (var c in _server.Clients.Values.Where(c => State(c) != null).ToList())
            {
                if (c == client) (c.AfterReply ??= new()).Add(() => SendInvalidation(c, R.Null));
                else SendInvalidation(c, R.Null);
            }
            return;
        }
        if (cmd.Name == "reset" && State(client) == null) client.Extensions.Remove("tracking-redirect");
        Flush(client.IsFake ? null : client);

        // remember keys read by tracking clients
        if (client.IsFake || !cmd.HasFlag("readonly") || cmd.Name is "eval_ro" or "evalsha_ro" or "fcall_ro") return;
        var st = State(client);
        if (st == null || st.Bcast) return;
        if ((st.OptIn && !st.Caching) || (st.OptOut && st.Caching)) return;
        foreach (var key in cmd.GetKeys(args))
        {
            if (!Table.TryGetValue(key, out var ids)) Table[key] = ids = new HashSet<long>();
            ids.Add(client.Id);
        }
    }

    /// <summary>Sends invalidations for keys modified since the last flush. origin = client that caused them (or null).</summary>
    public void Flush(Client? origin)
    {
        if (_pending.Count == 0) return;
        if (BcastClients.Count > 0) BcastClients.RemoveWhere(c => State(c) is not { Bcast: true });
        if (Table.Count == 0 && BcastClients.Count == 0)
        {
            _pending.Clear(); // nobody can be interested in these keys
            return;
        }
        var keys = _pending.Distinct().ToList();
        _pending.Clear();
        foreach (var key in keys)
        {
            if (!Table.Remove(key, out var ids)) continue;
            foreach (var id in ids)
            {
                if (!_server.Clients.TryGetValue(id, out var c)) continue;
                var st = State(c);
                if (st == null || st.Bcast) continue;
                if (st.NoLoop && c == origin) continue;
                var payload = R.BulkArr([key]);
                if (c == origin) (c.AfterReply ??= new()).Add(() => SendInvalidation(c, payload));
                else SendInvalidation(c, payload);
            }
        }
        // broadcast mode: one message per prefix with all the matching keys
        foreach (var c in BcastClients)
        {
            var st = State(c)!;
            if (st.NoLoop && c == origin) continue;
            foreach (var prefix in st.Prefixes)
            {
                var matching = keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                if (matching.Count == 0) continue;
                var payload = R.BulkArr(matching);
                if (c == origin) (c.AfterReply ??= new()).Add(() => SendInvalidation(c, payload));
                else SendInvalidation(c, payload);
            }
        }
    }

    /// <summary>Redis sendTrackingMessage: RESP3 push, or RESP2 Pub/Sub message to the redirect client.</summary>
    public void SendInvalidation(Client c, Reply payload)
    {
        var st = State(c);
        if (st == null) return;
        var target = c;
        bool redirected = false;
        if (st.Redirect != 0)
        {
            if (!_server.Clients.TryGetValue(st.Redirect, out var redir))
            {
                st.BrokenRedirect = true;
                if (c.Protocol >= 3) c.Send(R.Push(R.Bulk("tracking-redir-broken"), R.Int(st.Redirect)));
                return;
            }
            target = redir;
            redirected = true;
        }
        if (target.Protocol >= 3) target.Send(R.Push(R.Bulk("invalidate"), payload));
        else if (redirected && target.SubscriptionCount > 0) target.Send(R.Arr(R.Bulk("message"), R.Bulk(InvalidateChannel), payload));
    }

    public int TotalItems => Table.Values.Sum(s => s.Count);
    public int TotalPrefixes => _server.Clients.Values.Select(State).Where(s => s is { Bcast: true }).SelectMany(s => s!.Prefixes).Distinct().Count();
}

public sealed class TrackingFeature : IServerFeature
{
    public void Initialize(RedisServer server)
    {
        var tm = new TrackingManager(server);
        server.Extensions["tracking"] = tm;
        server.KeyModified += (_, key) => tm.OnKeyModified(key);
        server.CommandExecuted += (client, cmd, args, _, _) => tm.OnCommandExecuted(client, cmd, args);
        server.Cron += () => tm.Flush(null);
        server.ClientClosed += c => tm.BcastClients.Remove(c);
        InfoPatches.Patch("stats", (s, field) =>
        {
            if (s.Extensions.GetValueOrDefault("tracking") is not TrackingManager t) return null;
            return field switch
            {
                "tracking_total_keys" => t.Table.Count.ToString(),
                "tracking_total_items" => t.TotalItems.ToString(),
                "tracking_total_prefixes" => t.TotalPrefixes.ToString(),
                _ => null,
            };
        });
    }
}

public static class TrackingCommands
{
    [RedisCommand("client|tracking", -3, "noscript loading stale", Group = "connection", Since = "6.0.0", Complexity = "O(1). Some options may introduce additional complexity.",
        Summary = "Controls server-assisted client-side caching for the connection.")]
    public static Reply ClientTracking(CommandContext ctx)
    {
        var c = ctx.Client;
        long redir = 0;
        bool bcast = false, optin = false, optout = false, noloop = false;
        var prefixes = new List<string>();
        for (int j = 3; j < ctx.Argc; j++)
        {
            bool more = j + 1 < ctx.Argc;
            if (ctx.ArgIs(j, "REDIRECT") && more)
            {
                j++;
                if (redir != 0) throw new RedisException("ERR A client can only redirect to a single other client");
                redir = ctx.ArgLong(j);
                if (!ctx.Server.Clients.ContainsKey(redir)) throw new RedisException("ERR The client ID you want redirect to does not exist");
            }
            else if (ctx.ArgIs(j, "BCAST")) bcast = true;
            else if (ctx.ArgIs(j, "OPTIN")) optin = true;
            else if (ctx.ArgIs(j, "OPTOUT")) optout = true;
            else if (ctx.ArgIs(j, "NOLOOP")) noloop = true;
            else if (ctx.ArgIs(j, "PREFIX") && more) prefixes.Add(ctx.Arg(++j));
            else throw new RedisException(Errors.Syntax);
        }
        var st = TrackingManager.State(c);
        if (ctx.ArgIs(2, "ON"))
        {
            if (!bcast && prefixes.Count > 0) throw new RedisException("ERR PREFIX option requires BCAST mode to be enabled");
            if (st != null && st.Bcast != bcast)
                throw new RedisException("ERR You can't switch BCAST mode on/off before disabling tracking for this client, and then re-enabling it with a different mode.");
            if (bcast && (optin || optout)) throw new RedisException("ERR OPTIN and OPTOUT are not compatible with BCAST");
            if (optin && optout) throw new RedisException("ERR You can't use both OPTIN and OPTOUT");
            if (st != null && ((optin && st.OptOut) || (optout && st.OptIn)))
                throw new RedisException("ERR You can't switch OPTIN/OPTOUT mode before disabling tracking for this client, and then re-enabling it with a different mode.");
            if (bcast) CheckPrefixCollisions(st?.Prefixes ?? [], prefixes);

            st ??= new TrackingState();
            st.Bcast = bcast; st.OptIn = optin; st.OptOut = optout; st.NoLoop = noloop;
            st.BrokenRedirect = false;
            st.Redirect = redir;
            if (bcast)
            {
                if (prefixes.Count == 0) prefixes.Add("");
                foreach (var p in prefixes) if (!st.Prefixes.Contains(p)) st.Prefixes.Add(p);
            }
            c.Extensions["tracking"] = st;
            c.Extensions["tracking-redirect"] = redir;
            if (bcast && !c.IsFake && ctx.Server.Extensions.GetValueOrDefault("tracking") is TrackingManager tm) tm.BcastClients.Add(c);
        }
        else if (ctx.ArgIs(2, "OFF"))
        {
            c.Extensions.Remove("tracking");
            c.Extensions.Remove("tracking-redirect");
        }
        else throw new RedisException(Errors.Syntax);
        return R.Ok;
    }

    private static bool Overlap(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        return string.CompareOrdinal(a, 0, b, 0, n) == 0;
    }

    private static void CheckPrefixCollisions(List<string> existing, List<string> prefixes)
    {
        for (int i = 0; i < prefixes.Count; i++)
        {
            foreach (var e in existing)
                if (Overlap(e, prefixes[i]))
                    throw new RedisException($"ERR Prefix '{prefixes[i]}' overlaps with an existing prefix '{e}'. Prefixes for a single client must not overlap.");
            for (int j = i + 1; j < prefixes.Count; j++)
                if (Overlap(prefixes[i], prefixes[j]))
                    throw new RedisException($"ERR Prefix '{prefixes[i]}' overlaps with another provided prefix '{prefixes[j]}'. Prefixes for a single client must not overlap.");
        }
    }

    [RedisCommand("client|caching", 3, "noscript loading stale", Group = "connection", Since = "6.0.0",
        Summary = "Instructs the server whether to track the keys in the next request.")]
    public static Reply ClientCaching(CommandContext ctx)
    {
        var st = TrackingManager.State(ctx.Client)
                 ?? throw new RedisException("ERR CLIENT CACHING can be called only when the client is in tracking mode with OPTIN or OPTOUT mode enabled");
        if (ctx.ArgIs(2, "YES"))
        {
            if (!st.OptIn) throw new RedisException("ERR CLIENT CACHING YES is only valid when tracking is enabled in OPTIN mode.");
        }
        else if (ctx.ArgIs(2, "NO"))
        {
            if (!st.OptOut) throw new RedisException("ERR CLIENT CACHING NO is only valid when tracking is enabled in OPTOUT mode.");
        }
        else throw new RedisException(Errors.Syntax);
        st.Caching = true;
        st.CachingArmed = true;
        return R.Ok;
    }

    [RedisCommand("client|trackinginfo", 2, "noscript loading stale", Group = "connection", Since = "6.2.0",
        Summary = "Returns information about server-assisted client-side caching for the connection.")]
    public static Reply ClientTrackingInfo(CommandContext ctx)
    {
        var st = TrackingManager.State(ctx.Client);
        var flags = new List<string>();
        if (st == null) flags.Add("off");
        else
        {
            flags.Add("on");
            if (st.Bcast) flags.Add("bcast");
            if (st.OptIn) { flags.Add("optin"); if (st.Caching) flags.Add("caching-yes"); }
            if (st.OptOut) { flags.Add("optout"); if (st.Caching) flags.Add("caching-no"); }
            if (st.NoLoop) flags.Add("noloop");
            if (st.BrokenRedirect) flags.Add("broken_redirect");
        }
        return R.Map(
            ("flags", R.BulkSet(flags)),
            ("redirect", R.Int(st == null ? -1 : st.Redirect)),
            ("prefixes", R.BulkArr(st?.Prefixes ?? [])));
    }

    [RedisCommand("client|getredir", 2, "noscript loading stale", Group = "connection", Since = "6.0.0",
        Summary = "Returns the client ID to which the connection's tracking notifications are redirected.")]
    public static Reply ClientGetRedir(CommandContext ctx)
    {
        var st = TrackingManager.State(ctx.Client);
        return R.Int(st == null ? -1 : st.Redirect);
    }
}
