using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FakeRedis.Protocol;

namespace FakeRedis.Server;

public delegate Reply CommandHandler(CommandContext ctx);

/// <summary>
/// Marks a static method <c>static Reply X(CommandContext ctx)</c> as a Redis command handler.
/// Discovered by reflection at startup, so adding a command never requires editing a central table.
///
/// Subcommands use "parent|sub" names (e.g. "config|get"). The parent container is created automatically.
/// Arity follows Redis: positive = exact argc (including the command name), negative = minimum.
/// For subcommands, arity counts the parent too (CONFIG GET param =&gt; 3).
/// Flags are Redis command flags separated by spaces: write readonly denyoom admin pubsub noscript blocking
/// loading stale skip_monitor skip_slowlog fast no_auth may_replicate no_mandatory_keys no_multi allow_busy module.
/// FirstKey/LastKey/Step describe key positions (LastKey -1 = last arg). Use KeysMethod for complex cases:
/// a static method <c>static IEnumerable&lt;int&gt; M(IReadOnlyList&lt;string&gt; args)</c> in the same class returning key indexes.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class RedisCommandAttribute(string name, int arity, string flags = "", int firstKey = 0, int lastKey = 0, int step = 0) : Attribute
{
    public string Name { get; } = name;
    public int Arity { get; } = arity;
    public string Flags { get; } = flags;
    public int FirstKey { get; } = firstKey;
    public int LastKey { get; } = lastKey;
    public int Step { get; } = step;
    /// <summary>generic, string, list, set, sorted-set, hash, pubsub, transactions, connection, server, scripting, hyperloglog, cluster, geo, stream, bitmap, module</summary>
    public string Group { get; set; } = "generic";
    public string Summary { get; set; } = "";
    public string Since { get; set; } = "1.0.0";
    public string Complexity { get; set; } = "O(1)";
    /// <summary>Extra ACL categories without '@', space separated (e.g. "keyspace read fast").</summary>
    public string AclCategories { get; set; } = "";
    public string? KeysMethod { get; set; }
}

public sealed class CommandInfo
{
    public required string Name { get; init; }
    public int Arity { get; set; }
    public HashSet<string> Flags { get; set; } = new();
    public int FirstKey { get; set; }
    public int LastKey { get; set; }
    public int Step { get; set; }
    public string Group { get; set; } = "generic";
    public string Summary { get; set; } = "";
    public string Since { get; set; } = "1.0.0";
    public string Complexity { get; set; } = "";
    public HashSet<string> AclCategories { get; set; } = new();
    public CommandHandler? Handler { get; set; }
    public Func<IReadOnlyList<string>, IEnumerable<int>>? KeyExtractor { get; set; }
    public CommandInfo? Parent { get; set; }
    public Dictionary<string, CommandInfo> Subcommands { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"config|get" style name used in errors and stats.</summary>
    public string FullName => Name;
    /// <summary>Name without the parent prefix.</summary>
    public string ShortName => Parent == null ? Name : Name[(Name.IndexOf('|') + 1)..];

    public bool IsWrite => Flags.Contains("write");
    public bool HasFlag(string f) => Flags.Contains(f);

    // stats
    public long Calls, Usec, RejectedCalls, FailedCalls;

    /// <summary>Key argument positions for these args.</summary>
    public List<int> GetKeyPositions(IReadOnlyList<string> args)
    {
        if (KeyExtractor != null)
        {
            try { return KeyExtractor(args).Where(i => i > 0 && i < args.Count).ToList(); }
            catch { return new List<int>(); }
        }
        var res = new List<int>();
        if (FirstKey <= 0) return res;
        int last = LastKey < 0 ? args.Count + LastKey : LastKey;
        int step = Step <= 0 ? 1 : Step;
        for (int i = FirstKey; i <= last && i < args.Count; i += step) res.Add(i);
        return res;
    }

    public List<string> GetKeys(IReadOnlyList<string> args) => GetKeyPositions(args).Select(i => args[i]).ToList();
}

public sealed class CommandTable
{
    private readonly Dictionary<string, CommandInfo> _commands = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, CommandInfo> All => _commands;

    public CommandInfo? Find(string name) => _commands.GetValueOrDefault(name);

    /// <summary>Looks up "cmd" or "cmd|sub".</summary>
    public CommandInfo? FindFull(string fullName)
    {
        int bar = fullName.IndexOf('|');
        if (bar < 0) return Find(fullName);
        var parent = Find(fullName[..bar]);
        return parent?.Subcommands.GetValueOrDefault(fullName[(bar + 1)..]);
    }

    public IEnumerable<CommandInfo> AllIncludingSubcommands()
    {
        foreach (var c in _commands.Values)
        {
            yield return c;
            foreach (var s in c.Subcommands.Values) yield return s;
        }
    }

    public void Register(CommandInfo info)
    {
        int bar = info.Name.IndexOf('|');
        if (bar < 0)
        {
            if (_commands.TryGetValue(info.Name, out var existing) && existing.Subcommands.Count > 0)
            {
                // keep collected subcommands
                foreach (var s in existing.Subcommands) { info.Subcommands[s.Key] = s.Value; s.Value.Parent = info; }
            }
            _commands[info.Name] = info;
            return;
        }
        var parentName = info.Name[..bar];
        if (!_commands.TryGetValue(parentName, out var parent))
        {
            parent = new CommandInfo { Name = parentName, Arity = -2, Group = info.Group, Since = info.Since };
            _commands[parentName] = parent;
        }
        info.Parent = parent;
        parent.Subcommands[info.Name[(bar + 1)..]] = info;
    }

    /// <summary>Registers every [RedisCommand] method found in the given assembly.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only called with the FakeRedis assembly, a TrimmerRootAssembly (FakeRedis.csproj): all its types and methods are kept.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Only called with the FakeRedis assembly, a TrimmerRootAssembly (FakeRedis.csproj): all its types and methods are kept.")]
    [UnconditionalSuppressMessage("Trimming", "IL2065", Justification = "Only called with the FakeRedis assembly, a TrimmerRootAssembly (FakeRedis.csproj): all its types and methods are kept.")]
    public void RegisterAssembly(Assembly asm)
    {
        foreach (var type in asm.GetTypes())
        {
            foreach (var m in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                foreach (var attr in m.GetCustomAttributes<RedisCommandAttribute>())
                {
                    var handler = (CommandHandler)Delegate.CreateDelegate(typeof(CommandHandler), m);
                    Func<IReadOnlyList<string>, IEnumerable<int>>? keys = null;
                    if (attr.KeysMethod != null)
                    {
                        var km = type.GetMethod(attr.KeysMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                 ?? throw new InvalidOperationException($"KeysMethod {attr.KeysMethod} not found on {type}");
                        keys = (Func<IReadOnlyList<string>, IEnumerable<int>>)Delegate.CreateDelegate(typeof(Func<IReadOnlyList<string>, IEnumerable<int>>), km);
                    }
                    Register(new CommandInfo
                    {
                        Name = attr.Name.ToLowerInvariant(),
                        Arity = attr.Arity,
                        Flags = attr.Flags.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
                        FirstKey = attr.FirstKey,
                        LastKey = attr.LastKey,
                        Step = attr.Step,
                        Group = attr.Group,
                        Summary = attr.Summary,
                        Since = attr.Since,
                        Complexity = attr.Complexity,
                        AclCategories = attr.AclCategories.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
                        Handler = handler,
                        KeyExtractor = keys,
                    });
                }
            }
        }
        foreach (var c in AllIncludingSubcommands()) FillAclCategories(c);
    }

    private static readonly (string Prefix, string Category)[] ModuleCategories =
    [
        ("ft.", "search"), ("json.", "json"), ("ts.", "timeseries"), ("bf.", "bloom"), ("cf.", "cuckoo"),
        ("topk.", "topk"), ("cms.", "cms"), ("tdigest.", "tdigest"),
    ];

    private static void FillAclCategories(CommandInfo c)
    {
        var cats = c.AclCategories;
        if (c.HasFlag("write")) cats.Add("write");
        // setImplicitACLCategories: scripting commands are excluded from @read
        if (c.HasFlag("readonly") && !c.HasFlag("write") && c.Group != "scripting") cats.Add("read");
        if (c.HasFlag("admin")) { cats.Add("admin"); cats.Add("dangerous"); }
        if (c.HasFlag("pubsub")) cats.Add("pubsub");
        if (c.HasFlag("fast")) cats.Add("fast"); else cats.Add("slow");
        if (c.HasFlag("blocking")) cats.Add("blocking");
        // Redis 8 module categories, by command prefix
        var root = c.Parent?.Name ?? c.Name;
        foreach (var (prefix, cat) in ModuleCategories)
            if (root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) cats.Add(cat);
        if (c.Handler == null) return; // subcommand containers (CLIENT, XINFO...) are only @slow in Redis
        switch (c.Group)
        {
            case "string": cats.Add("string"); break;
            case "list": cats.Add("list"); break;
            case "set": cats.Add("set"); break;
            case "sorted-set": cats.Add("sortedset"); break;
            case "hash": cats.Add("hash"); break;
            case "stream": cats.Add("stream"); break;
            case "bitmap": cats.Add("bitmap"); break;
            case "hyperloglog": cats.Add("hyperloglog"); break;
            case "geo": cats.Add("geo"); break;
            case "scripting": cats.Add("scripting"); break;
            case "connection": cats.Add("connection"); break;
            case "transactions": cats.Add("transaction"); break;
        }
        if (c.Group is "generic" && (c.FirstKey > 0 || c.KeyExtractor != null) && c.Name is not ("sort" or "sort_ro")) cats.Add("keyspace");
    }
}
