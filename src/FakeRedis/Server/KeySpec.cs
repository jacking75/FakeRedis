using FakeRedis.Protocol;

namespace FakeRedis.Server;

/// <summary>
/// Redis key spec of a command (COMMAND INFO, COMMAND GETKEYSANDFLAGS, ACL key permissions), taken from
/// <see cref="KeySpecTable"/>. Commands missing from the table (newer than the table, modules) use an approximation.
/// </summary>
public sealed class KeySpec
{
    public required string[] Flags { get; init; }
    public required string BeginType { get; init; }   // index | keyword | unknown
    public required string[] Begin { get; init; }      // index: [pos]; keyword: [keyword, startfrom]
    public required string FindType { get; init; }    // range | keynum | unknown
    public required int[] Find { get; init; }          // range: [lastkey, keystep, limit]; keynum: [keynumidx, firstkey, keystep]
    public string Notes { get; init; } = "";

    private static readonly Dictionary<string, List<KeySpec>> Table = Load();

    private static Dictionary<string, List<KeySpec>> Load()
    {
        var t = new Dictionary<string, List<KeySpec>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in KeySpecTable.Data.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var col = line.TrimEnd('\r').Split('\t');
            var begin = col[2].Split(' ');
            var find = col[3].Split(' ');
            var spec = new KeySpec
            {
                Flags = col[1].Split(','),
                BeginType = begin[0],
                Begin = begin[1..],
                FindType = find[0],
                Find = find[1..].Select(int.Parse).ToArray(),
                Notes = col.Length > 4 ? col[4] : "",
            };
            if (!t.TryGetValue(col[0], out var list)) t[col[0]] = list = new List<KeySpec>();
            list.Add(spec);
        }
        return t;
    }

    public static IReadOnlyList<KeySpec>? For(CommandInfo c) => Table.GetValueOrDefault(c.Name);

    private static readonly Dictionary<string, string[]> TipTable = KeySpecTable.Tips
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r').Split('\t'))
        .ToDictionary(c => c[0], c => c[1].Split(','), StringComparer.OrdinalIgnoreCase);

    /// <summary>Command tips of COMMAND INFO (e.g. "nondeterministic_output").</summary>
    public static string[] TipsFor(CommandInfo c) => TipTable.GetValueOrDefault(c.Name) ?? [];

    /// <summary>Key positions described by this spec (Redis getKeysUsingKeySpecs). Empty for unknown or invalid specs.</summary>
    public IEnumerable<int> Positions(IReadOnlyList<string> args)
    {
        int argc = args.Count, first = -1;
        if (BeginType == "index") first = int.Parse(Begin[0]);
        else if (BeginType == "keyword")
        {
            int startfrom = int.Parse(Begin[1]);
            int start = startfrom > 0 ? startfrom : argc + startfrom, end = startfrom > 0 ? argc - 1 : 1;
            for (int i = start; i != end; i = start <= end ? i + 1 : i - 1)
            {
                if (i >= argc || i < 1) break;
                if (string.Equals(args[i], Begin[0], StringComparison.OrdinalIgnoreCase)) { first = i + 1; break; }
            }
        }
        if (first < 0) yield break;
        int last, step;
        if (FindType == "range")
        {
            int lastkey = Find[0], limit = Find[2];
            step = Find[1];
            last = lastkey >= 0 ? first + lastkey : limit == 0 ? argc + lastkey : first + ((argc - first) / limit + lastkey);
        }
        else if (FindType == "keynum")
        {
            if (first + Find[0] >= argc || !RStr.TryParseLong(args[first + Find[0]], out var n) || n < 0) yield break;
            first += Find[1];
            last = first + (int)n - 1;
            step = Find[2];
        }
        else yield break;
        for (int i = first; i <= last && i < argc; i += step) yield return i;
    }

    /// <summary>Flags of the key at <paramref name="pos"/> (the spec that covers it, else an approximation).</summary>
    public static string[] FlagsAt(CommandInfo c, IReadOnlyList<string> args, int pos)
    {
        // variable_flags specs: Redis asks setGetKeys / bitfieldGetKeys
        if (c.Name == "set")
            return args.Skip(3).Any(a => a.Equals("GET", StringComparison.OrdinalIgnoreCase)) ? ["RW", "access", "update"] : ["OW", "update"];
        if (c.Name == "bitfield") return BitfieldReadOnly(args) ? ["RO", "access"] : ["RW", "access", "update"];
        var specs = For(c);
        if (specs != null)
        {
            foreach (var s in specs)
                if (s.Positions(args).Contains(pos)) return s.Flags;
            // found by the command's own key finder (e.g. SORT ... STORE): Redis uses the "unknown" spec's flags
            if (specs.LastOrDefault(s => s.BeginType == "unknown") is { } unknown) return unknown.Flags;
        }
        return ApproxFlags(c);
    }

    private static bool BitfieldReadOnly(IReadOnlyList<string> args)
    {
        for (int i = 2; i < args.Count; i++)
        {
            int rem = args.Count - i - 1;
            if (args[i].Equals("GET", StringComparison.OrdinalIgnoreCase) && rem >= 2) i += 2;
            else if (args[i].Equals("OVERFLOW", StringComparison.OrdinalIgnoreCase) && rem >= 1) i += 1;
            else return false; // SET / INCRBY / syntax error: assume not read-only
        }
        return true;
    }

    /// <summary>Key spec flags approximated from the command flags, for commands without a table entry.</summary>
    public static string[] ApproxFlags(CommandInfo c)
    {
        if (c.Name is "del" or "unlink" or "getdel" or "lpop" or "rpop" or "spop" or "zpopmin" or "zpopmax") return ["RW", "access", "delete"];
        if (c.IsWrite) return c.Name is "set" or "mset" or "setex" or "psetex" or "restore" ? ["OW", "update"] : ["RW", "update"];
        return ["RO", "access"];
    }

    public Reply ToReply()
    {
        var items = new List<(string, Reply)>();
        if (Notes.Length > 0) items.Add(("notes", R.Bulk(Notes)));
        items.Add(("flags", R.Set(Flags.Select(R.Simple))));
        var bs = BeginType switch
        {
            "index" => R.Map(("index", R.Int(int.Parse(Begin[0])))),
            "keyword" => R.Map(("keyword", R.Bulk(Begin[0])), ("startfrom", R.Int(int.Parse(Begin[1])))),
            _ => R.Map(Array.Empty<KeyValuePair<Reply, Reply>>()),
        };
        var fk = FindType switch
        {
            "range" => R.Map(("lastkey", R.Int(Find[0])), ("keystep", R.Int(Find[1])), ("limit", R.Int(Find[2]))),
            "keynum" => R.Map(("keynumidx", R.Int(Find[0])), ("firstkey", R.Int(Find[1])), ("keystep", R.Int(Find[2]))),
            _ => R.Map(Array.Empty<KeyValuePair<Reply, Reply>>()),
        };
        items.Add(("begin_search", R.Map(("type", R.Bulk(BeginType)), ("spec", bs))));
        items.Add(("find_keys", R.Map(("type", R.Bulk(FindType)), ("spec", fk))));
        return R.Map(items.ToArray());
    }
}
