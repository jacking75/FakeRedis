using System.Globalization;
using System.Text;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Search;

/// <summary>Options of FT.SEARCH.</summary>
public sealed class SearchRequest
{
    public string Query = "";
    public bool NoContent, Verbatim, WithScores, WithPayloads, WithSortKeys, NoStopwords, ExplainScore;
    public List<(string Name, string? Alias)>? Return;
    public string? SortBy;
    public bool SortAsc = true;
    public int Offset, Num = 10;
    public List<string>? InKeys, InFields;
    public List<(string Field, double Lo, bool LoEx, double Hi, bool HiEx)> NumFilters = new();
    public List<(string Field, double Lon, double Lat, double Meters)> GeoFilters = new();
    public Dictionary<string, string> Params = new(StringComparer.Ordinal);
    public int Dialect;
    public bool Highlight;
    public List<string>? HighlightFields;
    public string HlOpen = "<b>", HlClose = "</b>";
}

/// <summary>RediSearch (FT.*) commands, brute-force implementation (queries scan the keyspace).</summary>
public static class SearchCommands
{
    public const string UnknownIndex = "Unknown Index name";
    public static string NoSuchIndex(string name) => $"No such index {name}";

    public static SearchState State(CommandContext ctx) => SearchState.Get(ctx.Server);

    public static SearchIndex Index(CommandContext ctx, string name, bool searchStyleError = false)
        => State(ctx).Find(name) ?? throw new RedisException(searchStyleError ? NoSuchIndex(name) : UnknownIndex);

    private static bool R3(CommandContext ctx) => ctx.Client.Protocol >= 3;

    // ------------------------------------------------------------------ definitions (shared with persistence)

    /// <summary>Applies an index definition command (FT.CREATE / FT.ALTER / FT.SYNUPDATE / FT.ALIASADD...).</summary>
    public static void ApplyDefinition(SearchState st, IReadOnlyList<string> args, int dbIndex)
    {
        var cmd = args[0].ToUpperInvariant();
        switch (cmd)
        {
            case "FT.CREATE":
            {
                if (st.Indexes.ContainsKey(args[1])) throw new RedisException("Index already exists");
                var idx = SearchIndex.Parse(args);
                idx.DbIndex = dbIndex;
                st.Indexes[idx.Name] = idx;
                break;
            }
            case "FT.ALTER":
            {
                var idx = st.Find(args[1]) ?? throw new RedisException(UnknownIndex);
                int i = 2;
                if (i < args.Count && args[i].Equals("SKIPINITIALSCAN", StringComparison.OrdinalIgnoreCase)) i++;
                if (i + 1 >= args.Count || !args[i].Equals("SCHEMA", StringComparison.OrdinalIgnoreCase) || !args[i + 1].Equals("ADD", StringComparison.OrdinalIgnoreCase))
                    throw new RedisException("ALTER must be followed by SCHEMA ADD");
                var probe = new SearchIndex { OnJson = idx.OnJson, Fields = idx.Fields.ToList() };
                SearchIndex.ParseSchema(probe, args, i + 2);
                idx.Fields.Clear();
                idx.Fields.AddRange(probe.Fields);
                idx.Definition.Add(args.ToList());
                break;
            }
            case "FT.SYNUPDATE":
            {
                var idx = st.Find(args[1]) ?? throw new RedisException(UnknownIndex);
                var gid = args[2];
                int i = 3;
                if (i < args.Count && args[i].Equals("SKIPINITIALSCAN", StringComparison.OrdinalIgnoreCase)) i++;
                if (!idx.Synonyms.TryGetValue(gid, out var set)) idx.Synonyms[gid] = set = new HashSet<string>(StringComparer.Ordinal);
                for (; i < args.Count; i++) set.Add(RStr.ToUtf8(args[i]).ToLowerInvariant());
                idx.Definition.Add(args.ToList());
                break;
            }
        }
    }

    // ------------------------------------------------------------------ index management

    [RedisCommand("ft.create", -2, "write denyoom", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Creates an index with the given spec")]
    public static Reply Create(CommandContext ctx)
    {
        ApplyDefinition(State(ctx), ctx.Args, ctx.Client.DbIndex);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.dropindex", -2, "write", 0, 0, 0, Group = "search", Since = "2.0.0",
        Summary = "Deletes the index")]
    [RedisCommand("ft._dropindexifx", -2, "write", 0, 0, 0, Group = "search", Since = "2.0.0",
        Summary = "Deletes the index if it exists")]
    public static Reply DropIndex(CommandContext ctx)
    {
        var st = State(ctx);
        bool ifx = ctx.Arg(0).Equals("ft._dropindexifx", StringComparison.OrdinalIgnoreCase);
        var idx = st.Find(ctx.Arg(1));
        if (idx == null) return ifx ? R.Ok : R.Err(UnknownIndex);
        bool dd = false;
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (ctx.ArgIs(i, "DD")) dd = true;
            else return R.Err($"Unknown argument `{ctx.Arg(i)}`");
        }
        if (dd)
        {
            var db = ctx.Server.Databases[Math.Min(idx.DbIndex, ctx.Server.Databases.Length - 1)];
            foreach (var doc in idx.LoadDocs(ctx.Server))
                if (db.Delete(doc.Key)) ctx.Server.Notify(db, NotifyFlags.Generic, "del", doc.Key);
        }
        st.Indexes.Remove(idx.Name);
        foreach (var a in st.Aliases.Where(kv => kv.Value == idx.Name).Select(kv => kv.Key).ToList()) st.Aliases.Remove(a);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft._list", 1, "readonly", 0, 0, 0, Group = "search", Since = "2.0.0",
        Summary = "Returns a list of all existing indexes")]
    public static Reply List(CommandContext ctx) => R.BulkSet(State(ctx).Indexes.Keys.ToList());

    [RedisCommand("ft.alter", -5, "write denyoom", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Adds a new field to the index")]
    public static Reply Alter(CommandContext ctx)
    {
        ApplyDefinition(State(ctx), ctx.Args, ctx.Client.DbIndex);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.aliasadd", 3, "write", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Adds an alias to the index")]
    public static Reply AliasAdd(CommandContext ctx)
    {
        var st = State(ctx);
        var idx = st.Indexes.GetValueOrDefault(ctx.Arg(2)) ?? throw new RedisException(UnknownIndex);
        if (st.Aliases.ContainsKey(ctx.Arg(1)) || st.Indexes.ContainsKey(ctx.Arg(1))) throw new RedisException("Alias already exists");
        st.Aliases[ctx.Arg(1)] = idx.Name;
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.aliasupdate", 3, "write", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Adds or updates an alias to the index")]
    public static Reply AliasUpdate(CommandContext ctx)
    {
        var st = State(ctx);
        var idx = st.Indexes.GetValueOrDefault(ctx.Arg(2)) ?? throw new RedisException(UnknownIndex);
        st.Aliases[ctx.Arg(1)] = idx.Name;
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.aliasdel", 2, "write", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Deletes an alias from the index")]
    public static Reply AliasDel(CommandContext ctx)
    {
        if (!State(ctx).Aliases.Remove(ctx.Arg(1))) throw new RedisException("Alias does not exist");
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.tagvals", 3, "readonly", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Returns the distinct tags indexed in a Tag field")]
    public static Reply TagVals(CommandContext ctx)
    {
        var idx = Index(ctx, ctx.Arg(1));
        var f = idx.FindField(ctx.Arg(2));
        if (f == null) throw new RedisException($"No such field `{ctx.Arg(2)}`");
        if (f.Type != FieldType.Tag) throw new RedisException("Not a tag field");
        var vals = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var d in idx.LoadDocs(ctx.Server)) foreach (var t in d.Tags(f)) vals.Add(t);
        return R.BulkSet(vals.Select(RStr.FromUtf8));
    }

    // ------------------------------------------------------------------ FT.INFO

    private static Reply AttributeReply(SchemaField f, bool r3)
    {
        var items = new List<(string, Reply)>
        {
            ("identifier", R.Bulk(f.Identifier)),
            ("attribute", R.Bulk(f.Name)),
            ("type", R.Bulk(f.TypeName)),
        };
        var flags = new List<string>();
        switch (f.Type)
        {
            case FieldType.Text:
                items.Add(("WEIGHT", R.Dbl(f.Weight)));
                if (f.NoStem) flags.Add("NOSTEM");
                if (f.Phonetic != null) items.Add(("PHONETIC", R.Bulk(f.Phonetic)));
                break;
            case FieldType.Tag:
                items.Add(("SEPARATOR", R.Bulk(f.Separator)));
                if (f.CaseSensitive) flags.Add("CASESENSITIVE");
                break;
            case FieldType.Vector:
                items.Add(("algorithm", R.Bulk(f.VecAlgo)));
                items.Add(("data_type", R.Bulk(f.VecType)));
                items.Add(("dim", R.Int(f.Dim)));
                items.Add(("distance_metric", R.Bulk(f.Metric)));
                foreach (var kv in f.VecParams)
                    items.Add((kv.Key.ToLowerInvariant(), RStr.TryParseLong(kv.Value, out var lv) ? R.Int(lv) : R.Bulk(kv.Value)));
                break;
            case FieldType.GeoShape:
                items.Add(("coord_system", R.Bulk(f.CoordSystem)));
                break;
        }
        if (f.WithSuffixTrie) flags.Add("WITHSUFFIXTRIE");
        if (f.Sortable) flags.Add("SORTABLE");
        if (f.Unf || (f.Sortable && f.Type is FieldType.Numeric or FieldType.Geo)) flags.Add("UNF");
        if (f.NoIndex) flags.Add("NOINDEX");
        if (f.IndexEmpty) flags.Add("INDEXEMPTY");
        if (f.IndexMissing) flags.Add("INDEXMISSING");
        if (r3)
        {
            items.Add(("flags", R.BulkArr(flags)));
            return R.Map(items.ToArray());
        }
        var flat = new List<Reply>();
        foreach (var (k, v) in items) { flat.Add(R.Bulk(k)); flat.Add(v); }
        flat.AddRange(flags.Select(R.Bulk));
        return R.Arr(flat);
    }

    [RedisCommand("ft.info", 2, "readonly", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Returns information and statistics on the index")]
    public static Reply Info(CommandContext ctx)
    {
        var idx = Index(ctx, ctx.Arg(1));
        bool r3 = R3(ctx);
        var docs = idx.LoadDocs(ctx.Server);
        int failures = idx.CountFailures(ctx.Server);
        var terms = new HashSet<string>(StringComparer.Ordinal);
        long records = 0;
        foreach (var d in docs)
            foreach (var f in idx.Fields)
            {
                if (f.Type == FieldType.Text)
                    foreach (var t in d.Texts(f)) foreach (var tok in TextUtil.Tokenize(t)) { terms.Add(tok); records++; }
                else if (d.Has(f)) records++;
            }

        var def = new List<(string, Reply)>
        {
            ("key_type", R.Bulk(idx.OnJson ? "JSON" : "HASH")),
            ("prefixes", R.BulkArr(idx.Prefixes)),
        };
        if (idx.Filter != null) def.Add(("filter", R.Bulk(idx.Filter)));
        if (idx.LanguageField != null) def.Add(("language_field", R.Bulk(idx.LanguageField)));
        def.Add(("default_score", R.Dbl(idx.DefaultScore)));
        if (idx.ScoreField != null) def.Add(("score_field", R.Bulk(idx.ScoreField)));
        if (idx.PayloadField != null) def.Add(("payload_field", R.Bulk(idx.PayloadField)));
        def.Add(("indexes_all", R.Bulk(idx.IndexAll ? "true" : "false")));

        Reply Zero() => R.Dbl(0);
        var info = new List<(string, Reply)>
        {
            ("index_name", R.Bulk(idx.Name)),
            ("index_options", R.BulkArr(idx.Options)),
            ("index_definition", R.Map(def.ToArray())),
            ("attributes", R.Arr(idx.Fields.Select(f => AttributeReply(f, r3)))),
            ("num_docs", R.Dbl(docs.Count)),
            ("max_doc_id", R.Dbl(docs.Count)),
            ("num_terms", R.Dbl(terms.Count)),
            ("num_records", R.Dbl(records)),
            ("inverted_sz_mb", Zero()),
            ("vector_index_sz_mb", Zero()),
            ("total_inverted_index_blocks", R.Dbl(terms.Count)),
            ("offset_vectors_sz_mb", Zero()),
            ("doc_table_size_mb", Zero()),
            ("sortable_values_size_mb", Zero()),
            ("key_table_size_mb", Zero()),
            ("tag_overhead_sz_mb", Zero()),
            ("text_overhead_sz_mb", Zero()),
            ("total_index_memory_sz_mb", Zero()),
            ("geoshapes_sz_mb", Zero()),
            ("records_per_doc_avg", R.Dbl(docs.Count == 0 ? double.NaN : (double)records / docs.Count)),
            ("bytes_per_record_avg", Zero()),
            ("offsets_per_term_avg", Zero()),
            ("offset_bits_per_record_avg", Zero()),
            ("hash_indexing_failures", R.Dbl(failures)),
            ("total_indexing_time", Zero()),
            ("indexing", R.Dbl(0)),
            ("percent_indexed", R.Dbl(1)),
            ("number_of_uses", R.Int(idx.NumberOfUses)),
            ("cleaning", R.Int(0)),
            ("gc_stats", R.Map(
                ("bytes_collected", Zero()), ("total_ms_run", Zero()), ("total_cycles", Zero()),
                ("average_cycle_time_ms", R.Dbl(double.NaN)), ("last_run_time_ms", Zero()),
                ("gc_numeric_trees_missed", Zero()), ("gc_blocks_denied", Zero()))),
            ("cursor_stats", R.Map(
                ("global_idle", R.Int(0)), ("global_total", R.Int(State(ctx).Cursors.Count)),
                ("index_capacity", R.Int(128)), ("index_total", R.Int(State(ctx).Cursors.Values.Count(c => c.Index == idx.Name))))),
            ("dialect_stats", R.Map(
                ("dialect_1", R.Int(idx.DialectStats[0])), ("dialect_2", R.Int(idx.DialectStats[1])),
                ("dialect_3", R.Int(idx.DialectStats[2])), ("dialect_4", R.Int(idx.DialectStats[3])))),
            ("Index Errors", ErrorsMap(failures)),
            ("field statistics", R.Arr(idx.Fields.Select(f => R.Map(
                ("identifier", R.Bulk(f.Identifier)), ("attribute", R.Bulk(f.Name)), ("Index Errors", ErrorsMap(0)))))),
        };
        return R.Map(info.ToArray());
    }

    private static Reply ErrorsMap(long failures) => R.Map(
        ("indexing failures", R.Int(failures)),
        ("last indexing error", R.Bulk("N/A")),
        ("last indexing error key", R.Bulk("N/A")),
        ("background indexing status", R.Bulk("OK")));

    // ------------------------------------------------------------------ FT.SEARCH

    private static int ParseCount(IReadOnlyList<string> args, int i, string what)
    {
        if (i >= args.Count) throw new RedisException($"Bad arguments for {what}: Expected an argument, but none provided");
        if (!RStr.TryParseLong(args[i], out var n) || n < 0) throw new RedisException($"Bad arguments for {what}: Value is not an integer");
        if (i + 1 + n > args.Count) throw new RedisException($"Bad arguments for {what}: Expected an argument, but none provided");
        return (int)n;
    }

    public static int DefaultDialect(CommandContext ctx)
        => int.TryParse(State(ctx).Config.GetValueOrDefault("DEFAULT_DIALECT"), out var d) ? d : 1;

    /// <summary>Parses PARAMS / DIALECT / TIMEOUT style common options. Returns true if consumed.</summary>
    private static bool CommonOption(IReadOnlyList<string> args, ref int i, Dictionary<string, string> prms, ref int dialect)
    {
        var a = args[i].ToUpperInvariant();
        switch (a)
        {
            case "PARAMS":
            {
                int n = ParseCount(args, i + 1, "PARAMS");
                if (n % 2 != 0) throw new RedisException("Parameters must be specified in PARAM VALUE pairs");
                for (int k = 0; k < n; k += 2) prms[RStr.ToUtf8(args[i + 2 + k])] = args[i + 3 + k];
                i += 1 + n;
                return true;
            }
            case "DIALECT":
            {
                if (i + 1 >= args.Count) throw new RedisException("Need an argument for DIALECT");
                if (!int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out dialect) || dialect < 1 || dialect > 4)
                    throw new RedisException("DIALECT requires a non negative integer >=1 and <= 4");
                i++;
                return true;
            }
            case "TIMEOUT":
                if (i + 1 >= args.Count) throw new RedisException("Need an argument for TIMEOUT");
                i++;
                return true;
        }
        return false;
    }

    public static SearchRequest ParseSearchRequest(CommandContext ctx, IReadOnlyList<string> args, int start)
    {
        var req = new SearchRequest { Query = args[start - 1], Dialect = DefaultDialect(ctx) };
        for (int i = start; i < args.Count; i++)
        {
            var a = args[i].ToUpperInvariant();
            if (CommonOption(args, ref i, req.Params, ref req.Dialect)) continue;
            switch (a)
            {
                case "NOCONTENT": req.NoContent = true; break;
                case "VERBATIM": req.Verbatim = true; break;
                case "NOSTOPWORDS": req.NoStopwords = true; break;
                case "WITHSCORES": req.WithScores = true; break;
                case "WITHPAYLOADS": req.WithPayloads = true; break;
                case "WITHSORTKEYS": req.WithSortKeys = true; break;
                case "EXPLAINSCORE": req.ExplainScore = true; break;
                case "INORDER": break;
                case "SLOP": case "LANGUAGE": case "EXPANDER": case "SCORER": case "PAYLOAD":
                    if (i + 1 >= args.Count) throw new RedisException($"Bad arguments for {a}: Expected an argument, but none provided");
                    i++;
                    break;
                case "LIMIT":
                    if (i + 2 >= args.Count || !RStr.TryParseLong(args[i + 1], out var off) || !RStr.TryParseLong(args[i + 2], out var num) || off < 0 || num < 0)
                        throw new RedisException("LIMIT: Bad arguments");
                    req.Offset = (int)off; req.Num = (int)num;
                    i += 2;
                    break;
                case "SORTBY":
                    if (i + 1 >= args.Count) throw new RedisException("SORTBY: Expected an argument, but none provided");
                    req.SortBy = args[++i];
                    if (i + 1 < args.Count && (args[i + 1].Equals("ASC", StringComparison.OrdinalIgnoreCase) || args[i + 1].Equals("DESC", StringComparison.OrdinalIgnoreCase)))
                        req.SortAsc = args[++i].Equals("ASC", StringComparison.OrdinalIgnoreCase);
                    if (i + 1 < args.Count && args[i + 1].Equals("WITHCOUNT", StringComparison.OrdinalIgnoreCase)) i++;
                    break;
                case "RETURN":
                {
                    int n = ParseCount(args, i + 1, "RETURN");
                    req.Return = new();
                    int k = i + 2, end = i + 2 + n;
                    while (k < end)
                    {
                        var name = args[k++];
                        string? alias = null;
                        if (k + 1 < end + 1 && k < end && args[k].Equals("AS", StringComparison.OrdinalIgnoreCase))
                        {
                            if (k + 1 >= end) throw new RedisException("RETURN: AS must be followed by a name");
                            alias = args[k + 1];
                            k += 2;
                        }
                        req.Return.Add((name, alias));
                    }
                    i = end - 1;
                    break;
                }
                case "INKEYS":
                {
                    int n = ParseCount(args, i + 1, "INKEYS");
                    req.InKeys = args.Skip(i + 2).Take(n).ToList();
                    i += 1 + n;
                    break;
                }
                case "INFIELDS":
                {
                    int n = ParseCount(args, i + 1, "INFIELDS");
                    req.InFields = args.Skip(i + 2).Take(n).ToList();
                    i += 1 + n;
                    break;
                }
                case "FILTER":
                {
                    if (i + 3 >= args.Count) throw new RedisException("Bad arguments for FILTER: Expected an argument, but none provided");
                    var (lo, loEx) = Bound(args[i + 2]);
                    var (hi, hiEx) = Bound(args[i + 3]);
                    req.NumFilters.Add((args[i + 1], lo, loEx, hi, hiEx));
                    i += 3;
                    break;
                }
                case "GEOFILTER":
                {
                    if (i + 5 >= args.Count) throw new RedisException("Bad arguments for GEOFILTER: Expected an argument, but none provided");
                    if (!RStr.TryParseDouble(args[i + 2], out var lon) || !RStr.TryParseDouble(args[i + 3], out var lat) || !RStr.TryParseDouble(args[i + 4], out var rad))
                        throw new RedisException("Bad arguments for GEOFILTER: Could not parse number");
                    var mul = Geo.UnitToMeters(args[i + 5]) ?? throw new RedisException("Invalid GeoFilter unit");
                    req.GeoFilters.Add((args[i + 1], lon, lat, rad * mul));
                    i += 5;
                    break;
                }
                case "HIGHLIGHT":
                {
                    req.Highlight = true;
                    while (i + 1 < args.Count)
                    {
                        var o = args[i + 1].ToUpperInvariant();
                        if (o == "FIELDS")
                        {
                            int n = ParseCount(args, i + 2, "HIGHLIGHT FIELDS");
                            req.HighlightFields = args.Skip(i + 3).Take(n).ToList();
                            i += 2 + n;
                        }
                        else if (o == "TAGS" && i + 3 < args.Count) { req.HlOpen = args[i + 2]; req.HlClose = args[i + 3]; i += 3; }
                        else break;
                    }
                    break;
                }
                case "SUMMARIZE":
                {
                    while (i + 1 < args.Count)
                    {
                        var o = args[i + 1].ToUpperInvariant();
                        if (o == "FIELDS") { int n = ParseCount(args, i + 2, "SUMMARIZE FIELDS"); i += 2 + n; }
                        else if (o is "FRAGS" or "LEN" or "SEPARATOR" && i + 2 < args.Count) i += 2;
                        else break;
                    }
                    break;
                }
                default:
                    throw new RedisException($"Unknown argument `{args[i]}` at position {i - start + 1} for <main>");
            }
        }
        return req;
    }

    private static (double, bool) Bound(string s)
    {
        bool ex = s.StartsWith('(');
        if (ex) s = s[1..];
        if (!RStr.TryParseDouble(s, out var v)) throw new RedisException("Bad arguments for FILTER: Could not parse number");
        return (v, ex);
    }

    public static ParsedQuery ParseQuery(SearchIndex idx, string queryBin, int dialect, Dictionary<string, string> prms)
    {
        if (dialect >= 1 && dialect <= 4) idx.DialectStats[dialect - 1]++;
        return QueryParser.Parse(RStr.ToUtf8(queryBin), idx, dialect, prms);
    }

    /// <summary>Runs a query: returns matching documents (scored, KNN applied, filtered) in default order.</summary>
    public static List<SearchDoc> Execute(CommandContext ctx, SearchIndex idx, ParsedQuery q, QEnv env,
        List<string>? inKeys = null, SearchRequest? req = null)
    {
        idx.NumberOfUses++;
        var docs = idx.LoadDocs(ctx.Server);
        if (inKeys != null)
        {
            var set = new HashSet<string>(inKeys, StringComparer.Ordinal);
            docs = docs.Where(d => set.Contains(d.Key)).ToList();
        }
        if (req != null)
        {
            foreach (var (field, lo, loEx, hi, hiEx) in req.NumFilters)
            {
                var f = idx.FindField(field) ?? throw new RedisException($"Unknown field `{field}`");
                var node = new NumericNode(f, lo, loEx, hi, hiEx);
                docs = docs.Where(d => node.Match(d, env)).ToList();
            }
            foreach (var (field, lon, lat, m) in req.GeoFilters)
            {
                var f = idx.FindField(field) ?? throw new RedisException($"Unknown field `{field}`");
                var node = new GeoNode(f, lon, lat, m, "");
                docs = docs.Where(d => node.Match(d, env)).ToList();
            }
        }
        var matched = docs.Where(d => q.Root.Match(d, env)).ToList();
        foreach (var d in matched)
        {
            var s = q.Root.Score(d, env);
            d.Score = (s <= 0 ? 1 : s) * d.DocScore;
        }
        if (q.Knn != null)
        {
            var knn = q.Knn;
            var withDist = new List<(SearchDoc doc, double dist)>();
            foreach (var d in matched)
            {
                var v = d.Vector(knn.Field);
                if (v == null || v.Length != knn.Vector.Length) continue;
                withDist.Add((d, VectorMath.Distance(knn.Field.Metric, v, knn.Vector)));
            }
            matched = withDist.OrderBy(x => x.dist).Take(knn.K).Select(x =>
            {
                x.doc.SortDistance = x.dist;
                x.doc.Extra.Insert(0, new(knn.ScoreName, TextUtil.Num(x.dist)));
                return x.doc;
            }).ToList();
        }
        else
        {
            matched = matched.OrderByDescending(d => d.Score).ToList(); // stable: ties keep keyspace order
        }
        return matched;
    }

    /// <summary>Sort key for SORTBY: numbers for NUMERIC fields, normalized strings otherwise.</summary>
    public static object? SortValue(SearchDoc d, string name)
    {
        var n = name.StartsWith('@') ? name[1..] : name;
        foreach (var kv in d.Extra) if (kv.Key == n) return RStr.TryParseDouble(kv.Value, out var ev) ? ev : kv.Value;
        var f = d.Index.FindField(n);
        var raw = d.RawValue(n);
        if (raw == null) return null;
        if (f?.Type == FieldType.Numeric && RStr.TryParseDouble(raw, out var v)) return v;
        if (f != null && !f.Unf) return RStr.FromUtf8(RStr.ToUtf8(raw).ToLowerInvariant());
        return raw;
    }

    private static int CompareSort(object? a, object? b, bool asc)
    {
        if (a == null && b == null) return 0;
        if (a == null) return 1;
        if (b == null) return -1;
        int c = a is double x && b is double y ? x.CompareTo(y) : string.CompareOrdinal(Expr.ToStr(a), Expr.ToStr(b));
        return asc ? c : -c;
    }

    private static string Highlight(string raw, List<string> terms, SearchRequest req)
    {
        var text = RStr.ToUtf8(raw);
        var open = RStr.ToUtf8(req.HlOpen);
        var close = RStr.ToUtf8(req.HlClose);
        var sb = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            if (!TextUtil.IsTokenChar(text[i])) { sb.Append(text[i++]); continue; }
            int s = i;
            while (i < text.Length && TextUtil.IsTokenChar(text[i])) i++;
            var tok = text[s..i];
            var low = tok.ToLowerInvariant();
            bool hit = terms.Any(t => t == low || TextUtil.Stem(t) == TextUtil.Stem(low));
            if (hit) sb.Append(open).Append(tok).Append(close); else sb.Append(tok);
        }
        return RStr.FromUtf8(sb.ToString());
    }

    /// <summary>Fields returned for a document (KNN/yield values first).</summary>
    private static List<KeyValuePair<string, string>> DocFields(SearchDoc d, SearchRequest req, List<string> terms)
    {
        var res = new List<KeyValuePair<string, string>>();
        if (req.Return == null)
        {
            res.AddRange(d.Extra);
            res.AddRange(d.AllFields());
        }
        else
        {
            foreach (var (name, alias) in req.Return)
            {
                var n = name.StartsWith('@') ? name[1..] : name;
                string? v = null;
                foreach (var kv in d.Extra) if (kv.Key == n) v = kv.Value;
                v ??= d.RawValue(n);
                if (v != null) res.Add(new(alias ?? name, v));
            }
        }
        if (req.Highlight && terms.Count > 0)
        {
            for (int i = 0; i < res.Count; i++)
            {
                var f = d.Index.FindField(res[i].Key);
                if (f == null || f.Type != FieldType.Text) continue;
                if (req.HighlightFields != null && !req.HighlightFields.Contains(f.Name) && !req.HighlightFields.Contains(res[i].Key)) continue;
                res[i] = new(res[i].Key, Highlight(res[i].Value, terms, req));
            }
        }
        return res;
    }

    public static Reply DoSearch(CommandContext ctx, IReadOnlyList<string> args)
    {
        if (args.Count < 3) throw new RedisException(Errors.WrongArgs("ft.search"));
        var idx = Index(ctx, args[1], true);
        var req = ParseSearchRequest(ctx, args, 3);
        var q = ParseQuery(idx, req.Query, req.Dialect, req.Params);
        var env = new QEnv { Index = idx, Verbatim = req.Verbatim, InFields = req.InFields };
        var docs = Execute(ctx, idx, q, env, req.InKeys, req);
        if (req.SortBy != null)
        {
            var sname = req.SortBy.StartsWith('@') ? req.SortBy[1..] : req.SortBy;
            if (idx.FindField(sname) == null && !(docs.Count > 0 && docs[0].Extra.Any(e => e.Key == sname)) && q.Knn?.ScoreName != sname)
                throw new RedisException($"Property `{sname}` not loaded nor in schema");
            var keyed = docs.Select(d => (d, v: SortValue(d, sname))).ToList();
            var sorted = keyed.OrderBy(x => x, Comparer<(SearchDoc d, object? v)>.Create((a, b) => CompareSort(a.v, b.v, req.SortAsc))).ToList();
            docs = sorted.Select(x => x.d).ToList();
        }
        int total = docs.Count;
        var page = docs.Skip(req.Offset).Take(req.Num).ToList();
        var terms = new List<string>();
        q.Root.CollectTerms(terms);
        bool noContent = req.NoContent || req.Return is { Count: 0 };

        if (R3(ctx))
        {
            var results = new List<Reply>();
            foreach (var d in page)
            {
                var m = new List<(string, Reply)> { ("id", R.Bulk(d.Key)) };
                if (req.WithScores) m.Add(("score", R.Dbl(d.Score)));
                if (req.WithPayloads) m.Add(("payload", R.Nil));
                if (req.WithSortKeys && req.SortBy != null) m.Add(("sortkey", SortKeyReply(d, req.SortBy)));
                if (!noContent)
                {
                    m.Add(("extra_attributes", R.Map(DocFields(d, req, terms).Select(kv => new KeyValuePair<Reply, Reply>(R.Bulk(kv.Key), R.Bulk(kv.Value))))));
                    m.Add(("values", R.EmptyArray));
                }
                results.Add(R.Map(m.ToArray()));
            }
            return R.Map(
                ("attributes", R.EmptyArray),
                ("warning", R.EmptyArray),
                ("total_results", R.Int(total)),
                ("format", R.Simple("STRING")),
                ("results", R.Arr(results)));
        }
        var res = new List<Reply> { R.Int(total) };
        foreach (var d in page)
        {
            res.Add(R.Bulk(d.Key));
            if (req.WithScores) res.Add(R.Dbl(d.Score));
            if (req.WithPayloads) res.Add(R.Nil);
            if (req.WithSortKeys && req.SortBy != null) res.Add(SortKeyReply(d, req.SortBy));
            if (!noContent)
                res.Add(R.Arr(DocFields(d, req, terms).SelectMany(kv => new[] { R.Bulk(kv.Key), R.Bulk(kv.Value) })));
        }
        return R.Arr(res);
    }

    private static Reply SortKeyReply(SearchDoc d, string sortBy)
    {
        var v = SortValue(d, sortBy);
        return v switch
        {
            null => R.Nil,
            double x => R.Bulk("#" + TextUtil.Num(x)),
            _ => R.Bulk("$" + Expr.ToStr(v)),
        };
    }

    [RedisCommand("ft.search", -3, "readonly", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Searches the index with a textual query, returning either documents or just ids")]
    public static Reply Search(CommandContext ctx) => DoSearch(ctx, ctx.Args);

    // ------------------------------------------------------------------ FT.EXPLAIN / EXPLAINCLI / PROFILE

    private static string ExplainText(CommandContext ctx)
    {
        var idx = Index(ctx, ctx.Arg(1), true);
        var prms = new Dictionary<string, string>(StringComparer.Ordinal);
        int dialect = DefaultDialect(ctx);
        var args = ctx.Args;
        for (int i = 3; i < args.Count; i++)
            if (!CommonOption(args, ref i, prms, ref dialect)) throw new RedisException($"Unknown argument `{args[i]}`");
        var q = QueryParser.Parse(RStr.ToUtf8(ctx.Arg(2)), idx, dialect, prms);
        var sb = new StringBuilder();
        if (q.Knn != null)
        {
            sb.Append($"VECTOR {{K={q.Knn.K} nearest vectors to `vector` in @{q.Knn.Field.Name}, yields distance as `{q.Knn.ScoreName}`}}\n");
            if (q.Root is not AllNode) q.Root.Explain(sb, 1);
        }
        else q.Root.Explain(sb, 0);
        return RStr.FromUtf8(sb.ToString());
    }

    [RedisCommand("ft.explain", -3, "readonly", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Returns the execution plan for a complex query")]
    public static Reply Explain(CommandContext ctx) => R.Bulk(ExplainText(ctx));

    [RedisCommand("ft.explaincli", -3, "readonly", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Returns the execution plan for a complex query")]
    public static Reply ExplainCli(CommandContext ctx)
        => R.BulkArr(ExplainText(ctx).Split('\n'));

    [RedisCommand("ft.profile", -5, "readonly", 0, 0, 0, Group = "search", Since = "2.2.0",
        Summary = "Performs a FT.SEARCH or FT.AGGREGATE command and collects performance information")]
    public static Reply Profile(CommandContext ctx)
    {
        var kind = ctx.ArgUpper(2);
        if (kind is not ("SEARCH" or "AGGREGATE")) throw new RedisException("No `SEARCH` or `AGGREGATE` provided");
        int i = 3;
        if (i < ctx.Argc && ctx.ArgIs(i, "LIMITED")) i++;
        if (i >= ctx.Argc || !ctx.ArgIs(i, "QUERY")) throw new RedisException("The QUERY keyword is expected");
        if (i + 1 >= ctx.Argc) throw new RedisException("The query string is expected");
        var args = new List<string> { kind == "SEARCH" ? "FT.SEARCH" : "FT.AGGREGATE", ctx.Arg(1) };
        args.AddRange(ctx.Args.Skip(i + 1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = kind == "SEARCH" ? DoSearch(ctx, args) : AggregateCommands.DoAggregate(ctx, args);
        var ms = R.Dbl(Math.Round(sw.Elapsed.TotalMilliseconds, 3));
        var shard = R.Map(
            ("Total profile time", ms),
            ("Parsing time", R.Dbl(0)),
            ("Pipeline creation time", R.Dbl(0)),
            ("Warning", R.Bulk("None")),
            ("Iterators profile", R.Map(("Type", R.Bulk("SCAN")), ("Time", ms), ("Counter", R.Int(0)))),
            ("Result processors profile", R.Arr(
                R.Map(("Type", R.Bulk("Index")), ("Time", R.Dbl(0)), ("Counter", R.Int(0))),
                R.Map(("Type", R.Bulk("Scorer")), ("Time", R.Dbl(0)), ("Counter", R.Int(0))),
                R.Map(("Type", R.Bulk("Sorter")), ("Time", R.Dbl(0)), ("Counter", R.Int(0))),
                R.Map(("Type", R.Bulk("Loader")), ("Time", R.Dbl(0)), ("Counter", R.Int(0))))));
        var profile = R.Map(("Shards", R.Arr(shard)), ("Coordinator", R.EmptyArray));
        if (R3(ctx)) return R.Map(("Results", result), ("Profile", profile));
        return R.Arr(result, profile);
    }

    // ------------------------------------------------------------------ FT.SPELLCHECK

    [RedisCommand("ft.spellcheck", -3, "readonly", 0, 0, 0, Group = "search", Since = "1.4.0",
        Summary = "Performs spelling correction on a query, returning suggestions for misspelled terms")]
    public static Reply SpellCheck(CommandContext ctx)
    {
        var st = State(ctx);
        var idx = Index(ctx, ctx.Arg(1), true);
        int distance = 1;
        var include = new List<string>();
        var exclude = new List<string>();
        var prms = new Dictionary<string, string>(StringComparer.Ordinal);
        int dialect = DefaultDialect(ctx);
        var args = ctx.Args;
        for (int i = 3; i < args.Count; i++)
        {
            if (CommonOption(args, ref i, prms, ref dialect)) continue;
            if (ctx.ArgIs(i, "DISTANCE") && i + 1 < args.Count)
            {
                if (!int.TryParse(args[++i], out distance) || distance < 1 || distance > 4)
                    throw new RedisException("DISTANCE argument should be between 1 to 4");
            }
            else if (ctx.ArgIs(i, "TERMS") && i + 2 < args.Count)
            {
                var mode = args[++i].ToUpperInvariant();
                var dict = args[++i];
                if (mode == "INCLUDE") include.Add(dict);
                else if (mode == "EXCLUDE") exclude.Add(dict);
                else throw new RedisException("bad format of TERMS argument");
            }
            else throw new RedisException($"Unknown argument `{args[i]}`");
        }
        var q = QueryParser.Parse(RStr.ToUtf8(ctx.Arg(2)), idx, dialect, prms);
        var terms = new List<string>();
        q.Root.CollectTerms(terms);
        var docs = idx.LoadDocs(ctx.Server);
        var docFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in docs)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in idx.Fields.Where(f => f.Type == FieldType.Text))
                foreach (var t in d.Texts(f)) foreach (var tok in TextUtil.Tokenize(t)) seen.Add(tok);
            foreach (var t in seen) docFreq[t] = docFreq.GetValueOrDefault(t) + 1;
        }
        var excluded = new HashSet<string>(exclude.SelectMany(dn => st.Dicts.GetValueOrDefault(dn) ?? new SortedSet<string>()).Select(x => RStr.ToUtf8(x).ToLowerInvariant()));
        var includeTerms = include.SelectMany(dn => st.Dicts.GetValueOrDefault(dn) ?? new SortedSet<string>()).Select(x => RStr.ToUtf8(x).ToLowerInvariant()).Distinct().ToList();
        var results = new List<(string term, List<(double score, string sugg)> suggs)>();
        foreach (var term in terms.Distinct())
        {
            if (docFreq.ContainsKey(term) || excluded.Contains(term) || includeTerms.Contains(term)) continue;
            var suggs = new List<(double, string)>();
            foreach (var (cand, df) in docFreq)
                if (TextUtil.Levenshtein(cand, term) <= distance && !excluded.Contains(cand))
                    suggs.Add((docs.Count == 0 ? 0 : (double)df / docs.Count, cand));
            foreach (var cand in includeTerms)
                if (TextUtil.Levenshtein(cand, term) <= distance && suggs.All(s => s.Item2 != cand)) suggs.Add((0, cand));
            suggs = suggs.OrderByDescending(s => s.Item1).ThenBy(s => s.Item2, StringComparer.Ordinal).ToList();
            results.Add((term, suggs));
        }
        if (R3(ctx))
        {
            return R.Map(("results", R.Map(results.Select(r => new KeyValuePair<Reply, Reply>(
                R.Bulk(RStr.FromUtf8(r.term)),
                R.Arr(r.suggs.Select(s => R.Map((R.Bulk(RStr.FromUtf8(s.sugg)), R.Dbl(s.score)))))))))) ;
        }
        return R.Arr(results.Select(r => R.Arr(R.Bulk("TERM"), R.Bulk(RStr.FromUtf8(r.term)),
            R.Arr(r.suggs.Select(s => R.Arr(R.Bulk(TextUtil.Num(s.score)), R.Bulk(RStr.FromUtf8(s.sugg))))))));
    }

    // ------------------------------------------------------------------ dictionaries / synonyms

    [RedisCommand("ft.dictadd", -3, "write denyoom", 0, 0, 0, Group = "search", Since = "1.4.0",
        Summary = "Adds terms to a dictionary")]
    public static Reply DictAdd(CommandContext ctx)
    {
        var st = State(ctx);
        if (!st.Dicts.TryGetValue(ctx.Arg(1), out var d)) st.Dicts[ctx.Arg(1)] = d = new SortedSet<string>(StringComparer.Ordinal);
        int n = 0;
        for (int i = 2; i < ctx.Argc; i++) if (d.Add(ctx.Arg(i))) n++;
        if (n > 0) ctx.Server.Dirty++;
        return R.Int(n);
    }

    [RedisCommand("ft.dictdel", -3, "write", 0, 0, 0, Group = "search", Since = "1.4.0",
        Summary = "Deletes terms from a dictionary")]
    public static Reply DictDel(CommandContext ctx)
    {
        var st = State(ctx);
        if (!st.Dicts.TryGetValue(ctx.Arg(1), out var d)) return R.Zero;
        int n = 0;
        for (int i = 2; i < ctx.Argc; i++) if (d.Remove(ctx.Arg(i))) n++;
        if (d.Count == 0) st.Dicts.Remove(ctx.Arg(1));
        if (n > 0) ctx.Server.Dirty++;
        return R.Int(n);
    }

    [RedisCommand("ft.dictdump", 2, "readonly", 0, 0, 0, Group = "search", Since = "1.4.0",
        Summary = "Dumps all terms in the given dictionary")]
    public static Reply DictDump(CommandContext ctx)
    {
        if (!State(ctx).Dicts.TryGetValue(ctx.Arg(1), out var d)) throw new RedisException("could not open dict key");
        return R.BulkSet(d.ToList());
    }

    [RedisCommand("ft.synupdate", -4, "write denyoom", 0, 0, 0, Group = "search", Since = "1.2.0",
        Summary = "Creates or updates a synonym group with additional terms")]
    public static Reply SynUpdate(CommandContext ctx)
    {
        ApplyDefinition(State(ctx), ctx.Args, ctx.Client.DbIndex);
        ctx.Server.Dirty++;
        return R.Ok;
    }

    [RedisCommand("ft.syndump", 2, "readonly", 0, 0, 0, Group = "search", Since = "1.2.0",
        Summary = "Dumps the contents of a synonym group")]
    public static Reply SynDump(CommandContext ctx)
    {
        var idx = Index(ctx, ctx.Arg(1));
        var byTerm = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (gid, terms) in idx.Synonyms)
            foreach (var t in terms)
            {
                if (!byTerm.TryGetValue(t, out var l)) { byTerm[t] = l = new List<string>(); order.Add(t); }
                l.Add(gid);
            }
        return R.Map(order.Select(t => new KeyValuePair<Reply, Reply>(R.Bulk(RStr.FromUtf8(t)), R.BulkArr(byTerm[t]))));
    }

    // ------------------------------------------------------------------ FT.CONFIG

    [RedisCommand("ft.config", -2, "admin", 0, 0, 0, Group = "search", Since = "1.0.0",
        Summary = "Configures runtime parameters (deprecated, use CONFIG SET)")]
    public static Reply Config(CommandContext ctx)
    {
        var st = State(ctx);
        var sub = ctx.ArgUpper(1);
        if (sub == "GET" && ctx.Argc == 3)
        {
            var pat = ctx.Arg(2);
            var items = st.Config.Where(kv => TextUtil.Glob(pat, kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            if (R3(ctx))
                return R.Map(items.Select(kv => new KeyValuePair<Reply, Reply>(R.Bulk(kv.Key), R.Bulk(kv.Value))));
            return R.Arr(items.Select(kv => R.Arr(R.Bulk(kv.Key), R.Bulk(kv.Value))));
        }
        if (sub == "SET" && ctx.Argc >= 4)
        {
            var name = ctx.Arg(2);
            if (!st.Config.ContainsKey(name)) throw new RedisException("Invalid option");
            st.Config[name] = ctx.Arg(3);
            return R.Ok;
        }
        if (sub == "HELP" && ctx.Argc == 3)
        {
            var name = ctx.Arg(2);
            if (!st.Config.TryGetValue(name, out var v)) return R.EmptyArray;
            return R.Arr(R.Arr(R.Bulk(name.ToUpperInvariant()), R.Bulk("Description"), R.Bulk(name), R.Bulk("Value"), R.Bulk(v)));
        }
        throw new RedisException(Errors.WrongArgs("ft.config"));
    }
}
