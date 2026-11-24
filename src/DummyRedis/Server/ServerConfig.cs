using System.Globalization;
using System.Text;
using DummyRedis.Protocol;

namespace DummyRedis.Server;

public sealed class ConfigParam
{
    public required string Name { get; init; }
    public string Value { get; set; } = "";
    public string Default { get; init; } = "";
    public string[] Aliases { get; init; } = [];
    /// <summary>Can be changed with CONFIG SET.</summary>
    public bool Mutable { get; init; } = true;
    /// <summary>Returns an error message or null. Receives the new value.</summary>
    public Func<string, string?>? Validate { get; init; }
    /// <summary>Normalizes the value (e.g. "1gb" -> bytes, "YES" -> "yes").</summary>
    public Func<string, string>? Normalize { get; init; }
}

/// <summary>
/// Configuration parameters (redis.conf / command line / CONFIG GET|SET).
/// Everything is stored as strings; typed accessors are provided. Unknown parameters are rejected like Redis does.
/// DummyRedis specific parameters: web-port, web-bind.
/// </summary>
public sealed class ServerConfig
{
    private readonly Dictionary<string, ConfigParam> _params = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised after a parameter value changed (name, new value).</summary>
    public event Action<string, string>? Changed;

    /// <summary>Path of the config file used at startup (for CONFIG REWRITE), or null.</summary>
    public string? ConfigFile { get; set; }

    public ServerConfig()
    {
        // networking
        Add("port", "6379", mutable: false, validate: ValidInt(0, 65535));
        Add("bind", "* -::*", mutable: false);
        Add("protected-mode", "no", validate: ValidBool, normalize: NormBool);
        Add("tcp-backlog", "511", mutable: false);
        Add("timeout", "0", validate: ValidInt(0, int.MaxValue));
        Add("tcp-keepalive", "300", validate: ValidInt(0, int.MaxValue));
        Add("unixsocket", "", mutable: false);
        Add("unixsocketperm", "0", mutable: false);
        // general
        Add("daemonize", "no", mutable: false, validate: ValidBool, normalize: NormBool);
        Add("supervised", "no", mutable: false);
        Add("pidfile", "", mutable: false);
        Add("loglevel", "notice", validate: v => v is "debug" or "verbose" or "notice" or "warning" or "nothing" ? null : "argument(s) must be one of the following: debug, verbose, notice, warning, nothing");
        Add("logfile", "", mutable: false);
        Add("syslog-enabled", "no", mutable: false);
        Add("databases", "16", mutable: false, validate: ValidInt(1, int.MaxValue));
        Add("always-show-logo", "no", mutable: false);
        Add("set-proc-title", "yes", mutable: false);
        Add("proc-title-template", "{title} {listen-addr} {server-mode}");
        Add("locale-collate", "");
        Add("enable-debug-command", "yes", mutable: false);
        Add("enable-module-command", "no", mutable: false);
        Add("enable-protected-configs", "no", mutable: false);
        // snapshotting
        Add("save", "", normalize: NormSave, validate: ValidSave);
        Add("stop-writes-on-bgsave-error", "yes", validate: ValidBool, normalize: NormBool);
        Add("rdbcompression", "yes", validate: ValidBool, normalize: NormBool);
        Add("rdbchecksum", "yes", validate: ValidBool, normalize: NormBool);
        Add("sanitize-dump-payload", "no");
        Add("dbfilename", "dump.rdb", validate: v => v.Contains('/') || v.Contains('\\') ? "dbfilename can't be a path, just a filename" : null);
        Add("rdb-del-sync-files", "no");
        Add("dir", Directory.GetCurrentDirectory(), validate: v => Directory.Exists(v) ? null : $"No such file or directory");
        Add("rdb-key-save-delay", "0");
        Add("key-load-delay", "0");
        // replication (accepted, not functional)
        Add("replicaof", "", aliases: ["slaveof"], mutable: false);
        Add("masterauth", "");
        Add("masteruser", "");
        Add("replica-serve-stale-data", "yes", aliases: ["slave-serve-stale-data"]);
        Add("replica-read-only", "yes", aliases: ["slave-read-only"]);
        Add("repl-diskless-sync", "yes");
        Add("repl-diskless-sync-delay", "5");
        Add("repl-diskless-sync-max-replicas", "0");
        Add("repl-diskless-load", "disabled");
        Add("repl-ping-replica-period", "10", aliases: ["repl-ping-slave-period"]);
        Add("repl-timeout", "60");
        Add("repl-disable-tcp-nodelay", "no");
        Add("repl-backlog-size", "1048576", normalize: NormMemory);
        Add("repl-backlog-ttl", "3600");
        Add("replica-priority", "100", aliases: ["slave-priority"]);
        Add("replica-announced", "yes");
        Add("min-replicas-to-write", "0", aliases: ["min-slaves-to-write"]);
        Add("min-replicas-max-lag", "10", aliases: ["min-slaves-max-lag"]);
        Add("replica-announce-ip", "", aliases: ["slave-announce-ip"]);
        Add("replica-announce-port", "0", aliases: ["slave-announce-port"]);
        Add("replica-ignore-maxmemory", "yes", aliases: ["slave-ignore-maxmemory"]);
        Add("replica-lazy-flush", "no", aliases: ["slave-lazy-flush"]);
        // security
        Add("requirepass", "");
        Add("acllog-max-len", "128");
        Add("aclfile", "", mutable: false);
        Add("acl-pubsub-default", "resetchannels", validate: v => v is "allchannels" or "resetchannels" ? null : "argument(s) must be one of the following: allchannels, resetchannels");
        Add("rename-command", "", mutable: false);
        // clients / memory
        Add("maxclients", "10000", validate: ValidInt(1, int.MaxValue));
        Add("maxmemory", "0", normalize: NormMemory);
        Add("maxmemory-policy", "noeviction", validate: v => v is "volatile-lru" or "allkeys-lru" or "volatile-lfu" or "allkeys-lfu" or "volatile-random" or "allkeys-random" or "volatile-ttl" or "noeviction" ? null : "argument(s) must be one of the following: volatile-lru, volatile-lfu, volatile-random, volatile-ttl, allkeys-lru, allkeys-lfu, allkeys-random, noeviction");
        Add("maxmemory-samples", "5");
        Add("maxmemory-eviction-tenacity", "10");
        Add("maxmemory-clients", "0");
        Add("lazyfree-lazy-eviction", "yes");
        Add("lazyfree-lazy-expire", "yes");
        Add("lazyfree-lazy-server-del", "yes");
        Add("lazyfree-lazy-user-del", "yes");
        Add("lazyfree-lazy-user-flush", "yes");
        Add("io-threads", "1", mutable: false);
        Add("io-threads-do-reads", "no", mutable: false);
        Add("oom-score-adj", "no");
        Add("oom-score-adj-values", "0 200 800");
        Add("disable-thp", "yes");
        // append only
        Add("appendonly", "no", validate: ValidBool, normalize: NormBool);
        Add("appendfilename", "appendonly.aof", mutable: false);
        Add("appenddirname", "appendonlydir", mutable: false);
        Add("appendfsync", "everysec", validate: v => v is "always" or "everysec" or "no" ? null : "argument(s) must be one of the following: always, everysec, no");
        Add("no-appendfsync-on-rewrite", "no");
        Add("auto-aof-rewrite-percentage", "100");
        Add("auto-aof-rewrite-min-size", "67108864", normalize: NormMemory);
        Add("aof-load-truncated", "yes");
        Add("aof-use-rdb-preamble", "yes", validate: ValidBool, normalize: NormBool);
        Add("aof-timestamp-enabled", "no");
        Add("aof-rewrite-incremental-fsync", "yes");
        Add("rdb-save-incremental-fsync", "yes");
        // shutdown
        Add("shutdown-timeout", "10");
        Add("shutdown-on-sigint", "default");
        Add("shutdown-on-sigterm", "default");
        // scripting / functions
        Add("lua-time-limit", "5000", aliases: ["busy-reply-threshold"]);
        Add("busy-reply-threshold", "5000");
        // cluster (not supported, accepted)
        Add("cluster-enabled", "no", mutable: false);
        Add("cluster-config-file", "nodes.conf", mutable: false);
        Add("cluster-node-timeout", "15000");
        // slow log / latency
        Add("slowlog-log-slower-than", "10000");
        Add("slowlog-max-len", "128");
        Add("latency-monitor-threshold", "0");
        Add("latency-tracking", "yes");
        Add("latency-tracking-info-percentiles", "50 99 99.9");
        // notifications
        Add("notify-keyspace-events", "", validate: v => NotifyFlagsParser.TryParse(v, out _) ? null : "Invalid event class character. Use 'Ag$lshzxeKEtmdn'.",
            normalize: v => NotifyFlagsParser.TryParse(v, out var f) ? NotifyFlagsParser.ToString(f) : v);
        // advanced
        Add("hash-max-listpack-entries", "128", aliases: ["hash-max-ziplist-entries"]);
        Add("hash-max-listpack-value", "64", aliases: ["hash-max-ziplist-value"]);
        Add("list-max-listpack-size", "-2", aliases: ["list-max-ziplist-size"]);
        Add("list-compress-depth", "0");
        Add("set-max-intset-entries", "512");
        Add("set-max-listpack-entries", "128");
        Add("set-max-listpack-value", "64");
        Add("zset-max-listpack-entries", "128", aliases: ["zset-max-ziplist-entries"]);
        Add("zset-max-listpack-value", "64", aliases: ["zset-max-ziplist-value"]);
        Add("hll-sparse-max-bytes", "3000");
        Add("stream-node-max-bytes", "4096", normalize: NormMemory);
        Add("stream-node-max-entries", "100");
        Add("stream-idmp-duration", "100");
        Add("stream-idmp-maxsize", "100");
        Add("activerehashing", "yes");
        Add("client-output-buffer-limit", "normal 0 0 0 slave 268435456 67108864 60 pubsub 33554432 8388608 60");
        Add("client-query-buffer-limit", "1073741824", normalize: NormMemory);
        Add("proto-max-bulk-len", "536870912", normalize: NormMemory);
        Add("hz", "10", validate: ValidInt(1, 500));
        Add("dynamic-hz", "yes");
        Add("aof-rewrite-incremental-fsync", "yes");
        Add("lfu-log-factor", "10");
        Add("lfu-decay-time", "1");
        Add("activedefrag", "no");
        Add("active-defrag-ignore-bytes", "104857600");
        Add("active-defrag-threshold-lower", "10");
        Add("active-defrag-threshold-upper", "100");
        Add("active-defrag-cycle-min", "1");
        Add("active-defrag-cycle-max", "25");
        Add("active-defrag-max-scan-fields", "1000");
        Add("jemalloc-bg-thread", "yes");
        Add("crash-log-enabled", "yes");
        Add("crash-memcheck-enabled", "yes");
        Add("ignore-warnings", "");
        Add("tracking-table-max-keys", "1000000");
        Add("lazyfree-lazy-user-flush", "no");
        Add("hide-user-data-from-log", "no");
        Add("max-new-connections-per-cycle", "10");
        Add("max-new-tls-connections-per-cycle", "1");
        // modules (bundled in Redis 8): accepted for compatibility
        Add("search-default-dialect", "1");
        Add("search-timeout", "500");
        Add("search-min-prefix", "2");
        Add("search-max-search-results", "1000000");
        Add("search-max-aggregate-results", "-1");
        Add("ts-retention-policy", "0");
        Add("ts-duplicate-policy", "block");
        Add("ts-chunk-size-bytes", "4096");
        Add("ts-encoding", "compressed");
        Add("ts-ignore-max-time-diff", "0");
        Add("ts-ignore-max-val-diff", "0");
        Add("ts-compaction-policy", "");
        Add("bf-error-rate", "0.01");
        Add("bf-initial-size", "100");
        Add("bf-expansion-factor", "2");
        Add("cf-bucket-size", "2");
        Add("cf-initial-size", "1024");
        Add("cf-expansion-factor", "1");
        Add("cf-max-expansions", "32");
        Add("cf-max-iterations", "20");
        // DummyRedis specific
        Add("web-port", "7379", mutable: false, validate: ValidInt(0, 65535));
        Add("web-bind", "127.0.0.1", mutable: false);
    }

    public void Add(string name, string defaultValue, bool mutable = true, string[]? aliases = null,
        Func<string, string?>? validate = null, Func<string, string>? normalize = null)
    {
        var p = new ConfigParam { Name = name, Default = defaultValue, Value = defaultValue, Mutable = mutable, Aliases = aliases ?? [], Validate = validate, Normalize = normalize };
        _params[name] = p;
        foreach (var a in p.Aliases) _aliases[a] = name;
    }

    public ConfigParam? Find(string name)
    {
        if (_params.TryGetValue(name, out var p)) return p;
        if (_aliases.TryGetValue(name, out var real)) return _params[real];
        return null;
    }

    public IEnumerable<ConfigParam> All => _params.Values;

    public string Get(string name) => Find(name)?.Value ?? throw new KeyNotFoundException(name);
    public long GetLong(string name) => long.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    public int GetInt(string name) => (int)Math.Clamp(GetLong(name), int.MinValue, int.MaxValue);
    public bool GetBool(string name) => Get(name) == "yes";
    public double GetDouble(string name) => double.TryParse(Get(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>Sets a value (used by startup config and CONFIG SET). Returns an error message or null.</summary>
    public string? Set(string name, string value, bool startup = false)
    {
        var p = Find(name);
        if (p == null) return $"Unknown option or number of arguments for CONFIG SET - '{name}'";
        if (!startup && !p.Mutable) return $"CONFIG SET failed (possibly related to argument '{name}') - can't set immutable config";
        var v = p.Normalize != null ? p.Normalize(value) : value;
        var err = p.Validate?.Invoke(v);
        if (err != null) return $"CONFIG SET failed (possibly related to argument '{name}') - {err}";
        p.Value = v;
        Changed?.Invoke(p.Name, v);
        return null;
    }

    /// <summary>Parses redis.conf style text. Throws on errors.</summary>
    public void LoadConfigText(string text, string? sourcePath = null)
    {
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = RespReader.SplitArgs(line) ?? throw new InvalidOperationException($"Unbalanced quotes in configuration line {lineNo}");
            if (parts.Count == 0) continue;
            var name = parts[0].ToLowerInvariant();
            if (name == "include")
            {
                var path = parts[1];
                if (sourcePath != null && !Path.IsPathRooted(path)) path = Path.Combine(Path.GetDirectoryName(sourcePath) ?? ".", path);
                LoadConfigText(File.ReadAllText(path), path);
                continue;
            }
            if (name is "loadmodule" or "rename-command" or "user") { ExtraDirectives.Add(parts); continue; }
            string value = string.Join(" ", parts.Skip(1));
            if (name == "save" && Find("save")!.Value != "" && startupSaveSeen)
                value = Find("save")!.Value + " " + value;
            if (name == "save") startupSaveSeen = true;
            var err = Set(name, value, startup: true);
            if (err != null) throw new InvalidOperationException($"*** FATAL CONFIG FILE ERROR *** line {lineNo}: >>> '{line}' {err}");
        }
    }

    private bool startupSaveSeen;

    /// <summary>Directives that are not simple parameters (user, rename-command, loadmodule).</summary>
    public List<List<string>> ExtraDirectives { get; } = new();

    /// <summary>Writes the current configuration back to the config file (CONFIG REWRITE).</summary>
    public string? Rewrite()
    {
        if (ConfigFile == null) return "ERR The server is running without a config file";
        var sb = new StringBuilder();
        var existing = File.Exists(ConfigFile) ? File.ReadAllLines(ConfigFile).ToList() : new List<string>();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in existing)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) { sb.AppendLine(line); continue; }
            var name = t.Split(' ', 2)[0];
            var p = Find(name);
            if (p == null) { sb.AppendLine(line); continue; }
            if (written.Add(p.Name)) sb.AppendLine(FormatLine(p));
        }
        bool header = false;
        foreach (var p in _params.Values)
        {
            if (written.Contains(p.Name) || p.Value == p.Default) continue;
            if (!header) { sb.AppendLine("# Generated by CONFIG REWRITE"); header = true; }
            sb.AppendLine(FormatLine(p));
        }
        File.WriteAllText(ConfigFile, sb.ToString());
        return null;
    }

    private static string FormatLine(ConfigParam p)
    {
        var v = p.Value;
        if (v.Length == 0 || v.Contains(' ') && p.Name is not ("save" or "bind" or "client-output-buffer-limit" or "oom-score-adj-values" or "latency-tracking-info-percentiles"))
            v = "\"" + v.Replace("\"", "\\\"") + "\"";
        return $"{p.Name} {v}";
    }

    // ---- validators / normalizers ----
    public static Func<string, string?> ValidInt(long min, long max) => v =>
        long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? null : "argument couldn't be parsed into an integer";

    public static string? ValidBool(string v) => v is "yes" or "no" ? null : "argument must be 'yes' or 'no'";
    public static string NormBool(string v) => v.ToLowerInvariant();

    public static string NormMemory(string v)
    {
        var s = v.Trim().ToLowerInvariant();
        long mul = 1;
        foreach (var (suf, m) in new[] { ("kb", 1024L), ("mb", 1024L * 1024), ("gb", 1024L * 1024 * 1024), ("k", 1000L), ("m", 1000L * 1000), ("g", 1000L * 1000 * 1000), ("b", 1L) })
        {
            if (s.EndsWith(suf)) { mul = m; s = s[..^suf.Length]; break; }
        }
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? (n * mul).ToString(CultureInfo.InvariantCulture) : v;
    }

    private static string NormSave(string v) => v.Trim() == "\"\"" ? "" : string.Join(" ", v.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string? ValidSave(string v)
    {
        var parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length % 2 != 0) return "Invalid save parameters";
        foreach (var p in parts) if (!long.TryParse(p, out var n) || n < 0) return "Invalid save parameters";
        return null;
    }

    /// <summary>Save points (seconds, changes) parsed from "save".</summary>
    public List<(long Seconds, long Changes)> SavePoints
    {
        get
        {
            var parts = Get("save").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var res = new List<(long, long)>();
            for (int i = 0; i + 1 < parts.Length; i += 2) res.Add((long.Parse(parts[i]), long.Parse(parts[i + 1])));
            return res;
        }
    }
}
