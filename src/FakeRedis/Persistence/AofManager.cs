using System.Globalization;
using System.Text;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Persistence;

/// <summary>One line of the AOF manifest ("file NAME seq N type b|h|i").</summary>
public sealed record AofFileInfo(string Name, long Seq, char Type);

/// <summary>
/// Multi-part AOF (Redis 7+): appenddirname/ holds a manifest, one base file (RDB preamble or commands)
/// and incremental files with RESP commands. All methods must be called under <see cref="RedisServer.Lock"/>.
/// </summary>
public sealed class AofManager(RedisServer server)
{
    private readonly RedisServer _server = server;
    private FileStream? _incr;
    private string? _incrPath;
    private int _selectedDb = -1;
    private long _lastFsyncMs;

    public List<AofFileInfo> Manifest { get; private set; } = new();

    /// <summary>True when commands are being appended (appendonly yes).</summary>
    public bool Active => _incr != null;

    public long Rewrites;
    public long LastRewriteTimeSec = -1;
    public string LastBgrewriteStatus = "ok";
    public long RewriteConsecutiveFailures;
    public string LastWriteStatus = "ok";
    /// <summary>AOF size after the last rewrite / startup load (auto-aof-rewrite-percentage base).</summary>
    public long RewriteBaseSize;

    private ServerConfig Cfg => _server.Config;
    public string DirPath => Path.Combine(Cfg.Get("dir"), Cfg.Get("appenddirname"));
    public string ManifestPath => Path.Combine(DirPath, Cfg.Get("appendfilename") + ".manifest");

    // ------------------------------------------------------------------ manifest

    public static List<AofFileInfo> ParseManifest(string text)
    {
        var res = new List<AofFileInfo>();
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = RespReader.SplitArgs(line);
            if (parts == null || parts.Count % 2 != 0) throw new RdbException($"Invalid AOF manifest file format (line {lineNo})");
            string? name = null; long seq = -1; char type = '\0';
            for (int i = 0; i < parts.Count; i += 2)
            {
                switch (parts[i])
                {
                    case "file": name = parts[i + 1]; break;
                    case "seq": seq = long.TryParse(parts[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : -1; break;
                    case "type": type = parts[i + 1].Length == 1 ? parts[i + 1][0] : '\0'; break;
                }
            }
            if (name == null || seq < 0 || type is not ('b' or 'h' or 'i'))
                throw new RdbException($"Invalid AOF manifest file format (line {lineNo})");
            if (name.Contains('/') || name.Contains('\\')) throw new RdbException($"File can't be a path, just a filename (line {lineNo})");
            res.Add(new AofFileInfo(name, seq, type));
        }
        if (res.Count(f => f.Type == 'b') > 1) throw new RdbException("Found duplicate base file information");
        return res;
    }

    public static string FormatManifest(IEnumerable<AofFileInfo> files)
    {
        var sb = new StringBuilder();
        var list = files.ToList();
        foreach (var f in list.Where(f => f.Type == 'b').Concat(list.Where(f => f.Type == 'h')).Concat(list.Where(f => f.Type == 'i')))
        {
            var name = f.Name.Any(c => c <= ' ' || c == '"' || c == '\'' || c == '\\' || c > '~') ? RStr.Repr(f.Name) : f.Name;
            sb.Append("file ").Append(name).Append(" seq ").Append(f.Seq.ToString(CultureInfo.InvariantCulture)).Append(" type ").Append(f.Type).Append('\n');
        }
        return sb.ToString();
    }

    private void WriteManifest(List<AofFileInfo> files)
    {
        Directory.CreateDirectory(DirPath);
        var temp = Path.Combine(DirPath, "temp-" + Cfg.Get("appendfilename") + ".manifest");
        File.WriteAllText(temp, FormatManifest(files), Encoding.Latin1);
        File.Move(temp, ManifestPath, overwrite: true);
        Manifest = files;
    }

    public bool Exists => File.Exists(ManifestPath);

    /// <summary>Total size of the base + incremental files.</summary>
    public long CurrentSize()
    {
        long total = 0;
        foreach (var f in Manifest.Where(f => f.Type != 'h'))
        {
            var p = Path.Combine(DirPath, f.Name);
            if (File.Exists(p)) total += new FileInfo(p).Length;
        }
        return total;
    }

    public long BaseSize()
    {
        var b = Manifest.FirstOrDefault(f => f.Type == 'b');
        if (b == null) return 0;
        var p = Path.Combine(DirPath, b.Name);
        return File.Exists(p) ? new FileInfo(p).Length : 0;
    }

    // ------------------------------------------------------------------ feeding

    /// <summary>Appends a propagated command (with SELECT when the database changes).</summary>
    public void Feed(int db, IReadOnlyList<string> args)
    {
        if (_incr == null) return;
        try
        {
            if (db != _selectedDb)
            {
                _incr.Write(RespWriter.EncodeCommand(["SELECT", db.ToString(CultureInfo.InvariantCulture)]));
                _selectedDb = db;
            }
            _incr.Write(RespWriter.EncodeCommand(args));
            _incr.Flush();
            if (Cfg.Get("appendfsync") == "always") _incr.Flush(true);
            LastWriteStatus = "ok";
        }
        catch (Exception ex)
        {
            LastWriteStatus = "err";
            _server.Log("warning", "Error writing to the AOF file: " + ex.Message);
        }
    }

    public void Fsync()
    {
        try { _incr?.Flush(true); } catch { }
        _lastFsyncMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    /// <summary>Periodic work: everysec fsync and automatic rewrite.</summary>
    public void Cron()
    {
        if (_incr == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Cfg.Get("appendfsync") == "everysec" && now - _lastFsyncMs >= 1000) Fsync();

        long pct = Cfg.GetLong("auto-aof-rewrite-percentage");
        long min = Cfg.GetLong("auto-aof-rewrite-min-size");
        if (pct <= 0) return;
        long size = CurrentSize();
        if (size <= min) return;
        long baseSize = RewriteBaseSize > 0 ? RewriteBaseSize : 1;
        long growth = size * 100 / baseSize - 100;
        if (growth >= pct)
        {
            _server.Log("notice", $"Starting automatic rewriting of AOF on {growth}% growth");
            Rewrite();
        }
    }

    // ------------------------------------------------------------------ start / stop

    /// <summary>Opens the AOF for appending at startup (after loading). Creates base/incr files when needed.</summary>
    public void OpenOnStartup(bool existed)
    {
        if (!existed)
        {
            Rewrite(enableAppend: true, log: "on server start");
            return;
        }
        var lastIncr = Manifest.Where(f => f.Type == 'i').OrderBy(f => f.Seq).LastOrDefault();
        if (lastIncr == null)
        {
            var files = new List<AofFileInfo>(Manifest);
            long seq = 1;
            var incr = new AofFileInfo($"{Cfg.Get("appendfilename")}.{seq}.incr.aof", seq, 'i');
            files.Add(incr);
            OpenIncr(incr.Name, truncate: true);
            WriteManifest(files);
            _server.Log("notice", $"Creating AOF incr file {incr.Name} on server start");
        }
        else
        {
            OpenIncr(lastIncr.Name, truncate: false);
        }
        RewriteBaseSize = CurrentSize();
    }

    private void OpenIncr(string name, bool truncate)
    {
        CloseIncr();
        Directory.CreateDirectory(DirPath);
        _incrPath = Path.Combine(DirPath, name);
        _incr = new FileStream(_incrPath, truncate ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _selectedDb = -1;
        _lastFsyncMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private void CloseIncr()
    {
        if (_incr == null) return;
        try { _incr.Flush(true); } catch { }
        try { _incr.Dispose(); } catch { }
        _incr = null;
        _incrPath = null;
    }

    /// <summary>appendonly no / shutdown: flush, fsync and close the incremental file.</summary>
    public void Stop() => CloseIncr();

    // ------------------------------------------------------------------ rewrite

    /// <summary>
    /// BGREWRITEAOF (performed synchronously): new base file from the current dataset, new incremental file
    /// (when appending), new manifest, old files deleted. Returns false on failure.
    /// </summary>
    public bool Rewrite(bool? enableAppend = null, string? log = null)
    {
        bool append = enableAppend ?? Active;
        var started = DateTimeOffset.UtcNow;
        try
        {
            Directory.CreateDirectory(DirPath);
            if (Manifest.Count == 0 && Exists) Manifest = ParseManifest(File.ReadAllText(ManifestPath, Encoding.Latin1));
            var old = Manifest.ToList();
            var fn = Cfg.Get("appendfilename");
            long baseSeq = (old.Where(f => f.Type is 'b' or 'h').Select(f => f.Seq).DefaultIfEmpty(0).Max()) + 1;
            long incrSeq = (old.Where(f => f.Type is 'i' or 'h').Select(f => f.Seq).DefaultIfEmpty(0).Max()) + 1;
            bool preamble = Cfg.GetBool("aof-use-rdb-preamble");
            var baseName = $"{fn}.{baseSeq}.base.{(preamble ? "rdb" : "aof")}";
            var basePath = Path.Combine(DirPath, baseName);
            if (preamble)
                RdbPersistence.WriteFile(_server, basePath, aofBase: true);
            else
            {
                var temp = Path.Combine(DirPath, $"temp-rewriteaof-{Environment.ProcessId}.aof");
                File.WriteAllBytes(temp, AofRewriter.GenerateBase(_server));
                File.Move(temp, basePath, overwrite: true);
            }
            if (log != null) _server.Log("notice", $"Creating AOF base file {baseName} {log}");

            var files = new List<AofFileInfo> { new(baseName, baseSeq, 'b') };
            if (append)
            {
                var incrName = $"{fn}.{incrSeq}.incr.aof";
                OpenIncr(incrName, truncate: true);
                files.Add(new AofFileInfo(incrName, incrSeq, 'i'));
                if (log != null) _server.Log("notice", $"Creating AOF incr file {incrName} {log}");
            }
            else CloseIncr();
            WriteManifest(files);

            foreach (var f in old)
            {
                if (files.Any(n => n.Name == f.Name)) continue;
                try { File.Delete(Path.Combine(DirPath, f.Name)); } catch { }
            }
            if (log == null) Rewrites++; // the base created on server start is not a BGREWRITEAOF
            RewriteConsecutiveFailures = 0;
            LastBgrewriteStatus = "ok";
            LastRewriteTimeSec = (long)(DateTimeOffset.UtcNow - started).TotalSeconds;
            RewriteBaseSize = CurrentSize();
            if (log == null) _server.Log("notice", "Background AOF rewrite finished successfully");
            return true;
        }
        catch (Exception ex)
        {
            LastBgrewriteStatus = "err";
            RewriteConsecutiveFailures++;
            _server.Log("warning", "Background AOF rewrite failed: " + ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------ loading

    /// <summary>
    /// Loads base + incremental files listed in the manifest. Returns false when no AOF exists.
    /// Throws <see cref="RdbException"/> on fatal errors.
    /// </summary>
    public bool Load()
    {
        if (!Exists) return false;
        Manifest = ParseManifest(File.ReadAllText(ManifestPath, Encoding.Latin1));
        var toLoad = Manifest.Where(f => f.Type == 'b').Concat(Manifest.Where(f => f.Type == 'i').OrderBy(f => f.Seq)).ToList();
        if (toLoad.Count == 0) return false;
        bool wasLoading = _server.Loading;
        _server.Loading = true;
        try
        {
            for (int i = 0; i < toLoad.Count; i++)
            {
                var path = Path.Combine(DirPath, toLoad[i].Name);
                if (!File.Exists(path))
                {
                    // Redis tolerates a missing last incr file only if it is empty (never created); be strict otherwise.
                    throw new RdbException($"Can't open the append-only file {toLoad[i].Name}: No such file or directory");
                }
                LoadFile(path, isLast: i == toLoad.Count - 1);
            }
        }
        finally
        {
            _server.Loading = wasLoading;
        }
        RewriteBaseSize = CurrentSize();
        return true;
    }

    private static byte[] ReadAllShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// DEBUG LOADAOF: fsyncs the AOF, empties all databases and reloads the AOF files.
    /// Throws <see cref="RedisException"/> on failure. Call under lock.
    /// </summary>
    public static void DebugLoadAof(RedisServer server)
    {
        var aof = PersistenceState.Of(server).Aof ?? throw new RedisException("ERR AOF is not available");
        if (aof.Active) aof.Fsync();
        foreach (var db in server.Databases) db.Clear();
        server.InvalidateAllWatchers();
        try { aof.Load(); }
        catch (RdbException ex) { throw new RedisException("ERR Error loading the AOF: " + ex.Message); }
        server.Dirty = 0;
    }

    private void LoadFile(string path, bool isLast)
    {
        var data = ReadAllShared(path);
        if (data.Length == 0) return;
        int pos = 0;
        if (data.Length >= 5 && Encoding.ASCII.GetString(data, 0, 5) == "REDIS")
        {
            _server.Log("notice", $"Reading RDB base file on AOF loading...");
            pos = RdbPersistence.Load(_server, data, 0, aofPreamble: true);
        }
        ReplayCommands(path, data, pos, isLast);
    }

    private void ReplayCommands(string path, byte[] data, int pos, bool isLast)
    {
        var client = _server.CreateFakeClient();
        int validUpTo = pos, validBeforeMulti = pos;
        bool truncated = false;
        while (pos < data.Length)
        {
            if (data[pos] == '#')
            {
                // annotation (e.g. #TS:...)
                int nl = Array.IndexOf(data, (byte)'\n', pos);
                if (nl < 0) { truncated = true; break; }
                pos = nl + 1;
                validUpTo = pos;
                continue;
            }
            if (data[pos] != '*') throw new RdbException($"Bad file format reading the append only file {Path.GetFileName(path)}: make a backup of your AOF file, then use ./redis-check-aof --fix <filename.manifest>");
            var args = ParseCommand(data, ref pos, out bool incomplete);
            if (incomplete) { truncated = true; break; }
            if (args == null || args.Count == 0)
                throw new RdbException($"Bad file format reading the append only file {Path.GetFileName(path)}");
            var cmd = _server.Commands.Find(args[0]);
            if (cmd == null)
                throw new RdbException($"Unknown command '{RStr.ToUtf8(args[0])}' reading the append only file {Path.GetFileName(path)}");
            bool isMulti = string.Equals(args[0], "multi", StringComparison.OrdinalIgnoreCase);
            if (isMulti) validBeforeMulti = validUpTo;
            var reply = _server.Execute(client, args);
            if (reply is ErrorReply err && !client.InMulti)
                _server.Log("warning", $"Error executing '{RStr.ToUtf8(args[0])}' while loading the AOF: {err.Message}");
            validUpTo = pos;
        }
        if (client.InMulti)
        {
            _server.Log("warning", $"Revert incomplete MULTI/EXEC transaction in AOF file {Path.GetFileName(path)}");
            client.InMulti = false;
            client.MultiQueue.Clear();
            validUpTo = validBeforeMulti;
            truncated = true;
        }
        if (!truncated) return;
        if (isLast && Cfg.Get("aof-load-truncated") == "yes")
        {
            _server.Log("warning", $"!!! Warning: short read while loading the AOF file {Path.GetFileName(path)}!!!");
            _server.Log("warning", $"AOF {Path.GetFileName(path)} loaded anyway because aof-load-truncated is enabled");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength(validUpTo);
            return;
        }
        throw new RdbException($"Unexpected end of file reading the append only file {Path.GetFileName(path)}. You can: 1) Make a backup of your AOF file, then use ./redis-check-aof --fix <filename.manifest>. 2) Alternatively you can set the 'aof-load-truncated' configuration option to yes and restart the server.");
    }

    /// <summary>Parses one RESP multibulk command. <paramref name="incomplete"/> is set at a premature EOF.</summary>
    private static List<string>? ParseCommand(byte[] data, ref int pos, out bool incomplete)
    {
        incomplete = false;
        int p = pos;
        long ReadNum(char prefix, ref int q, out bool ok, out bool eof)
        {
            ok = false; eof = false;
            if (q >= data.Length) { eof = true; return 0; }
            if (data[q] != prefix) return 0;
            int nl = Array.IndexOf(data, (byte)'\n', q);
            if (nl < 0) { eof = true; return 0; }
            var s = Encoding.ASCII.GetString(data, q + 1, nl - q - 1).TrimEnd('\r');
            q = nl + 1;
            ok = long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v);
            return v;
        }
        long argc = ReadNum('*', ref p, out bool ok1, out bool eof1);
        if (eof1) { incomplete = true; return null; }
        if (!ok1 || argc < 1) return null;
        var args = new List<string>((int)Math.Min(argc, 1024));
        for (long i = 0; i < argc; i++)
        {
            long len = ReadNum('$', ref p, out bool ok, out bool eof);
            if (eof) { incomplete = true; return null; }
            if (!ok || len < 0) return null;
            if (p + len + 2 > data.Length) { incomplete = true; return null; }
            args.Add(RStr.FromBytes(data.AsSpan(p, (int)len)));
            p += (int)len + 2;
        }
        pos = p;
        return args;
    }
}

/// <summary>Generates the commands of an AOF base file without RDB preamble (aof-use-rdb-preamble no).</summary>
public static class AofRewriter
{
    private const int ItemsPerCmd = 64; // AOF_REWRITE_ITEMS_PER_CMD

    private static string I(long v) => v.ToString(CultureInfo.InvariantCulture);

    public static byte[] GenerateBase(RedisServer server)
    {
        using var ms = new MemoryStream();
        foreach (var cmd in GenerateCommands(server)) ms.Write(RespWriter.EncodeCommand(cmd));
        return ms.ToArray();
    }

    public static IEnumerable<List<string>> GenerateCommands(RedisServer server)
    {
        long now = server.NowMs;
        foreach (var db in server.Databases)
        {
            if (db.Count == 0) continue;
            yield return ["SELECT", I(db.Index)];
            foreach (var (key, obj) in db.RawDict.ToList())
            {
                long exp = db.RawExpires.TryGetValue(key, out var e) ? e : -1;
                if (exp != -1 && exp < now) continue; // Redis skips already expired keys
                foreach (var c in CommandsFor(key, obj)) yield return c;
                if (exp != -1) yield return ["PEXPIREAT", key, I(exp)];
            }
        }
    }

    private static IEnumerable<List<string>> Batched(string cmd, string key, IEnumerable<IEnumerable<string>> items, int perCmd = ItemsPerCmd)
    {
        List<string>? cur = null;
        int n = 0;
        foreach (var it in items)
        {
            cur ??= [cmd, key];
            cur.AddRange(it);
            if (++n == perCmd) { yield return cur; cur = null; n = 0; }
        }
        if (cur != null) yield return cur;
    }

    public static IEnumerable<List<string>> CommandsFor(string key, RedisObject obj)
    {
        switch (obj)
        {
            case RString s:
                yield return ["SET", key, s.Value];
                break;
            case RList l:
                foreach (var c in Batched("RPUSH", key, l.Items.Select(x => new[] { x }))) yield return c;
                break;
            case RSet set:
                foreach (var c in Batched("SADD", key, set.Members.Select(x => new[] { x }))) yield return c;
                break;
            case RZSet z:
                foreach (var c in Batched("ZADD", key, z.Sorted.Select(x => new[] { RStr.FormatDouble(x.Score), x.Member }))) yield return c;
                break;
            case RHash h:
                foreach (var c in Batched("HMSET", key, h.Fields.Select(kv => new[] { kv.Key, kv.Value }))) yield return c;
                foreach (var (f, t) in h.FieldExpires) yield return ["HPEXPIREAT", key, I(t), "FIELDS", "1", f];
                break;
            case RStream st:
                foreach (var c in StreamCommands(key, st)) yield return c;
                break;
            default:
                // Module values: Redis calls the module's aof_rewrite callback; FakeRedis emits a RESTORE instead.
                yield return ["RESTORE", key, "0", RdbPersistence.CreateDumpPayload(obj), "REPLACE"];
                break;
        }
    }

    private static IEnumerable<List<string>> StreamCommands(string key, RStream s)
    {
        if (s.Entries.Count > 0)
        {
            foreach (var e in s.Entries)
            {
                var c = new List<string> { "XADD", key, e.Id.ToString() };
                c.AddRange(e.FieldValues);
                yield return c;
            }
        }
        else
        {
            // Use the XADD MAXLEN 0 trick to create an empty stream, like Redis (always ID 0-1; XSETID sets the real one).
            yield return ["XADD", key, "MAXLEN", "0", "0-1", "x", "y"];
        }
        yield return ["XSETID", key, s.LastId.ToString(), "ENTRIESADDED", I(s.EntriesAdded), "MAXDELETEDID", s.MaxDeletedId.ToString()];
        foreach (var g in s.Groups.Values)
        {
            yield return ["XGROUP", "CREATE", key, g.Name, g.LastDeliveredId.ToString(), "ENTRIESREAD", I(g.EntriesRead)];
            foreach (var (id, pe) in g.Pel)
                yield return ["XCLAIM", key, g.Name, pe.Consumer, "0", id.ToString(), "TIME", I(pe.DeliveryTimeMs), "RETRYCOUNT", I(pe.DeliveryCount), "JUSTID", "FORCE"];
            foreach (var c in g.Consumers.Values)
                if (!g.Pel.Values.Any(p => p.Consumer == c.Name))
                    yield return ["XGROUP", "CREATECONSUMER", key, g.Name, c.Name];
        }
    }
}
