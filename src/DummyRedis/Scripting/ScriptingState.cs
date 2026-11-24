using System.Diagnostics;
using DummyRedis.Protocol;
using DummyRedis.Server;
using MoonSharp.Interpreter;

namespace DummyRedis.Scripting;

/// <summary>Script / function flags (shebang "flags=" for EVAL, register_function flags for functions).</summary>
[Flags]
public enum ScriptFlags
{
    None = 0,
    NoWrites = 1,
    AllowOom = 2,
    AllowStale = 4,
    NoCluster = 8,
    AllowCrossSlotKeys = 16,
    /// <summary>EVAL script without shebang (legacy mode: may write, flags ignored).</summary>
    EvalCompat = 32,
}

public static class ScriptFlagNames
{
    public static readonly (string Name, ScriptFlags Flag)[] All =
    [
        ("no-writes", ScriptFlags.NoWrites),
        ("allow-oom", ScriptFlags.AllowOom),
        ("allow-stale", ScriptFlags.AllowStale),
        ("no-cluster", ScriptFlags.NoCluster),
        ("allow-cross-slot-keys", ScriptFlags.AllowCrossSlotKeys),
    ];

    public static ScriptFlags? Parse(string name)
    {
        foreach (var (n, f) in All) if (n == name) return f;
        return null;
    }
}

/// <summary>An EVAL script in the script cache.</summary>
public sealed class CachedScript
{
    public required string Sha { get; init; }
    public required string Body { get; init; }
    public required DynValue Function { get; init; }
    public ScriptFlags Flags { get; init; }
}

/// <summary>A function registered by a library (redis.register_function).</summary>
public sealed class LuaFunction
{
    public required string Name { get; init; }
    public required DynValue Callback { get; init; }
    public string? Description { get; init; }
    public ScriptFlags Flags { get; init; }
    public FunctionLibrary Library { get; set; } = null!;
}

/// <summary>A library loaded with FUNCTION LOAD. Each library has its own Lua VM (MoonSharp Script).</summary>
public sealed class FunctionLibrary
{
    public required string Name { get; init; }
    /// <summary>Full source code including the "#!lua name=..." shebang line.</summary>
    public required string Code { get; init; }
    public required LuaEngine Engine { get; init; }
    public List<LuaFunction> Functions { get; } = new();
}

/// <summary>State of the script/function currently executing (at most one: scripts are atomic).</summary>
public sealed class ScriptRun
{
    public required RedisServer Server { get; init; }
    /// <summary>The client that sent EVAL/FCALL (null while loading a library).</summary>
    public Client? Caller { get; init; }
    /// <summary>Client used to execute redis.call commands (shares db/user with the caller).</summary>
    public Client? ScriptClient { get; init; }
    public bool IsEval { get; init; }
    /// <summary>Script sha (EVAL) or function name (FCALL), used in error messages.</summary>
    public required string Name { get; init; }
    /// <summary>Lua chunk name ("user_script" / "user_function").</summary>
    public required string Chunk { get; init; }
    public bool ReadOnly { get; init; }
    /// <summary>Original command (for FUNCTION STATS).</summary>
    public IReadOnlyList<string> Command { get; init; } = [];
    /// <summary>FUNCTION LOAD timeout (0 = none).</summary>
    public long LoadTimeoutMs { get; init; }

    /// <summary>redis.setresp() protocol used to convert redis.call replies.</summary>
    public int Resp = 2;
    public bool WriteDirty;
    public bool MultiEmitted;
    public bool Killed;
    public bool Busy;
    public long LastYieldWaitMs;
    public Stopwatch Watch { get; } = Stopwatch.StartNew();
}

/// <summary>Per-server scripting state, stored in <c>server.Extensions["scripting"]</c>.</summary>
public sealed class ScriptingState
{
    public RedisServer Server { get; }
    private LuaEngine? _evalEngine;

    /// <summary>EVAL script cache (sha1 lowercase hex -> script).</summary>
    public Dictionary<string, CachedScript> Scripts { get; } = new(StringComparer.Ordinal);
    /// <summary>Libraries by name (insertion ordered).</summary>
    public List<FunctionLibrary> Libraries { get; } = new();
    /// <summary>All functions of all libraries by name.</summary>
    public Dictionary<string, LuaFunction> Functions { get; } = new(StringComparer.Ordinal);

    /// <summary>Currently running script (null when idle).</summary>
    public ScriptRun? Running;

    public ScriptingState(RedisServer server) => Server = server;

    public static ScriptingState Get(RedisServer server)
        => (ScriptingState)server.Extensions.GetOrAdd("scripting", _ => new ScriptingState(server));

    public LuaEngine EvalEngine => _evalEngine ??= new LuaEngine(this, LuaEngineKind.Eval);

    /// <summary>SCRIPT FLUSH: drops the cache and resets the Lua VM.</summary>
    public void FlushScripts()
    {
        Scripts.Clear();
        _evalEngine = null;
    }

    public FunctionLibrary? FindLibrary(string name) => Libraries.FirstOrDefault(l => l.Name == name);

    public void RemoveLibrary(FunctionLibrary lib)
    {
        Libraries.Remove(lib);
        foreach (var f in lib.Functions) Functions.Remove(f.Name);
    }

    public void AddLibrary(FunctionLibrary lib)
    {
        Libraries.Add(lib);
        foreach (var f in lib.Functions) Functions[f.Name] = f;
    }

    public void FlushFunctions()
    {
        Libraries.Clear();
        Functions.Clear();
    }

    public const string SlowEvalErr = "BUSY Redis is busy running a script. You can only call SCRIPT KILL or SHUTDOWN NOSAVE.";
    public const string SlowScriptErr = "BUSY Redis is busy running a script. You can only call FUNCTION KILL or SHUTDOWN NOSAVE.";

    private bool _busyHooked;
    private Func<Client, CommandInfo, IReadOnlyList<string>, string?>? _savedAclCheck;

    /// <summary>
    /// Called when the running script exceeds busy-reply-threshold. While busy, the script periodically releases the
    /// global lock; other clients then get BUSY for every command not flagged allow_busy. Implemented by temporarily
    /// wrapping <see cref="RedisServer.AclCheck"/> (the pre-execution hook of the core pipeline).
    /// </summary>
    public void EnterBusy()
    {
        if (_busyHooked) return;
        _busyHooked = true;
        var saved = _savedAclCheck = Server.AclCheck;
        Server.AclCheck = (c, cmd, args) =>
        {
            var r = Running;
            if (r is { Busy: true } && c != r.ScriptClient && !cmd.HasFlag("allow_busy"))
                return r.IsEval ? SlowEvalErr : SlowScriptErr;
            return saved?.Invoke(c, cmd, args);
        };
    }

    public void LeaveBusy()
    {
        if (!_busyHooked) return;
        _busyHooked = false;
        Server.AclCheck = _savedAclCheck;
        _savedAclCheck = null;
    }

    /// <summary>SCRIPT KILL / FUNCTION KILL.</summary>
    public Reply Kill(bool fromScriptCommand)
    {
        var r = Running;
        if (r == null) return R.Err("NOTBUSY No scripts in execution right now.");
        if (r.WriteDirty)
            return R.Err("UNKILLABLE Sorry the script already executed write commands against the dataset. You can either wait the script termination or kill the server in a hard way using the SHUTDOWN NOSAVE command.");
        if (fromScriptCommand && !r.IsEval) return R.Err(SlowScriptErr);
        if (!fromScriptCommand && r.IsEval) return R.Err(SlowEvalErr);
        r.Killed = true;
        return R.Ok;
    }
}
