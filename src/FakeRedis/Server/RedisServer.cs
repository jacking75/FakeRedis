using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using FakeRedis.Protocol;
using FakeRedis.Storage;

namespace FakeRedis.Server;

public sealed class ServerStats
{
    public long TotalConnections, RejectedConnections, TotalCommands;
    public long ExpiredKeys, EvictedKeys, KeyspaceHits, KeyspaceMisses;
    public long PubSubMessages;
    public long TotalErrorReplies;
    public long ExpiredFields;
    public ConcurrentDictionary<string, long> ErrorStats = new();
}

/// <summary>
/// The server. A single global lock (<see cref="Lock"/>) serializes command execution, like Redis' single thread.
/// Features register themselves through the events/hooks below instead of editing this class.
/// </summary>
public sealed class RedisServer
{
    public const string RedisVersion = "8.4.0";
    public const string FakeVersion = "0.1.0";

    /// <summary>Global lock: hold it whenever touching databases or server state.</summary>
    public readonly object Lock = new();

    public ServerConfig Config { get; }
    public Database[] Databases { get; private set; }
    public CommandTable Commands { get; } = new();
    public ConcurrentDictionary<long, Client> Clients { get; } = new();
    public ServerStats Stats { get; } = new();
    public PubSubHub PubSub { get; }
    public string RunId { get; } = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant() + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..8].ToLowerInvariant();
    public DateTimeOffset StartTime { get; } = DateTimeOffset.UtcNow;
    public int ActualPort { get; private set; }

    /// <summary>Changes since last save.</summary>
    public long Dirty;
    public long LastSaveUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>True while loading RDB/AOF: expiration is disabled.</summary>
    public bool Loading;

    private long _nextClientId;
    private long? _frozenNowMs;
    private int _execNesting;

    /// <summary>Current time in unix ms. Frozen during a top-level command (scripts/MULTI see a stable clock).</summary>
    public long NowMs => _frozenNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Free-form state for features (scripting engine, ACL, persistence...).</summary>
    public ConcurrentDictionary<string, object> Extensions { get; } = new();

    // ---------- hooks for features ----------
    /// <summary>Called with (dbIndex, args) for every command that changed data (AOF feeding). Under lock.</summary>
    public event Action<int, IReadOnlyList<string>>? Propagated;
    /// <summary>Called after every executed command (client, command, args, reply). Under lock.</summary>
    public event Action<Client, CommandInfo, IReadOnlyList<string>, Reply, long>? CommandExecuted;
    /// <summary>Called when a key is read through Database.Lookup (client tracking). Under lock.</summary>
    public Action<Database, string>? OnKeyRead;
    /// <summary>Called when a key is modified (client tracking invalidation). Under lock.</summary>
    public event Action<Database, string>? KeyModified;
    /// <summary>Permission check: return an error message (e.g. "NOPERM ...") or null. Under lock.</summary>
    public Func<Client, CommandInfo, IReadOnlyList<string>, string?>? AclCheck;
    /// <summary>Authentication requirement check: returns true if the client must authenticate first.</summary>
    public Func<Client, bool>? RequiresAuth;
    /// <summary>Validates credentials for AUTH/HELLO (user, password). Default: requirepass for "default".</summary>
    public Func<string, string, bool>? Authenticator;
    /// <summary>Periodic tasks (called ~hz times per second, under lock).</summary>
    public event Action? Cron;
    /// <summary>Called on client disconnect (under lock).</summary>
    public event Action<Client>? ClientClosed;
    /// <summary>
    /// Called by the network connection before each top-level command, NOT under lock. The returned task is awaited
    /// before the command executes (CLIENT PAUSE, per-command client state such as CLIENT CACHING).
    /// </summary>
    public Func<Client, IReadOnlyList<string>, Task>? BeforeCommandAsync;
    /// <summary>Active (cron) expiration of keys. DEBUG SET-ACTIVE-EXPIRE toggles it.</summary>
    public bool ActiveExpireEnabled = true;
    /// <summary>Shutdown hook (SHUTDOWN, Ctrl+C). Receives "save"/"nosave"/null. Under lock.</summary>
    public event Action<string?>? ShuttingDown;

    public CancellationTokenSource ShutdownToken { get; } = new();

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Scans the FakeRedis assembly, a TrimmerRootAssembly (FakeRedis.csproj): all its types and constructors are kept.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Scans the FakeRedis assembly, a TrimmerRootAssembly (FakeRedis.csproj): all its types and constructors are kept.")]
    public RedisServer(ServerConfig? config = null)
    {
        Config = config ?? new ServerConfig();
        Databases = Enumerable.Range(0, Config.GetInt("databases")).Select(i => new Database(this, i)).ToArray();
        PubSub = new PubSubHub(this);
        Commands.RegisterAssembly(typeof(RedisServer).Assembly);
        foreach (var init in typeof(RedisServer).Assembly.GetTypes()
                     .Where(t => typeof(IServerFeature).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                     .Select(t => (IServerFeature)Activator.CreateInstance(t)!)
                     .OrderBy(f => f.Order))
        {
            init.Initialize(this);
        }
    }

    // ---------------- logging ----------------
    public void Log(string level, string message)
    {
        var levels = new[] { "debug", "verbose", "notice", "warning" };
        var cfg = Config.Get("loglevel");
        if (cfg == "nothing") return;
        if (Array.IndexOf(levels, level) < Array.IndexOf(levels, cfg)) return;
        char mark = level switch { "debug" => '.', "verbose" => '-', "notice" => '*', _ => '#' };
        var line = $"{Environment.ProcessId}:M {DateTime.Now.ToString("dd MMM yyyy HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)} {mark} {message}";
        LogWritten?.Invoke(line);
        if (Config.Get("logfile") == "") Console.WriteLine(line);
        else try { File.AppendAllText(Config.LogFilePath, line + Environment.NewLine); } catch { }
        if (Config.GetBool("syslog-enabled")) _syslog.Write(Config, level, message);
    }

    private readonly Syslog _syslog = new();

    public event Action<string>? LogWritten;

    // ---------------- clients ----------------
    public Client CreateClient(string addr, string laddr, bool fake = false)
    {
        var c = new Client { Id = Interlocked.Increment(ref _nextClientId), Addr = addr, LAddr = laddr, IsFake = fake };
        c.Authenticated = RequiresAuth == null ? Config.Get("requirepass").Length == 0 : !RequiresAuth(c);
        if (!fake)
        {
            Clients[c.Id] = c;
            Interlocked.Increment(ref Stats.TotalConnections);
        }
        return c;
    }

    /// <summary>Fake client for internal execution (Lua, AOF loading, web UI).</summary>
    public Client CreateFakeClient(int db = 0) => new() { Id = Interlocked.Increment(ref _nextClientId), IsFake = true, Authenticated = true, DbIndex = db, Addr = "", LAddr = "" };

    public void RemoveClient(Client c)
    {
        lock (Lock)
        {
            Clients.TryRemove(c.Id, out _);
            UnwatchAll(c);
            PubSub.UnsubscribeAll(c);
            SetMonitor(c, false);
            ClientClosed?.Invoke(c);
        }
    }

    // ---------------- command execution ----------------

    /// <summary>
    /// Executes one command for a client. Must be called while holding <see cref="Lock"/>.
    /// Handles lookup, arity, auth, ACL, pub/sub context, MULTI queueing, stats and propagation.
    /// May return <see cref="BlockedReply"/> (only for real clients outside MULTI/scripts).
    /// </summary>
    public Reply Execute(Client client, IReadOnlyList<string> args, bool inScript = false, bool inMulti = false)
    {
        if (args.Count == 0) return R.Nil;
        bool topLevel = _execNesting == 0;
        if (topLevel) _frozenNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _execNesting++;
        try
        {
            return ExecuteInner(client, args, inScript, inMulti);
        }
        finally
        {
            _execNesting--;
            if (_execNesting == 0) _frozenNowMs = null;
        }
    }

    /// <summary>Resolves command/subcommand. Returns error reply text when not found or wrong arity.</summary>
    public CommandInfo? Resolve(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        var name = args[0];
        var cmd = Commands.Find(name);
        if (cmd == null)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var a in args.Skip(1).Take(127)) sb.Append('\'').Append(a.Length > 128 ? a[..128] : a).Append("' ");
            error = $"ERR unknown command '{Trunc(name)}', with args beginning with: {sb}";
            return null;
        }
        if (cmd.Subcommands.Count > 0 && cmd.Handler == null)
        {
            if (args.Count < 2)
            {
                error = Errors.WrongArgs(cmd.Name);
                return null;
            }
            var sub = cmd.Subcommands.GetValueOrDefault(args[1]);
            if (sub == null)
            {
                error = $"ERR unknown subcommand '{Trunc(args[1])}'. Try {cmd.Name.ToUpperInvariant()} HELP.";
                return null;
            }
            cmd = sub;
        }
        else if (cmd.Subcommands.Count > 0 && args.Count >= 2 && cmd.Subcommands.TryGetValue(args[1], out var sub2))
        {
            cmd = sub2;
        }
        if ((cmd.Arity > 0 && args.Count != cmd.Arity) || args.Count < -cmd.Arity)
        {
            error = Errors.WrongArgs(cmd.Name);
            return null;
        }
        return cmd;
    }

    private static string Trunc(string s) => s.Length > 128 ? s[..128] : s;

    private static readonly HashSet<string> PubSubAllowed = new(StringComparer.OrdinalIgnoreCase)
        { "subscribe", "ssubscribe", "unsubscribe", "sunsubscribe", "psubscribe", "punsubscribe", "ping", "quit", "reset" };

    private static readonly HashSet<string> MultiImmediate = new(StringComparer.OrdinalIgnoreCase)
        { "exec", "discard", "multi", "watch", "quit", "reset" };

    private Reply ExecuteInner(Client client, IReadOnlyList<string> args, bool inScript, bool inMulti)
    {
        client.LastInteractionMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cmd = Resolve(args, out var error);
        if (cmd == null)
        {
            if (client.InMulti) client.MultiError = true;
            return CountError(R.Err(error!));
        }

        // authentication
        if (!client.Authenticated && !cmd.HasFlag("no_auth") && !inScript)
        {
            if (client.InMulti) client.MultiError = true;
            cmd.RejectedCalls++;
            return CountError(R.Err("NOAUTH Authentication required."));
        }

        // ACL
        if (AclCheck != null && (!client.IsFake || inScript))
        {
            var aclErr = AclCheck(client, cmd, args);
            if (aclErr != null)
            {
                if (client.InMulti) client.MultiError = true;
                cmd.RejectedCalls++;
                return CountError(R.Err(aclErr));
            }
        }

        // RESP2 pub/sub context
        if (client.InPubSubContext && !inScript && !inMulti && !PubSubAllowed.Contains(cmd.Parent?.Name ?? cmd.Name))
        {
            cmd.RejectedCalls++;
            return CountError(R.Err($"ERR Can't execute '{cmd.Name}': only (P|S)SUBSCRIBE / (P|S)UNSUBSCRIBE / PING / QUIT / RESET are allowed in this context"));
        }

        // MULTI queueing
        if (client.InMulti && !inMulti && !inScript && !MultiImmediate.Contains(cmd.Parent?.Name ?? cmd.Name))
        {
            if (cmd.HasFlag("no_multi"))
            {
                client.MultiError = true;
                return CountError(R.Err("ERR Command not allowed inside a transaction"));
            }
            client.MultiQueue.Add(args.ToList());
            return R.Queued;
        }

        if (inScript && cmd.HasFlag("noscript"))
            return R.Err("ERR This Redis command is not allowed from script");

        if (_monitors.Count > 0) FeedMonitors(client, args, cmd);
        return Invoke(client, cmd, args, inScript, inMulti, null, false);
    }

    /// <summary>Runs the handler with stats and propagation. Used by Execute and by blocked-command retries.</summary>
    public Reply Invoke(Client client, CommandInfo cmd, IReadOnlyList<string> args, bool inScript, bool inMulti, object? blockState, bool isRetry)
    {
        var ctx = new CommandContext { Server = this, Client = client, Args = args, Command = cmd, InScript = inScript, InMulti = inMulti, BlockState = blockState, IsRetry = isRetry };
        long dirtyBefore = Dirty;
        int dbBefore = client.DbIndex;
        long started = Stopwatch.GetTimestamp();
        Reply reply;
        try
        {
            reply = cmd.Handler!(ctx);
        }
        catch (RedisException ex)
        {
            reply = R.Err(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("warning", $"Unhandled exception in '{cmd.Name}': {ex}");
            reply = R.Err("ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
        }
        long usec = (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds;

        if (reply is BlockedReply) return reply;

        cmd.Calls++;
        cmd.Usec += usec;
        Stats.TotalCommands++;
        client.CommandsProcessed++;
        client.LastCommand = cmd.Name;
        if (reply is ErrorReply)
        {
            cmd.FailedCalls++;
            CountError(reply);
        }

        // propagation (AOF)
        if (Dirty != dirtyBefore && Propagated != null && !Loading)
        {
            if (ctx.PropagateOverride != null)
                foreach (var p in ctx.PropagateOverride) Propagated(dbBefore, p);
            else if (!cmd.HasFlag("no_propagate") && !(cmd.Name is "exec" or "eval" or "evalsha" or "fcall" or "eval_ro" or "evalsha_ro" or "fcall_ro"))
                Propagated(dbBefore, args);
        }

        CommandExecuted?.Invoke(client, cmd, args, reply, usec);
        return reply;
    }

    /// <summary>Directly propagate a command to the AOF (used by EXEC wrapping, scripts effects, expirations).</summary>
    public void Propagate(int db, IReadOnlyList<string> args)
    {
        if (!Loading) Propagated?.Invoke(db, args);
    }

    internal void PropagateExpire(Database db, string key) => Propagate(db.Index, ["DEL", key]);

    private Reply CountError(Reply r)
    {
        if (r is ErrorReply e)
        {
            Stats.TotalErrorReplies++;
            var code = e.Message.Split(' ', 2)[0];
            Stats.ErrorStats.AddOrUpdate(code, 1, (_, v) => v + 1);
        }
        return r;
    }

    // ---------------- MONITOR ----------------
    private readonly List<Client> _monitors = new();

    /// <summary>Turns MONITOR mode on/off for a client. Always use this instead of writing <see cref="Client.IsMonitor"/>.</summary>
    public void SetMonitor(Client c, bool on)
    {
        if (c.IsMonitor == on) return;
        c.IsMonitor = on;
        if (c.IsFake) return; // fake clients are not in Clients and never receive the feed
        if (on) _monitors.Add(c);
        else _monitors.Remove(c);
    }

    private void FeedMonitors(Client client, IReadOnlyList<string> args, CommandInfo cmd)
    {
        // EVAL/FCALL are skip_monitor but Redis feeds them explicitly so they show before the script's commands
        bool scriptCall = (cmd.Parent?.Name ?? cmd.Name) is "eval" or "evalsha" or "eval_ro" or "evalsha_ro" or "fcall" or "fcall_ro";
        if ((cmd.HasFlag("skip_monitor") && !scriptCall) || cmd.HasFlag("admin")) return;
        var monitors = _monitors;
        args = RedactArgs(args);
        var now = DateTimeOffset.UtcNow;
        var ts = $"{now.ToUnixTimeSeconds()}.{(now.ToUnixTimeMilliseconds() % 1000) * 1000 + now.Microsecond:D6}";
        var who = client.IsFake ? "lua" : client.Addr;
        var line = $"{ts} [{client.DbIndex} {who}] " + string.Join(" ", args.Select(RStr.Repr));
        foreach (var m in monitors) m.Send(new SimpleReply(line));
    }

    /// <summary>Hides credentials like Redis does in MONITOR / SLOWLOG (AUTH args, HELLO AUTH user pass).</summary>
    public static IReadOnlyList<string> RedactArgs(IReadOnlyList<string> args)
    {
        if (args.Count < 2) return args;
        var name = args[0].ToLowerInvariant();
        if (name == "auth") return args.Select((a, i) => i == 0 ? a : "(redacted)").ToList();
        if (name == "hello")
        {
            var copy = args.ToList();
            for (int i = 1; i + 2 < copy.Count; i++)
                if (copy[i].Equals("AUTH", StringComparison.OrdinalIgnoreCase)) { copy[i + 1] = "(redacted)"; copy[i + 2] = "(redacted)"; i += 2; }
            return copy;
        }
        return args;
    }

    // ---------------- WATCH ----------------
    private readonly Dictionary<(int, string), HashSet<Client>> _watchers = new();

    public void Watch(Client c, int db, string key)
    {
        if (!c.Watched.Add((db, key))) return;
        if (!_watchers.TryGetValue((db, key), out var set)) _watchers[(db, key)] = set = new HashSet<Client>();
        set.Add(c);
        // Redis: if the key is already expired at WATCH time, an expire before EXEC does not count. Keep it simple.
    }

    public void UnwatchAll(Client c)
    {
        foreach (var k in c.Watched)
            if (_watchers.TryGetValue(k, out var set)) { set.Remove(c); if (set.Count == 0) _watchers.Remove(k); }
        c.Watched.Clear();
        c.DirtyCas = false;
    }

    /// <summary>Marks every WATCH on any key as dirty (FLUSHALL, SWAPDB...).</summary>
    public void InvalidateAllWatchers(int? db = null)
    {
        foreach (var ((d, _), set) in _watchers)
            if (db == null || d == db) foreach (var c in set) c.DirtyCas = true;
    }

    // ---------------- key modification signal / blocking ----------------
    private readonly Dictionary<(int, string), List<Client>> _blockedOnKey = new();

    /// <summary>Called on every key modification (Database.Touch).</summary>
    public void SignalKeyModified(Database db, string key)
    {
        if (_watchers.TryGetValue((db.Index, key), out var set))
            foreach (var c in set) c.DirtyCas = true;
        if (_blockedOnKey.TryGetValue((db.Index, key), out var list))
            foreach (var c in list) c.BlockSignal?.TrySetResult(true);
        KeyModified?.Invoke(db, key);
    }

    /// <summary>Registers the client as blocked on keys. Call under lock.</summary>
    public TaskCompletionSource<bool> RegisterBlocked(Client c, int db, IEnumerable<string> keys, string command)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.BlockSignal = tcs;
        c.Blocked = true;
        c.BlockedCommand = command;
        foreach (var k in keys.Distinct())
        {
            if (!_blockedOnKey.TryGetValue((db, k), out var list)) _blockedOnKey[(db, k)] = list = new List<Client>();
            list.Add(c);
        }
        return tcs;
    }

    public void UnregisterBlocked(Client c)
    {
        // Dictionary.Remove during enumeration is allowed (.NET Core 3.0+)
        foreach (var (k, list) in _blockedOnKey)
        {
            list.Remove(c);
            if (list.Count == 0) _blockedOnKey.Remove(k);
        }
        c.Blocked = false;
        c.BlockedCommand = null;
        c.BlockSignal = null;
    }

    public int BlockedClientCount => Clients.Values.Count(c => c.Blocked);
    public int BlockedKeyCount => _blockedOnKey.Count;

    // ---------------- keyspace notifications ----------------
    public void Notify(Database db, NotifyFlags type, string evt, string key)
    {
        var cfg = Config.Get("notify-keyspace-events");
        if (cfg.Length == 0) return;
        NotifyFlagsParser.TryParse(cfg, out var flags);
        if ((flags & type) == 0) return;
        if (flags.HasFlag(NotifyFlags.Keyspace))
            PubSub.Publish($"__keyspace@{db.Index}__:{key}", evt);
        if (flags.HasFlag(NotifyFlags.Keyevent))
            PubSub.Publish($"__keyevent@{db.Index}__:{evt}", key);
    }

    // ---------------- hash field expiration ----------------
    /// <summary>Removes expired hash fields (lazy). Call before reading/modifying a hash. Deletes the key if it becomes empty.</summary>
    public void ExpireHashFields(Database db, string key, RHash hash)
    {
        if (hash.FieldExpires.Count == 0 || Loading) return;
        var removed = hash.RemoveExpiredFields(NowMs);
        if (removed == null) return;
        Stats.ExpiredFields += removed.Count;
        var del = new List<string> { "HDEL", key };
        del.AddRange(removed);
        Propagate(db.Index, del);
        Notify(db, NotifyFlags.Hash, "hexpired", key);
        db.Touch(key);
        db.RemoveIfEmpty(key);
    }

    // ---------------- database ops ----------------
    public void FlushAll()
    {
        foreach (var db in Databases) db.Clear();
    }

    public void SwapDb(int a, int b)
    {
        Databases[a].SwapWith(Databases[b]);
        // touchAllWatchedKeysInDb: a WATCH in either db is dirty only if the key exists in one of the two dbs
        foreach (var ((d, key), set) in _watchers)
            if ((d == a || d == b) && (Databases[a].RawDict.ContainsKey(key) || Databases[b].RawDict.ContainsKey(key)))
                foreach (var c in set) c.DirtyCas = true;
        // wake clients blocked on either db
        foreach (var ((d, _), list) in _blockedOnKey)
            if (d == a || d == b) foreach (var c in list) c.BlockSignal?.TrySetResult(true);
    }

    // ---------------- networking ----------------
    private TcpListener? _listener;
    private readonly List<TcpListener> _extraListeners = new();

    /// <summary>Starts listening. Returns when the listener is up; accept loop runs in background.</summary>
    public void Start(int? portOverride = null)
    {
        int port = portOverride ?? Config.GetInt("port");
        var binds = Config.Get("bind").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var addrs = new List<IPAddress>();
        foreach (var b0 in binds)
        {
            var b = b0.TrimStart('-');
            if (b == "*") addrs.Add(IPAddress.Any);
            else if (b == "::*") addrs.Add(IPAddress.IPv6Any);
            else if (IPAddress.TryParse(b, out var ip)) addrs.Add(ip);
            else if (b.Equals("localhost", StringComparison.OrdinalIgnoreCase)) addrs.Add(IPAddress.Loopback);
        }
        if (addrs.Count == 0) addrs.Add(IPAddress.Loopback);
        bool first = true;
        foreach (var addr in addrs)
        {
            try
            {
                var l = new TcpListener(addr, first ? port : ActualPort);
                if (addr.AddressFamily == AddressFamily.InterNetworkV6) l.Server.DualMode = false;
                l.Start(Config.GetInt("tcp-backlog"));
                if (first) { _listener = l; ActualPort = ((IPEndPoint)l.LocalEndpoint).Port; first = false; }
                else _extraListeners.Add(l);
                _ = AcceptLoop(l);
            }
            catch (SocketException ex) when (!first || addrs.Count > 1 && addr != addrs[0])
            {
                Log("warning", $"Could not bind {addr}:{port}: {ex.Message}");
            }
        }
        _ = CronLoop();
        Log("notice", $"Ready to accept connections tcp on port {ActualPort}");
    }

    public void Stop()
    {
        try { ShutdownToken.Cancel(); } catch { }
        _listener?.Stop();
        foreach (var l in _extraListeners) l.Stop();
        foreach (var c in Clients.Values) c.Kill();
    }

    /// <summary>Runs shutdown hooks (save etc.) then stops. Under lock.</summary>
    public void Shutdown(string? mode)
    {
        ShuttingDown?.Invoke(mode);
        Log("warning", "Redis is now ready to exit, bye bye...");
        Stop();
    }

    private async Task AcceptLoop(TcpListener listener)
    {
        while (!ShutdownToken.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ShutdownToken.Token); }
            catch { break; }
            if (Clients.Count >= Config.GetInt("maxclients"))
            {
                Stats.RejectedConnections++;
                try
                {
                    var b = RespWriter.Serialize(R.Err("ERR max number of clients reached"), 2);
                    await tcp.GetStream().WriteAsync(b);
                    tcp.Close();
                }
                catch { }
                continue;
            }
            tcp.NoDelay = true;
            _ = new ClientConnection(this, tcp).RunAsync();
        }
    }

    private async Task CronLoop()
    {
        while (!ShutdownToken.IsCancellationRequested)
        {
            try { await Task.Delay(1000 / Math.Max(1, Config.GetInt("hz")), ShutdownToken.Token); }
            catch { break; }
            lock (Lock)
            {
                try
                {
                    _frozenNowMs = null;
                    if (ActiveExpireEnabled) foreach (var db in Databases) db.ActiveExpire();
                    CheckClientTimeouts();
                    Cron?.Invoke();
                }
                catch (Exception ex) { Log("warning", "cron error: " + ex); }
            }
        }
    }

    private void CheckClientTimeouts()
    {
        var timeout = Config.GetLong("timeout");
        if (timeout <= 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var c in Clients.Values)
        {
            if (c.Blocked || c.SubscriptionCount > 0 || c.IsMonitor) continue;
            if (now - c.LastInteractionMs > timeout * 1000) c.Kill();
        }
    }

    /// <summary>Replaces the databases array (used when the number of databases must change at startup).</summary>
    public void ResizeDatabases(int count)
    {
        Databases = Enumerable.Range(0, count).Select(i => i < Databases.Length ? Databases[i] : new Database(this, i)).ToArray();
    }
}

/// <summary>
/// Implement to hook a feature into the server at construction time (registered automatically by reflection).
/// Use it to subscribe to server events, register module types, add config parameters, etc.
/// </summary>
public interface IServerFeature
{
    int Order => 0;
    void Initialize(RedisServer server);
}
