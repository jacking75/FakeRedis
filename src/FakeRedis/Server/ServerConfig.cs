using System.Globalization;
using System.Text;
using FakeRedis.Protocol;

namespace FakeRedis.Server;

public sealed class ConfigParam
{
    public required string Name { get; init; }
    public string Value { get; set; } = "";
    public string Default { get; init; } = "";
    public string[] Aliases { get; init; } = [];
    /// <summary>Can be changed with CONFIG SET.</summary>
    public bool Mutable { get; init; } = true;
    /// <summary>Redis PROTECTED_CONFIG: CONFIG SET only with enable-protected-configs yes/local.</summary>
    public bool Protected { get; init; }
    /// <summary>Returns an error message or null. Receives the new value.</summary>
    public Func<string, string?>? Validate { get; init; }
    /// <summary>Normalizes the value (e.g. "1gb" -> bytes, "YES" -> "yes").</summary>
    public Func<string, string>? Normalize { get; init; }
}

/// <summary>
/// Configuration parameters (redis.conf / command line / CONFIG GET|SET).
/// Everything is stored as strings; typed accessors are provided. Unknown parameters are rejected like Redis does.
/// FakeRedis specific parameters: web-port, web-bind.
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
        Add("protected-mode", "no");
        Add("tcp-backlog", "511");
        Add("timeout", "0");
        Add("tcp-keepalive", "300");
        Add("unixsocket", "", mutable: false);
        Add("unixsocketperm", "0");
        // general
        Add("daemonize", "no", mutable: false, validate: ValidBool, normalize: NormBool);
        Add("supervised", "no");
        Add("pidfile", "", mutable: false);
        Add("loglevel", "notice");
        Add("logfile", "", mutable: false);
        Add("syslog-enabled", "no", validate: ValidBool, normalize: NormBool);
        Add("syslog-ident", "redis");
        Add("syslog-facility", "local0", normalize: v => v.ToLowerInvariant(),
            validate: v => SyslogFacilities.Contains(v) ? null : "argument(s) must be one of the following: " + string.Join(", ", SyslogFacilities));
        Add("databases", "16", validate: ValidInt(1, int.MaxValue));
        Add("always-show-logo", "no");
        Add("set-proc-title", "yes");
        Add("proc-title-template", "{title} {listen-addr} {server-mode}");
        Add("locale-collate", "", validate: ValidLocale);
        Add("enable-debug-command", "yes");
        Add("enable-module-command", "no");
        Add("enable-protected-configs", "no");
        // snapshotting
        Add("save", "", normalize: NormSave, validate: ValidSave);
        Add("stop-writes-on-bgsave-error", "yes");
        Add("rdbcompression", "yes");
        Add("rdbchecksum", "yes");
        Add("sanitize-dump-payload", "no");
        Add("dbfilename", "dump.rdb", protectedConfig: true, validate: v => v.Contains('/') || v.Contains('\\') ? "dbfilename can't be a path, just a filename" : null);
        Add("rdb-del-sync-files", "no");
        Add("dir", Directory.GetCurrentDirectory(), protectedConfig: true, validate: v => Directory.Exists(v) ? null : $"No such file or directory");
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
        Add("repl-backlog-size", "1048576", normalize: v => MemToUll(v, out var n) ? Math.Max(n, 16384UL).ToString(CultureInfo.InvariantCulture) : v); // min backlog 16k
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
        Add("acl-pubsub-default", "resetchannels");
        Add("rename-command", "", mutable: false);
        // clients / memory
        Add("maxclients", "10000");
        Add("maxmemory", "0");
        Add("maxmemory-policy", "noeviction");
        Add("maxmemory-samples", "5");
        Add("maxmemory-eviction-tenacity", "10");
        Add("maxmemory-clients", "0");
        Add("lazyfree-lazy-eviction", "yes");
        Add("lazyfree-lazy-expire", "yes");
        Add("lazyfree-lazy-server-del", "yes");
        Add("lazyfree-lazy-user-del", "yes");
        Add("lazyfree-lazy-user-flush", "yes");
        Add("io-threads", "1");
        Add("io-threads-do-reads", "no");
        Add("oom-score-adj", "no");
        Add("oom-score-adj-values", "0 200 800", validate: ValidOomScoreAdjValues, normalize: v => ValidOomScoreAdjValues(v) == null ? string.Join(" ", SplitArgs(v).Select(long.Parse)) : v);
        Add("disable-thp", "yes");
        // append only
        Add("appendonly", "no", validate: ValidBool, normalize: NormBool);
        Add("appendfilename", "appendonly.aof");
        Add("appenddirname", "appendonlydir");
        Add("appendfsync", "everysec");
        Add("no-appendfsync-on-rewrite", "no");
        Add("auto-aof-rewrite-percentage", "100");
        Add("auto-aof-rewrite-min-size", "67108864");
        Add("aof-load-truncated", "yes");
        Add("aof-use-rdb-preamble", "yes");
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
        Add("cluster-enabled", "no");
        Add("cluster-config-file", "nodes.conf");
        Add("cluster-node-timeout", "15000");
        // slow log / latency
        Add("slowlog-log-slower-than", "10000");
        Add("slowlog-max-len", "128");
        Add("latency-monitor-threshold", "0");
        Add("latency-tracking", "yes");
        Add("latency-tracking-info-percentiles", "50 99 99.9", validate: ValidPercentiles, normalize: NormPercentiles);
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
        Add("stream-node-max-bytes", "4096");
        Add("stream-node-max-entries", "100");
        Add("stream-idmp-duration", "100");
        Add("stream-idmp-maxsize", "100");
        Add("activerehashing", "yes");
        Add("client-output-buffer-limit", "normal 0 0 0 slave 268435456 67108864 60 pubsub 33554432 8388608 60",
            validate: ValidBufferLimit, normalize: v => MergeBufferLimit(Find("client-output-buffer-limit")?.Value ?? "", v));
        Add("client-query-buffer-limit", "1073741824");
        Add("proto-max-bulk-len", "536870912");
        Add("hz", "10", normalize: v => RStr.TryParseLong(v, out var n) && n >= 0 && n <= int.MaxValue ? Math.Clamp(n, 1, 500).ToString(CultureInfo.InvariantCulture) : v); // updateHZ clamps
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
        // FakeRedis specific
        Add("web-port", "25199", mutable: false, validate: ValidInt(0, 65535));
        Add("web-bind", "127.0.0.1", mutable: false);
    }

    private static readonly Dictionary<string, string[]> TypeTable = ConfigTypeTable.Data
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r').Split('\t'))
        .ToDictionary(c => c[0], c => c[1].Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds a parameter. Type, bounds and mutability of Redis parameters come from <see cref="ConfigTypeTable"/>.</summary>
    public void Add(string name, string defaultValue, bool mutable = true, string[]? aliases = null,
        Func<string, string?>? validate = null, Func<string, string>? normalize = null, bool protectedConfig = false)
    {
        if (TypeTable.TryGetValue(name, out var t))
        {
            switch (t[0])
            {
                case "immutable": mutable = false; break;
                case "bool": validate ??= ValidBool; normalize ??= NormBool; break;
                case "enum":
                    var values = t[1].Split(',');
                    normalize ??= v => values.FirstOrDefault(x => x.Equals(v, StringComparison.OrdinalIgnoreCase)) ?? v;
                    validate ??= v => values.Contains(v) ? null : "argument(s) must be one of the following: " + string.Join(", ", values);
                    break;
                case "int" or "mem" or "percent":
                    validate ??= ValidNumeric(t[0], t[1], t[2]);
                    if (t[0] != "int") normalize ??= NormMemory;
                    break;
            }
        }
        var p = new ConfigParam { Name = name, Default = defaultValue, Value = defaultValue, Mutable = mutable, Protected = protectedConfig, Aliases = aliases ?? [], Validate = validate, Normalize = normalize };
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
        // "local" means local connections only in Redis; FakeRedis treats it like "yes" (assumption: dev server)
        if (!startup && p.Protected && Get("enable-protected-configs") is not ("yes" or "local"))
            return $"CONFIG SET failed (possibly related to argument '{name}') - can't set protected config";
        var err = Apply(p, value);
        return err == null ? null : $"CONFIG SET failed (possibly related to argument '{name}') - {err}";
    }

    private string? Apply(ConfigParam p, string value)
    {
        var v = p.Normalize != null ? p.Normalize(value) : value;
        var err = p.Validate?.Invoke(v);
        if (err != null) return err;
        p.Value = v;
        Changed?.Invoke(p.Name, v);
        return null;
    }

    /// <summary>Parses redis.conf style text. Throws on errors with Redis' "FATAL CONFIG FILE ERROR" text.</summary>
    public void LoadConfigText(string text, string? sourcePath = null)
    {
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = RespReader.SplitArgs(line) ?? throw FatalConfigError(lineNo, line, "Unbalanced quotes in configuration line");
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
            // Startup "save" lines accumulate; save "" resets them (setConfigSaveOption in Redis)
            if (name == "save" && value != "" && Find("save")!.Value != "" && startupSaveSeen)
                value = Find("save")!.Value + " " + value;
            if (name == "save") startupSaveSeen = true;
            var p = Find(name);
            var err = p == null ? "Bad directive or wrong number of arguments" : Apply(p, value);
            if (err != null) throw FatalConfigError(lineNo, line, err);
        }
        // Like loadServerConfigFromString: the log file must be openable (relative to dir, Redis chdir()s there)
        if (Get("logfile") != "")
        {
            try { File.AppendText(LogFilePath).Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"\n*** FATAL CONFIG FILE ERROR (Redis {RedisServer.RedisVersion}) ***\nCan't open the log file: {StrError(ex)}");
            }
        }
    }

    private static InvalidOperationException FatalConfigError(int lineNo, string line, string err) =>
        new($"\n*** FATAL CONFIG FILE ERROR (Redis {RedisServer.RedisVersion}) ***\nReading the configuration file, at line {lineNo}\n>>> '{line}'\n{err}");

    /// <summary>strerror() text for common file errors.</summary>
    public static string StrError(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        UnauthorizedAccessException => "Permission denied",
        _ => ex.Message,
    };

    /// <summary>logfile resolved like Redis: relative paths are relative to dir (Redis chdir()s to dir).</summary>
    public string LogFilePath => Path.Combine(Get("dir"), Get("logfile"));

    public static readonly string[] SyslogFacilities = ["user", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7"];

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

    /// <summary>Redis numeric config parsing (string2ll for integers, memtoull for memory, "N%" for percent) and bounds.</summary>
    public static Func<string, string?> ValidNumeric(string kind, string min, string max)
    {
        var lo = System.Numerics.BigInteger.Parse(min, CultureInfo.InvariantCulture);
        var hi = System.Numerics.BigInteger.Parse(max, CultureInfo.InvariantCulture);
        return v =>
        {
            if (kind == "percent" && v.Length > 1 && v[^1] == '%' && RStr.TryParseLong(v[..^1], out var pct) && pct >= 0) return null;
            System.Numerics.BigInteger n;
            if (kind == "int")
            {
                if (!RStr.TryParseLong(v, out var l)) return "argument couldn't be parsed into an integer";
                n = l;
            }
            else
            {
                if (!MemToUll(v, out var u)) return kind == "mem" ? "argument must be a memory value" : "argument must be a memory or percent value";
                n = u;
            }
            return n < lo || n > hi ? $"argument must be between {min} and {max} inclusive" : null;
        };
    }

    /// <summary>Redis memtoull: digits with optional b/k/kb/m/mb/g/gb suffix (case-insensitive), no sign.</summary>
    public static bool MemToUll(string v, out ulong value)
    {
        value = 0;
        int i = 0;
        while (i < v.Length && v[i] >= '0' && v[i] <= '9') i++;
        ulong mul = v[i..].ToLowerInvariant() switch
        {
            "" or "b" => 1, "k" => 1000, "kb" => 1024, "m" => 1000_000, "mb" => 1024 * 1024,
            "g" => 1000_000_000, "gb" => 1024L * 1024 * 1024, _ => 0,
        };
        if (mul == 0 || i == 0 || !ulong.TryParse(v[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
        value = unchecked(n * mul);
        return true;
    }

    private static List<string> SplitArgs(string v) => RespReader.SplitArgs(v) ?? [v];

    /// <summary>setConfigClientOutputBufferLimitOption checks.</summary>
    private static string? ValidBufferLimit(string v)
    {
        var a = SplitArgs(v);
        if (a.Count % 4 != 0) return "Wrong number of arguments in buffer limit configuration.";
        for (int j = 0; j < a.Count; j += 4)
        {
            if (a[j].ToLowerInvariant() is not ("normal" or "slave" or "replica" or "pubsub")) return "Invalid client class specified in buffer limit configuration.";
            if (!MemToUll(a[j + 1], out _) || !MemToUll(a[j + 2], out _) || !long.TryParse(a[j + 3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var secs) || secs < 0)
                return "Error in hard, soft or soft-seconds setting in buffer limit configuration.";
        }
        return null;
    }

    /// <summary>Applies the given classes onto the current value; CONFIG GET always shows all three classes in bytes.</summary>
    private static string MergeBufferLimit(string current, string v)
    {
        if (ValidBufferLimit(v) != null) return v;
        var classes = new Dictionary<string, string>();
        foreach (var src in new[] { current, v })
        {
            var a = SplitArgs(src);
            for (int j = 0; j + 3 < a.Count; j += 4)
            {
                var cls = a[j].ToLowerInvariant() == "replica" ? "slave" : a[j].ToLowerInvariant();
                classes[cls] = $"{NormMemory(a[j + 1])} {NormMemory(a[j + 2])} {long.Parse(a[j + 3], CultureInfo.InvariantCulture)}";
            }
        }
        return string.Join(" ", new[] { "normal", "slave", "pubsub" }.Select(c => c + " " + classes.GetValueOrDefault(c, "0 0 0")));
    }

    private static string? ValidOomScoreAdjValues(string v)
    {
        var a = SplitArgs(v);
        if (a.Count != 3) return "wrong number of arguments";
        foreach (var x in a)
            if (!long.TryParse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < -2000 || n > 2000)
                return "Invalid oom-score-adj-values, elements must be between -2000 and 2000.";
        return null;
    }

    private static string? ValidPercentiles(string v)
    {
        foreach (var x in SplitArgs(v))
        {
            if (!double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return "Invalid latency-tracking-info-percentiles parameters";
            if (d < 0 || d > 100) return "latency-tracking-info-percentiles parameters should sit between [0.0,100.0]";
        }
        return null;
    }

    /// <summary>"%f" with trailing zeros trimmed, like Redis' CONFIG GET.</summary>
    private static string NormPercentiles(string v) => ValidPercentiles(v) != null ? v : string.Join(" ", SplitArgs(v).Select(x =>
        double.Parse(x, CultureInfo.InvariantCulture).ToString("F6", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.')));

    /// <summary>setlocale() check. Installed locales are not known here: accept C/POSIX and ll_CC[.encoding] names (assumption).</summary>
    private static string? ValidLocale(string v) =>
        v is "" or "C" or "POSIX" or "C.UTF-8" || System.Text.RegularExpressions.Regex.IsMatch(v, @"^[a-z]{2,3}_[A-Z]{2}(\.[A-Za-z0-9-]+)?(@\w+)?$") ? null : "Invalid locale name";

    /// <summary>Memory values are kept (and shown by CONFIG GET) as bytes.</summary>
    public static string NormMemory(string v) => MemToUll(v, out var n) ? n.ToString(CultureInfo.InvariantCulture) : v;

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
