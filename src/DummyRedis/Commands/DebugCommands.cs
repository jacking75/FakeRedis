using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Commands;

/// <summary>DEBUG command (a single command with free-form subcommands, like Redis).</summary>
public static class DebugCommands
{
    /// <summary>
    /// DEBUG RELOAD implementation: save the dataset to RDB and load it back. Returns an error message or null.
    /// Set by the persistence feature; when null, <c>DummyRedis.Persistence.RdbPersistence.SaveAndReload(RedisServer)</c>
    /// is looked up by reflection.
    /// </summary>
    public static Func<RedisServer, string?>? ReloadHook;

    private static readonly string[] HelpLines =
    [
        "DIGEST",
        "    Output a hex signature representing the current DB content.",
        "DIGEST-VALUE <key> [<key> ...]",
        "    Output a hex signature of the values of all the specified keys.",
        "JMAP",
        "    Create a memory dump (no-op in DummyRedis).",
        "LISTPACK <key>",
        "    Show low level info about the listpack encoding of <key>.",
        "LOG <message>",
        "    Write <message> to the server log.",
        "OBJECT <key>",
        "    Show low level info about `key` and associated value.",
        "POPULATE <count> [<prefix>] [<size>]",
        "    Create <count> string keys named key:<num>. If <prefix> is specified then",
        "    it is used instead of the 'key' prefix. These are not propagated to",
        "    replicas. Cluster slots are not respected so keys not belonging to the",
        "    current node can be created in cluster mode.",
        "PROTOCOL <type>",
        "    Reply with a test value of the specified type. <type> can be: string,",
        "    integer, double, bignum, null, array, set, map, attrib, push, verbatim,",
        "    true, false.",
        "QUICKLIST-PACKED-THRESHOLD <size>",
        "    Sets the threshold for elements to be inserted as plain vs packed nodes",
        "    Default value is 1GB, allows values up to 4GB. Setting to 0 restores to default.",
        "RELOAD [option ...]",
        "    Save the RDB on disk and reload it back to memory. Valid <option> values:",
        "    * MERGE: conflicting keys will be loaded from RDB.",
        "    * NOFLUSH: the existing database will not be removed before load, but",
        "      conflicting keys will generate an exception and kill the server.",
        "    * NOSAVE: the database will be loaded from an existing RDB file.",
        "    Examples:",
        "    * DEBUG RELOAD: verify that the server is able to persist, flush and reload",
        "      the database.",
        "    * DEBUG RELOAD NOSAVE: replace the current database with the contents of an",
        "      existing RDB file.",
        "    * DEBUG RELOAD NOSAVE NOFLUSH MERGE: add the contents of an existing RDB",
        "      file to the database.",
        "SET-ACTIVE-EXPIRE <0|1>",
        "    Setting it to 0 disables expiring keys in background when they are not",
        "    accessed (otherwise the Redis behavior). Setting it to 1 reenables back the",
        "    default.",
        "SLEEP <seconds>",
        "    Stop the server for <seconds>. Decimals allowed.",
        "STRINGMATCH-LEN",
        "    Run a fuzz tester against the stringmatchlen() function.",
        "CHANGE-REPL-ID",
        "    Change the replication IDs of the instance.",
        "    Dangerous: should be used only for testing the replication subsystem.",
    ];

    [RedisCommand("debug", -2, "admin noscript loading stale", Group = "server", Since = "1.0.0", Complexity = "Depends on subcommand.",
        Summary = "A container for debugging commands.")]
    public static Reply Debug(CommandContext ctx)
    {
        var mode = ctx.Server.Config.Get("enable-debug-command");
        if (!(mode == "yes" || mode == "local" && AdminCommands.IsLocal(ctx.Client)))
            throw new RedisException("ERR DEBUG command not allowed. If the enable-debug-command option is set to \"local\", you can run it from a local connection, otherwise you need to set this option in the configuration file, and then restart the server.");

        var sub = ctx.ArgLower(1);
        switch (sub)
        {
            case "help" when ctx.Argc == 2:
                return ConnectionCommands.Help("DEBUG", HelpLines);
            case "object" when ctx.Argc == 3:
                return DebugObject(ctx);
            case "sleep" when ctx.Argc == 3:
            {
                var sec = ctx.ArgDouble(2);
                if (sec > 0) Thread.Sleep(TimeSpan.FromSeconds(sec));
                return R.Ok;
            }
            case "set-active-expire" when ctx.Argc == 3:
                ctx.Server.ActiveExpireEnabled = ctx.ArgLong(2) != 0;
                return R.Ok;
            case "jmap" or "change-repl-id" or "stringmatch-len" or "set-disable-deny-scripts" or "dict-resizing" or "pause-cron"
                or "replybuffer" or "set-skip-checksum-validation" or "aof-flush-sleep" or "client-eviction" or "mallctl" or "mallctl-str"
                or "script" or "replicate" or "drop-cluster-packet-filter" or "close-cluster-link-on-packet-drop" or "client-enforce-reply-list":
                return R.Ok;
            case "quicklist-packed-threshold" when ctx.Argc == 3:
                if (!RStr.TryParseLong(ServerConfig.NormMemory(ctx.Arg(2)), out _)) throw new RedisException("ERR argument must be a memory value bigger than 1 and smaller than 4gb");
                return R.Ok;
            case "listpack" when ctx.Argc == 3:
            {
                var o = ctx.Db.Peek(ctx.Arg(2)) ?? throw new RedisException(Errors.NoSuchKey);
                if (o.Encoding is not ("listpack" or "listpackex")) throw new RedisException("ERR The value stored at the specified key is not represented using an listpack");
                return R.Simple("Listpack structure printed on stdout");
            }
            case "quicklist" when ctx.Argc >= 3:
            {
                var o = ctx.Db.Peek(ctx.Arg(2)) ?? throw new RedisException(Errors.NoSuchKey);
                if (o.Encoding != "quicklist") throw new RedisException("ERR The value stored at the specified key is not represented using an quicklist");
                return R.Simple("Quicklist structure printed on stdout");
            }
            case "log" when ctx.Argc == 3:
                ctx.Server.Log("warning", "DEBUG LOG: " + ctx.Arg(2));
                return R.Ok;
            case "digest" when ctx.Argc == 2:
                return R.Simple(DatasetDigest(ctx.Server));
            case "digest-value" when ctx.Argc >= 2:
                return R.Arr(ctx.Args.Skip(2).Select(k => (Reply)R.Simple(ctx.Db.Peek(k) is { } o ? Hex(ValueDigest(o)) : new string('0', 40))));
            case "protocol" when ctx.Argc == 3:
                return Protocol(ctx);
            case "populate" when ctx.Argc is >= 3 and <= 5:
                return Populate(ctx);
            case "reload":
                return Reload(ctx);
            case "error" when ctx.Argc == 3:
                return R.Err(ctx.Arg(2));
            case "segfault" or "panic" or "oom" or "assert" or "restart" or "crash-and-recover":
                throw new RedisException("ERR DummyRedis does not crash on purpose");
        }
        throw new RedisException($"ERR unknown subcommand or wrong number of arguments for '{ctx.Arg(1)}'. Try DEBUG HELP.");
    }

    private static Reply DebugObject(CommandContext ctx)
    {
        var o = ctx.Db.Peek(ctx.Arg(2)) ?? throw new RedisException(Errors.NoSuchKey);
        long idle = Math.Max(0, (ctx.NowMs - o.LastAccessMs) / 1000);
        long lru = (o.LastAccessMs / 1000) & ((1 << 24) - 1);
        long addr = 0x7f0000000000 + (System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o) & 0xffffff) * 16;
        var extra = "";
        if (o is RList l && o.Encoding == "quicklist")
            extra = $" ql_nodes:{Math.Max(1, l.Items.Count / 128)} ql_avg_node:{(double)l.Items.Count / Math.Max(1, l.Items.Count / 128):0.00} ql_listpack_max:-2 ql_compressed:0 ql_uncompressed_size:{o.ApproxMemory}";
        return R.Simple($"Value at:0x{addr:x} refcount:1 encoding:{o.Encoding} serializedlength:{Math.Max(1, o.ApproxMemory - 48)} lru:{lru} lru_seconds_idle:{idle}{extra}");
    }

    private static Reply Protocol(CommandContext ctx)
    {
        var c = ctx.Client;
        switch (ctx.ArgLower(2))
        {
            case "string": return R.Bulk("Hello World");
            case "integer": return R.Int(12345);
            case "double": return R.Dbl(3.141);
            case "bignum": return new BigNumberReply("1234567999999999999999999999999999999");
            case "null": return R.Null;
            case "array": return R.Arr(R.Int(0), R.Int(1), R.Int(2));
            case "set": return R.Set([R.Int(0), R.Int(1), R.Int(2)]);
            case "map": return R.Map((R.Int(0), R.Bool(false)), (R.Int(1), R.Bool(true)), (R.Int(2), R.Bool(false)));
            case "attrib":
                // attribute replies have no Reply type: write the RESP3 bytes directly before the real reply
                if (c.Protocol >= 3) c.SendRaw(Encoding.ASCII.GetBytes("|1\r\n$14\r\nkey-popularity\r\n*2\r\n$7\r\nkey:123\r\n:90\r\n"));
                return R.Bulk("Some real reply following the attribute");
            case "push":
                if (c.Protocol < 3) throw new RedisException("ERR RESP2 is not supported by this command");
                c.Send(R.Push(R.Bulk("server-cpu-usage"), R.Int(42)));
                return R.Bulk("Some real reply following the push reply");
            case "true": return R.Bool(true);
            case "false": return R.Bool(false);
            case "verbatim": return R.Verbatim("This is a verbatim\nstring");
            default:
                throw new RedisException("ERR Wrong protocol type name. Please use one of the following: string|integer|double|bignum|null|array|set|map|attrib|push|verbatim|true|false");
        }
    }

    private static Reply Populate(CommandContext ctx)
    {
        var count = ctx.ArgLong(2);
        if (count < 0) throw new RedisException(Errors.NotInteger);
        var prefix = ctx.Argc >= 4 ? ctx.Arg(3) : "key";
        long size = -1;
        if (ctx.Argc == 5)
        {
            size = ctx.ArgLong(4);
            if (size < 0) throw new RedisException(Errors.NotInteger);
        }
        for (long i = 0; i < count; i++)
        {
            var key = $"{prefix}:{i}";
            if (ctx.Db.Exists(key)) continue;
            var val = $"value:{i}";
            if (size >= 0)
                val = val.Length >= size ? val[..(int)size] : val + new string('\0', (int)(size - val.Length));
            ctx.Db.Set(key, new RString(val));
        }
        ctx.PreventPropagation();
        return R.Ok;
    }

    private static Reply Reload(CommandContext ctx)
    {
        for (int i = 2; i < ctx.Argc; i++)
            if (!(ctx.ArgIs(i, "MERGE") || ctx.ArgIs(i, "NOFLUSH") || ctx.ArgIs(i, "NOSAVE"))) throw new RedisException("ERR DEBUG RELOAD only supports the MERGE, NOFLUSH and NOSAVE options.");
        var hook = ReloadHook;
        if (hook == null)
        {
            var m = typeof(DebugCommands).Assembly.GetType("DummyRedis.Persistence.RdbPersistence")
                ?.GetMethod("SaveAndReload", BindingFlags.Public | BindingFlags.Static, [typeof(RedisServer)]);
            if (m != null) hook = s => m.Invoke(null, [s]) as string;
        }
        if (hook == null) throw new RedisException("ERR Error trying to load the RDB dump, check server logs.");
        string? err;
        try { err = hook(ctx.Server); }
        catch (TargetInvocationException ex) { err = ex.InnerException?.Message ?? ex.Message; }
        if (err != null)
        {
            ctx.Server.Log("warning", "DEBUG RELOAD failed: " + err);
            throw new RedisException(err.StartsWith("ERR ") ? err : "ERR Error trying to load the RDB dump, check server logs.");
        }
        ctx.Server.Log("notice", "DB reloaded by DEBUG RELOAD");
        return R.Ok;
    }

    // ---------------- digests ----------------

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>Order independent digest of the whole dataset (40 zeros when empty), like DEBUG DIGEST.</summary>
    public static string DatasetDigest(RedisServer server)
    {
        var acc = new byte[20];
        bool any = false;
        foreach (var db in server.Databases)
        {
            foreach (var key in db.KeysSnapshot())
            {
                var o = db.Peek(key);
                if (o == null) continue;
                any = true;
                var exp = db.GetExpire(key);
                var d = SHA1.HashData(RStr.ToBytes($"{db.Index}\0{key}\0{exp}\0").Concat(ValueDigest(o)).ToArray());
                for (int i = 0; i < 20; i++) acc[i] ^= d[i];
            }
        }
        return any ? Hex(acc) : new string('0', 40);
    }

    public static byte[] ValueDigest(RedisObject o)
    {
        var sb = new StringBuilder();
        sb.Append(o.TypeName).Append('\0');
        switch (o)
        {
            case RString s: sb.Append(s.Value); break;
            case RList l: foreach (var x in l.Items) sb.Append(x.Length).Append(':').Append(x); break;
            case RHash h:
                foreach (var kv in h.Fields.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key.Length).Append(':').Append(kv.Key).Append(kv.Value.Length).Append(':').Append(kv.Value);
                break;
            case RSet st: foreach (var m in st.Members.Order(StringComparer.Ordinal)) sb.Append(m.Length).Append(':').Append(m); break;
            case RZSet z: foreach (var e in z.Sorted) sb.Append(e.Member.Length).Append(':').Append(e.Member).Append(RStr.FormatDouble(e.Score)).Append(';'); break;
            case RStream x: foreach (var e in x.Entries) { sb.Append(e.Id).Append(';'); foreach (var f in e.FieldValues) sb.Append(f.Length).Append(':').Append(f); } break;
            case IModuleValue mv: sb.Append(RStr.FromBytes(mv.SaveModule())); break;
            default: sb.Append(o.ToDisplayJson()?.ToJsonString() ?? o.GetHashCode().ToString()); break;
        }
        return SHA1.HashData(RStr.ToBytes(sb.ToString()));
    }
}
