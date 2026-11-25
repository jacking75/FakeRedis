using FakeRedis.Protocol;
using FakeRedis.Scripting;
using FakeRedis.Server;
using MoonSharp.Interpreter;

namespace FakeRedis.Commands;

/// <summary>EVAL / EVALSHA / SCRIPT *, FUNCTION * and FCALL (Lua via MoonSharp, see Scripting/).</summary>
public static class ScriptingCommands
{
    /// <summary>Keys of EVAL-like commands: numkeys at index 2, keys follow.</summary>
    public static IEnumerable<int> NumKeysAt2(IReadOnlyList<string> args)
    {
        if (args.Count < 3 || !RStr.TryParseLong(args[2], out var n) || n <= 0) yield break;
        for (int i = 0; i < n && 3 + i < args.Count; i++) yield return 3 + i;
    }

    private static (List<string> Keys, List<string> Argv) SplitKeys(CommandContext ctx, string notIntError)
    {
        if (!RStr.TryParseLong(ctx.Arg(2), out var numkeys)) throw new RedisException(notIntError);
        if (numkeys > ctx.Argc - 3) throw new RedisException("ERR Number of keys can't be greater than number of args");
        if (numkeys < 0) throw new RedisException("ERR Number of keys can't be negative");
        var keys = new List<string>();
        var argv = new List<string>();
        for (int i = 3; i < ctx.Argc; i++) (i < 3 + numkeys ? keys : argv).Add(ctx.Arg(i));
        return (keys, argv);
    }

    private static ScriptRun NewRun(CommandContext ctx, bool isEval, string name, string chunk, bool readOnly)
    {
        var sc = ctx.Server.CreateFakeClient(ctx.Client.DbIndex);
        sc.User = ctx.Client.User;
        sc.Name = ctx.Client.Name;
        return new ScriptRun
        {
            Server = ctx.Server, Caller = ctx.Client, ScriptClient = sc, IsEval = isEval, Name = name, Chunk = chunk,
            ReadOnly = readOnly, Command = ctx.Args.ToList(),
        };
    }

    // ------------------------------------------------------------------ EVAL

    /// <summary>Parses an EVAL script shebang ("#!lua flags=no-writes,..."). Returns flags and the code to compile.</summary>
    public static (ScriptFlags Flags, string Code) ParseEvalShebang(string body)
    {
        if (!body.StartsWith("#!")) return (ScriptFlags.EvalCompat, body);
        int nl = body.IndexOf('\n');
        if (nl < 0) throw new RedisException("ERR Invalid script shebang");
        var parts = body[..nl].Split([' ', '\t', '\r', '\v', '\f'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new RedisException("ERR Invalid engine in script shebang");
        if (parts[0] != "#!lua") throw new RedisException($"ERR Unexpected engine in script shebang: {parts[0]}");
        var flags = ScriptFlags.None;
        foreach (var part in parts.Skip(1))
        {
            if (!part.StartsWith("flags=")) throw new RedisException($"ERR Unknown lua shebang option: {part}");
            var list = part[6..];
            if (list.Length == 0) continue;
            foreach (var f in list.Split(','))
                flags |= ScriptFlagNames.Parse(f) ?? throw new RedisException($"ERR Unexpected flag in script shebang: {f}");
        }
        return (flags, body[nl..]);
    }

    /// <summary>Returns the cached script for this body, compiling and caching it if needed (EVAL / SCRIPT LOAD).</summary>
    public static CachedScript GetOrCompile(ScriptingState state, string body)
    {
        var sha = LuaEngine.Sha1Hex(body);
        if (state.Scripts.TryGetValue(sha, out var cached)) return cached;
        var (flags, code) = ParseEvalShebang(body);
        DynValue fn;
        try { fn = state.EvalEngine.Compile(code); }
        catch (LuaCompileException ex) { throw new RedisException("ERR Error compiling script (new function): " + ex.Message); }
        var script = new CachedScript { Sha = sha, Body = body, Function = fn, Flags = flags };
        state.Scripts[sha] = script;
        return script;
    }

    private static Reply EvalGeneric(CommandContext ctx, bool evalsha, bool ro)
    {
        // evalShaCommand: a SHA that is not 40 chars long can't match, checked before numkeys
        if (evalsha && ctx.Arg(1).Length != 40) return R.Err("NOSCRIPT No matching script. Please use EVAL.");
        var (keys, argv) = SplitKeys(ctx, Errors.NotInteger);
        var state = ScriptingState.Get(ctx.Server);
        CachedScript script;
        if (evalsha)
        {
            if (!state.Scripts.TryGetValue(ctx.Arg(1).ToLowerInvariant(), out script!))
                return R.Err("NOSCRIPT No matching script. Please use EVAL.");
        }
        else script = GetOrCompile(state, ctx.Arg(1));

        bool compat = script.Flags.HasFlag(ScriptFlags.EvalCompat);
        if (ro && !compat && !script.Flags.HasFlag(ScriptFlags.NoWrites))
            return R.Err("ERR Can not execute a script with write flag using *_ro command.");

        var engine = state.EvalEngine;
        var run = NewRun(ctx, isEval: true, script.Sha, engine.Chunk, ro || (!compat && script.Flags.HasFlag(ScriptFlags.NoWrites)));
        engine.Globals["KEYS"] = engine.StringTable(keys);
        engine.Globals["ARGV"] = engine.StringTable(argv);
        return engine.ExecuteForReply(run, script.Function, []);
    }

    [RedisCommand("eval", -3, "noscript skip_monitor stale may_replicate no_mandatory_keys", Group = "scripting", Since = "2.6.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the script that is executed.", Summary = "Executes a server-side Lua script.")]
    public static Reply Eval(CommandContext ctx) => EvalGeneric(ctx, evalsha: false, ro: false);

    [RedisCommand("evalsha", -3, "noscript skip_monitor stale may_replicate no_mandatory_keys", Group = "scripting", Since = "2.6.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the script that is executed.", Summary = "Executes a server-side Lua script by SHA1 digest.")]
    public static Reply EvalSha(CommandContext ctx) => EvalGeneric(ctx, evalsha: true, ro: false);

    [RedisCommand("eval_ro", -3, "readonly noscript skip_monitor stale no_mandatory_keys", Group = "scripting", Since = "7.0.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the script that is executed.", Summary = "Executes a read-only server-side Lua script.")]
    public static Reply EvalRo(CommandContext ctx) => EvalGeneric(ctx, evalsha: false, ro: true);

    [RedisCommand("evalsha_ro", -3, "readonly noscript skip_monitor stale no_mandatory_keys", Group = "scripting", Since = "7.0.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the script that is executed.", Summary = "Executes a read-only server-side Lua script by SHA1 digest.")]
    public static Reply EvalShaRo(CommandContext ctx) => EvalGeneric(ctx, evalsha: true, ro: true);

    // ------------------------------------------------------------------ SCRIPT

    [RedisCommand("script|load", 3, "noscript stale", Group = "scripting", Since = "2.6.0", Complexity = "O(N) with N being the length in bytes of the script body.",
        Summary = "Loads a server-side Lua script to the script cache.")]
    public static Reply ScriptLoad(CommandContext ctx) => R.Bulk(GetOrCompile(ScriptingState.Get(ctx.Server), ctx.Arg(2)).Sha);

    [RedisCommand("script|exists", -3, "noscript", Group = "scripting", Since = "2.6.0", Complexity = "O(N) with N being the number of scripts to check (so checking a single script is an O(1) operation).",
        Summary = "Determines whether server-side Lua scripts exist in the script cache.")]
    public static Reply ScriptExists(CommandContext ctx)
    {
        var state = ScriptingState.Get(ctx.Server);
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Int(state.Scripts.ContainsKey(ctx.Arg(i).ToLowerInvariant())));
        return R.Arr(res);
    }

    [RedisCommand("script|flush", -2, "noscript", Group = "scripting", Since = "2.6.0", Complexity = "O(N) with N being the number of scripts in cache",
        Summary = "Removes all server-side Lua scripts from the script cache.")]
    public static Reply ScriptFlush(CommandContext ctx)
    {
        if (ctx.Argc > 3 || (ctx.Argc == 3 && !ctx.ArgIs(2, "ASYNC") && !ctx.ArgIs(2, "SYNC")))
            throw new RedisException("ERR SCRIPT FLUSH only support SYNC|ASYNC option");
        ScriptingState.Get(ctx.Server).FlushScripts();
        return R.Ok;
    }

    [RedisCommand("script|kill", 2, "noscript allow_busy", Group = "scripting", Since = "2.6.0", Summary = "Terminates a server-side Lua script during execution.")]
    public static Reply ScriptKill(CommandContext ctx) => ScriptingState.Get(ctx.Server).Kill(fromScriptCommand: true);

    [RedisCommand("script|debug", 3, "noscript", Group = "scripting", Since = "3.2.0", Summary = "Sets the debug mode of server-side Lua scripts.")]
    public static Reply ScriptDebug(CommandContext ctx)
    {
        // The Lua debugger (LDB) is not implemented: the modes are accepted and scripts run normally.
        if (ctx.ArgIs(2, "NO") || ctx.ArgIs(2, "YES") || ctx.ArgIs(2, "SYNC")) return R.Ok;
        throw new RedisException("ERR Use SCRIPT DEBUG YES/SYNC/NO");
    }

    [RedisCommand("script|help", 2, "loading stale", Group = "scripting", Since = "5.0.0", Summary = "Returns helpful text about the different subcommands.")]
    public static Reply ScriptHelp(CommandContext ctx) => ConnectionCommands.Help("SCRIPT",
        "DEBUG (YES|SYNC|NO)",
        "    Set the debug mode for subsequent scripts executed.",
        "EXISTS <sha1> [<sha1> ...]",
        "    Return information about the existence of the scripts in the script cache.",
        "FLUSH [ASYNC|SYNC]",
        "    Flush the Lua scripts cache. Very dangerous on replicas.",
        "    When called without the optional mode argument, the behavior is determined by the",
        "    lazyfree-lazy-user-flush configuration directive. Valid modes are:",
        "    * ASYNC: Asynchronously flush the scripts cache.",
        "    * SYNC: Synchronously flush the scripts cache.",
        "KILL",
        "    Kill the currently executing Lua script.",
        "LOAD <script>",
        "    Load a script into the scripts cache without executing it.");

    // ------------------------------------------------------------------ FCALL

    private static Reply FcallGeneric(CommandContext ctx, bool ro)
    {
        var state = ScriptingState.Get(ctx.Server);
        if (!state.Functions.TryGetValue(ctx.Arg(1), out var fn)) return R.Err("ERR Function not found");
        var (keys, argv) = SplitKeys(ctx, "ERR Bad number of keys provided");
        bool noWrites = fn.Flags.HasFlag(ScriptFlags.NoWrites);
        if (ro && !noWrites) return R.Err("ERR Can not execute a script with write flag using *_ro command.");
        var engine = fn.Library.Engine;
        var run = NewRun(ctx, isEval: false, fn.Name, engine.Chunk, ro || noWrites);
        return engine.ExecuteForReply(run, fn.Callback, [engine.StringTable(keys), engine.StringTable(argv)]);
    }

    [RedisCommand("fcall", -3, "noscript skip_monitor stale may_replicate no_mandatory_keys", Group = "scripting", Since = "7.0.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the function that is executed.", Summary = "Invokes a function.")]
    public static Reply Fcall(CommandContext ctx) => FcallGeneric(ctx, ro: false);

    [RedisCommand("fcall_ro", -3, "readonly noscript skip_monitor stale no_mandatory_keys", Group = "scripting", Since = "7.0.0", KeysMethod = nameof(NumKeysAt2),
        Complexity = "Depends on the function that is executed.", Summary = "Invokes a read-only function.")]
    public static Reply FcallRo(CommandContext ctx) => FcallGeneric(ctx, ro: true);

    // ------------------------------------------------------------------ FUNCTION

    [RedisCommand("function|load", -3, "write denyoom noscript", Group = "scripting", Since = "7.0.0", Complexity = "O(1) (considering compilation time is redundant)",
        Summary = "Creates a library.")]
    public static Reply FunctionLoad(CommandContext ctx)
    {
        bool replace = false;
        int pos = 2;
        while (pos < ctx.Argc - 1)
        {
            if (ctx.ArgIs(pos, "REPLACE")) { replace = true; pos++; continue; }
            throw new RedisException($"ERR Unknown option given: {ctx.Arg(pos)}");
        }
        if (pos >= ctx.Argc) throw new RedisException("ERR Function code is missing");
        var name = FunctionRegistry.LoadLibrary(ctx.Server, ctx.Arg(pos), replace);
        ctx.Server.Dirty++;
        return R.Bulk(name);
    }

    [RedisCommand("function|delete", 3, "write noscript", Group = "scripting", Since = "7.0.0", Summary = "Deletes a library and its functions.")]
    public static Reply FunctionDelete(CommandContext ctx)
    {
        if (!FunctionRegistry.Delete(ctx.Server, ctx.Arg(2))) throw new RedisException("ERR Library not found");
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("function|flush", -2, "write noscript", Group = "scripting", Since = "7.0.0", Complexity = "O(N) where N is the number of functions deleted",
        Summary = "Deletes all libraries and functions.")]
    public static Reply FunctionFlush(CommandContext ctx)
    {
        if (ctx.Argc > 3) throw new RedisException($"ERR unknown subcommand or wrong number of arguments for '{ctx.Arg(1)}'. Try FUNCTION HELP.");
        if (ctx.Argc == 3 && !ctx.ArgIs(2, "ASYNC") && !ctx.ArgIs(2, "SYNC"))
            throw new RedisException("ERR FUNCTION FLUSH only supports SYNC|ASYNC option");
        FunctionRegistry.Flush(ctx.Server);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("function|list", -2, "noscript", Group = "scripting", Since = "7.0.0", Complexity = "O(N) where N is the number of functions",
        Summary = "Returns information about all libraries.")]
    public static Reply FunctionList(CommandContext ctx)
    {
        bool withCode = false;
        string? pattern = null;
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (!withCode && ctx.ArgIs(i, "WITHCODE")) { withCode = true; continue; }
            if (pattern == null && ctx.ArgIs(i, "LIBRARYNAME"))
            {
                if (i >= ctx.Argc - 1) throw new RedisException("ERR library name argument was not given");
                pattern = ctx.Arg(++i);
                continue;
            }
            throw new RedisException($"ERR Unknown argument {ctx.Arg(i)}");
        }
        var res = new List<Reply>();
        foreach (var lib in ScriptingState.Get(ctx.Server).Libraries)
        {
            if (pattern != null && !RStr.GlobMatch(pattern, lib.Name, nocase: true)) continue;
            var funcs = lib.Functions.Select(f => R.Map(
                ("name", R.Bulk(f.Name)),
                ("description", f.Description == null ? R.Null : R.Bulk(f.Description)),
                ("flags", FlagsReply(f.Flags)))).ToList();
            var items = new List<(string, Reply)>
            {
                ("library_name", R.Bulk(lib.Name)),
                ("engine", R.Bulk("LUA")),
                ("functions", R.Arr(funcs)),
            };
            if (withCode) items.Add(("library_code", R.Bulk(lib.Code)));
            res.Add(R.Map(items.ToArray()));
        }
        return R.Arr(res);
    }

    private static Reply FlagsReply(ScriptFlags flags)
        => R.BulkSet(ScriptFlagNames.All.Where(f => flags.HasFlag(f.Flag)).Select(f => f.Name));

    [RedisCommand("function|dump", 2, "noscript", Group = "scripting", Since = "7.0.0", Complexity = "O(N) where N is the number of functions",
        Summary = "Dumps all libraries into a serialized binary payload.")]
    public static Reply FunctionDump(CommandContext ctx) => R.Bulk(FunctionRegistry.Dump(ctx.Server));

    [RedisCommand("function|restore", -3, "write denyoom noscript", Group = "scripting", Since = "7.0.0", Complexity = "O(N) where N is the number of functions on the payload",
        Summary = "Restores all libraries from a payload.")]
    public static Reply FunctionRestore(CommandContext ctx)
    {
        if (ctx.Argc > 4) throw new RedisException($"ERR unknown subcommand or wrong number of arguments for '{ctx.Arg(1)}'. Try FUNCTION HELP.");
        FunctionRegistry.Restore(ctx.Server, ctx.Arg(2), ctx.Argc == 4 ? ctx.Arg(3) : "APPEND");
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("function|stats", 2, "noscript allow_busy", Group = "scripting", Since = "7.0.0", Complexity = "O(1)",
        Summary = "Returns information about a function during execution.")]
    public static Reply FunctionStats(CommandContext ctx)
    {
        var state = ScriptingState.Get(ctx.Server);
        var r = state.Running;
        Reply running = R.Null;
        if (r is { IsEval: false })
            running = R.Map(("name", R.Bulk(r.Name)), ("command", R.BulkArr(r.Command)), ("duration_ms", R.Int(r.Watch.ElapsedMilliseconds)));
        return R.Map(
            ("running_script", running),
            ("engines", R.Map(("LUA", R.Map(
                ("libraries_count", R.Int(state.Libraries.Count)),
                ("functions_count", R.Int(state.Functions.Count)))))));
    }

    [RedisCommand("function|kill", 2, "noscript allow_busy", Group = "scripting", Since = "7.0.0", Complexity = "O(1)",
        Summary = "Terminates a function during execution.")]
    public static Reply FunctionKill(CommandContext ctx) => ScriptingState.Get(ctx.Server).Kill(fromScriptCommand: false);

    [RedisCommand("function|help", 2, "loading stale", Group = "scripting", Since = "7.0.0", Summary = "Returns helpful text about the different subcommands.")]
    public static Reply FunctionHelp(CommandContext ctx) => ConnectionCommands.Help("FUNCTION",
        "LOAD [REPLACE] <FUNCTION CODE>",
        "    Create a new library with the given library name and code.",
        "DELETE <LIBRARY NAME>",
        "    Delete the given library.",
        "LIST [LIBRARYNAME PATTERN] [WITHCODE]",
        "    Return general information on all the libraries:",
        "    * Library name",
        "    * The engine used to run the Library",
        "    * Library description",
        "    * Functions list",
        "    * Library code (if WITHCODE is given)",
        "    It also possible to get only function that matches a pattern using LIBRARYNAME argument.",
        "STATS",
        "    Return information about the current function running:",
        "    * Function name",
        "    * Command used to run the function",
        "    * Duration in MS that the function is running",
        "    If no function is running, return nil",
        "    In addition, returns a list of available engines.",
        "KILL",
        "    Kill the current running function.",
        "FLUSH [ASYNC|SYNC]",
        "    Delete all the libraries.",
        "    When called without the optional mode argument, the behavior is determined by the",
        "    lazyfree-lazy-user-flush configuration directive. Valid modes are:",
        "    * ASYNC: Asynchronously flush the libraries.",
        "    * SYNC: Synchronously flush the libraries.",
        "DUMP",
        "    Return a serialized payload representing the current libraries, can be restored using FUNCTION RESTORE command",
        "RESTORE <PAYLOAD> [FLUSH|APPEND|REPLACE]",
        "    Restore the libraries represented by the given payload, it is possible to give a restore policy to",
        "    control how to handle existing libraries (default APPEND):",
        "    * FLUSH: delete all existing libraries.",
        "    * APPEND: appends the restored libraries to the existing libraries. On collision, abort.",
        "    * REPLACE: appends the restored libraries to the existing libraries, On collision, replace the old",
        "      libraries with the new libraries (notice that even on this option there is a chance of failure",
        "      in case of functions name collision with another library).");
}

/// <summary>Real values for the scripting fields of INFO memory.</summary>
public sealed class ScriptingInfoFeature : IServerFeature
{
    private static bool _wrapped;

    public void Initialize(RedisServer server)
    {
        lock (ServerCommands.InfoSections)
        {
            if (_wrapped) return;
            _wrapped = true;
            int i = ServerCommands.InfoSections.FindIndex(s => s.Name == "memory");
            if (i < 0) return;
            var inner = ServerCommands.InfoSections[i].Provider;
            ServerCommands.InfoSections[i] = ("memory", ServerCommands.InfoSections[i].Group, s => Wrap(s, inner(s)));
        }
    }

    private static IEnumerable<(string, string)> Wrap(RedisServer s, IEnumerable<(string, string)> fields)
    {
        var st = s.Extensions.TryGetValue("scripting", out var o) ? (ScriptingState)o : null;
        foreach (var (k, v) in fields)
        {
            yield return k switch
            {
                "number_of_cached_scripts" => (k, (st?.Scripts.Count ?? 0).ToString()),
                "number_of_functions" => (k, (st?.Functions.Count ?? 0).ToString()),
                "number_of_libraries" => (k, (st?.Libraries.Count ?? 0).ToString()),
                _ => (k, v),
            };
        }
    }
}
