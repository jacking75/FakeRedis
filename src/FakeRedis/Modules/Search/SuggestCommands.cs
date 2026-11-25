using System.Buffers;
using System.Text.Json;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Modules.Search;

/// <summary>Auto-complete dictionary (FT.SUGADD). Stored as a key, like RediSearch's "trietype0" module type.</summary>
public sealed class RSugDict : RedisObject, IModuleValue
{
    /// <summary>string -> (score, payload). Insertion ordered.</summary>
    public List<(string Text, double Score, string? Payload)> Entries = new();

    public override string TypeName => "trietype0";
    public override string Encoding => "raw";
    public override bool IsEmpty => Entries.Count == 0;
    public override RedisObject Clone() => new RSugDict { Entries = Entries.ToList() };
    public override long ApproxMemory => 64 + Entries.Sum(e => 24L + e.Text.Length + (e.Payload?.Length ?? 0));

    public override System.Text.Json.Nodes.JsonNode? ToDisplayJson()
    {
        var arr = new System.Text.Json.Nodes.JsonArray();
        foreach (var e in Entries)
            arr.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["string"] = RStr.ToUtf8(e.Text), ["score"] = e.Score, ["payload"] = e.Payload == null ? null : RStr.ToUtf8(e.Payload) });
        return arr;
    }

    public const string ModuleType = "trietype0";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 1;

    /// <summary>[[text, score, payload|null], ...] (Utf8JsonWriter: no reflection-based JsonSerializer, so it works trimmed).</summary>
    public byte[] SaveModule()
    {
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartArray();
            foreach (var e in Entries)
            {
                w.WriteStartArray();
                w.WriteStringValue(e.Text);
                w.WriteNumberValue(e.Score);
                if (e.Payload == null) w.WriteNullValue();
                else w.WriteStringValue(e.Payload);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        return buf.WrittenSpan.ToArray();
    }

    public static RSugDict Load(byte[] payload, int encver)
    {
        var d = new RSugDict();
        using var doc = JsonDocument.Parse(payload);
        foreach (var e in doc.RootElement.EnumerateArray())
            d.Entries.Add((e[0].GetString()!, e[1].GetDouble(), e[2].ValueKind == JsonValueKind.Null ? null : e[2].GetString()));
        return d;
    }

    public int IndexOf(string text)
    {
        var low = RStr.ToUtf8(text).ToLowerInvariant();
        return Entries.FindIndex(e => RStr.ToUtf8(e.Text).ToLowerInvariant() == low);
    }
}

public static class SuggestCommands
{
    [RedisCommand("ft.sugadd", -4, "write denyoom", 1, 1, 1, Group = "search", Since = "1.0.0",
        Summary = "Adds a suggestion string to an auto-complete suggestion dictionary")]
    public static Reply SugAdd(CommandContext ctx)
    {
        string key = ctx.Arg(1), text = ctx.Arg(2);
        if (!RStr.TryParseDouble(ctx.Arg(3), out var score)) throw new RedisException("ERR invalid score");
        bool incr = false;
        string? payload = null;
        for (int i = 4; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "INCR")) incr = true;
            else if (ctx.ArgIs(i, "PAYLOAD") && i + 1 < ctx.Argc) payload = ctx.Arg(++i);
            else throw new RedisException("Unknown argument `" + ctx.Arg(i) + "`");
        }
        var d = ctx.Db.GetOrCreate(key, () => new RSugDict());
        int idx = d.Entries.FindIndex(e => e.Text == text);
        if (idx >= 0)
        {
            var e = d.Entries[idx];
            d.Entries[idx] = (text, incr ? e.Score + score : score, payload ?? e.Payload);
        }
        else d.Entries.Add((text, score, payload));
        return R.Int(d.Entries.Count);
    }

    [RedisCommand("ft.sugget", -3, "readonly", 1, 1, 1, Group = "search", Since = "1.0.0",
        Summary = "Gets completion suggestions for a prefix")]
    public static Reply SugGet(CommandContext ctx)
    {
        bool fuzzy = false, withScores = false, withPayloads = false;
        long max = 5;
        for (int i = 3; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "FUZZY")) fuzzy = true;
            else if (ctx.ArgIs(i, "WITHSCORES")) withScores = true;
            else if (ctx.ArgIs(i, "WITHPAYLOADS")) withPayloads = true;
            else if (ctx.ArgIs(i, "MAX") && i + 1 < ctx.Argc)
            {
                if (!RStr.TryParseLong(ctx.Arg(++i), out max) || max < 0) throw new RedisException("Invalid value for MAX");
            }
            else throw new RedisException("Unknown argument `" + ctx.Arg(i) + "`");
        }
        var d = ctx.Db.Get<RSugDict>(ctx.Arg(1));
        if (d == null) return R.EmptyArray;
        var prefix = RStr.ToUtf8(ctx.Arg(2)).ToLowerInvariant();
        var matches = d.Entries.Where(e =>
        {
            var t = RStr.ToUtf8(e.Text).ToLowerInvariant();
            if (t.StartsWith(prefix, StringComparison.Ordinal)) return true;
            return fuzzy && TextUtil.Levenshtein(t.Length > prefix.Length ? t[..prefix.Length] : t, prefix) <= 1;
        }).OrderByDescending(e => e.Score).Take((int)max).ToList();
        var res = new List<Reply>();
        foreach (var e in matches)
        {
            res.Add(R.Bulk(e.Text));
            if (withScores) res.Add(R.Dbl(e.Score));
            if (withPayloads) res.Add(R.Bulk(e.Payload));
        }
        return R.Arr(res);
    }

    [RedisCommand("ft.sugdel", 3, "write", 1, 1, 1, Group = "search", Since = "1.0.0",
        Summary = "Deletes a string from a suggestion index")]
    public static Reply SugDel(CommandContext ctx)
    {
        var d = ctx.Db.Get<RSugDict>(ctx.Arg(1));
        if (d == null) return R.Zero;
        int idx = d.Entries.FindIndex(e => e.Text == ctx.Arg(2));
        if (idx < 0) return R.Zero;
        d.Entries.RemoveAt(idx);
        ctx.Db.Touch(ctx.Arg(1));
        ctx.Db.RemoveIfEmpty(ctx.Arg(1));
        return R.One;
    }

    [RedisCommand("ft.suglen", 2, "readonly", 1, 1, 1, Group = "search", Since = "1.0.0",
        Summary = "Gets the size of an auto-complete suggestion dictionary")]
    public static Reply SugLen(CommandContext ctx) => R.Int(ctx.Db.Get<RSugDict>(ctx.Arg(1))?.Entries.Count ?? 0);
}

/// <summary>
/// Persistence hook for index definitions (they are not keys, so RDB needs an aux blob).
/// The persistence layer can call <see cref="Save"/> / <see cref="Load"/> directly, or use the delegates
/// stored in <c>server.Extensions["search.aux.save"]</c> (Func&lt;byte[]&gt;) and
/// <c>server.Extensions["search.aux.load"]</c> (Action&lt;byte[]&gt;).
/// The blob is UTF-8 JSON: {"defs":[{"db":0,"args":[...]}...],"aliases":{...},"dicts":{...}} where every string is
/// a binary (Latin1) Redis string.
/// </summary>
public static class SearchPersistence
{
    public const string AuxName = "search-defs";

    public static byte[] Save(RedisServer server)
    {
        var st = SearchState.Get(server);
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteStartArray("defs");
            foreach (var i in st.Indexes.Values)
            {
                foreach (var d in i.Definition)
                {
                    w.WriteStartObject();
                    w.WriteNumber("db", i.DbIndex);
                    w.WriteStartArray("args");
                    foreach (var a in d) w.WriteStringValue(a);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteStartObject("aliases");
            foreach (var (alias, index) in st.Aliases) w.WriteString(alias, index);
            w.WriteEndObject();
            w.WriteStartObject("dicts");
            foreach (var (name, terms) in st.Dicts)
            {
                w.WriteStartArray(name);
                foreach (var t in terms) w.WriteStringValue(t);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>Replaces current index definitions with the saved ones. Errors in single definitions are ignored.</summary>
    public static void Load(RedisServer server, byte[] data)
    {
        var st = SearchState.Get(server);
        st.Indexes.Clear();
        st.Aliases.Clear();
        st.Dicts.Clear();
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.TryGetProperty("defs", out var defs))
        {
            foreach (var d in defs.EnumerateArray())
            {
                var args = d.GetProperty("args").EnumerateArray().Select(x => x.GetString()!).ToList();
                try { SearchCommands.ApplyDefinition(st, args, d.GetProperty("db").GetInt32()); }
                catch (RedisException) { }
            }
        }
        if (root.TryGetProperty("aliases", out var aliases))
            foreach (var p in aliases.EnumerateObject()) st.Aliases[p.Name] = p.Value.GetString()!;
        if (root.TryGetProperty("dicts", out var dicts))
            foreach (var p in dicts.EnumerateObject())
                st.Dicts[p.Name] = new SortedSet<string>(p.Value.EnumerateArray().Select(x => x.GetString()!), StringComparer.Ordinal);
    }
}

/// <summary>Registers module types and persistence delegates for the Search module.</summary>
public sealed class SearchModuleFeature : IServerFeature
{
    public void Initialize(RedisServer server)
    {
        ModuleTypeRegistry.Register(RSugDict.ModuleType, RSugDict.Load);
        SearchState.Get(server);
        server.Extensions["search.aux.save"] = (Func<byte[]>)(() => SearchPersistence.Save(server));
        server.Extensions["search.aux.load"] = (Action<byte[]>)(b => SearchPersistence.Load(server, b));
    }
}
