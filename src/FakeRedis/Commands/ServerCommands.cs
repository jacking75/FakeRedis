using System.Diagnostics;
using System.Text;
using FakeRedis.Protocol;
using FakeRedis.Server;

namespace FakeRedis.Commands;

/// <summary>INFO, CONFIG, TIME, SHUTDOWN.</summary>
public static class ServerCommands
{
    /// <summary>
    /// INFO sections in output order. Features may replace an entry (e.g. persistence) or add new ones.
    /// Each provider returns "field:value" pairs.
    /// </summary>
    public static readonly List<(string Name, string Group, Func<RedisServer, IEnumerable<(string, string)>> Provider)> InfoSections =
    [
        ("server", "default", ServerSection),
        ("clients", "default", ClientsSection),
        ("memory", "default", MemorySection),
        ("persistence", "default", PersistenceSection),
        ("stats", "default", StatsSection),
        ("replication", "default", ReplicationSection),
        ("cpu", "default", CpuSection),
        ("modules", "default", ConnectionCommands.ModulesInfo),
        ("commandstats", "all", CommandStatsSection),
        ("errorstats", "default", ErrorStatsSection),
        ("cluster", "default", _ => [("cluster_enabled", "0")]),
        ("keyspace", "default", KeyspaceSection),
        ("keysizes", "all", _ => []),
    ];

    public static void ReplaceInfoSection(string name, Func<RedisServer, IEnumerable<(string, string)>> provider)
    {
        lock (InfoSections)
        {
            int i = InfoSections.FindIndex(s => s.Name == name);
            if (i >= 0) InfoSections[i] = (name, InfoSections[i].Group, provider);
            else InfoSections.Add((name, "default", provider));
        }
    }

    public static string BuildInfo(RedisServer server, IEnumerable<string> requested)
    {
        var req = requested.Select(r => r.ToLowerInvariant()).ToHashSet();
        bool all = req.Contains("all") || req.Contains("everything");
        bool def = req.Count == 0 || req.Contains("default");
        var sb = new StringBuilder();
        foreach (var (name, group, provider) in InfoSections.ToList())
        {
            bool include = all && (name != "keysizes" || req.Contains("everything")) || req.Contains(name) || def && group == "default";
            if (!include) continue;
            if (sb.Length > 0) sb.Append("\r\n");
            sb.Append("# ").Append(char.ToUpperInvariant(name[0])).Append(name[1..]).Append("\r\n");
            foreach (var (k, v) in provider(server)) sb.Append(k).Append(':').Append(v).Append("\r\n");
        }
        return sb.ToString();
    }

    private static IEnumerable<(string, string)> ServerSection(RedisServer s)
    {
        var uptime = (long)(DateTimeOffset.UtcNow - s.StartTime).TotalSeconds;
        yield return ("redis_version", RedisServer.RedisVersion);
        yield return ("redis_git_sha1", "00000000");
        yield return ("redis_git_dirty", "0");
        yield return ("redis_build_id", "fakeredis");
        yield return ("fake_redis_version", RedisServer.FakeVersion);
        yield return ("redis_mode", "standalone");
        yield return ("os", $"{Environment.OSVersion} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        yield return ("arch_bits", Environment.Is64BitProcess ? "64" : "32");
        yield return ("monotonic_clock", "POSIX clock_gettime");
        yield return ("multiplexing_api", ".NET");
        yield return ("atomicvar_api", "c11-builtin");
        yield return ("gcc_version", "0.0.0");
        yield return ("process_id", Environment.ProcessId.ToString());
        yield return ("process_supervised", "no");
        yield return ("run_id", s.RunId);
        yield return ("tcp_port", s.ActualPort.ToString());
        yield return ("server_time_usec", (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000).ToString());
        yield return ("uptime_in_seconds", uptime.ToString());
        yield return ("uptime_in_days", (uptime / 86400).ToString());
        yield return ("hz", s.Config.Get("hz"));
        yield return ("configured_hz", s.Config.Get("hz"));
        yield return ("lru_clock", ((DateTimeOffset.UtcNow.ToUnixTimeSeconds()) & ((1 << 24) - 1)).ToString());
        yield return ("executable", Environment.ProcessPath ?? "");
        yield return ("config_file", s.Config.ConfigFile ?? "");
        yield return ("io_threads_active", "0");
        yield return ("listener0", $"name=tcp,bind={s.Config.Get("bind").Replace(' ', ',')},port={s.ActualPort}");
    }

    private static IEnumerable<(string, string)> ClientsSection(RedisServer s)
    {
        var clients = s.Clients.Values.ToList();
        yield return ("connected_clients", clients.Count.ToString());
        yield return ("cluster_connections", "0");
        yield return ("maxclients", s.Config.Get("maxclients"));
        yield return ("client_recent_max_input_buffer", "0");
        yield return ("client_recent_max_output_buffer", "0");
        yield return ("blocked_clients", s.BlockedClientCount.ToString());
        yield return ("tracking_clients", clients.Count(c => c.Extensions.ContainsKey("tracking")).ToString());
        yield return ("pubsub_clients", clients.Count(c => c.SubscriptionCount > 0).ToString());
        yield return ("watching_clients", clients.Count(c => c.Watched.Count > 0).ToString());
        yield return ("clients_in_timeout_table", s.BlockedClientCount.ToString());
        yield return ("total_watched_keys", clients.Sum(c => c.Watched.Count).ToString());
        yield return ("total_blocking_keys", s.BlockedKeyCount.ToString());
        yield return ("total_blocking_keys_on_nokey", "0");
    }

    public static long UsedMemory(RedisServer s)
    {
        long total = 1024 * 1024;
        foreach (var db in s.Databases)
            foreach (var (k, v) in db.RawDict) total += k.Length + 48 + v.ApproxMemory;
        return total;
    }

    public static string HumanBytes(long n)
    {
        if (n < 1024) return n + "B";
        if (n < 1024 * 1024) return (n / 1024.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "K";
        if (n < 1024L * 1024 * 1024) return (n / 1024.0 / 1024).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "M";
        return (n / 1024.0 / 1024 / 1024).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "G";
    }

    private static IEnumerable<(string, string)> MemorySection(RedisServer s)
    {
        long used = UsedMemory(s);
        long rss = Process.GetCurrentProcess().WorkingSet64;
        long max = s.Config.GetLong("maxmemory");
        yield return ("used_memory", used.ToString());
        yield return ("used_memory_human", HumanBytes(used));
        yield return ("used_memory_rss", rss.ToString());
        yield return ("used_memory_rss_human", HumanBytes(rss));
        yield return ("used_memory_peak", used.ToString());
        yield return ("used_memory_peak_human", HumanBytes(used));
        yield return ("used_memory_peak_perc", "100.00%");
        yield return ("used_memory_overhead", "1048576");
        yield return ("used_memory_startup", "1048576");
        yield return ("used_memory_dataset", Math.Max(0, used - 1048576).ToString());
        yield return ("used_memory_dataset_perc", "100.00%");
        yield return ("allocator_allocated", used.ToString());
        yield return ("total_system_memory", GC.GetGCMemoryInfo().TotalAvailableMemoryBytes.ToString());
        yield return ("total_system_memory_human", HumanBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));
        yield return ("used_memory_lua", "31744");
        yield return ("used_memory_vm_eval", "31744");
        yield return ("used_memory_lua_human", "31.00K");
        yield return ("used_memory_scripts_eval", "0");
        yield return ("number_of_cached_scripts", "0");
        yield return ("number_of_functions", "0");
        yield return ("number_of_libraries", "0");
        yield return ("used_memory_vm_functions", "32768");
        yield return ("used_memory_vm_total", "64512");
        yield return ("used_memory_vm_total_human", "63.00K");
        yield return ("used_memory_functions", "0");
        yield return ("used_memory_scripts", "0");
        yield return ("used_memory_scripts_human", "0B");
        yield return ("maxmemory", max.ToString());
        yield return ("maxmemory_human", HumanBytes(max));
        yield return ("maxmemory_policy", s.Config.Get("maxmemory-policy"));
        yield return ("allocator_frag_ratio", "1.00");
        yield return ("mem_fragmentation_ratio", "1.00");
        yield return ("mem_fragmentation_bytes", "0");
        yield return ("mem_not_counted_for_evict", "0");
        yield return ("mem_replication_backlog", "0");
        yield return ("mem_total_replication_buffers", "0");
        yield return ("mem_clients_slaves", "0");
        yield return ("mem_clients_normal", (s.Clients.Count * 1024).ToString());
        yield return ("mem_cluster_links", "0");
        yield return ("mem_aof_buffer", "0");
        yield return ("mem_allocator", "dotnet");
        yield return ("mem_overhead_db_hashtable_rehashing", "0");
        yield return ("active_defrag_running", "0");
        yield return ("lazyfree_pending_objects", "0");
        yield return ("lazyfreed_objects", "0");
    }

    private static IEnumerable<(string, string)> PersistenceSection(RedisServer s)
    {
        yield return ("loading", s.Loading ? "1" : "0");
        yield return ("async_loading", "0");
        yield return ("current_cow_peak", "0");
        yield return ("current_cow_size", "0");
        yield return ("current_cow_size_age", "0");
        yield return ("current_fork_perc", "0.00");
        yield return ("current_save_keys_processed", "0");
        yield return ("current_save_keys_total", "0");
        yield return ("rdb_changes_since_last_save", s.Dirty.ToString());
        yield return ("rdb_bgsave_in_progress", "0");
        yield return ("rdb_last_save_time", s.LastSaveUnix.ToString());
        yield return ("rdb_last_bgsave_status", "ok");
        yield return ("rdb_last_bgsave_time_sec", "-1");
        yield return ("rdb_current_bgsave_time_sec", "-1");
        yield return ("rdb_saves", "0");
        yield return ("rdb_last_cow_size", "0");
        yield return ("rdb_last_load_keys_expired", "0");
        yield return ("rdb_last_load_keys_loaded", "0");
        yield return ("aof_enabled", s.Config.GetBool("appendonly") ? "1" : "0");
        yield return ("aof_rewrite_in_progress", "0");
        yield return ("aof_rewrite_scheduled", "0");
        yield return ("aof_last_rewrite_time_sec", "-1");
        yield return ("aof_current_rewrite_time_sec", "-1");
        yield return ("aof_last_bgrewrite_status", "ok");
        yield return ("aof_rewrites", "0");
        yield return ("aof_rewrites_consecutive_failures", "0");
        yield return ("aof_last_write_status", "ok");
        yield return ("aof_last_cow_size", "0");
        yield return ("module_fork_in_progress", "0");
        yield return ("module_fork_last_cow_size", "0");
    }

    private static IEnumerable<(string, string)> StatsSection(RedisServer s)
    {
        var st = s.Stats;
        yield return ("total_connections_received", st.TotalConnections.ToString());
        yield return ("total_commands_processed", st.TotalCommands.ToString());
        yield return ("instantaneous_ops_per_sec", "0");
        yield return ("total_net_input_bytes", s.Clients.Values.Sum(c => c.NetInputBytes).ToString());
        yield return ("total_net_output_bytes", s.Clients.Values.Sum(c => c.NetOutputBytes).ToString());
        yield return ("total_net_repl_input_bytes", "0");
        yield return ("total_net_repl_output_bytes", "0");
        yield return ("instantaneous_input_kbps", "0.00");
        yield return ("instantaneous_output_kbps", "0.00");
        yield return ("instantaneous_input_repl_kbps", "0.00");
        yield return ("instantaneous_output_repl_kbps", "0.00");
        yield return ("rejected_connections", st.RejectedConnections.ToString());
        yield return ("sync_full", "0");
        yield return ("sync_partial_ok", "0");
        yield return ("sync_partial_err", "0");
        yield return ("expired_subkeys", st.ExpiredFields.ToString());
        yield return ("expired_keys", st.ExpiredKeys.ToString());
        yield return ("expired_stale_perc", "0.00");
        yield return ("expired_time_cap_reached_count", "0");
        yield return ("expire_cycle_cpu_milliseconds", "0");
        yield return ("evicted_keys", st.EvictedKeys.ToString());
        yield return ("evicted_clients", "0");
        yield return ("evicted_scripts", "0");
        yield return ("total_eviction_exceeded_time", "0");
        yield return ("current_eviction_exceeded_time", "0");
        yield return ("keyspace_hits", st.KeyspaceHits.ToString());
        yield return ("keyspace_misses", st.KeyspaceMisses.ToString());
        yield return ("pubsub_channels", s.PubSub.Channels.Count.ToString());
        yield return ("pubsub_patterns", s.PubSub.Patterns.Count.ToString());
        yield return ("pubsubshard_channels", s.PubSub.ShardChannels.Count.ToString());
        yield return ("latest_fork_usec", "0");
        yield return ("total_forks", "0");
        yield return ("migrate_cached_sockets", "0");
        yield return ("slave_expires_tracked_keys", "0");
        yield return ("active_defrag_hits", "0");
        yield return ("active_defrag_misses", "0");
        yield return ("active_defrag_key_hits", "0");
        yield return ("active_defrag_key_misses", "0");
        yield return ("total_active_defrag_time", "0");
        yield return ("current_active_defrag_time", "0");
        yield return ("tracking_total_keys", "0");
        yield return ("tracking_total_items", "0");
        yield return ("tracking_total_prefixes", "0");
        yield return ("unexpected_error_replies", "0");
        yield return ("total_error_replies", st.TotalErrorReplies.ToString());
        yield return ("dump_payload_sanitizations", "0");
        yield return ("total_reads_processed", st.TotalCommands.ToString());
        yield return ("total_writes_processed", st.TotalCommands.ToString());
        yield return ("io_threaded_reads_processed", "0");
        yield return ("io_threaded_writes_processed", "0");
        yield return ("client_query_buffer_limit_disconnections", "0");
        yield return ("client_output_buffer_limit_disconnections", "0");
        yield return ("reply_buffer_shrinks", "0");
        yield return ("reply_buffer_expands", "0");
        yield return ("eventloop_cycles", "0");
        yield return ("eventloop_duration_sum", "0");
        yield return ("eventloop_duration_cmd_sum", "0");
        yield return ("instantaneous_eventloop_cycles_per_sec", "0");
        yield return ("instantaneous_eventloop_duration_usec", "0");
        yield return ("acl_access_denied_auth", "0");
        yield return ("acl_access_denied_cmd", "0");
        yield return ("acl_access_denied_key", "0");
        yield return ("acl_access_denied_channel", "0");
    }

    private static IEnumerable<(string, string)> ReplicationSection(RedisServer s)
    {
        yield return ("role", "master");
        yield return ("connected_slaves", "0");
        yield return ("master_failover_state", "no-failover");
        yield return ("master_replid", s.RunId);
        yield return ("master_replid2", "0000000000000000000000000000000000000000");
        yield return ("master_repl_offset", "0");
        yield return ("second_repl_offset", "-1");
        yield return ("repl_backlog_active", "0");
        yield return ("repl_backlog_size", s.Config.Get("repl-backlog-size"));
        yield return ("repl_backlog_first_byte_offset", "0");
        yield return ("repl_backlog_histlen", "0");
    }

    private static IEnumerable<(string, string)> CpuSection(RedisServer s)
    {
        var p = Process.GetCurrentProcess();
        var f = System.Globalization.CultureInfo.InvariantCulture;
        yield return ("used_cpu_sys", p.PrivilegedProcessorTime.TotalSeconds.ToString("0.000000", f));
        yield return ("used_cpu_user", p.UserProcessorTime.TotalSeconds.ToString("0.000000", f));
        yield return ("used_cpu_sys_children", "0.000000");
        yield return ("used_cpu_user_children", "0.000000");
        yield return ("used_cpu_sys_main_thread", p.PrivilegedProcessorTime.TotalSeconds.ToString("0.000000", f));
        yield return ("used_cpu_user_main_thread", p.UserProcessorTime.TotalSeconds.ToString("0.000000", f));
    }

    private static IEnumerable<(string, string)> CommandStatsSection(RedisServer s)
    {
        var f = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var c in s.Commands.AllIncludingSubcommands().Where(c => c.Calls > 0 || c.RejectedCalls > 0 || c.FailedCalls > 0).OrderBy(c => c.Name))
        {
            var per = c.Calls > 0 ? (double)c.Usec / c.Calls : 0;
            yield return ($"cmdstat_{c.Name}", $"calls={c.Calls},usec={c.Usec},usec_per_call={per.ToString("0.00", f)},rejected_calls={c.RejectedCalls},failed_calls={c.FailedCalls}");
        }
    }

    private static IEnumerable<(string, string)> ErrorStatsSection(RedisServer s)
    {
        foreach (var (k, v) in s.Stats.ErrorStats.OrderBy(x => x.Key))
            yield return ($"errorstat_{k}", $"count={v}");
    }

    private static IEnumerable<(string, string)> KeyspaceSection(RedisServer s)
    {
        foreach (var db in s.Databases)
        {
            if (db.Count == 0) continue;
            long now = s.NowMs;
            var ttls = db.RawExpires.Values.Where(v => v > now).Select(v => v - now).ToList();
            long avg = ttls.Count > 0 ? (long)ttls.Average() : 0;
            yield return ($"db{db.Index}", $"keys={db.Count},expires={db.ExpiresCount},avg_ttl={avg},subexpiry={db.RawDict.Values.Count(v => v is Storage.RHash h && h.FieldExpires.Count > 0)}");
        }
    }

    [RedisCommand("info", -1, "loading stale", Group = "server", Summary = "Returns information and statistics about the server.", AclCategories = "dangerous")]
    public static Reply Info(CommandContext ctx) => R.Verbatim(BuildInfo(ctx.Server, ctx.Args.Skip(1)));

    [RedisCommand("time", 1, "loading stale fast", Group = "server", Summary = "Returns the server time.", Since = "2.6.0")]
    public static Reply Time(CommandContext ctx)
    {
        var now = DateTime.UtcNow;
        long ticks = now.Ticks - DateTime.UnixEpoch.Ticks;
        long sec = ticks / TimeSpan.TicksPerSecond;
        long usec = ticks % TimeSpan.TicksPerSecond / 10;
        return R.Arr(R.Bulk(sec.ToString()), R.Bulk(usec.ToString()));
    }

    // ---------------- CONFIG ----------------

    [RedisCommand("config|get", -3, "admin noscript loading stale", Group = "server", Summary = "Returns the effective values of configuration parameters.", Since = "2.0.0")]
    public static Reply ConfigGet(CommandContext ctx)
    {
        var result = new List<KeyValuePair<Reply, Reply>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 2; i < ctx.Argc; i++)
        {
            var pattern = ctx.Arg(i);
            bool glob = pattern.IndexOfAny(['*', '?', '[']) >= 0;
            if (!glob)
            {
                var p = ctx.Server.Config.Find(pattern);
                if (p != null && seen.Add(pattern)) result.Add(new(R.Bulk(pattern.ToLowerInvariant()), R.Bulk(p.Value)));
                continue;
            }
            foreach (var p in ctx.Server.Config.All)
            {
                if (RStr.GlobMatch(pattern, p.Name, nocase: true) && seen.Add(p.Name))
                    result.Add(new(R.Bulk(p.Name), R.Bulk(p.Value)));
                foreach (var a in p.Aliases)
                    if (RStr.GlobMatch(pattern, a, nocase: true) && seen.Add(a))
                        result.Add(new(R.Bulk(a), R.Bulk(p.Value)));
            }
        }
        return R.Map(result);
    }

    [RedisCommand("config|set", -4, "admin noscript loading stale", Group = "server", Summary = "Sets configuration parameters in-flight.", Since = "2.0.0")]
    public static Reply ConfigSet(CommandContext ctx)
    {
        if ((ctx.Argc - 2) % 2 != 0) throw new RedisException(Errors.Syntax);
        var cfg = ctx.Server.Config;
        var pairs = new List<(string, string)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 2; i < ctx.Argc; i += 2)
        {
            var p = cfg.Find(ctx.Arg(i)) ?? throw new RedisException($"ERR Unknown option or number of arguments for CONFIG SET - '{ctx.Arg(i)}'");
            if (!names.Add(p.Name)) throw new RedisException($"ERR CONFIG SET failed (possibly related to argument '{ctx.Arg(i)}') - duplicate parameter");
            pairs.Add((ctx.Arg(i), ctx.Arg(i + 1)));
        }
        // validate all first (atomic)
        var backup = pairs.Select(p => (p.Item1, cfg.Find(p.Item1)!.Value)).ToList();
        foreach (var (n, v) in pairs)
        {
            var err = cfg.Set(n, v);
            if (err != null)
            {
                foreach (var (bn, bv) in backup) cfg.Set(bn, bv, startup: true);
                throw new RedisException("ERR " + err);
            }
        }
        return R.Ok;
    }

    [RedisCommand("config|resetstat", 2, "admin noscript loading stale", Group = "server", Summary = "Resets the server's statistics.", Since = "2.0.0")]
    public static Reply ConfigResetStat(CommandContext ctx)
    {
        var st = ctx.Server.Stats;
        st.TotalCommands = 0; st.TotalConnections = 0; st.RejectedConnections = 0;
        st.ExpiredKeys = 0; st.EvictedKeys = 0; st.KeyspaceHits = 0; st.KeyspaceMisses = 0;
        st.TotalErrorReplies = 0; st.ExpiredFields = 0; st.PubSubMessages = 0;
        st.ErrorStats.Clear();
        foreach (var c in ctx.Server.Commands.AllIncludingSubcommands()) { c.Calls = 0; c.Usec = 0; c.FailedCalls = 0; c.RejectedCalls = 0; }
        ctx.Server.Extensions.TryGetValue("on-resetstat", out var hook);
        (hook as Action)?.Invoke();
        return R.Ok;
    }

    [RedisCommand("config|rewrite", 2, "admin noscript loading stale", Group = "server", Summary = "Persists the effective configuration to file.", Since = "2.8.0")]
    public static Reply ConfigRewrite(CommandContext ctx)
    {
        var err = ctx.Server.Config.Rewrite();
        if (err != null) throw new RedisException(err);
        return R.Ok;
    }

    [RedisCommand("config|help", 2, "loading stale", Group = "server", Summary = "Returns helpful text about the different subcommands.", Since = "5.0.0")]
    public static Reply ConfigHelp(CommandContext ctx) => ConnectionCommands.Help("CONFIG",
        "GET <pattern>", "    Return parameters matching the glob-like <pattern> and their values.",
        "SET <directive> <value>", "    Set the configuration <directive> to <value>.",
        "RESETSTAT", "    Reset statistics reported by the INFO command.",
        "REWRITE", "    Rewrite the configuration file.");

    // ---------------- SHUTDOWN ----------------

    [RedisCommand("shutdown", -1, "admin noscript loading stale no_multi allow_busy", Group = "server", Summary = "Synchronously saves the database(s) to disk and shuts down the Redis server.")]
    public static Reply Shutdown(CommandContext ctx)
    {
        string? mode = null;
        for (int i = 1; i < ctx.Argc; i++)
        {
            switch (ctx.ArgUpper(i))
            {
                case "NOSAVE": mode = "nosave"; break;
                case "SAVE": mode = "save"; break;
                case "NOW": case "FORCE": break;
                case "ABORT": throw new RedisException("ERR No shutdown in progress.");
                default: throw new RedisException(Errors.Syntax);
            }
        }
        ctx.Server.Shutdown(mode);
        return NoReply.Instance;
    }
}
