using System.Globalization;
using System.Text;
using DummyRedis.Server;

namespace DummyRedis.Scripting;

/// <summary>
/// Redis Functions libraries. Public API used by FUNCTION commands and by persistence (RDB_OPCODE_FUNCTION2 stores
/// each library's source code):
/// <list type="bullet">
/// <item><see cref="GetLibraries"/> — (name, full source code incl. "#!lua name=..." line) for every library.</item>
/// <item><see cref="LoadLibrary"/> — creates a library from source (like FUNCTION LOAD [REPLACE]); throws RedisException.</item>
/// <item><see cref="Delete"/>, <see cref="Flush"/>, <see cref="Dump"/>, <see cref="Restore"/>.</item>
/// </list>
/// Call these while holding <see cref="RedisServer.Lock"/> (or before the server starts accepting clients).
/// </summary>
public static class FunctionRegistry
{
    public static IReadOnlyList<(string Name, string Code)> GetLibraries(RedisServer server)
        => ScriptingState.Get(server).Libraries.Select(l => (l.Name, l.Code)).ToList();

    /// <summary>Loads (or with <paramref name="replace"/> replaces) a library. Returns the library name.</summary>
    public static string LoadLibrary(RedisServer server, string code, bool replace = false)
    {
        var state = ScriptingState.Get(server);
        var (name, body) = ParseMetadata(code);
        if (state.FindLibrary(name) != null && !replace) throw new RedisException($"ERR Library '{name}' already exists");
        var lib = Build(state, name, code, body);
        Commit(state, [lib], replace, quoteLibName: true);
        return lib.Name;
    }

    public static bool Delete(RedisServer server, string name)
    {
        var state = ScriptingState.Get(server);
        var lib = state.FindLibrary(name);
        if (lib == null) return false;
        state.RemoveLibrary(lib);
        return true;
    }

    public static void Flush(RedisServer server) => ScriptingState.Get(server).FlushFunctions();

    /// <summary>Parses "#!lua name=libname". Returns the name and the code to compile (shebang removed, newline kept).</summary>
    private static (string Name, string Body) ParseMetadata(string code)
    {
        if (!code.StartsWith("#!")) throw new RedisException("ERR Missing library metadata");
        int nl = code.IndexOf('\n');
        var shebang = nl < 0 ? code : code[..nl];
        var parts = shebang.Split([' ', '\t', '\r', '\v', '\f'], StringSplitOptions.RemoveEmptyEntries);
        var engine = parts[0][2..];
        string? name = null;
        foreach (var part in parts.Skip(1))
        {
            if (part.StartsWith("name=", StringComparison.OrdinalIgnoreCase)) name = part[5..];
            else throw new RedisException($"ERR Invalid metadata value given: {part}");
        }
        if (name == null) throw new RedisException("ERR Library name was not given");
        if (!engine.Equals("lua", StringComparison.OrdinalIgnoreCase)) throw new RedisException($"ERR Engine '{engine}' not found");
        if (!LuaEngine.IsValidName(name))
            throw new RedisException("ERR Library names can only contain letters, numbers, or underscores(_) and must be at least one character long");
        return (name, nl < 0 ? "" : code[nl..]);
    }

    /// <summary>Compiles and runs the library code in a fresh Lua VM, collecting redis.register_function calls.</summary>
    private static FunctionLibrary Build(ScriptingState state, string name, string code, string body)
    {
        var lua = new LuaEngine(state, LuaEngineKind.Function);
        MoonSharp.Interpreter.DynValue chunk;
        try { chunk = lua.Compile(body); }
        catch (LuaCompileException ex) { throw new RedisException("ERR Error compiling function: " + ex.Message); }
        List<LuaFunction> funcs;
        try { funcs = lua.LoadLibrary(chunk); }
        catch (LuaRunException ex) { throw new RedisException("ERR Error registering functions: " + ex.Message); }
        if (funcs.Count == 0) throw new RedisException("ERR No functions registered");
        var lib = new FunctionLibrary { Name = name, Code = code, Engine = lua };
        foreach (var f in funcs) { f.Library = lib; lib.Functions.Add(f); }
        return lib;
    }

    /// <summary>Adds libraries; existing libraries with the same name are replaced when <paramref name="replace"/>.</summary>
    private static void Commit(ScriptingState state, List<FunctionLibrary> libs, bool replace, bool quoteLibName)
    {
        var replaced = new List<FunctionLibrary>();
        foreach (var lib in libs)
        {
            var old = state.FindLibrary(lib.Name);
            if (old == null) continue;
            if (!replace) throw new RedisException(quoteLibName ? $"ERR Library '{lib.Name}' already exists" : $"ERR Library {lib.Name} already exists");
            replaced.Add(old);
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lib in libs)
            foreach (var f in lib.Functions)
            {
                if (!names.Add(f.Name)) throw new RedisException($"ERR Function {f.Name} already exists");
                if (state.Functions.TryGetValue(f.Name, out var existing) && !replaced.Contains(existing.Library))
                    throw new RedisException($"ERR Function {f.Name} already exists");
            }
        foreach (var old in replaced) state.RemoveLibrary(old);
        foreach (var lib in libs) state.AddLibrary(lib);
    }

    // ---------------------------------------------------------------- DUMP / RESTORE
    // DummyRedis-specific payload: "DRFUNC1\n" + for each library "<length>\n<code>", then "\n<checksum>".

    private const string Magic = "DRFUNC1\n";

    public static string Dump(RedisServer server)
    {
        var sb = new StringBuilder(Magic);
        foreach (var lib in ScriptingState.Get(server).Libraries)
            sb.Append(lib.Code.Length.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(lib.Code);
        var body = sb.ToString();
        return body + "\n" + Checksum(body).ToString(CultureInfo.InvariantCulture);
    }

    private static long Checksum(string s)
    {
        long sum = 0;
        foreach (var ch in s) sum = (sum * 31 + ch) % 1_000_000_007;
        return sum;
    }

    private static List<string>? ParsePayload(string payload)
    {
        if (!payload.StartsWith(Magic)) return null;
        int lastNl = payload.LastIndexOf('\n');
        if (lastNl < Magic.Length - 1) return null;
        var body = payload[..lastNl];
        if (!long.TryParse(payload[(lastNl + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var crc) || crc != Checksum(body)) return null;
        var codes = new List<string>();
        int pos = Magic.Length;
        while (pos < body.Length)
        {
            int nl = body.IndexOf('\n', pos);
            if (nl < 0 || !int.TryParse(body.AsSpan(pos, nl - pos), NumberStyles.None, CultureInfo.InvariantCulture, out var len)) return null;
            pos = nl + 1;
            if (len < 0 || pos + len > body.Length) return null;
            codes.Add(body.Substring(pos, len));
            pos += len;
        }
        return codes;
    }

    /// <summary>FUNCTION RESTORE. policy: FLUSH, APPEND (default) or REPLACE.</summary>
    public static void Restore(RedisServer server, string payload, string policy = "APPEND")
    {
        var p = policy.ToUpperInvariant();
        if (p is not ("FLUSH" or "APPEND" or "REPLACE"))
            throw new RedisException("ERR Wrong restore policy given, value should be either FLUSH, APPEND or REPLACE.");
        var state = ScriptingState.Get(server);
        var codes = ParsePayload(payload) ?? throw new RedisException("ERR payload version or checksum are wrong");
        var libs = new List<FunctionLibrary>();
        foreach (var code in codes)
        {
            var (name, body) = ParseMetadata(code);
            if (libs.Any(l => l.Name == name)) throw new RedisException($"ERR Library {name} already exists");
            libs.Add(Build(state, name, code, body));
        }
        if (p == "FLUSH")
        {
            // validate against an empty set of libraries, then swap
            var oldLibs = state.Libraries.ToList();
            state.FlushFunctions();
            try { Commit(state, libs, replace: false, quoteLibName: false); }
            catch
            {
                state.FlushFunctions();
                foreach (var l in oldLibs) state.AddLibrary(l);
                throw;
            }
        }
        else Commit(state, libs, replace: p == "REPLACE", quoteLibName: false);
    }
}
