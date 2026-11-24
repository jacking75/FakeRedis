using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DummyRedis.Commands;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Persistence;

/// <summary>
/// Hooks other features plug into so their state is persisted in RDB files.
/// </summary>
public static class RdbHooks
{
    /// <summary>
    /// Returns the source code of every function library (FUNCTION LOAD bodies) of the given server.
    /// Each library is saved as an RDB_OPCODE_FUNCTION2 entry. Set by the scripting feature. Called under lock.
    /// </summary>
    public static Func<RedisServer, IEnumerable<string>>? FunctionsProvider;

    /// <summary>
    /// Loads (creates, replacing any existing library with the same name) a function library from its source code
    /// found in an RDB file (RDB_OPCODE_FUNCTION2). Throw an exception to abort loading. Called under lock.
    /// </summary>
    public static Action<RedisServer, string>? FunctionLoader;

    /// <summary>
    /// Extra AUX fields written to every RDB (name -> value provider). Real Redis ignores unknown AUX fields, so files stay
    /// loadable by Redis. Used to persist DummyRedis-only state such as search index definitions.
    /// </summary>
    public static readonly Dictionary<string, Func<RedisServer, string?>> AuxProviders = new();

    /// <summary>Loaders for the AUX fields above (name -> loader). Called under lock while loading.</summary>
    public static readonly Dictionary<string, Action<RedisServer, string>> AuxLoaders = new();
}

/// <summary>Per-server persistence statistics and state (server.Extensions["persistence"]).</summary>
public sealed class PersistenceState
{
    public long RdbSaves;
    public string LastBgsaveStatus = "ok";
    public long LastBgsaveTimeSec = -1;
    public long LastBgsaveTryUnix;
    public long LastLoadKeysLoaded;
    public long LastLoadKeysExpired;
    public AofManager? Aof;

    public static PersistenceState Of(RedisServer server) =>
        (PersistenceState)server.Extensions.GetOrAdd("persistence", _ => new PersistenceState());
}

/// <summary>RDB files, DUMP/RESTORE payloads, SAVE and DEBUG RELOAD support.</summary>
public static class RdbPersistence
{
    // ------------------------------------------------------------------ whole file

    /// <summary>Serializes the whole dataset as an RDB file (version 12). Call under lock.</summary>
    public static byte[] Serialize(RedisServer server, bool aofBase = false)
    {
        var w = new RdbWriter(server.Config.GetBool("rdbcompression"));
        w.WriteBytes(Encoding.ASCII.GetBytes($"REDIS{Rdb.Version:D4}"));
        w.WriteAux("redis-ver", RedisServer.RedisVersion);
        w.WriteAux("redis-bits", Environment.Is64BitProcess ? "64" : "32");
        w.WriteAux("ctime", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        w.WriteAux("used-mem", ServerCommands.UsedMemory(server).ToString(CultureInfo.InvariantCulture));
        w.WriteAux("aof-base", aofBase ? "1" : "0");
        foreach (var (auxName, provider) in RdbHooks.AuxProviders)
        {
            var v = provider(server);
            if (v != null) w.WriteAux(auxName, v);
        }

        if (RdbHooks.FunctionsProvider != null)
        {
            foreach (var code in RdbHooks.FunctionsProvider(server))
            {
                w.WriteByte(Rdb.OpFunction2);
                w.WriteString(code);
            }
        }

        var policy = server.Config.Get("maxmemory-policy");
        bool saveLru = policy.Contains("lru"), saveLfu = policy.Contains("lfu");
        long now = server.NowMs;
        foreach (var db in server.Databases)
        {
            if (db.Count == 0) continue;
            w.WriteByte(Rdb.OpSelectDb);
            w.WriteLen((ulong)db.Index);
            w.WriteByte(Rdb.OpResizeDb);
            w.WriteLen((ulong)db.Count);
            w.WriteLen((ulong)db.ExpiresCount);
            foreach (var (key, obj) in db.RawDict)
            {
                if (db.RawExpires.TryGetValue(key, out var exp))
                {
                    w.WriteByte(Rdb.OpExpireTimeMs);
                    w.WriteMillis(exp);
                }
                if (saveLru)
                {
                    w.WriteByte(Rdb.OpIdle);
                    w.WriteLen((ulong)Math.Max(0, (now - obj.LastAccessMs) / 1000));
                }
                if (saveLfu)
                {
                    w.WriteByte(Rdb.OpFreq);
                    w.WriteByte((byte)Math.Clamp(obj.Frequency, 0, 255));
                }
                w.WriteObject(obj, key);
            }
        }
        w.WriteByte(Rdb.OpEof);
        var bytes = w.ToArray();
        ulong crc = server.Config.GetBool("rdbchecksum") ? Crc64.Compute(bytes) : 0;
        var result = new byte[bytes.Length + 8];
        bytes.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(bytes.Length), crc);
        return result;
    }

    /// <summary>Writes the dataset to <paramref name="path"/> atomically (temp file + rename). Call under lock.</summary>
    public static void WriteFile(RedisServer server, string path, bool aofBase = false)
    {
        var data = Serialize(server, aofBase);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(dir, $"temp-{Environment.ProcessId}-{Guid.NewGuid():N}.rdb");
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public static string RdbPath(RedisServer server) => Path.Combine(server.Config.Get("dir"), server.Config.Get("dbfilename"));

    /// <summary>SAVE: writes dir/dbfilename, resets the dirty counter. Returns false (and logs) on failure. Call under lock.</summary>
    public static bool Save(RedisServer server)
    {
        var st = PersistenceState.Of(server);
        var started = DateTimeOffset.UtcNow;
        st.LastBgsaveTryUnix = started.ToUnixTimeSeconds();
        try
        {
            WriteFile(server, RdbPath(server));
        }
        catch (Exception ex)
        {
            server.Log("warning", $"Failed opening the temp RDB file for saving: {ex.Message}");
            st.LastBgsaveStatus = "err";
            return false;
        }
        server.Dirty = 0;
        server.LastSaveUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        st.RdbSaves++;
        st.LastBgsaveStatus = "ok";
        st.LastBgsaveTimeSec = (long)(DateTimeOffset.UtcNow - started).TotalSeconds;
        server.Log("notice", "DB saved on disk");
        return true;
    }

    /// <summary>Loads an RDB file into the (current) databases. Throws <see cref="RdbException"/> on errors. Call under lock.</summary>
    public static void LoadFile(RedisServer server, string path)
    {
        var data = File.ReadAllBytes(path);
        Load(server, data, 0, aofPreamble: false);
    }

    /// <summary>
    /// Loads RDB data starting at <paramref name="offset"/>. Returns the offset right after the checksum
    /// (an AOF with RDB preamble continues with commands there). Call under lock.
    /// </summary>
    public static int Load(RedisServer server, byte[] data, int offset, bool aofPreamble)
    {
        if (data.Length - offset < 9 || Encoding.ASCII.GetString(data, offset, 5) != "REDIS")
            throw new RdbException("Wrong signature trying to load DB from file");
        if (!int.TryParse(Encoding.ASCII.GetString(data, offset + 5, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version < 1 || version > Rdb.Version)
            throw new RdbException($"Can't handle RDB format version {Encoding.ASCII.GetString(data, offset + 5, 4)}");

        var st = PersistenceState.Of(server);
        var r = new RdbReader(data, offset + 9) { RdbVersion = version };
        bool wasLoading = server.Loading;
        server.Loading = true;
        long loaded = 0, expired = 0;
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var db = server.Databases[0];
            long expireMs = -1;
            long idle = -1;
            int freq = -1;
            while (true)
            {
                int type = r.ReadByte();
                switch (type)
                {
                    case Rdb.OpExpireTime:
                        expireMs = BinaryPrimitives.ReadInt32LittleEndian(r.ReadBytes(4)) * 1000L;
                        continue;
                    case Rdb.OpExpireTimeMs:
                        expireMs = r.ReadMillis();
                        continue;
                    case Rdb.OpIdle:
                        idle = (long)r.ReadLen();
                        continue;
                    case Rdb.OpFreq:
                        freq = r.ReadByte();
                        continue;
                    case Rdb.OpSelectDb:
                    {
                        var n = r.ReadLen();
                        if (n >= (ulong)server.Databases.Length)
                            throw new RdbException($"FATAL: Data file was created with a Redis server configured to handle more than {server.Databases.Length} databases. Exiting");
                        db = server.Databases[(int)n];
                        continue;
                    }
                    case Rdb.OpResizeDb:
                        r.ReadLen(); r.ReadLen();
                        continue;
                    case Rdb.OpSlotInfo:
                        r.ReadLen(); r.ReadLen(); r.ReadLen();
                        continue;
                    case Rdb.OpAux:
                    {
                        var auxKey = r.ReadString();
                        var auxVal = r.ReadString();
                        if (RdbHooks.AuxLoaders.TryGetValue(auxKey, out var auxLoader)) auxLoader(server, auxVal);
                        continue;
                    }
                    case Rdb.OpModuleAux:
                        r.ReadLen(); r.ReadLen(); r.ReadLen();
                        r.SkipModuleBody();
                        continue;
                    case Rdb.OpFunction2:
                    {
                        var code = r.ReadString();
                        if (RdbHooks.FunctionLoader != null) RdbHooks.FunctionLoader(server, code);
                        else server.Log("warning", "RDB file contains a function library but functions are not supported; skipped");
                        continue;
                    }
                    case Rdb.OpFunctionPreGa:
                        throw new RdbException("Pre-GA function format (Redis 7.0 RC) is not supported");
                    case Rdb.OpEof:
                        break;
                    default:
                    {
                        if (!Rdb.IsObjectType(type)) throw new RdbException($"Unknown RDB encoding type {type}");
                        var key = r.ReadString();
                        var obj = r.ReadObject(type, now, dropExpiredFields: !aofPreamble);
                        bool isExpired = !aofPreamble && expireMs != -1 && expireMs < now;
                        if (isExpired) expired++;
                        else if (obj.IsEmpty) server.Log("warning", $"rdbLoadObject skipping empty key: {key}");
                        else
                        {
                            obj.LastAccessMs = idle >= 0 ? now - idle * 1000 : now;
                            if (freq >= 0) obj.Frequency = freq;
                            db.LoadRaw(key, obj, expireMs);
                            loaded++;
                        }
                        expireMs = -1; idle = -1; freq = -1;
                        continue;
                    }
                }
                break; // EOF
            }
            if (version >= 5)
            {
                int crcPos = r.Position;
                ulong stored = BinaryPrimitives.ReadUInt64LittleEndian(r.ReadBytes(8));
                if (server.Config.GetBool("rdbchecksum") && stored != 0)
                {
                    ulong computed = Crc64.Compute(data.AsSpan(offset, crcPos - offset));
                    if (computed != stored)
                        throw new RdbException($"Wrong RDB checksum expected: ({stored:x}) got: ({computed:x}). Aborting now.");
                }
            }
        }
        finally
        {
            server.Loading = wasLoading;
        }
        st.LastLoadKeysLoaded = loaded;
        st.LastLoadKeysExpired = expired;
        return r.Position;
    }

    /// <summary>
    /// DEBUG RELOAD: saves the dataset to dir/dbfilename, empties all databases and loads the file back.
    /// Throws <see cref="RedisException"/> on failure. Call under lock.
    /// </summary>
    public static void SaveAndReload(RedisServer server)
    {
        if (!Save(server)) throw new RedisException("ERR Error trying to save the DB, check logs");
        var data = File.ReadAllBytes(RdbPath(server));
        foreach (var db in server.Databases) db.Clear();
        server.InvalidateAllWatchers();
        try
        {
            Load(server, data, 0, aofPreamble: false);
        }
        catch (RdbException ex)
        {
            throw new RedisException("ERR Error trying to load the RDB dump: " + ex.Message);
        }
        server.Dirty = 0;
    }

    // ------------------------------------------------------------------ DUMP / RESTORE payloads

    private static byte[] AddFooter(byte[] body)
    {
        var res = new byte[body.Length + 10];
        body.CopyTo(res, 0);
        res[body.Length] = Rdb.Version & 0xff;
        res[body.Length + 1] = (Rdb.Version >> 8) & 0xff;
        ulong crc = Crc64.Compute(res.AsSpan(0, body.Length + 2));
        BinaryPrimitives.WriteUInt64LittleEndian(res.AsSpan(body.Length + 2), crc);
        return res;
    }

    /// <summary>Creates a DUMP payload (object type + value + 2 bytes RDB version + CRC64), as a binary string.</summary>
    public static string CreateDumpPayload(RedisObject obj, bool compress = true)
    {
        var w = new RdbWriter(compress);
        w.WriteObject(obj);
        return RStr.FromBytes(AddFooter(w.ToArray()));
    }

    /// <summary>verifyDumpPayload: checks length, RDB version and CRC64.</summary>
    public static bool VerifyPayload(byte[] p, out int rdbVersion)
    {
        rdbVersion = 0;
        if (p.Length < 10) return false;
        int f = p.Length - 10;
        rdbVersion = p[f] | (p[f + 1] << 8);
        if (rdbVersion > Rdb.Version) return false;
        ulong crc = Crc64.Compute(p.AsSpan(0, p.Length - 8));
        return crc == BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(p.Length - 8));
    }

    /// <summary>
    /// Parses a DUMP payload. Throws RedisException with the exact Redis errors
    /// ("ERR DUMP payload version or checksum are wrong" / "ERR Bad data format").
    /// </summary>
    public static RedisObject ParseDumpPayload(string payload, long nowMs = 0)
    {
        var p = RStr.ToBytes(payload);
        if (!VerifyPayload(p, out var ver)) throw new RedisException("ERR DUMP payload version or checksum are wrong");
        try
        {
            var r = new RdbReader(p, 0, p.Length - 10) { RdbVersion = ver };
            int type = r.ReadByte();
            if (!Rdb.IsObjectType(type)) throw new RdbException("bad type");
            var obj = r.ReadObject(type, nowMs);
            if (obj.IsEmpty) throw new RdbException("empty key");
            return obj;
        }
        catch (RdbException)
        {
            throw new RedisException("ERR Bad data format");
        }
    }

    /// <summary>FUNCTION DUMP payload: FUNCTION2 opcode + library code for each library, then version + CRC64.</summary>
    public static string CreateFunctionDump(IEnumerable<string> libraryCodes)
    {
        var w = new RdbWriter(compress: true);
        foreach (var code in libraryCodes)
        {
            w.WriteByte(Rdb.OpFunction2);
            w.WriteString(code);
        }
        return RStr.FromBytes(AddFooter(w.ToArray()));
    }

    /// <summary>
    /// Parses a FUNCTION DUMP payload into library sources. Throws RedisException with Redis' texts
    /// ("ERR payload version or checksum are wrong", "ERR given type is not a function").
    /// </summary>
    public static List<string> ParseFunctionDump(string payload)
    {
        var p = RStr.ToBytes(payload);
        if (!VerifyPayload(p, out _)) throw new RedisException("ERR payload version or checksum are wrong");
        var r = new RdbReader(p, 0, p.Length - 10);
        var res = new List<string>();
        try
        {
            while (!r.AtEnd)
            {
                int t = r.ReadByte();
                if (t == Rdb.OpFunctionPreGa) throw new RedisException("ERR Pre-GA function format not supported");
                if (t != Rdb.OpFunction2) throw new RedisException("ERR given type is not a function");
                res.Add(r.ReadString());
            }
        }
        catch (RdbException ex)
        {
            throw new RedisException("ERR " + ex.Message);
        }
        return res;
    }
}
