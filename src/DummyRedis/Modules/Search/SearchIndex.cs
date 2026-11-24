using System.Globalization;
using DummyRedis.Modules.Json;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Search;

public enum FieldType { Text, Tag, Numeric, Geo, Vector, GeoShape }

/// <summary>One SCHEMA attribute.</summary>
public sealed class SchemaField
{
    /// <summary>Hash field name or JSON path (binary string).</summary>
    public string Identifier = "";
    /// <summary>Attribute name (AS alias, defaults to the identifier).</summary>
    public string Name = "";
    public FieldType Type;
    public bool Sortable, Unf, NoIndex, NoStem, CaseSensitive, WithSuffixTrie, IndexEmpty, IndexMissing;
    public double Weight = 1;
    public string Separator = ",";
    public string? Phonetic;
    // vector
    public string VecAlgo = "FLAT";
    public List<KeyValuePair<string, string>> VecParams = new();
    public int Dim;
    public string Metric = "L2";
    public string VecType = "FLOAT32";
    // geoshape
    public string CoordSystem = "SPHERICAL";

    public string TypeName => Type switch
    {
        FieldType.Text => "TEXT", FieldType.Tag => "TAG", FieldType.Numeric => "NUMERIC", FieldType.Geo => "GEO",
        FieldType.Vector => "VECTOR", _ => "GEOSHAPE",
    };
}

/// <summary>Index definition. Documents are not indexed ahead of time: every query scans the keyspace.</summary>
public sealed class SearchIndex
{
    public string Name = "";
    public bool OnJson;
    public List<string> Prefixes = new() { "" };
    public string? Filter;
    public string Language = "english";
    public string? LanguageField, ScoreField, PayloadField;
    public double DefaultScore = 1;
    public List<string> Options = new();
    public HashSet<string>? CustomStopwords;
    public List<SchemaField> Fields = new();
    public int DbIndex;
    public bool IndexAll;
    /// <summary>Commands that rebuild this index (FT.CREATE + FT.ALTER/FT.SYNUPDATE), used for persistence.</summary>
    public List<List<string>> Definition = new();
    public Dictionary<string, HashSet<string>> Synonyms = new(StringComparer.Ordinal);
    public long NumberOfUses;
    public long[] DialectStats = new long[4];

    public bool NoStopwordsList => CustomStopwords != null && CustomStopwords.Count == 0;
    public bool IsStopword(string token) => (CustomStopwords ?? DefaultStopSet).Contains(token);
    private static readonly HashSet<string> DefaultStopSet = new(TextUtil.DefaultStopwords, StringComparer.Ordinal);
    public IEnumerable<string> Stopwords => CustomStopwords ?? (IEnumerable<string>)TextUtil.DefaultStopwords;

    public SchemaField? FindField(string name)
    {
        if (name.StartsWith('@')) name = name[1..];
        return Fields.FirstOrDefault(f => f.Name == name) ?? Fields.FirstOrDefault(f => f.Identifier == name)
            ?? Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Synonym group ids containing the term.</summary>
    public IEnumerable<string> SynonymsOf(string term)
    {
        foreach (var (_, terms) in Synonyms)
            if (terms.Contains(term)) foreach (var t in terms) yield return t;
    }

    // ------------------------------------------------------------------ parsing FT.CREATE

    private static RedisException Err(string m) => new(m);

    /// <summary>Parses FT.CREATE arguments (args[0] = "FT.CREATE", args[1] = index name).</summary>
    public static SearchIndex Parse(IReadOnlyList<string> args)
    {
        var idx = new SearchIndex { Name = args[1] };
        int i = 2;
        bool schema = false;
        while (i < args.Count)
        {
            var a = args[i].ToUpperInvariant();
            i++;
            switch (a)
            {
                case "ON":
                    if (i >= args.Count) throw Err("Bad arguments for ON: Expected an argument, but none provided");
                    var on = args[i++].ToUpperInvariant();
                    if (on == "JSON") idx.OnJson = true;
                    else if (on != "HASH") throw Err($"Invalid `ON` argument: `{args[i - 1]}`");
                    break;
                case "PREFIX":
                {
                    if (i >= args.Count || !RStr.TryParseLong(args[i], out var n) || n < 0) throw Err("Bad arguments for PREFIX: Value is not an integer");
                    i++;
                    if (i + n > args.Count) throw Err("Bad arguments for PREFIX: Expected an argument, but none provided");
                    idx.Prefixes = args.Skip(i).Take((int)n).ToList();
                    if (idx.Prefixes.Count == 0) idx.Prefixes.Add("");
                    i += (int)n;
                    break;
                }
                case "FILTER": idx.Filter = Need(args, ref i, "FILTER"); Expr.Parse(RStr.ToUtf8(idx.Filter)); break;
                case "LANGUAGE": idx.Language = Need(args, ref i, "LANGUAGE").ToLowerInvariant(); break;
                case "LANGUAGE_FIELD": idx.LanguageField = Need(args, ref i, "LANGUAGE_FIELD"); break;
                case "SCORE":
                    if (!RStr.TryParseDouble(Need(args, ref i, "SCORE"), out idx.DefaultScore) || idx.DefaultScore < 0 || idx.DefaultScore > 1)
                        throw Err("Invalid score");
                    break;
                case "SCORE_FIELD": idx.ScoreField = Need(args, ref i, "SCORE_FIELD"); break;
                case "PAYLOAD_FIELD": idx.PayloadField = Need(args, ref i, "PAYLOAD_FIELD"); break;
                case "TEMPORARY": Need(args, ref i, "TEMPORARY"); idx.Options.Add("TEMPORARY"); break;
                case "MAXTEXTFIELDS": case "NOOFFSETS": case "NOHL": case "NOFIELDS": case "NOFREQS": case "SKIPINITIALSCAN": case "ASYNC":
                    if (a != "SKIPINITIALSCAN" && a != "ASYNC") idx.Options.Add(a);
                    break;
                case "INDEXALL":
                    idx.IndexAll = Need(args, ref i, "INDEXALL").Equals("ENABLE", StringComparison.OrdinalIgnoreCase);
                    break;
                case "STOPWORDS":
                {
                    if (i >= args.Count || !RStr.TryParseLong(args[i], out var n) || n < 0) throw Err("Bad arguments for STOPWORDS: Value is not an integer");
                    i++;
                    idx.CustomStopwords = new HashSet<string>(args.Skip(i).Take((int)n).Select(w => RStr.ToUtf8(w).ToLowerInvariant()), StringComparer.Ordinal);
                    i += (int)n;
                    break;
                }
                case "SCHEMA":
                    schema = true;
                    ParseSchema(idx, args, i);
                    i = args.Count;
                    break;
                default:
                    throw Err($"Unknown argument `{args[i - 1]}`");
            }
        }
        if (!schema) throw Err("No schema found");
        if (idx.Fields.Count == 0) throw Err("Fields arguments are missing");
        idx.Definition.Add(args.ToList());
        return idx;
    }

    private static string Need(IReadOnlyList<string> args, ref int i, string what)
    {
        if (i >= args.Count) throw Err($"Bad arguments for {what}: Expected an argument, but none provided");
        return args[i++];
    }

    public static void ParseSchema(SearchIndex idx, IReadOnlyList<string> args, int i)
    {
        if (i >= args.Count) throw Err("Fields arguments are missing");
        while (i < args.Count)
        {
            var f = new SchemaField { Identifier = args[i++] };
            f.Name = f.Identifier;
            if (i < args.Count && args[i].Equals("AS", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count) throw Err("Bad arguments for AS: Expected an argument, but none provided");
                f.Name = args[i + 1];
                i += 2;
            }
            if (idx.OnJson && !f.Identifier.StartsWith('$'))
            {
                // RediSearch accepts plain names for JSON as "$.name"
                f.Identifier = "$." + f.Identifier;
            }
            if (i >= args.Count) throw Err($"Field `{f.Name}` does not have a type");
            var type = args[i++].ToUpperInvariant();
            switch (type)
            {
                case "TEXT": f.Type = FieldType.Text; break;
                case "TAG": f.Type = FieldType.Tag; break;
                case "NUMERIC": f.Type = FieldType.Numeric; break;
                case "GEO": f.Type = FieldType.Geo; break;
                case "GEOSHAPE": f.Type = FieldType.GeoShape; break;
                case "VECTOR": f.Type = FieldType.Vector; i = ParseVector(f, args, i); break;
                default: throw Err($"Invalid field type for field `{f.Name}`");
            }
            // options
            while (i < args.Count)
            {
                var o = args[i].ToUpperInvariant();
                bool consumed = true;
                switch (o)
                {
                    case "SORTABLE": f.Sortable = true; break;
                    case "UNF": f.Unf = true; break;
                    case "NOINDEX": f.NoIndex = true; break;
                    case "INDEXEMPTY": f.IndexEmpty = true; break;
                    case "INDEXMISSING": f.IndexMissing = true; break;
                    case "NOSTEM" when f.Type == FieldType.Text: f.NoStem = true; break;
                    case "WITHSUFFIXTRIE" when f.Type is FieldType.Text or FieldType.Tag: f.WithSuffixTrie = true; break;
                    case "CASESENSITIVE" when f.Type == FieldType.Tag: f.CaseSensitive = true; break;
                    case "WEIGHT" when f.Type == FieldType.Text:
                        if (i + 1 >= args.Count || !RStr.TryParseDouble(args[i + 1], out f.Weight)) throw Err("Bad arguments for WEIGHT: Could not parse number");
                        i++;
                        break;
                    case "PHONETIC" when f.Type == FieldType.Text:
                        if (i + 1 >= args.Count) throw Err("Bad arguments for PHONETIC: Expected an argument, but none provided");
                        f.Phonetic = args[++i];
                        break;
                    case "SEPARATOR" when f.Type == FieldType.Tag:
                        if (i + 1 >= args.Count) throw Err("Bad arguments for SEPARATOR: Expected an argument, but none provided");
                        f.Separator = args[++i];
                        if (f.Separator.Length != 1) throw Err("Tag separator must be a single character. Got `" + f.Separator + "`");
                        break;
                    case "FLAT" or "SPHERICAL" when f.Type == FieldType.GeoShape: f.CoordSystem = o; break;
                    default: consumed = false; break;
                }
                if (!consumed) break;
                i++;
            }
            if (idx.Fields.Any(x => x.Name == f.Name)) throw Err($"Duplicate field in schema - {f.Name}");
            idx.Fields.Add(f);
        }
    }

    private static int ParseVector(SchemaField f, IReadOnlyList<string> args, int i)
    {
        if (i >= args.Count) throw Err("Bad arguments for vector similarity algorithm: Expected an argument, but none provided");
        f.VecAlgo = args[i++].ToUpperInvariant();
        if (f.VecAlgo is not ("FLAT" or "HNSW" or "SVS-VAMANA"))
            throw Err($"Bad arguments for vector similarity algorithm: Unknown argument `{args[i - 1]}`");
        if (i >= args.Count || !RStr.TryParseLong(args[i], out var n) || n < 0)
            throw Err("Bad arguments for vector similarity number of parameters: Expected an argument, but none provided");
        i++;
        if (n % 2 != 0) throw Err("Bad number of arguments for vector similarity index: got " + n + " but expected even number (as algorithm parameters should be submitted as named arguments)");
        if (i + n > args.Count) throw Err("Bad arguments for vector similarity algorithm: Expected an argument, but none provided");
        bool dim = false, type = false, metric = false;
        for (int k = 0; k < n; k += 2)
        {
            var key = args[i + k].ToUpperInvariant();
            var val = args[i + k + 1];
            switch (key)
            {
                case "TYPE":
                    f.VecType = val.ToUpperInvariant();
                    if (f.VecType is not ("FLOAT32" or "FLOAT64" or "FLOAT16" or "BFLOAT16" or "INT8" or "UINT8"))
                        throw Err($"Bad arguments for vector similarity {f.VecAlgo} index type: Unknown argument `{val}`");
                    type = true;
                    break;
                case "DIM":
                    if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out f.Dim) || f.Dim <= 0)
                        throw Err($"Bad arguments for vector similarity {f.VecAlgo} index dim: Invalid value");
                    dim = true;
                    break;
                case "DISTANCE_METRIC":
                    f.Metric = val.ToUpperInvariant();
                    if (f.Metric is not ("L2" or "IP" or "COSINE"))
                        throw Err($"Bad arguments for vector similarity {f.VecAlgo} index metric: Unknown argument `{val}`");
                    metric = true;
                    break;
                default:
                    f.VecParams.Add(new(key, val));
                    break;
            }
        }
        if (!type) throw Err($"Missing mandatory parameter: cannot create {f.VecAlgo} index without specifying TYPE argument");
        if (!dim) throw Err($"Missing mandatory parameter: cannot create {f.VecAlgo} index without specifying DIM argument");
        if (!metric) throw Err($"Missing mandatory parameter: cannot create {f.VecAlgo} index without specifying DISTANCE_METRIC argument");
        return i + (int)n;
    }

    // ------------------------------------------------------------------ documents

    public bool KeyMatches(string key, RedisObject? obj)
    {
        if (obj == null) return false;
        if (OnJson ? obj is not RJson : obj is not RHash) return false;
        foreach (var p in Prefixes) if (key.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Scans the database and returns every document currently indexed (brute force).</summary>
    public List<SearchDoc> LoadDocs(RedisServer server)
    {
        var db = server.Databases[Math.Min(DbIndex, server.Databases.Length - 1)];
        var res = new List<SearchDoc>();
        Expr? filter = Filter == null ? null : Expr.Parse(RStr.ToUtf8(Filter));
        foreach (var key in db.KeysSnapshot())
        {
            var obj = db.RawDict.GetValueOrDefault(key);
            if (!KeyMatches(key, obj)) continue;
            var doc = new SearchDoc(this, key, obj!);
            if (!doc.IsIndexable()) continue;
            if (filter != null && !Expr.Truthy(filter.Eval(new ExprContext(doc, null)))) continue;
            if (ScoreField != null && RStr.TryParseDouble(doc.RawValue(ScoreField) ?? "", out var sc)) doc.DocScore = sc;
            else doc.DocScore = DefaultScore;
            res.Add(doc);
        }
        return res;
    }

    /// <summary>Count of documents that failed to index (bad numeric/geo/vector values).</summary>
    public int CountFailures(RedisServer server)
    {
        var db = server.Databases[Math.Min(DbIndex, server.Databases.Length - 1)];
        int n = 0;
        foreach (var key in db.KeysSnapshot())
        {
            var obj = db.RawDict.GetValueOrDefault(key);
            if (KeyMatches(key, obj) && !new SearchDoc(this, key, obj!).IsIndexable()) n++;
        }
        return n;
    }
}

/// <summary>A document seen through an index schema.</summary>
public sealed class SearchDoc(SearchIndex index, string key, RedisObject obj)
{
    public SearchIndex Index { get; } = index;
    public string Key { get; } = key;
    public RedisObject Obj { get; } = obj;
    public double DocScore = 1;
    public double Score;
    /// <summary>Extra fields produced by the query (e.g. vector distance), returned before document fields.</summary>
    public List<KeyValuePair<string, string>> Extra = new();
    public double SortDistance;

    private RHash? Hash => Obj as RHash;
    private RJson? Json => Obj as RJson;

    /// <summary>JSON values at a path (JSON documents only).</summary>
    public List<JNode> JsonValues(string path)
    {
        if (Json == null) return new();
        try { return JsonPath.Parse(RStr.ToUtf8(path)).Evaluate(Json.Root).Select(m => m.Value).ToList(); }
        catch (JsonPathException) { return new(); }
    }

    private static IEnumerable<JNode> Flatten(IEnumerable<JNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n is JArray a) foreach (var x in a.Items) yield return x;
            else yield return n;
        }
    }

    public bool Has(SchemaField f)
    {
        if (Hash != null) return Hash.Fields.ContainsKey(f.Identifier);
        return JsonValues(f.Identifier).Count > 0;
    }

    /// <summary>Raw value (binary string) of a field/attribute name or JSON path, used by RETURN/LOAD/SORTBY.</summary>
    public string? RawValue(string name)
    {
        if (name.StartsWith('@')) name = name[1..];
        if (name == "__key") return Key;
        var f = Index.FindField(name);
        if (Hash != null)
        {
            var id = f?.Identifier ?? name;
            return Hash.Fields.TryGetValue(id, out var v) ? v : Hash.Fields.TryGetValue(name, out var v2) ? v2 : null;
        }
        if (Json != null)
        {
            var path = f?.Identifier ?? name;
            if (path == "$") return JsonCommands.Ser(Json.Root);
            if (!path.StartsWith('$')) return null;
            var vals = JsonValues(path);
            if (vals.Count == 0) return null;
            if (vals.Count == 1)
            {
                var v = vals[0];
                if (v is JString s) return RStr.FromUtf8(s.Value);
                return JsonCommands.Ser(v);
            }
            var arr = new JArray();
            arr.Items.AddRange(vals);
            return JsonCommands.Ser(arr);
        }
        return null;
    }

    /// <summary>Text values (decoded) of a TEXT field.</summary>
    public List<string> Texts(SchemaField f)
    {
        if (Hash != null) return Hash.Fields.TryGetValue(f.Identifier, out var v) ? [RStr.ToUtf8(v)] : [];
        return Flatten(JsonValues(f.Identifier)).OfType<JString>().Select(s => s.Value).ToList();
    }

    /// <summary>Normalized tag values of a TAG field.</summary>
    public List<string> Tags(SchemaField f)
    {
        IEnumerable<string> raw;
        if (Hash != null)
        {
            if (!Hash.Fields.TryGetValue(f.Identifier, out var v)) return [];
            raw = RStr.ToUtf8(v).Split(f.Separator[0]);
        }
        else
        {
            raw = Flatten(JsonValues(f.Identifier)).SelectMany(n => n switch
            {
                JString s => (IEnumerable<string>)s.Value.Split(f.Separator[0]),
                JBool b => [b.Value ? "true" : "false"],
                JNumber num => [JsonFormat.FormatNumber(num)],
                _ => [],
            });
        }
        return raw.Select(t => t.Trim()).Where(t => t.Length > 0 || f.IndexEmpty)
            .Select(t => f.CaseSensitive ? t : t.ToLowerInvariant()).ToList();
    }

    /// <summary>Numeric values; null when the value cannot be parsed (indexing failure).</summary>
    public List<double>? Numbers(SchemaField f)
    {
        if (Hash != null)
        {
            if (!Hash.Fields.TryGetValue(f.Identifier, out var v)) return [];
            return RStr.TryParseDouble(v, out var d) ? [d] : null;
        }
        var res = new List<double>();
        foreach (var n in Flatten(JsonValues(f.Identifier)))
        {
            if (n is JNumber num) res.Add(num.Value);
            else if (n is JNull) continue;
            else return null;
        }
        return res;
    }

    public List<(double Lon, double Lat)>? Geos(SchemaField f)
    {
        IEnumerable<string> raw;
        if (Hash != null)
        {
            if (!Hash.Fields.TryGetValue(f.Identifier, out var v)) return [];
            raw = [v];
        }
        else raw = Flatten(JsonValues(f.Identifier)).OfType<JString>().Select(s => s.Value);
        var res = new List<(double, double)>();
        foreach (var s in raw)
        {
            var parts = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !RStr.TryParseDouble(parts[0], out var lon) || !RStr.TryParseDouble(parts[1], out var lat)
                || lon < -180 || lon > 180 || lat < -85.05112878 || lat > 85.05112878) return null;
            res.Add((lon, lat));
        }
        return res;
    }

    /// <summary>Vector value, empty when missing, null when invalid.</summary>
    public double[]? Vector(SchemaField f)
    {
        if (Hash != null)
        {
            if (!Hash.Fields.TryGetValue(f.Identifier, out var v)) return [];
            return DecodeBlob(v, f);
        }
        var vals = JsonValues(f.Identifier);
        if (vals.Count == 0) return [];
        if (vals[0] is not JArray a || a.Items.Count != f.Dim || a.Items.Any(x => x is not JNumber)) return null;
        return a.Items.Select(x => ((JNumber)x).Value).ToArray();
    }

    public static double[]? DecodeBlob(string blob, SchemaField f)
    {
        var bytes = RStr.ToBytes(blob);
        int size = f.VecType switch { "FLOAT64" => 8, "FLOAT16" or "BFLOAT16" => 2, "INT8" or "UINT8" => 1, _ => 4 };
        if (bytes.Length != size * f.Dim) return null;
        var res = new double[f.Dim];
        for (int i = 0; i < f.Dim; i++)
        {
            res[i] = f.VecType switch
            {
                "FLOAT64" => BitConverter.ToDouble(bytes, i * 8),
                "FLOAT16" => (double)BitConverter.ToHalf(bytes, i * 2),
                "BFLOAT16" => BitConverter.Int32BitsToSingle(BitConverter.ToUInt16(bytes, i * 2) << 16),
                "INT8" => (sbyte)bytes[i],
                "UINT8" => bytes[i],
                _ => BitConverter.ToSingle(bytes, i * 4),
            };
        }
        return res;
    }

    /// <summary>False when a NUMERIC/GEO/VECTOR value is invalid (RediSearch then skips the document).</summary>
    public bool IsIndexable()
    {
        foreach (var f in Index.Fields)
        {
            if (f.NoIndex) continue;
            switch (f.Type)
            {
                case FieldType.Numeric: if (Numbers(f) == null) return false; break;
                case FieldType.Geo: if (Geos(f) == null) return false; break;
                case FieldType.Vector: if (Vector(f) == null) return false; break;
            }
        }
        return true;
    }

    /// <summary>Document content for FT.SEARCH replies: field/value pairs (binary strings).</summary>
    public List<KeyValuePair<string, string>> AllFields()
    {
        if (Hash != null) return Hash.Fields.ToList();
        if (Json != null) return [new("$", JsonCommands.Ser(Json.Root))];
        return [];
    }
}

/// <summary>Per-server Search state (indexes, aliases, dictionaries, cursors, config).</summary>
public sealed class SearchState
{
    public readonly Dictionary<string, SearchIndex> Indexes = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal);
    public readonly Dictionary<string, SortedSet<string>> Dicts = new(StringComparer.Ordinal);
    public readonly Dictionary<long, AggregateCursor> Cursors = new();
    public long NextCursorId = 1;

    public readonly Dictionary<string, string> Config = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MINPREFIX"] = "2", ["MAXPREFIXEXPANSIONS"] = "200", ["MAXEXPANSIONS"] = "200", ["TIMEOUT"] = "500",
        ["ON_TIMEOUT"] = "return", ["MAXSEARCHRESULTS"] = "1000000", ["MAXAGGREGATERESULTS"] = "unlimited",
        ["DEFAULT_DIALECT"] = "1", ["MAXDOCTABLESIZE"] = "1000000", ["FRISOINI"] = "", ["CURSOR_MAX_IDLE"] = "300000",
        ["GC_POLICY"] = "fork", ["FORK_GC_RUN_INTERVAL"] = "30", ["NOGC"] = "false", ["UNION_ITERATOR_HEAP"] = "20",
        ["MIN_PHONETIC_TERM_LEN"] = "3", ["WORKERS"] = "0", ["MINSTEMLEN"] = "4", ["DEFAULT_SCORER"] = "BM25STD",
    };

    public static SearchState Get(RedisServer server) => (SearchState)server.Extensions.GetOrAdd("search", _ => new SearchState());

    public SearchIndex? Find(string name)
    {
        if (Indexes.TryGetValue(name, out var i)) return i;
        if (Aliases.TryGetValue(name, out var target) && Indexes.TryGetValue(target, out var t)) return t;
        return null;
    }
}
