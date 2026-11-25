using System.Globalization;
using System.Text;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>
/// Lets features override single fields of an existing INFO section without copying the whole provider.
/// Patches are keyed (id) so that re-initialising a feature (several servers in one process) does not stack them.
/// </summary>
public static class InfoPatches
{
    private static readonly Dictionary<string, Dictionary<string, Func<RedisServer, string, string?>>> Patches = new();

    public static void Patch(string section, string id, Func<RedisServer, string, string?> patch)
    {
        lock (Patches)
        {
            if (!Patches.TryGetValue(section, out var map))
            {
                Patches[section] = map = new Dictionary<string, Func<RedisServer, string, string?>>();
                var idx = ServerCommands.InfoSections.FindIndex(s => s.Name == section);
                if (idx < 0) return;
                var orig = ServerCommands.InfoSections[idx].Provider;
                ServerCommands.ReplaceInfoSection(section, s => orig(s).Select(kv =>
                {
                    List<Func<RedisServer, string, string?>> fs;
                    lock (Patches) fs = map.Values.ToList();
                    foreach (var f in fs)
                        if (f(s, kv.Item1) is { } v) return (kv.Item1, v);
                    return kv;
                }).ToList());
            }
            map[id] = patch;
        }
    }

    public static void Patch(string section, Func<RedisServer, string, string?> patch, [System.Runtime.CompilerServices.CallerFilePath] string id = "")
        => Patch(section, id, patch);

    /// <summary>Inserts a new INFO section after another one (once per process).</summary>
    public static void AddSectionAfter(string after, string name, string group, Func<RedisServer, IEnumerable<(string, string)>> provider)
    {
        lock (ServerCommands.InfoSections)
        {
            if (ServerCommands.InfoSections.Any(s => s.Name == name)) return;
            int idx = ServerCommands.InfoSections.FindIndex(s => s.Name == after);
            ServerCommands.InfoSections.Insert(idx < 0 ? ServerCommands.InfoSections.Count : idx + 1, (name, group, provider));
        }
    }
}

/// <summary>Per-server state for SLOWLOG, LATENCY and CLIENT PAUSE.</summary>
public sealed class AdminState
{
    public sealed record SlowEntry(long Id, long Time, long Duration, List<string> Args, string Addr, string Name);

    public readonly List<SlowEntry> SlowLog = new();
    public long NextSlowId;
    /// <summary>LATENCY monitor events: name -> samples (unix sec, ms).</summary>
    public readonly Dictionary<string, List<(long Time, long Ms)>> LatencyEvents = new();
    public readonly Dictionary<string, long> LatencyMax = new();
    /// <summary>Command latency histograms: bucket i counts calls with duration in (2^(i-1), 2^i] usec.</summary>
    public readonly Dictionary<string, long[]> Histograms = new(StringComparer.OrdinalIgnoreCase);
    public long PauseEndMs;
    public bool PauseAll;

    public static AdminState Of(RedisServer s) => (AdminState)s.Extensions["admin"];
}

public sealed class AdminFeature : IServerFeature
{
    public void Initialize(RedisServer server)
    {
        var st = new AdminState();
        server.Extensions["admin"] = st;
        server.CommandExecuted += (client, cmd, args, _, usec) =>
        {
            if (client.IsFake) return;
            if (server.Config.GetBool("latency-tracking"))
            {
                if (!st.Histograms.TryGetValue(cmd.Name, out var h)) st.Histograms[cmd.Name] = h = new long[64];
                int b = 0;
                while (b < 63 && (1L << b) < usec) b++;
                h[b]++;
            }
            long thr = server.Config.GetLong("slowlog-log-slower-than");
            if (thr >= 0 && usec >= thr && !cmd.HasFlag("skip_slowlog"))
            {
                st.SlowLog.Insert(0, new AdminState.SlowEntry(st.NextSlowId++, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), usec,
                    SlowlogArgs(RedisServer.RedactArgs(args)), client.Addr, client.Name ?? ""));
                TrimSlowlog(server, st);
            }
            long lthr = server.Config.GetLong("latency-monitor-threshold");
            if (lthr > 0 && usec / 1000 >= lthr)
                AddLatencySample(st, cmd.HasFlag("fast") ? "fast-command" : "command", usec / 1000);
        };
        server.Config.Changed += (name, _) =>
        {
            if (name == "slowlog-max-len") lock (server.Lock) TrimSlowlog(server, st);
        };
        server.BeforeCommandAsync = (client, args) => BeforeCommand(server, st, client, args);
        InfoPatches.AddSectionAfter("errorstats", "latencystats", "default", LatencyStatsSection);
    }

    private static void TrimSlowlog(RedisServer server, AdminState st)
    {
        long max = Math.Max(0, server.Config.GetLong("slowlog-max-len"));
        while (st.SlowLog.Count > max) st.SlowLog.RemoveAt(st.SlowLog.Count - 1);
    }

    public static void AddLatencySample(AdminState st, string evt, long ms)
    {
        if (!st.LatencyEvents.TryGetValue(evt, out var list)) st.LatencyEvents[evt] = list = new();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (list.Count > 0 && list[^1].Time == now) list[^1] = (now, Math.Max(ms, list[^1].Ms));
        else list.Add((now, ms));
        if (list.Count > 160) list.RemoveAt(0);
        st.LatencyMax[evt] = Math.Max(ms, st.LatencyMax.GetValueOrDefault(evt));
    }

    /// <summary>Redis slowlog argument trimming: at most 32 args, 128 bytes each.</summary>
    public static List<string> SlowlogArgs(IReadOnlyList<string> args)
    {
        int argc = Math.Min(args.Count, 32);
        var res = new List<string>(argc);
        for (int i = 0; i < argc; i++)
        {
            if (argc != args.Count && i == argc - 1)
            {
                res.Add($"... ({args.Count - argc + 1} more arguments)");
                break;
            }
            var a = args[i];
            res.Add(a.Length > 128 ? a[..128] + $"... ({a.Length - 128} more bytes)" : a);
        }
        return res;
    }

    private static async Task BeforeCommand(RedisServer server, AdminState st, Client client, IReadOnlyList<string> args)
    {
        while (true)
        {
            bool wait;
            lock (server.Lock)
            {
                wait = MustPause(server, st, client, args);
                client.Paused = wait;
                if (!wait)
                {
                    (server.Extensions.GetValueOrDefault("tracking") as TrackingManager)?.BeforeCommand(client);
                    return;
                }
            }
            try { await Task.Delay(5, client.Closing.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool MustPause(RedisServer server, AdminState st, Client client, IReadOnlyList<string> args)
    {
        if (st.PauseEndMs == 0) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= st.PauseEndMs) { st.PauseEndMs = 0; return false; }
        if (st.PauseAll) return true;
        var cmd = server.Resolve(args, out _);
        if (cmd == null) return false;
        if (cmd.IsWrite || cmd.HasFlag("may_replicate")) return true;
        if (cmd.Name == "exec")
        {
            // a loop, not Any(lambda): a lambda capturing server would allocate a closure on every call
            foreach (var q in client.MultiQueue)
                if (server.Resolve(q, out _) is { } c && (c.IsWrite || c.HasFlag("may_replicate"))) return true;
        }
        return false;
    }

    // ---- INFO latencystats ----
    private static IEnumerable<(string, string)> LatencyStatsSection(RedisServer s)
    {
        if (!s.Extensions.TryGetValue("admin", out var o) || o is not AdminState st) yield break;
        var pcts = s.Config.Get("latency-tracking-info-percentiles").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : -1).Where(d => d >= 0).ToList();
        foreach (var (name, h) in st.Histograms.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList())
        {
            long total = h.Sum();
            if (total == 0) continue;
            var parts = pcts.Select(p => $"p{p.ToString(CultureInfo.InvariantCulture)}={Percentile(h, total, p).ToString("0.000", CultureInfo.InvariantCulture)}");
            yield return ($"latency_percentiles_usec_{name}", string.Join(",", parts));
        }
    }

    private static double Percentile(long[] h, long total, double p)
    {
        long need = (long)Math.Ceiling(total * p / 100.0);
        long cum = 0;
        for (int i = 0; i < h.Length; i++)
        {
            cum += h[i];
            if (cum >= need && cum > 0) return 1L << i;
        }
        return 1L << (h.Length - 1);
    }
}

/// <summary>MONITOR, SLOWLOG, LATENCY, MEMORY, LOLWUT, MODULE, replication/cluster stubs, CLIENT PAUSE/UNPAUSE.</summary>
public static class AdminCommands
{
    // ---------------- MONITOR ----------------

    [RedisCommand("monitor", 1, "admin noscript loading stale", Group = "server", Since = "1.0.0", Summary = "Listens for all requests received by the server in real-time.")]
    public static Reply Monitor(CommandContext ctx)
    {
        if (ctx.InMulti) throw new RedisException("ERR MONITOR isn't allowed for DENY BLOCKING client");
        if (ctx.Client.IsMonitor) return NoReply.Instance;
        ctx.Server.SetMonitor(ctx.Client, true);
        return R.Ok;
    }

    // ---------------- SLOWLOG ----------------

    [RedisCommand("slowlog|get", -2, "admin loading stale", Group = "server", Since = "2.2.12", Complexity = "O(N) where N is the number of entries returned",
        Summary = "Returns the slow log's entries.")]
    public static Reply SlowlogGet(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        long count = 10;
        if (ctx.Argc > 3) throw new RedisException($"ERR unknown subcommand or wrong number of arguments for '{ctx.Arg(1)}'. Try SLOWLOG HELP.");
        if (ctx.Argc == 3)
        {
            if (!RStr.TryParseLong(ctx.Arg(2), out count) || count < -1) throw new RedisException("ERR count should be greater than or equal to -1");
            if (count == -1) count = long.MaxValue;
        }
        return R.Arr(st.SlowLog.Take((int)Math.Min(count, int.MaxValue)).Select(e =>
            R.Arr(R.Int(e.Id), R.Int(e.Time), R.Int(e.Duration), R.BulkArr(e.Args), R.Bulk(e.Addr), R.Bulk(e.Name))));
    }

    [RedisCommand("slowlog|len", 2, "admin loading stale", Group = "server", Since = "2.2.12", Summary = "Returns the number of entries in the slow log.")]
    public static Reply SlowlogLen(CommandContext ctx) => R.Int(AdminState.Of(ctx.Server).SlowLog.Count);

    [RedisCommand("slowlog|reset", 2, "admin loading stale", Group = "server", Since = "2.2.12", Complexity = "O(N) where N is the number of entries in the slowlog",
        Summary = "Clears all entries from the slow log.")]
    public static Reply SlowlogReset(CommandContext ctx)
    {
        AdminState.Of(ctx.Server).SlowLog.Clear();
        return R.Ok;
    }

    [RedisCommand("slowlog|help", 2, "loading stale", Group = "server", Since = "6.2.0", Summary = "Show helpful text about the different subcommands")]
    public static Reply SlowlogHelp(CommandContext ctx) => ConnectionCommands.Help("SLOWLOG",
        "GET [<count>]",
        "    Return top <count> entries from the slowlog (default: 10, -1 mean all).",
        "    Entries are made of:",
        "    id, timestamp, time in microseconds, arguments array, client IP and port,",
        "    client name",
        "LEN",
        "    Return the length of the slowlog.",
        "RESET",
        "    Reset the slowlog.");

    // ---------------- LATENCY ----------------

    [RedisCommand("latency|latest", 2, "admin noscript loading stale", Group = "server", Since = "2.8.13", Summary = "Returns the latest latency samples for all events.")]
    public static Reply LatencyLatest(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        return R.Arr(st.LatencyEvents.Where(kv => kv.Value.Count > 0).Select(kv =>
            R.Arr(R.Bulk(kv.Key), R.Int(kv.Value[^1].Time), R.Int(kv.Value[^1].Ms), R.Int(st.LatencyMax.GetValueOrDefault(kv.Key)))));
    }

    [RedisCommand("latency|history", 3, "admin noscript loading stale", Group = "server", Since = "2.8.13", Summary = "Returns timestamp-latency samples for an event.")]
    public static Reply LatencyHistory(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        if (!st.LatencyEvents.TryGetValue(ctx.Arg(2), out var list)) return R.EmptyArray;
        return R.Arr(list.Select(s => R.Arr(R.Int(s.Time), R.Int(s.Ms))));
    }

    [RedisCommand("latency|reset", -2, "admin noscript loading stale", Group = "server", Since = "2.8.13", Summary = "Resets the latency data for one or more events.")]
    public static Reply LatencyReset(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        int n = 0;
        if (ctx.Argc == 2)
        {
            n = st.LatencyEvents.Count;
            st.LatencyEvents.Clear();
            st.LatencyMax.Clear();
        }
        else
        {
            for (int i = 2; i < ctx.Argc; i++)
                if (st.LatencyEvents.Remove(ctx.Arg(i))) { st.LatencyMax.Remove(ctx.Arg(i)); n++; }
        }
        return R.Int(n);
    }

    [RedisCommand("latency|graph", 3, "admin noscript loading stale", Group = "server", Since = "2.8.13", Summary = "Returns a latency graph for an event.")]
    public static Reply LatencyGraph(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        var evt = ctx.Arg(2);
        if (!st.LatencyEvents.TryGetValue(evt, out var list) || list.Count == 0)
            throw new RedisException($"ERR No samples available for event '{evt}'");
        long max = list.Max(s => s.Ms), min = list.Min(s => s.Ms);
        var sb = new StringBuilder();
        sb.Append($"{evt} - high {max} ms, low {min} ms (all time high {st.LatencyMax.GetValueOrDefault(evt)} ms)\n");
        sb.Append(new string('-', 80)).Append('\n');
        const int rows = 4;
        for (int r = rows; r >= 1; r--)
        {
            foreach (var s in list)
            {
                double level = max == min ? rows : 1 + (double)(s.Ms - min) / (max - min) * (rows - 1);
                sb.Append(level >= r ? (level - r < 0.5 && r != rows ? '_' : '#') : ' ');
            }
            sb.Append('\n');
        }
        sb.Append('\n');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var s in list) sb.Append(Math.Min(9, (now - s.Time) / 60));
        sb.Append('\n');
        return R.Verbatim(sb.ToString());
    }

    [RedisCommand("latency|doctor", 2, "admin noscript loading stale", Group = "server", Since = "2.8.13", Summary = "Returns a human-readable latency analysis report.")]
    public static Reply LatencyDoctor(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        if (ctx.Server.Config.GetLong("latency-monitor-threshold") <= 0 && st.LatencyEvents.Count == 0)
            return R.Verbatim("I'm sorry, Dave, I can't do that. Latency monitoring is disabled in this Redis instance. You may use \"CONFIG SET latency-monitor-threshold <milliseconds>.\" in order to enable it. If we weren't in a deep space mission I'd suggest to take a look at https://redis.io/topics/latency-monitor.\n");
        if (st.LatencyEvents.Count == 0)
            return R.Verbatim("Dave, no latency spike was observed during the lifetime of this Redis instance, not in the slightest bit. I honestly think you ought to sleep tonight.\n");
        var sb = new StringBuilder("Dave, I have observed latency spikes in this Redis instance. You don't mind talking about it, do you Dave?\n\n");
        int i = 1;
        foreach (var (evt, list) in st.LatencyEvents)
        {
            sb.Append($"{i++}. {evt}: {list.Count} latency spikes (average {(long)list.Average(s => s.Ms)}ms, mean deviation 0ms, period 0 sec). Worst all time event {st.LatencyMax.GetValueOrDefault(evt)}ms.\n");
        }
        sb.Append("\nI have a few advices for you:\n\n- Check your Slow Log to understand what are the commands you are running which are too slow to execute. Please check https://redis.io/commands/slowlog for more information.\n");
        return R.Verbatim(sb.ToString());
    }

    [RedisCommand("latency|histogram", -2, "admin noscript loading stale", Group = "server", Since = "7.0.0", Complexity = "O(N) where N is the number of commands with latency information being retrieved.",
        Summary = "Returns the cumulative distribution of latencies of a subset or all commands.")]
    public static Reply LatencyHistogram(CommandContext ctx)
    {
        var st = AdminState.Of(ctx.Server);
        var names = new List<string>();
        if (ctx.Argc == 2) names.AddRange(st.Histograms.Keys.OrderBy(k => k, StringComparer.Ordinal));
        else
        {
            for (int i = 2; i < ctx.Argc; i++)
            {
                var cmd = ctx.Server.Commands.FindFull(ctx.Arg(i));
                if (cmd == null) continue;
                if (cmd.Subcommands.Count == 0) names.Add(cmd.Name);
                else names.AddRange(cmd.Subcommands.Values.Select(s => s.Name));
            }
        }
        var items = new List<KeyValuePair<Reply, Reply>>();
        foreach (var n in names.Distinct())
        {
            if (!st.Histograms.TryGetValue(n, out var h)) continue;
            long total = h.Sum();
            if (total == 0) continue;
            var buckets = new List<KeyValuePair<Reply, Reply>>();
            long cum = 0;
            for (int i = 0; i < h.Length; i++)
            {
                if (h[i] == 0) continue;
                cum += h[i];
                buckets.Add(new(R.Int(1L << i), R.Int(cum)));
            }
            items.Add(new(R.Bulk(n), R.Map(("calls", R.Int(total)), ("histogram_usec", R.Map(buckets)))));
        }
        return R.Map(items);
    }

    [RedisCommand("latency|help", 2, "loading stale", Group = "server", Since = "2.8.13", Summary = "Returns helpful text about the different subcommands.")]
    public static Reply LatencyHelp(CommandContext ctx) => ConnectionCommands.Help("LATENCY",
        "DOCTOR",
        "    Return a human readable latency analysis report.",
        "GRAPH <event>",
        "    Return an ASCII latency graph for the <event> class.",
        "HISTORY <event>",
        "    Return time-latency samples for the <event> class.",
        "LATEST",
        "    Return the latest latency samples for all events.",
        "RESET [<event> ...]",
        "    Reset latency data of one or more <event> classes.",
        "    (default: reset all data for all event classes)",
        "HISTOGRAM [COMMAND ...]",
        "    Return a cumulative distribution of latencies in the format of a histogram for the specified command names.",
        "    If no commands are specified then all histograms are replied.");

    // ---------------- MEMORY ----------------

    [RedisCommand("memory|usage", -3, "readonly", 2, 2, 1, Group = "server", Since = "4.0.0", Complexity = "O(N) where N is the number of samples.",
        Summary = "Estimates the memory usage of a key.")]
    public static Reply MemoryUsage(CommandContext ctx)
    {
        for (int i = 3; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "SAMPLES") && i + 1 < ctx.Argc)
            {
                var n = ctx.ArgLong(++i);
                if (n < 0) throw new RedisException(Errors.Syntax);
            }
            else throw new RedisException(Errors.Syntax);
        }
        var key = ctx.Arg(2);
        var o = ctx.Db.Peek(key);
        if (o == null) return R.Nil;
        return R.Int(o.ApproxMemory + key.Length + 16);
    }

    [RedisCommand("memory|stats", 2, "", Group = "server", Since = "4.0.0", Summary = "Returns details about memory usage.")]
    public static Reply MemoryStats(CommandContext ctx)
    {
        var s = ctx.Server;
        long used = ServerCommands.UsedMemory(s);
        const long startup = 1024 * 1024;
        long keys = s.Databases.Sum(d => (long)d.Count);
        long clients = s.Clients.Count * 1024L;
        long overhead = startup + clients;
        long dataset = Math.Max(0, used - startup);
        var items = new List<(string, Reply)>
        {
            ("peak.allocated", R.Int(used)),
            ("total.allocated", R.Int(used)),
            ("startup.allocated", R.Int(startup)),
            ("replication.backlog", R.Int(0)),
            ("clients.slaves", R.Int(0)),
            ("clients.normal", R.Int(clients)),
            ("cluster.links", R.Int(0)),
            ("aof.buffer", R.Int(0)),
            ("lua.caches", R.Int(0)),
            ("functions.caches", R.Int(0)),
        };
        foreach (var db in s.Databases.Where(d => d.Count > 0))
            items.Add(($"db.{db.Index}", R.Map(("overhead.hashtable.main", R.Int(db.Count * 48L)), ("overhead.hashtable.expires", R.Int(db.ExpiresCount * 32L)))));
        items.AddRange(new (string, Reply)[]
        {
            ("overhead.total", R.Int(overhead)),
            ("dataset.bytes", R.Int(dataset)),
            ("dataset.percentage", R.Dbl(used == 0 ? 0 : Math.Round(dataset * 100.0 / used, 6))),
            ("keys.count", R.Int(keys)),
            ("keys.bytes-per-key", R.Int(keys == 0 ? 0 : dataset / keys)),
            ("peak.percentage", R.Dbl(100)),
            ("allocator.allocated", R.Int(used)),
            ("allocator.active", R.Int(used)),
            ("allocator.resident", R.Int(used)),
            ("allocator.muzzy", R.Int(0)),
            ("allocator-fragmentation.ratio", R.Dbl(1)),
            ("allocator-fragmentation.bytes", R.Int(0)),
            ("allocator.rss-ratio", R.Dbl(1)),
            ("allocator.rss-bytes", R.Int(0)),
            ("rss-overhead.ratio", R.Dbl(1)),
            ("rss-overhead.bytes", R.Int(0)),
            ("fragmentation", R.Dbl(1)),
            ("fragmentation.bytes", R.Int(0)),
        });
        return R.Map(items.ToArray());
    }

    [RedisCommand("memory|doctor", 2, "", Group = "server", Since = "4.0.0", Summary = "Outputs a memory problems report.")]
    public static Reply MemoryDoctor(CommandContext ctx)
    {
        if (ServerCommands.UsedMemory(ctx.Server) < 5 * 1024 * 1024)
            return R.Verbatim("Hi Sam, this instance is empty or is using very little memory, my issues detector can't be used in these conditions. Please, leave for your mission on Earth and fill it with some data. The new Sam and I will be back to our programming as soon as I finished rebooting.");
        return R.Verbatim("Hi Sam, I can't find any memory issue in your instance. I can only account for what occurs on this base.");
    }

    [RedisCommand("memory|malloc-stats", 2, "", Group = "server", Since = "4.0.0", Summary = "Returns the allocator statistics.")]
    public static Reply MemoryMallocStats(CommandContext ctx) => R.Bulk("Stats not supported for the current allocator");

    [RedisCommand("memory|purge", 2, "", Group = "server", Since = "4.0.0", Summary = "Asks the allocator to release memory.")]
    public static Reply MemoryPurge(CommandContext ctx)
    {
        GC.Collect();
        return R.Ok;
    }

    [RedisCommand("memory|help", 2, "loading stale", Group = "server", Since = "4.0.0", Summary = "Outputs helpful text about the different subcommands.")]
    public static Reply MemoryHelp(CommandContext ctx) => ConnectionCommands.Help("MEMORY",
        "DOCTOR",
        "    Return memory problems reports.",
        "MALLOC-STATS",
        "    Return internal statistics report from the memory allocator.",
        "PURGE",
        "    Attempt to purge dirty pages for reclamation by the allocator.",
        "STATS",
        "    Return information about the memory usage of the server.",
        "USAGE <key> [SAMPLES <count>]",
        "    Return memory in bytes used by <key> and its value. Nested values are",
        "    sampled up to <count> times (default: 5, 0 means sample all).");

    // ---------------- LOLWUT ----------------

    [RedisCommand("lolwut", -1, "readonly fast", Group = "server", Since = "5.0.0", Summary = "Displays computer art and the Redis version")]
    public static Reply Lolwut(CommandContext ctx)
    {
        long version = 8;
        for (int i = 1; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "VERSION") && i + 1 < ctx.Argc) version = ctx.ArgLong(++i);
            // other arguments are art parameters and are ignored
        }
        var sb = new StringBuilder();
        if (version == 5 || version == 6)
        {
            var rnd = new Random(42);
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 40; x++) sb.Append(" .:-=+*#%@"[Math.Min(9, rnd.Next(0, 2 + y))]);
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        else
        {
            sb.Append(" ____                                ____          _ _     \n");
            sb.Append("|  _ \\ _   _ _ __ ___  _ __ ___  _   |  _ \\ ___  __| (_)___ \n");
            sb.Append("| | | | | | | '_ ` _ \\| '_ ` _ \\| | || |_) / _ \\/ _` | / __|\n");
            sb.Append("| |_| | |_| | | | | | | | | | | | |_||  _ <  __/ (_| | \\__ \\\n");
            sb.Append("|____/ \\__,_|_| |_| |_|_| |_| |_|\\__, |_| \\_\\___|\\__,_|_|___/\n");
            sb.Append("                                 |___/                        \n");
        }
        sb.Append($"Redis ver. {RedisServer.RedisVersion}\n");
        return R.Verbatim(sb.ToString());
    }

    // ---------------- MODULE ----------------

    private static void CheckModuleCommandEnabled(CommandContext ctx)
    {
        var v = ctx.Server.Config.Get("enable-module-command");
        if (v == "yes" || v == "local" && IsLocal(ctx.Client)) return;
        throw new RedisException("ERR MODULE command not allowed. If the enable-module-command option is set to \"local\", you can run it from a local connection, otherwise you need to set this option in the configuration file, and then restart the server.");
    }

    public static bool IsLocal(Client c) => c.Addr.StartsWith("127.") || c.Addr.StartsWith("[::1]") || c.IsFake;

    [RedisCommand("module|list", 2, "admin noscript", Group = "server", Since = "4.0.0", Complexity = "O(N) where N is the number of loaded modules.", Summary = "Returns all loaded modules.")]
    public static Reply ModuleList(CommandContext ctx) => ConnectionCommands.ModuleList();

    [RedisCommand("module|load", -3, "admin noscript no_async_loading", Group = "server", Since = "4.0.0", Summary = "Loads a module.")]
    public static Reply ModuleLoad(CommandContext ctx)
    {
        CheckModuleCommandEnabled(ctx);
        ctx.Server.Log("warning", $"Module {ctx.Arg(2)} failed to load: FakeRedis cannot load native modules (JSON, Search, TimeSeries, Bloom and vector sets are built in)");
        throw new RedisException("ERR Error loading the extension. Please check the server logs.");
    }

    [RedisCommand("module|loadex", -3, "admin noscript no_async_loading", Group = "server", Since = "7.0.0", Summary = "Loads a module using extended parameters.")]
    public static Reply ModuleLoadEx(CommandContext ctx)
    {
        CheckModuleCommandEnabled(ctx);
        for (int i = 3; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "CONFIG") && i + 2 < ctx.Argc) i += 2;
            else if (ctx.ArgIs(i, "ARGS")) break;
            else throw new RedisException(Errors.Syntax);
        }
        ctx.Server.Log("warning", $"Module {ctx.Arg(2)} failed to load: FakeRedis cannot load native modules");
        throw new RedisException("ERR Error loading the extension. Please check the server logs.");
    }

    [RedisCommand("module|unload", 3, "admin noscript no_async_loading", Group = "server", Since = "4.0.0", Summary = "Unloads a module.")]
    public static Reply ModuleUnload(CommandContext ctx)
    {
        CheckModuleCommandEnabled(ctx);
        if (ctx.Arg(2) is "vectorset" or "search" or "timeseries" or "ReJSON" or "bf")
            throw new RedisException("ERR Error unloading module: the module exports one or more module-side data types, can't unload");
        throw new RedisException("ERR Error unloading module: no such module with that name");
    }

    [RedisCommand("module|help", 2, "loading stale", Group = "server", Since = "5.0.0", Summary = "Returns helpful text about the different subcommands.")]
    public static Reply ModuleHelp(CommandContext ctx) => ConnectionCommands.Help("MODULE",
        "LIST",
        "    Return a list of loaded modules.",
        "LOAD <path> [<arg> ...]",
        "    Load a module library from <path>, passing to it any optional arguments.",
        "LOADEX <path> [[CONFIG NAME VALUE] [CONFIG NAME VALUE]] [ARGS ...]",
        "    Load a module library from <path>, while passing it module configurations and optional arguments.",
        "UNLOAD <name>",
        "    Unload a module.");

    // ---------------- replication (standalone master only) ----------------

    [RedisCommand("role", 1, "noscript loading stale fast", Group = "server", Since = "2.8.12", Summary = "Returns the replication role.", AclCategories = "admin dangerous")]
    public static Reply Role(CommandContext ctx) => R.Arr(R.Bulk("master"), R.Int(0), R.EmptyArray);

    [RedisCommand("replicaof", 3, "admin noscript stale no_async_loading", Group = "server", Since = "5.0.0", Summary = "Configures a server as replica of another, or promotes it to a master.")]
    public static Reply ReplicaOf(CommandContext ctx) => ReplicaOfGeneric(ctx);

    [RedisCommand("slaveof", 3, "admin noscript stale no_async_loading", Group = "server", Since = "1.0.0", Summary = "Sets a Redis server as a replica of another, or promotes it to being a master.")]
    public static Reply SlaveOf(CommandContext ctx) => ReplicaOfGeneric(ctx);

    /// <summary>
    /// FakeRedis is always a master. "NO ONE" is accepted; "host port" is validated like Redis and acknowledged with OK
    /// (so tools do not break) but a warning is logged and the server keeps acting as a master.
    /// </summary>
    private static Reply ReplicaOfGeneric(CommandContext ctx)
    {
        if (ctx.ArgIs(1, "NO") && ctx.ArgIs(2, "ONE")) return R.Ok;
        var port = ctx.ArgLong(2);
        if (port < 0 || port > 65535) throw new RedisException("ERR Invalid master port");
        ctx.Server.Log("warning", $"REPLICAOF {ctx.Arg(1)}:{port} ignored: FakeRedis does not support replication, this instance stays a master");
        return R.Ok;
    }

    [RedisCommand("replconf", -1, "admin noscript loading stale allow_busy", Group = "server", Since = "3.0.0", Summary = "An internal command for configuring the replication stream.")]
    public static Reply ReplConf(CommandContext ctx)
    {
        if (ctx.Argc % 2 == 0) throw new RedisException(Errors.Syntax);
        for (int i = 1; i < ctx.Argc; i += 2)
            if (ctx.ArgIs(i, "ACK") || ctx.ArgIs(i, "FACK")) return NoReply.Instance;
        return R.Ok;
    }

    [RedisCommand("psync", -3, "admin noscript no_async_loading no_multi", Group = "server", Since = "2.8.0", Summary = "An internal command used in replication.")]
    public static Reply PSync(CommandContext ctx) => throw new RedisException("ERR Replication is not supported by FakeRedis");

    [RedisCommand("sync", 1, "admin noscript no_async_loading no_multi", Group = "server", Since = "1.0.0", Summary = "An internal command used in replication.")]
    public static Reply Sync(CommandContext ctx) => throw new RedisException("ERR Replication is not supported by FakeRedis");

    [RedisCommand("failover", -1, "admin noscript stale", Group = "server", Since = "6.2.0", Summary = "Starts a coordinated failover from a server to one of its replicas.")]
    public static Reply Failover(CommandContext ctx)
    {
        bool abort = false;
        for (int i = 1; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "ABORT")) abort = true;
            else if (ctx.ArgIs(i, "FORCE")) { }
            else if (ctx.ArgIs(i, "TO") && i + 2 < ctx.Argc) { ctx.ArgLong(i + 2); i += 2; }
            else if (ctx.ArgIs(i, "TIMEOUT") && i + 1 < ctx.Argc) { ctx.ArgLong(++i); }
            else throw new RedisException(Errors.Syntax);
        }
        if (abort) throw new RedisException("ERR No failover in progress.");
        throw new RedisException("ERR FAILOVER requires connected replicas.");
    }

    // ---------------- cluster (disabled) ----------------

    private const string ClusterDisabled = "ERR This instance has cluster support disabled";

    [RedisCommand("cluster", -2, "", Group = "cluster", Since = "3.0.0", Summary = "A container for Redis Cluster commands.")]
    public static Reply Cluster(CommandContext ctx) => throw new RedisException(ClusterDisabled);

    [RedisCommand("readonly", 1, "loading stale fast", Group = "cluster", Since = "3.0.0", Summary = "Enables read-only queries for a connection to a Redis Cluster replica node.", AclCategories = "connection")]
    public static Reply ReadOnly(CommandContext ctx) => throw new RedisException(ClusterDisabled);

    [RedisCommand("readwrite", 1, "loading stale fast", Group = "cluster", Since = "3.0.0", Summary = "Enables read-write queries for a connection to a Reids Cluster replica node.", AclCategories = "connection")]
    public static Reply ReadWrite(CommandContext ctx) => throw new RedisException(ClusterDisabled);

    [RedisCommand("asking", 1, "fast", Group = "cluster", Since = "3.0.0", Summary = "Signals that a cluster client is following an -ASK redirect.", AclCategories = "connection")]
    public static Reply Asking(CommandContext ctx) => throw new RedisException(ClusterDisabled);

    // ---------------- CLIENT PAUSE / UNPAUSE ----------------

    [RedisCommand("client|pause", -3, "admin noscript loading stale", Group = "connection", Since = "3.0.0", Summary = "Suspends commands processing.")]
    public static Reply ClientPause(CommandContext ctx)
    {
        if (!RStr.TryParseLong(ctx.Arg(2), out var ms))
            throw new RedisException("ERR timeout is not an integer or out of range");
        if (ms < 0) throw new RedisException("ERR timeout is negative");
        bool all = true;
        if (ctx.Argc == 4)
        {
            if (ctx.ArgIs(3, "WRITE")) all = false;
            else if (!ctx.ArgIs(3, "ALL")) throw new RedisException("ERR CLIENT PAUSE mode must be WRITE or ALL");
        }
        else if (ctx.Argc > 4) throw new RedisException(Errors.Syntax);
        var st = AdminState.Of(ctx.Server);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool active = st.PauseEndMs > now;
        long end = now + ms;
        st.PauseAll = all || (active && st.PauseAll);
        st.PauseEndMs = active ? Math.Max(st.PauseEndMs, end) : end;
        return R.Ok;
    }

    [RedisCommand("client|unpause", 2, "admin noscript loading stale", Group = "connection", Since = "6.2.0", Summary = "Resumes processing commands from paused clients.")]
    public static Reply ClientUnpause(CommandContext ctx)
    {
        AdminState.Of(ctx.Server).PauseEndMs = 0;
        return R.Ok;
    }
}
