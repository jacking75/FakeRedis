using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DummyRedis.Protocol;
using DummyRedis.Server;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Debugging;

namespace DummyRedis.Scripting;

public enum LuaEngineKind { Eval, Function }

/// <summary>Compile error (message already formatted like Lua: "user_script:1: ...").</summary>
public sealed class LuaCompileException(string message) : Exception(message);

/// <summary>Script runtime error. Message is Redis' err_info.msg (with error code), Line the Lua line.</summary>
public sealed class LuaRunException(string message, int line) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>Marker type for cjson.null (a light userdata in Redis).</summary>
public sealed class LuaNullMarker
{
    public static readonly LuaNullMarker Instance = new();
    public override string ToString() => "userdata: 0x0";
}

/// <summary>
/// One sandboxed Lua VM (MoonSharp, Lua 5.2 based, patched to look like Redis' Lua 5.1):
/// the redis API, cjson/cmsgpack/bit/struct libraries, read-only globals and Redis-style errors.
/// EVAL scripts share one engine; each function library has its own engine.
/// </summary>
public sealed class LuaEngine
{
    public const int AutoYieldInstructions = 1000;
    public const long FunctionLoadTimeoutMs = 500;

    public ScriptingState State { get; }
    public LuaEngineKind Kind { get; }
    public Script Lua { get; }
    /// <summary>The real globals table (raw, writable from C#).</summary>
    public Table Globals { get; }
    /// <summary>Read-only proxy used as _ENV of user code.</summary>
    public Table Env { get; }
    public DynValue NullValue { get; }
    public string Chunk => Kind == LuaEngineKind.Eval ? "user_script" : "user_function";

    /// <summary>Script currently executing in this engine.</summary>
    public ScriptRun? Run;
    /// <summary>Non-null while a library is being loaded (FUNCTION LOAD).</summary>
    internal List<LuaFunction>? Registrations;

    private readonly Dictionary<string, (DynValue Value, int Line)> _errors = new();
    private int _errSeq;

    static LuaEngine()
    {
        UserData.RegisterType<LuaNullMarker>();
    }

    public LuaEngine(ScriptingState state, LuaEngineKind kind)
    {
        State = state;
        Kind = kind;
        Lua = new Script(CoreModules.Basic | CoreModules.GlobalConsts | CoreModules.TableIterators | CoreModules.Metatables |
                         CoreModules.String | CoreModules.Table | CoreModules.ErrorHandling | CoreModules.Math | CoreModules.Coroutine);
        Globals = Lua.Globals;
        NullValue = UserData.Create(LuaNullMarker.Instance);
        foreach (var n in new[] { "print", "_MOONSHARP", "load", "loadsafe", "loadfile", "loadfilesafe", "dofile", "require", "getfenv", "setfenv", "json", "dynamic", "debug", "io" })
            Globals.Set(n, DynValue.Nil);
        Globals["_VERSION"] = "Lua 5.1";

        SetupBasics();
        Globals["redis"] = CreateRedisTable();
        Globals["cjson"] = LuaLibs.CreateCjson(this);
        Globals["cmsgpack"] = LuaLibs.CreateCmsgpack(this);
        Globals["bit"] = LuaLibs.CreateBit(this);
        Globals["struct"] = LuaLibs.CreateStruct(this);
        var os = new Table(Lua);
        os["clock"] = Cb((c, a) => DynValue.NewNumber(System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds), "clock");
        Globals["os"] = os;

        var env = Lua.DoString(Bootstrap, Globals, "=bootstrap");
        // bootstrap returns a function taking the C# helpers
        var r = Lua.Call(env,
            Cb(FixPcallResult, "fix"),
            Cb((c, a) => TranslateError(a.Count > 0 ? a[0] : DynValue.Nil), "fixone"),
            Cb((c, a) => DynValue.NewString(LuaNumbers.FormatLua(a[0].Number)), "numfmt"),
            Cb((c, a) => throw new ScriptRuntimeException("Attempt to modify a readonly table"), "roerr"),
            Cb((c, a) => throw new ScriptRuntimeException($"Script attempted to access nonexistent global variable '{(a.Count > 1 ? a[1].CastToString() : "?")}'"), "globerr"));
        Env = r.Table;
    }

    private const string Bootstrap = """
        return function(fix, fixone, numfmt, roerr, globerr)
          local rawpcall, rawxpcall, rawtostring, type, next, setmetatable, error = pcall, xpcall, tostring, type, next, setmetatable, error
          local coresume, cocreate = coroutine.resume, coroutine.create
          pcall = function(f, ...) return fix(rawpcall(f, ...)) end
          xpcall = function(f, h, ...) return rawxpcall(f, function(e) return h(fixone(e)) end, ...) end
          coroutine.resume = function(co, ...) return fix(coresume(co, ...)) end
          local function pass(ok, ...)
            if not ok then error((...), 0) end
            return ...
          end
          coroutine.wrap = function(f)
            local co = cocreate(f)
            return function(...) return pass(fix(coresume(co, ...))) end
          end
          tostring = function(v) if type(v) == 'number' then return numfmt(v) end return rawtostring(v) end
          table.getn = function(t) return #t end
          table.maxn = function(t) local m = 0 for k in next, t do if type(k) == 'number' and k > m then m = k end end return m end
          table.foreach = function(t, f) for k, v in next, t do local r = f(k, v) if r ~= nil then return r end end end
          table.foreachi = function(t, f) for i = 1, #t do local r = f(i, t[i]) if r ~= nil then return r end end end
          math.mod = math.fmod
          math.huge = 1/0
          string.gfind = string.gmatch
          if not unpack then unpack = table.unpack end
          local function ro(t)
            return setmetatable({}, {__index = t, __newindex = roerr, __pairs = function() return next, t, nil end,
                                     __len = function() return #t end, __metatable = false})
          end
          for _, name in ipairs({'string', 'table', 'math', 'coroutine', 'os', 'redis', 'cjson', 'cmsgpack', 'bit', 'struct'}) do
            _G[name] = ro(_G[name])
          end
          local G = _G
          local env = setmetatable({}, {__index = G, __newindex = roerr, __pairs = function() return next, G, nil end, __metatable = false})
          G._G = env
          setmetatable(G, {__index = globerr, __metatable = false})
          return env
        end
        """;

    internal static DynValue Cb(Func<ScriptExecutionContext, CallbackArguments, DynValue> f, string name) => DynValue.NewCallback(f, name);

    // ------------------------------------------------------------------ errors

    private static readonly Regex DecorationRx = new(@"^(?<chunk>[^\s:()]+):\((?<line>\d+),[^)]*\): ", RegexOptions.Compiled);
    private static readonly Regex PositionRx = new(@"^[^\s:()]+:(?<line>\d+): ", RegexOptions.Compiled);
    private static readonly Regex MarkerRx = new("\u0001E\\d+\u0001", RegexOptions.Compiled);

    /// <summary>Converts MoonSharp's "chunk:(line,col-col): msg" into Lua's "chunk:line: msg".</summary>
    public static string NormalizeMessage(string s) => DecorationRx.Replace(s, m => $"{m.Groups["chunk"].Value}:{m.Groups["line"].Value}: ", 1);

    internal static int LineOf(ScriptExecutionContext? c)
    {
        SourceRef? loc = null;
        try { loc = c?.CallingLocation; } catch { }
        return loc == null || loc.IsClrLocation ? 0 : loc.FromLine;
    }

    /// <summary>Raises an arbitrary Lua value as error (MoonSharp only supports string errors, so the value is smuggled).</summary>
    internal ScriptRuntimeException Raise(ScriptExecutionContext? c, DynValue value)
    {
        var key = $"\u0001E{++_errSeq}\u0001";
        _errors[key] = (value, LineOf(c));
        // decorated by MoonSharp with the calling position; the marker is found anywhere in the message
        return new ScriptRuntimeException(key);
    }

    /// <summary>luaPushError + luaError: raises {err="ERR msg"}.</summary>
    internal ScriptRuntimeException RaiseErr(ScriptExecutionContext? c, string msg) => Raise(c, ErrTable(PushErrorBuff(msg)));

    /// <summary>Redis' luaPushErrorBuff: "-CODE msg" or "msg" (=> "ERR msg").</summary>
    public static string PushErrorBuff(string s)
    {
        string code, msg;
        if (s.StartsWith('-'))
        {
            int sp = s.IndexOf(' ');
            if (sp < 0) { msg = s[1..]; code = "ERR"; }
            else { code = s[1..sp]; msg = s[(sp + 1)..]; }
        }
        else { msg = s; code = "ERR"; }
        msg = msg.Trim('\r', '\n');
        return code + " " + msg;
    }

    internal DynValue ErrTable(string err)
    {
        var t = new Table(Lua);
        t["err"] = err;
        return DynValue.NewTable(t);
    }

    private DynValue TranslateError(DynValue e)
    {
        if (e.Type != DataType.String) return e;
        var m = MarkerRx.Match(e.String);
        if (m.Success && _errors.TryGetValue(m.Value, out var v)) return v.Value;
        return DynValue.NewString(NormalizeMessage(e.String));
    }

    private DynValue FixPcallResult(ScriptExecutionContext c, CallbackArguments a)
    {
        var vals = new DynValue[a.Count];
        for (int i = 0; i < a.Count; i++) vals[i] = a[i];
        if (vals.Length >= 2 && vals[0].Type == DataType.Boolean && !vals[0].Boolean) vals[1] = TranslateError(vals[1]);
        return DynValue.NewTuple(vals);
    }

    /// <summary>Converts an exception that escaped the script into Redis' (err_info.msg, line).</summary>
    private LuaRunException ToRunException(InterpreterException ex)
    {
        string text = ex.DoNotDecorateMessage ? ex.Message : (ex.DecoratedMessage ?? ex.Message);
        int line = 0;
        string msg;
        var dm = DecorationRx.Match(text);
        int decoLine = dm.Success ? int.Parse(dm.Groups["line"].Value, CultureInfo.InvariantCulture) : 0;
        var m = MarkerRx.Match(text);
        if (m.Success && _errors.TryGetValue(m.Value, out var v))
        {
            line = decoLine > 0 ? decoLine : v.Line;
            if (v.Value.Type == DataType.Table)
            {
                var err = v.Value.Table.RawGet("err");
                msg = err != null && err.Type is DataType.String or DataType.Number ? err.CastToString() : "ERR unknown error";
            }
            else msg = "ERR " + ToLuaString(v.Value);
        }
        else
        {
            var norm = NormalizeMessage(text);
            var pm = PositionRx.Match(norm);
            if (pm.Success) line = int.Parse(pm.Groups["line"].Value, CultureInfo.InvariantCulture);
            msg = "ERR " + norm;
        }
        if (line <= 0)
        {
            try
            {
                var w = ex.CallStack?.FirstOrDefault(x => x.Location != null && !x.Location.IsClrLocation && x.Location.FromLine > 0);
                if (w != null) line = w.Location.FromLine;
            }
            catch { }
        }
        if (line <= 0) line = 1;
        return new LuaRunException(msg, line);
    }

    internal static string ToLuaString(DynValue v) => v.Type switch
    {
        DataType.Nil or DataType.Void => "nil",
        DataType.Boolean => v.Boolean ? "true" : "false",
        DataType.Number => LuaNumbers.FormatLua(v.Number),
        DataType.String => v.String,
        _ => v.ToPrintString(),
    };

    // ------------------------------------------------------------------ basics

    private void SetupBasics()
    {
        Globals["error"] = Cb((c, a) =>
        {
            var v = a.Count > 0 ? a[0] : DynValue.Nil;
            int level = a.Count > 1 && a[1].Type == DataType.Number ? (int)a[1].Number : 1;
            if (v.Type is DataType.String or DataType.Number)
            {
                var msg = v.Type == DataType.Number ? LuaNumbers.FormatLua(v.Number) : v.String;
                // level > 0: MoonSharp decorates the message with the calling position ("chunk:(line,col): msg"),
                // which NormalizeMessage turns into Lua's "chunk:line: msg".
                throw new ScriptRuntimeException(msg) { DoNotDecorateMessage = level <= 0 };
            }
            throw Raise(c, v);
        }, "error");

        Globals["tonumber"] = Cb((c, a) =>
        {
            var v = a.Count > 0 ? a[0] : DynValue.Nil;
            if (a.Count > 1 && !a[1].IsNil())
            {
                int b = (int)a[1].Number;
                if (b < 2 || b > 36) throw new ScriptRuntimeException("bad argument #2 to 'tonumber' (base out of range)");
                var s = v.CastToString()?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(s)) return DynValue.Nil;
                bool neg = s.StartsWith('-');
                if (neg) s = s[1..];
                if (s.Length == 0) return DynValue.Nil;
                double acc = 0;
                foreach (var ch in s)
                {
                    int d = ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'a' && ch <= 'z' ? ch - 'a' + 10 : 99;
                    if (d >= b) return DynValue.Nil;
                    acc = acc * b + d;
                }
                return DynValue.NewNumber(neg ? -acc : acc);
            }
            if (v.Type == DataType.Number) return v;
            if (v.Type != DataType.String) return DynValue.Nil;
            return LuaNumbers.TryParseLua(v.String, out var n) ? DynValue.NewNumber(n) : DynValue.Nil;
        }, "tonumber");

        Globals["loadstring"] = Cb((c, a) =>
        {
            var code = a.Count > 0 && a[0].Type is DataType.String or DataType.Number ? a[0].CastToString() : throw new ScriptRuntimeException("bad argument #1 to 'loadstring' (string expected)");
            var name = a.Count > 1 && a[1].Type == DataType.String ? a[1].String : "[string \"" + FirstLine(code) + "\"]";
            if (name.StartsWith('=') || name.StartsWith('@')) name = name[1..];
            try { return Lua.LoadString(code, Env, name); }
            catch (SyntaxErrorException ex) { return DynValue.NewTuple(DynValue.Nil, DynValue.NewString(NormalizeMessage(ex.DecoratedMessage ?? ex.Message))); }
        }, "loadstring");

        // binary-safe string helpers (MoonSharp strings are UTF-16; DummyRedis uses one char per byte)
        var str = Globals.Get("string").Table;
        str["char"] = Cb((c, a) =>
        {
            var chars = new char[a.Count];
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Type != DataType.Number && a[i].CastToNumber() == null) throw ScriptRuntimeException.BadArgument(i, "char", "number expected");
                var n = (long)(a[i].CastToNumber() ?? 0);
                if (n < 0 || n > 255) throw new ScriptRuntimeException($"bad argument #{i + 1} to 'char' (invalid value)");
                chars[i] = (char)n;
            }
            return DynValue.NewString(new string(chars));
        }, "char");
        str["byte"] = Cb((c, a) =>
        {
            var s = a.Count > 0 ? a[0].CastToString() : null;
            if (s == null) throw new ScriptRuntimeException("bad argument #1 to 'byte' (string expected, got no value)");
            long i = a.Count > 1 && !a[1].IsNil() ? (long)(a[1].CastToNumber() ?? 1) : 1;
            long j = a.Count > 2 && !a[2].IsNil() ? (long)(a[2].CastToNumber() ?? i) : i;
            if (i < 0) i = s.Length + i + 1;
            if (j < 0) j = s.Length + j + 1;
            if (i < 1) i = 1;
            if (j > s.Length) j = s.Length;
            var res = new List<DynValue>();
            for (long k = i; k <= j; k++) res.Add(DynValue.NewNumber(s[(int)k - 1] & 0xFF));
            return res.Count == 0 ? DynValue.Void : res.Count == 1 ? res[0] : DynValue.NewTuple(res.ToArray());
        }, "byte");
        str["upper"] = Cb((c, a) => DynValue.NewString(AsciiCase(CheckString(a, 0, "upper"), true)), "upper");
        str["lower"] = Cb((c, a) => DynValue.NewString(AsciiCase(CheckString(a, 0, "lower"), false)), "lower");
    }

    private static string FirstLine(string s)
    {
        var nl = s.IndexOf('\n');
        var l = nl >= 0 ? s[..nl] + "..." : s;
        return l.Length > 60 ? l[..57] + "..." : l;
    }

    internal static string CheckString(CallbackArguments a, int i, string fn)
    {
        var v = i < a.Count ? a[i] : DynValue.Nil;
        if (v.Type == DataType.String) return v.String;
        if (v.Type == DataType.Number) return LuaNumbers.FormatLua(v.Number);
        throw new ScriptRuntimeException($"bad argument #{i + 1} to '{fn}' (string expected, got {(v.IsNil() && i >= a.Count ? "no value" : v.Type.ToLuaTypeString())})");
    }

    private static string AsciiCase(string s, bool upper)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (upper && ch >= 'a' && ch <= 'z') chars[i] = (char)(ch - 32);
            else if (!upper && ch >= 'A' && ch <= 'Z') chars[i] = (char)(ch + 32);
        }
        return new string(chars);
    }

    // ------------------------------------------------------------------ redis API

    private Table CreateRedisTable()
    {
        var t = new Table(Lua);
        t["call"] = Cb((c, a) => RedisCall(c, a, raise: true), "call");
        t["pcall"] = Cb((c, a) => RedisCall(c, a, raise: false), "pcall");
        t["error_reply"] = Cb((c, a) =>
        {
            if (a.Count != 1 || a[0].Type != DataType.String) throw RaiseErr(c, "wrong number or type of arguments");
            var s = a[0].String;
            return ErrTable(PushErrorBuff(s.StartsWith('-') ? s : "-" + s));
        }, "error_reply");
        t["status_reply"] = Cb((c, a) =>
        {
            if (a.Count != 1 || a[0].Type != DataType.String) throw RaiseErr(c, "wrong number or type of arguments");
            var r = new Table(Lua);
            r["ok"] = a[0].String;
            return DynValue.NewTable(r);
        }, "status_reply");
        t["sha1hex"] = Cb((c, a) =>
        {
            if (a.Count != 1) throw RaiseErr(c, "wrong number of arguments");
            var s = a[0].Type is DataType.String or DataType.Number ? a[0].CastToString() : "";
            return DynValue.NewString(Sha1Hex(s));
        }, "sha1hex");
        t["LOG_DEBUG"] = 0;
        t["LOG_VERBOSE"] = 1;
        t["LOG_NOTICE"] = 2;
        t["LOG_WARNING"] = 3;
        t["log"] = Cb((c, a) =>
        {
            if (a.Count < 2) throw RaiseErr(c, "redis.log() requires two arguments or more.");
            if (a[0].Type != DataType.Number && a[0].CastToNumber() == null) throw RaiseErr(c, "First argument must be a number (log level).");
            var level = (int)(a[0].CastToNumber() ?? -1);
            if (level < 0 || level > 3) throw RaiseErr(c, "Invalid debug level.");
            var parts = new List<string>();
            for (int i = 1; i < a.Count; i++)
                if (a[i].Type is DataType.String or DataType.Number) parts.Add(a[i].CastToString());
            State.Server.Log(level switch { 0 => "debug", 1 => "verbose", 2 => "notice", _ => "warning" }, string.Join(" ", parts));
            return DynValue.Nil;
        }, "log");
        t["setresp"] = Cb((c, a) =>
        {
            if (a.Count != 1) throw RaiseErr(c, "redis.setresp() requires one argument.");
            var n = a[0].CastToNumber() ?? 0;
            if (n != 2 && n != 3) throw RaiseErr(c, "RESP version must be 2 or 3.");
            if (Run != null) Run.Resp = (int)n;
            return DynValue.Nil;
        }, "setresp");
        t["REPL_NONE"] = 0;
        t["REPL_AOF"] = 1;
        t["REPL_SLAVE"] = 2;
        t["REPL_REPLICA"] = 2;
        t["REPL_ALL"] = 3;
        t["set_repl"] = Cb((c, a) =>
        {
            if (Run == null || Registrations != null) throw RaiseErr(c, "redis.set_repl can only be called inside a script invocation");
            if (a.Count != 1) throw RaiseErr(c, "redis.set_repl() requires one argument.");
            var n = (long)(a[0].CastToNumber() ?? -1);
            if ((n & ~3L) != 0) throw RaiseErr(c, "Invalid replication flags. Use REPL_AOF, REPL_REPLICA, REPL_ALL or REPL_NONE.");
            return DynValue.Nil;
        }, "set_repl");
        t["replicate_commands"] = Cb((c, a) => DynValue.True, "replicate_commands");
        t["breakpoint"] = Cb((c, a) => DynValue.False, "breakpoint");
        t["debug"] = Cb((c, a) => DynValue.Nil, "debug");
        t["acl_check_cmd"] = Cb(AclCheckCmd, "acl_check_cmd");
        t["REDIS_VERSION"] = RedisServer.RedisVersion;
        t["REDIS_VERSION_NUM"] = (double)VersionNum(RedisServer.RedisVersion);
        if (Kind == LuaEngineKind.Function) t["register_function"] = Cb(RegisterFunction, "register_function");
        return t;
    }

    public static long VersionNum(string v)
    {
        var p = v.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).Concat([0, 0, 0]).ToArray();
        return (p[0] << 16) | (p[1] << 8) | p[2];
    }

    public static string Sha1Hex(string binary) => Convert.ToHexString(SHA1.HashData(RStr.ToBytes(binary))).ToLowerInvariant();

    /// <summary>Converts redis.call arguments (strings or numbers) to Redis arguments; null on invalid type.</summary>
    private static List<string>? ArgsToRedis(CallbackArguments a)
    {
        var args = new List<string>(a.Count);
        for (int i = 0; i < a.Count; i++)
        {
            var v = a[i];
            if (v.Type == DataType.String) args.Add(v.String);
            else if (v.Type == DataType.Number) args.Add(LuaNumbers.FormatArg(v.Number));
            else return null;
        }
        return args;
    }

    private DynValue RedisCall(ScriptExecutionContext c, CallbackArguments a, bool raise)
    {
        var run = Run;
        if (run == null || run.ScriptClient == null)
            throw new ScriptRuntimeException($"attempt to call field '{(raise ? "call" : "pcall")}' (a nil value)");
        var server = State.Server;

        DynValue Fail(string errWithCode) => raise ? throw Raise(c, ErrTable(errWithCode)) : ErrTable(errWithCode);

        if (a.Count == 0) return Fail(PushErrorBuff("Please specify at least one argument for this redis lib call"));
        var args = ArgsToRedis(a);
        if (args == null) return Fail(PushErrorBuff("Lua redis lib command arguments must be strings or integers"));

        var cmd = server.Resolve(args, out var resolveErr);
        if (cmd == null)
        {
            bool unknown = resolveErr != null && (resolveErr.StartsWith("ERR unknown command") || resolveErr.StartsWith("ERR unknown subcommand"));
            return Fail(PushErrorBuff(unknown ? "Unknown Redis command called from script" : "Wrong number of args calling Redis command from script"));
        }
        if (cmd.HasFlag("noscript")) return Fail(PushErrorBuff("This Redis command is not allowed from script"));
        bool isWrite = cmd.IsWrite || cmd.HasFlag("may_replicate");
        if (run.ReadOnly && isWrite) return Fail(PushErrorBuff("Write commands are not allowed from read-only scripts."));

        if (cmd.IsWrite)
        {
            run.WriteDirty = true;
            if (!run.MultiEmitted)
            {
                run.MultiEmitted = true;
                server.Propagate(run.ScriptClient.DbIndex, ["MULTI"]);
            }
        }
        run.ScriptClient.Protocol = run.Resp;
        var reply = server.Execute(run.ScriptClient, args, inScript: true);
        if (reply is ErrorReply e)
        {
            // ACL denials are checked by the core pipeline (server.AclCheck); Redis words them differently in scripts
            if (e.Message.StartsWith("NOPERM ")) return Fail(PushErrorBuff("ACL failure in script: " + e.Message["NOPERM ".Length..]));
            return Fail(PushErrorBuff("-" + e.Message));
        }
        return ReplyToLua(reply, run.Resp);
    }

    private DynValue AclCheckCmd(ScriptExecutionContext c, CallbackArguments a)
    {
        var run = Run;
        if (a.Count == 0) throw RaiseErr(c, "Please specify at least one argument for this redis lib call");
        var args = ArgsToRedis(a) ?? throw RaiseErr(c, "Lua redis lib command arguments must be strings or integers");
        var cmd = State.Server.Resolve(args, out var err);
        if (cmd == null && err != null && (err.StartsWith("ERR unknown command") || err.StartsWith("ERR unknown subcommand")))
            throw RaiseErr(c, "Invalid command passed to redis.acl_check_cmd()");
        cmd ??= State.Server.Commands.FindFull(args.Count > 1 ? args[0] + "|" + args[1] : args[0]) ?? State.Server.Commands.Find(args[0]);
        if (cmd == null) throw RaiseErr(c, "Invalid command passed to redis.acl_check_cmd()");
        var check = State.Server.AclCheck;
        var client = run?.ScriptClient ?? run?.Caller;
        if (check == null || client == null) return DynValue.True;
        var res = check(client, cmd, args);
        return DynValue.NewBoolean(res == null || res.StartsWith("BUSY "));
    }

    // ------------------------------------------------------------------ functions API

    private static readonly Regex NameRx = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);
    public static bool IsValidName(string s) => NameRx.IsMatch(s);

    private DynValue RegisterFunction(ScriptExecutionContext c, CallbackArguments a)
    {
        if (Registrations == null) throw new ScriptRuntimeException("attempt to call field 'register_function' (a nil value)");
        string? name = null;
        DynValue? callback = null;
        string? desc = null;
        var flags = ScriptFlags.None;
        if (a.Count == 1 && a[0].Type == DataType.Table)
        {
            foreach (var pair in a[0].Table.Pairs)
            {
                if (pair.Key.Type != DataType.String) throw RaiseErr(c, "named argument key given to redis.register_function is not a string");
                switch (pair.Key.String)
                {
                    case "function_name":
                        if (pair.Value.Type != DataType.String) throw RaiseErr(c, "function_name argument given to redis.register_function must be a string");
                        name = pair.Value.String;
                        break;
                    case "description":
                        if (pair.Value.Type != DataType.String) throw RaiseErr(c, "description argument given to redis.register_function must be a string");
                        desc = pair.Value.String;
                        break;
                    case "callback":
                        if (pair.Value.Type is not (DataType.Function or DataType.ClrFunction)) throw RaiseErr(c, "callback argument given to redis.register_function must be a function");
                        callback = pair.Value;
                        break;
                    case "flags":
                        if (pair.Value.Type != DataType.Table) throw RaiseErr(c, "flags argument to redis.register_function must be a table representing function flags");
                        foreach (var fp in pair.Value.Table.Pairs)
                        {
                            var f = fp.Value.Type == DataType.String ? ScriptFlagNames.Parse(fp.Value.String) : null;
                            if (f == null) throw RaiseErr(c, "unknown flag given");
                            flags |= f.Value;
                        }
                        break;
                    default:
                        throw RaiseErr(c, "unknown argument given to redis.register_function");
                }
            }
            if (name == null) throw RaiseErr(c, "redis.register_function must get a function name argument");
            if (callback == null) throw RaiseErr(c, "redis.register_function must get a callback argument");
        }
        else if (a.Count == 2)
        {
            if (a[0].Type != DataType.String) throw RaiseErr(c, "first argument to redis.register_function must be a string");
            if (a[1].Type is not (DataType.Function or DataType.ClrFunction)) throw RaiseErr(c, "second argument to redis.register_function must be a function");
            name = a[0].String;
            callback = a[1];
        }
        else throw RaiseErr(c, "wrong number of arguments to redis.register_function");

        if (!IsValidName(name)) throw RaiseErr(c, "Function names can only contain letters, numbers, or underscores(_) and must be at least one character long");
        if (Registrations.Any(f => f.Name == name)) throw RaiseErr(c, "Function already exists in the library");
        Registrations.Add(new LuaFunction { Name = name, Callback = callback, Description = desc, Flags = flags });
        return DynValue.Nil;
    }

    // ------------------------------------------------------------------ compile & run

    /// <summary>Compiles code in the sandbox (chunk name user_script / user_function).</summary>
    public DynValue Compile(string code)
    {
        try { return Lua.LoadString(code, Env, Chunk); }
        catch (SyntaxErrorException ex) { throw new LuaCompileException(NormalizeMessage(ex.DecoratedMessage ?? ex.Message)); }
    }

    /// <summary>Runs library code with redis.register_function enabled. Returns the registered functions.</summary>
    public List<LuaFunction> LoadLibrary(DynValue chunk)
    {
        Registrations = new List<LuaFunction>();
        try
        {
            var run = new ScriptRun { Server = State.Server, Name = "", Chunk = Chunk, LoadTimeoutMs = FunctionLoadTimeoutMs };
            Execute(run, chunk, []);
            return Registrations;
        }
        finally { Registrations = null; }
    }

    /// <summary>
    /// Executes a Lua function as a coroutine that auto-yields every few instructions, so long scripts can turn the
    /// server "busy" (other clients get BUSY and may SCRIPT KILL). Throws <see cref="LuaRunException"/> on error.
    /// </summary>
    public DynValue Execute(ScriptRun run, DynValue fn, DynValue[] args)
    {
        var prevRun = Run;
        Run = run;
        bool top = run.Caller != null;
        if (top) State.Running = run;
        try
        {
            var co = Lua.CreateCoroutine(fn).Coroutine;
            co.AutoYieldCounter = AutoYieldInstructions;
            DynValue res;
            try
            {
                res = co.Resume(args);
                while (co.State == CoroutineState.ForceSuspended)
                {
                    CheckInterrupt(run, co);
                    res = co.Resume();
                }
            }
            catch (InterpreterException ex)
            {
                throw ToRunException(ex);
            }
            catch (Exception ex) when (ex is not LuaRunException)
            {
                // MoonSharp signals Lua stack exhaustion (deep recursion) with a CLR IndexOutOfRangeException
                int line = CurrentLine(co);
                var what = ex is IndexOutOfRangeException or InsufficientExecutionStackException ? "stack overflow" : ex.Message;
                throw new LuaRunException($"ERR {run.Chunk}:{line}: {what}", line);
            }
            if (co.State != CoroutineState.Dead)
                throw new LuaRunException("ERR attempt to yield across a C-call boundary", CurrentLine(co));
            if (res.Type == DataType.Tuple) res = res.Tuple.Length > 0 ? res.Tuple[0] : DynValue.Nil;
            return res;
        }
        finally
        {
            Run = prevRun;
            if (top)
            {
                State.Running = null;
                State.LeaveBusy();
            }
            _errors.Clear();
        }
    }

    private static int CurrentLine(Coroutine co)
    {
        try
        {
            var w = co.GetStackTrace(0)?.FirstOrDefault(x => x.Location != null && !x.Location.IsClrLocation && x.Location.FromLine > 0);
            return w?.Location.FromLine ?? 1;
        }
        catch { return 1; }
    }

    private void CheckInterrupt(ScriptRun run, Coroutine co)
    {
        long elapsed = run.Watch.ElapsedMilliseconds;
        if (run.LoadTimeoutMs > 0 && elapsed > run.LoadTimeoutMs)
            throw new LuaRunException("ERR FUNCTION LOAD timeout", CurrentLine(co));
        if (run.Caller == null) return;
        var server = State.Server;
        if (!run.Busy && elapsed >= server.Config.GetLong("busy-reply-threshold"))
        {
            run.Busy = true;
            State.EnterBusy();
            server.Log("warning", $"Slow script detected: still in execution after {elapsed} milliseconds. You can try killing the script using the {(run.IsEval ? "SCRIPT KILL" : "FUNCTION KILL")} command. Script name is: {run.Name}.");
        }
        if (run.Busy && elapsed - run.LastYieldWaitMs >= 20 && Monitor.IsEntered(server.Lock))
        {
            // let other clients run (they get BUSY, or execute SCRIPT KILL / FUNCTION KILL)
            Monitor.Wait(server.Lock, 1);
            run.LastYieldWaitMs = run.Watch.ElapsedMilliseconds;
        }
        if (run.Killed)
        {
            server.Log("notice", "Lua script killed by user with SCRIPT KILL.");
            throw new LuaRunException("ERR Script killed by user with SCRIPT KILL...", CurrentLine(co));
        }
    }

    /// <summary>Runs a script/function for a client and converts the result (or error) into a reply.</summary>
    public Reply ExecuteForReply(ScriptRun run, DynValue fn, DynValue[] args)
    {
        try
        {
            var res = Execute(run, fn, args);
            return LuaToReply(res, run.Resp, 0);
        }
        catch (LuaRunException ex)
        {
            return R.Err($"{ex.Message} script: {run.Name}, on @{run.Chunk}:{ex.Line}.");
        }
        finally
        {
            if (run.MultiEmitted) State.Server.Propagate(run.ScriptClient?.DbIndex ?? 0, ["EXEC"]);
        }
    }

    public DynValue StringTable(IEnumerable<string> items)
    {
        var t = new Table(Lua);
        int i = 1;
        foreach (var s in items) t.Set(i++, DynValue.NewString(s));
        return DynValue.NewTable(t);
    }

    // ------------------------------------------------------------------ conversions

    /// <summary>Redis reply -> Lua value, following the RESP2/RESP3 rules of redis.setresp().</summary>
    public DynValue ReplyToLua(Reply r, int resp)
    {
        bool r3 = resp >= 3;
        switch (r)
        {
            case SimpleReply s:
            {
                var t = new Table(Lua);
                t["ok"] = s.Value;
                return DynValue.NewTable(t);
            }
            case ErrorReply e:
                return ErrTable(PushErrorBuff("-" + e.Message));
            case IntReply i:
                return DynValue.NewNumber(i.Value);
            case BulkReply b:
                return b.Value == null ? (r3 ? DynValue.Nil : DynValue.False) : DynValue.NewString(b.Value);
            case ArrayReply a:
                return a.Items == null ? (r3 ? DynValue.Nil : DynValue.False) : ArrayToLua(a.Items, resp);
            case PushReply p:
                return ArrayToLua(p.Items, resp);
            case MapReply m:
            {
                if (!r3)
                    return ArrayToLua(m.Items.SelectMany(kv => new[] { kv.Key, kv.Value }).ToList(), resp);
                var inner = new Table(Lua);
                foreach (var kv in m.Items)
                {
                    var k = ReplyToLua(kv.Key, resp);
                    if (k.IsNil()) continue;
                    inner.Set(k, ReplyToLua(kv.Value, resp));
                }
                var t = new Table(Lua);
                t["map"] = inner;
                return DynValue.NewTable(t);
            }
            case SetReply st:
            {
                if (!r3) return ArrayToLua(st.Items, resp);
                var inner = new Table(Lua);
                foreach (var item in st.Items)
                {
                    var k = ReplyToLua(item, resp);
                    if (!k.IsNil()) inner.Set(k, DynValue.True);
                }
                var t = new Table(Lua);
                t["set"] = inner;
                return DynValue.NewTable(t);
            }
            case DoubleReply d:
            {
                if (!r3) return DynValue.NewString(RStr.FormatDouble(d.Value));
                var t = new Table(Lua);
                t["double"] = d.Value;
                return DynValue.NewTable(t);
            }
            case BoolReply bo:
                return r3 ? DynValue.NewBoolean(bo.Value) : DynValue.NewNumber(bo.Value ? 1 : 0);
            case NullReply:
                return r3 ? DynValue.Nil : DynValue.False;
            case VerbatimReply v:
            {
                if (!r3) return DynValue.NewString(v.Text);
                var inner = new Table(Lua);
                inner["format"] = v.Format;
                inner["string"] = v.Text;
                var t = new Table(Lua);
                t["verbatim_string"] = inner;
                return DynValue.NewTable(t);
            }
            case BigNumberReply bn:
            {
                if (!r3) return DynValue.NewString(bn.Value);
                var t = new Table(Lua);
                t["big_number"] = bn.Value;
                return DynValue.NewTable(t);
            }
            default:
                return DynValue.Nil;
        }
    }

    private DynValue ArrayToLua(IReadOnlyList<Reply> items, int resp)
    {
        var t = new Table(Lua);
        for (int i = 0; i < items.Count; i++) t.Set(i + 1, ReplyToLua(items[i], resp));
        return DynValue.NewTable(t);
    }

    /// <summary>Lua value -> Redis reply (luaReplyToRedisReply). <paramref name="resp"/> is the script's redis.setresp() value.</summary>
    public Reply LuaToReply(DynValue v, int resp, int depth)
    {
        if (depth > 1000) return R.Err("ERR reached lua stack limit");
        switch (v.Type)
        {
            case DataType.String:
                return new BulkReply(v.String);
            case DataType.Boolean:
                if (resp == 2) return v.Boolean ? R.One : R.Nil;
                return R.Bool(v.Boolean);
            case DataType.Number:
                return R.Int(LuaNumbers.ToLong(v.Number));
            case DataType.Tuple:
                return LuaToReply(v.Tuple.Length > 0 ? v.Tuple[0] : DynValue.Nil, resp, depth);
            case DataType.Table:
            {
                var t = v.Table;
                var err = t.RawGet("err");
                if (err != null && err.Type == DataType.String) return R.Err(err.String);
                var ok = t.RawGet("ok");
                if (ok != null && ok.Type == DataType.String) return R.Simple(ok.String.Replace('\r', ' ').Replace('\n', ' '));
                var dbl = t.RawGet("double");
                if (dbl != null && dbl.Type == DataType.Number) return R.Dbl(dbl.Number);
                var big = t.RawGet("big_number");
                if (big != null && big.Type == DataType.String) return new BigNumberReply(big.String.Replace('\r', ' ').Replace('\n', ' '));
                var verb = t.RawGet("verbatim_string");
                if (verb != null && verb.Type == DataType.Table)
                {
                    var fmt = verb.Table.RawGet("format");
                    var str = verb.Table.RawGet("string");
                    if (fmt != null && fmt.Type == DataType.String && str != null && str.Type == DataType.String)
                        return R.Verbatim(str.String, fmt.String);
                }
                var map = t.RawGet("map");
                if (map != null && map.Type == DataType.Table)
                {
                    var items = new List<KeyValuePair<Reply, Reply>>();
                    foreach (var p in map.Table.Pairs)
                        items.Add(new(LuaToReply(p.Key, resp, depth + 1), LuaToReply(p.Value, resp, depth + 1)));
                    return R.Map(items);
                }
                var set = t.RawGet("set");
                if (set != null && set.Type == DataType.Table)
                    return R.Set(set.Table.Pairs.Select(p => LuaToReply(p.Key, resp, depth + 1)).ToList());
                var arr = new List<Reply>();
                for (int j = 1; ; j++)
                {
                    var e = t.RawGet(j);
                    if (e == null || e.IsNil()) break;
                    arr.Add(LuaToReply(e, resp, depth + 1));
                }
                return R.Arr(arr);
            }
            default:
                return R.Nil;
        }
    }
}

/// <summary>Number formatting / parsing compatible with Lua 5.1 / Redis.</summary>
public static class LuaNumbers
{
    /// <summary>Lua 5.1 tostring(number): "%.14g".</summary>
    public static string FormatLua(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e14) return ((long)d).ToString(CultureInfo.InvariantCulture);
        return CFormat(d.ToString("G14", CultureInfo.InvariantCulture));
    }

    /// <summary>Number argument of redis.call (Redis 7.2+: shortest round-trip representation).</summary>
    public static string FormatArg(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e17) return ((long)d).ToString(CultureInfo.InvariantCulture);
        return CFormat(d.ToString("R", CultureInfo.InvariantCulture));
    }

    /// <summary>.NET exponent notation "1E+20" -> C "1e+20".</summary>
    private static string CFormat(string s)
    {
        int e = s.IndexOf('E');
        if (e < 0) return s;
        var mant = s[..e];
        var exp = s[(e + 1)..];
        char sign = '+';
        if (exp.StartsWith('+') || exp.StartsWith('-')) { sign = exp[0]; exp = exp[1..]; }
        exp = exp.TrimStart('0');
        if (exp.Length < 2) exp = exp.PadLeft(2, '0');
        return mant + "e" + sign + exp;
    }

    /// <summary>C (long long) cast of a Lua number.</summary>
    public static long ToLong(double d)
    {
        if (double.IsNaN(d)) return long.MinValue;
        if (d >= 9.2233720368547758E18 || d < -9.2233720368547758E18) return long.MinValue;
        return (long)d;
    }

    /// <summary>lua_str2number: decimal (strtod) or hex integer, surrounded by optional whitespace.</summary>
    public static bool TryParseLua(string s, out double value)
    {
        value = 0;
        var t = s.Trim(' ', '\t', '\n', '\r', '\f', '\v');
        if (t.Length == 0) return false;
        var body = t;
        bool neg = false;
        if (body.StartsWith('-') || body.StartsWith('+')) { neg = body[0] == '-'; body = body[1..]; }
        if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = body[2..];
            if (hex.Length == 0 || !hex.All(Uri.IsHexDigit)) return false;
            double acc = 0;
            foreach (var ch in hex) acc = acc * 16 + Convert.ToInt32(ch.ToString(), 16);
            value = neg ? -acc : acc;
            return true;
        }
        if (body.Length == 0 || !(char.IsAsciiDigit(body[0]) || body[0] == '.')) return false;
        foreach (var ch in body)
            if (!(char.IsAsciiDigit(ch) || ch is '.' or 'e' or 'E' or '+' or '-')) return false;
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        return true;
    }
}
