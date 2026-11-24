using System.Globalization;
using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Modules.Search;

public sealed class AggregateCursor
{
    public long Id;
    public string Index = "";
    public List<AggRow> Rows = new();
    public int Pos;
    public int Count;
    public long Total;
}

/// <summary>FT.AGGREGATE pipeline (LOAD, GROUPBY/REDUCE, APPLY, FILTER, SORTBY, LIMIT) and FT.CURSOR.</summary>
public static class AggregateCommands
{
    private abstract class Step;
    private sealed class LoadStep : Step { public List<(string Name, string Alias)>? Fields; }
    private sealed class GroupStep : Step { public List<string> Keys = new(); public List<Reducer> Reducers = new(); }
    private sealed class ApplyStep : Step { public required Expr Expr; public required string Alias; }
    private sealed class FilterStep : Step { public required Expr Expr; }
    private sealed class SortStep : Step { public List<(string Field, bool Asc)> Keys = new(); public int Max = -1; }
    private sealed class LimitStep : Step { public int Offset, Num; }

    private sealed class Reducer
    {
        public string Name = "";
        public List<string> Args = new();
        public string Alias = "";
    }

    private static string Strip(string f) => f.StartsWith('@') ? f[1..] : f;

    private static int Count(IReadOnlyList<string> args, int i, string what)
    {
        if (i >= args.Count || !RStr.TryParseLong(args[i], out var n) || n < 0)
            throw new RedisException($"Bad arguments for {what}: Expected an argument, but none provided");
        if (i + 1 + n > args.Count) throw new RedisException($"Bad arguments for {what}: Expected an argument, but none provided");
        return (int)n;
    }

    public static Reply DoAggregate(CommandContext ctx, IReadOnlyList<string> args)
    {
        if (args.Count < 3) throw new RedisException(Errors.WrongArgs("ft.aggregate"));
        var st = SearchCommands.State(ctx);
        var idx = SearchCommands.Index(ctx, args[1], true);
        var steps = new List<Step>();
        var prms = new Dictionary<string, string>(StringComparer.Ordinal);
        int dialect = SearchCommands.DefaultDialect(ctx);
        bool verbatim = false, withCursor = false, addScores = false;
        int cursorCount = 1000;
        for (int i = 3; i < args.Count; i++)
        {
            var a = args[i].ToUpperInvariant();
            switch (a)
            {
                case "VERBATIM": verbatim = true; break;
                case "ADDSCORES": addScores = true; break;
                case "SCORER": case "TIMEOUT": i++; break;
                case "DIALECT":
                    if (i + 1 >= args.Count || !int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out dialect) || dialect < 1 || dialect > 4)
                        throw new RedisException("DIALECT requires a non negative integer >=1 and <= 4");
                    i++;
                    break;
                case "PARAMS":
                {
                    int n = Count(args, i + 1, "PARAMS");
                    if (n % 2 != 0) throw new RedisException("Parameters must be specified in PARAM VALUE pairs");
                    for (int k = 0; k < n; k += 2) prms[RStr.ToUtf8(args[i + 2 + k])] = args[i + 3 + k];
                    i += 1 + n;
                    break;
                }
                case "LOAD":
                {
                    if (i + 1 < args.Count && args[i + 1] == "*") { steps.Add(new LoadStep()); i++; break; }
                    int n = Count(args, i + 1, "LOAD");
                    var load = new LoadStep { Fields = new() };
                    int k = i + 2, end = i + 2 + n;
                    while (k < end)
                    {
                        var name = Strip(args[k++]);
                        var alias = name;
                        if (k + 1 < end + 1 && k < end && args[k].Equals("AS", StringComparison.OrdinalIgnoreCase) && k + 1 < end)
                        {
                            alias = args[k + 1];
                            k += 2;
                        }
                        load.Fields.Add((name, alias));
                    }
                    steps.Add(load);
                    i = end - 1;
                    break;
                }
                case "GROUPBY":
                {
                    int n = Count(args, i + 1, "GROUPBY");
                    var g = new GroupStep();
                    for (int k = 0; k < n; k++)
                    {
                        var f = args[i + 2 + k];
                        if (!f.StartsWith('@')) throw new RedisException($"Bad arguments for GROUPBY: Unknown property `{f}`. Did you mean `@{f}`?");
                        g.Keys.Add(Strip(f));
                    }
                    i += 1 + n;
                    while (i + 1 < args.Count && args[i + 1].Equals("REDUCE", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 3 >= args.Count) throw new RedisException("Bad arguments for REDUCE: Expected an argument, but none provided");
                        var r = new Reducer { Name = args[i + 2].ToUpperInvariant() };
                        int na = Count(args, i + 3, "REDUCE");
                        r.Args = args.Skip(i + 4).Take(na).ToList();
                        i += 3 + na;
                        if (i + 2 < args.Count && args[i + 1].Equals("AS", StringComparison.OrdinalIgnoreCase))
                        {
                            r.Alias = args[i + 2];
                            i += 2;
                        }
                        else r.Alias = "__generated_alias" + r.Name.ToLowerInvariant() + string.Join(",", r.Args.Select(Strip));
                        ValidateReducer(r);
                        g.Reducers.Add(r);
                    }
                    steps.Add(g);
                    break;
                }
                case "APPLY":
                {
                    if (i + 1 >= args.Count) throw new RedisException("Bad arguments for APPLY: Expected an argument, but none provided");
                    var expr = Expr.Parse(RStr.ToUtf8(args[i + 1]));
                    if (i + 3 >= args.Count || !args[i + 2].Equals("AS", StringComparison.OrdinalIgnoreCase))
                        throw new RedisException("AS is required for APPLY");
                    steps.Add(new ApplyStep { Expr = expr, Alias = args[i + 3] });
                    i += 3;
                    break;
                }
                case "FILTER":
                    if (i + 1 >= args.Count) throw new RedisException("Bad arguments for FILTER: Expected an argument, but none provided");
                    steps.Add(new FilterStep { Expr = Expr.Parse(RStr.ToUtf8(args[++i])) });
                    break;
                case "SORTBY":
                {
                    int n = Count(args, i + 1, "SORTBY");
                    var s = new SortStep();
                    var toks = args.Skip(i + 2).Take(n).ToList();
                    for (int k = 0; k < toks.Count; k++)
                    {
                        if (!toks[k].StartsWith('@')) throw new RedisException("MISSING ASC or DESC after sort field");
                        var field = Strip(toks[k]);
                        bool asc = true;
                        if (k + 1 < toks.Count && (toks[k + 1].Equals("ASC", StringComparison.OrdinalIgnoreCase) || toks[k + 1].Equals("DESC", StringComparison.OrdinalIgnoreCase)))
                            asc = toks[++k].Equals("ASC", StringComparison.OrdinalIgnoreCase);
                        s.Keys.Add((field, asc));
                    }
                    i += 1 + n;
                    if (i + 2 < args.Count && args[i + 1].Equals("MAX", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(args[i + 2], out s.Max)) throw new RedisException("Bad arguments for MAX: Value is not an integer");
                        i += 2;
                    }
                    steps.Add(s);
                    break;
                }
                case "LIMIT":
                    if (i + 2 >= args.Count || !int.TryParse(args[i + 1], out var off) || !int.TryParse(args[i + 2], out var num) || off < 0 || num < 0)
                        throw new RedisException("LIMIT: Bad arguments");
                    steps.Add(new LimitStep { Offset = off, Num = num });
                    i += 2;
                    break;
                case "WITHCURSOR":
                    withCursor = true;
                    while (i + 2 < args.Count + 1 && i + 1 < args.Count)
                    {
                        var o = args[i + 1].ToUpperInvariant();
                        if (o == "COUNT" && i + 2 < args.Count) { if (!int.TryParse(args[i + 2], out cursorCount) || cursorCount <= 0) throw new RedisException("Bad arguments for COUNT: Value is not an integer"); i += 2; }
                        else if (o == "MAXIDLE" && i + 2 < args.Count) i += 2;
                        else break;
                    }
                    break;
                default:
                    throw new RedisException($"Unknown argument `{args[i]}` at position {i - 2} for <main>");
            }
        }

        var q = SearchCommands.ParseQuery(idx, args[2], dialect, prms);
        var env = new QEnv { Index = idx, Verbatim = verbatim };
        var docs = SearchCommands.Execute(ctx, idx, q, env);
        var rows = docs.Select(d =>
        {
            var r = new AggRow { Doc = d };
            foreach (var kv in d.Extra) r.Set(kv.Key, kv.Value);
            if (addScores) r.Set("__score", d.Score);
            return r;
        }).ToList();

        foreach (var step in steps) rows = Apply(step, rows);
        long total = rows.Count;
        _ = st;

        if (withCursor)
        {
            var cur = new AggregateCursor { Id = st.NextCursorId++, Index = idx.Name, Rows = rows, Count = cursorCount, Total = total };
            st.Cursors[cur.Id] = cur;
            return ReadCursor(ctx, cur, cursorCount);
        }
        return RowsReply(ctx, total, rows);
    }

    private static void ValidateReducer(Reducer r)
    {
        int expected = r.Name switch
        {
            "COUNT" => 0,
            "COUNT_DISTINCT" or "COUNT_DISTINCTISH" or "SUM" or "MIN" or "MAX" or "AVG" or "TOLIST" or "STDDEV" => 1,
            "QUANTILE" or "RANDOM_SAMPLE" => 2,
            "FIRST_VALUE" => -1,
            _ => throw new RedisException($"Bad arguments for REDUCE: No such reducer `{r.Name}`"),
        };
        if (expected >= 0 && r.Args.Count != expected) throw new RedisException($"Bad arguments for {r.Name}: Bad arguments count");
        if (r.Name == "FIRST_VALUE" && r.Args.Count is not (1 or 3 or 4)) throw new RedisException("Bad arguments for FIRST_VALUE: Bad arguments count");
    }

    private static object? Value(AggRow r, string field) => new ExprContext(null, r).Resolve(Strip(field));

    private static List<AggRow> Apply(Step step, List<AggRow> rows)
    {
        switch (step)
        {
            case LoadStep load:
                foreach (var r in rows)
                {
                    if (r.Doc == null) continue;
                    if (load.Fields == null)
                    {
                        foreach (var kv in r.Doc.AllFields()) r.Set(kv.Key, kv.Value);
                        continue;
                    }
                    foreach (var (name, alias) in load.Fields)
                    {
                        if (name == "__key") { r.Set(alias, r.Doc.Key); continue; }
                        var v = r.Doc.RawValue(name);
                        if (v != null) r.Set(alias, v);
                    }
                }
                return rows;
            case ApplyStep ap:
                foreach (var r in rows) r.Set(ap.Alias, ap.Expr.Eval(new ExprContext(null, r)));
                return rows;
            case FilterStep fs:
                return rows.Where(r => Expr.Truthy(fs.Expr.Eval(new ExprContext(null, r)))).ToList();
            case LimitStep ls:
                return rows.Skip(ls.Offset).Take(ls.Num).ToList();
            case SortStep ss:
            {
                var cmp = Comparer<AggRow>.Create((a, b) =>
                {
                    foreach (var (f, asc) in ss.Keys)
                    {
                        var x = Value(a, f);
                        var y = Value(b, f);
                        if (x == null || y == null)
                        {
                            if (x == null && y == null) continue;
                            return x == null ? 1 : -1;
                        }
                        int c = Expr.CompareValues(x, y);
                        if (c != 0) return asc ? c : -c;
                    }
                    return 0;
                });
                var sorted = rows.OrderBy(r => r, cmp).ToList();
                return ss.Max >= 0 ? sorted.Take(ss.Max).ToList() : sorted;
            }
            case GroupStep g:
            {
                var groups = new List<(List<object?> key, List<AggRow> rows)>();
                var index = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var r in rows)
                {
                    var keyVals = g.Keys.Select(k => Value(r, k)).ToList();
                    var keyStr = string.Join("\u0000", keyVals.Select(v => v == null ? "\u0001null" : Expr.ToStr(v)));
                    if (!index.TryGetValue(keyStr, out var gi))
                    {
                        gi = groups.Count;
                        index[keyStr] = gi;
                        groups.Add((keyVals, new List<AggRow>()));
                    }
                    groups[gi].rows.Add(r);
                }
                var res = new List<AggRow>();
                foreach (var (key, members) in groups)
                {
                    var row = new AggRow();
                    for (int k = 0; k < g.Keys.Count; k++) row.Set(g.Keys[k], key[k]);
                    foreach (var red in g.Reducers) row.Set(red.Alias, Reduce(red, members));
                    res.Add(row);
                }
                return res;
            }
        }
        return rows;
    }

    private static object? Reduce(Reducer r, List<AggRow> rows)
    {
        List<object?> Vals() => rows.Select(x => Value(x, r.Args[0])).Where(v => v != null).ToList();
        List<double> Nums() => Vals().Select(Expr.ToNum).Where(v => v != null).Select(v => v!.Value).ToList();
        switch (r.Name)
        {
            case "COUNT": return (double)rows.Count;
            case "COUNT_DISTINCT":
            case "COUNT_DISTINCTISH":
                return (double)Vals().Select(Expr.ToStr).Distinct(StringComparer.Ordinal).Count();
            case "SUM": return Nums().Sum();
            case "MIN": { var n = Nums(); return n.Count == 0 ? double.PositiveInfinity : n.Min(); }
            case "MAX": { var n = Nums(); return n.Count == 0 ? double.NegativeInfinity : n.Max(); }
            case "AVG": { var n = Nums(); return n.Count == 0 ? double.NaN : n.Average(); }
            case "STDDEV":
            {
                var n = Nums();
                if (n.Count < 2) return 0.0;
                var avg = n.Average();
                return Math.Sqrt(n.Sum(x => (x - avg) * (x - avg)) / (n.Count - 1));
            }
            case "QUANTILE":
            {
                var n = Nums().OrderBy(x => x).ToList();
                if (n.Count == 0 || !RStr.TryParseDouble(r.Args[1], out var q)) return null;
                double pos = q * (n.Count - 1);
                int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
                return n[lo] + (n[hi] - n[lo]) * (pos - lo);
            }
            case "TOLIST":
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var list = new List<object?>();
                foreach (var v in Vals()) if (seen.Add(Expr.ToStr(v)!)) list.Add(v);
                return list;
            }
            case "RANDOM_SAMPLE":
            {
                int n = int.TryParse(r.Args[1], out var k) ? k : 1;
                return Vals().Take(n).ToList();
            }
            case "FIRST_VALUE":
            {
                IEnumerable<AggRow> ordered = rows;
                if (r.Args.Count >= 3 && r.Args[1].Equals("BY", StringComparison.OrdinalIgnoreCase))
                {
                    bool asc = r.Args.Count < 4 || r.Args[3].Equals("ASC", StringComparison.OrdinalIgnoreCase);
                    var by = r.Args[2];
                    ordered = rows.OrderBy(x => x, Comparer<AggRow>.Create((a, b) =>
                    {
                        var x = Value(a, by); var y = Value(b, by);
                        if (x == null || y == null) return x == null ? (y == null ? 0 : 1) : -1;
                        int c = Expr.CompareValues(x, y);
                        return asc ? c : -c;
                    }));
                }
                foreach (var row in ordered) { var v = Value(row, r.Args[0]); if (v != null) return v; }
                return null;
            }
        }
        return null;
    }

    private static Reply ValueReply(object? v) => v switch
    {
        null => R.Nil,
        double d => R.Bulk(TextUtil.Num(d)),
        string s => R.Bulk(s),
        List<object?> l => R.Arr(l.Select(ValueReply)),
        _ => R.Bulk(v.ToString()),
    };

    private static Reply RowsReply(CommandContext ctx, long total, IEnumerable<AggRow> rows)
    {
        if (ctx.Client.Protocol >= 3)
        {
            var results = rows.Select(r => R.Map(
                ("extra_attributes", R.Map(r.Fields.Select(kv => new KeyValuePair<Reply, Reply>(R.Bulk(kv.Key), ValueReply(kv.Value))))),
                ("values", R.EmptyArray))).ToList();
            return R.Map(
                ("attributes", R.EmptyArray),
                ("warning", R.EmptyArray),
                ("total_results", R.Int(total)),
                ("format", R.Simple("STRING")),
                ("results", R.Arr(results)));
        }
        var res = new List<Reply> { R.Int(total) };
        foreach (var r in rows)
            res.Add(R.Arr(r.Fields.SelectMany(kv => new[] { R.Bulk(kv.Key), ValueReply(kv.Value) })));
        return R.Arr(res);
    }

    private static Reply ReadCursor(CommandContext ctx, AggregateCursor cur, int count)
    {
        var st = SearchCommands.State(ctx);
        var batch = cur.Rows.Skip(cur.Pos).Take(count).ToList();
        cur.Pos += batch.Count;
        long id = cur.Id;
        if (cur.Pos >= cur.Rows.Count) { st.Cursors.Remove(cur.Id); id = 0; }
        return R.Arr(RowsReply(ctx, cur.Total, batch), R.Int(id));
    }

    [RedisCommand("ft.aggregate", -3, "readonly", 0, 0, 0, Group = "search", Since = "1.1.0",
        Summary = "Run a search query on an index and perform aggregate transformations on the results")]
    public static Reply Aggregate(CommandContext ctx) => DoAggregate(ctx, ctx.Args);

    [RedisCommand("ft.cursor", -2, "readonly", 0, 0, 0, Group = "search", Since = "1.1.0",
        Summary = "Reads from or deletes a cursor")]
    public static Reply Cursor(CommandContext ctx)
    {
        var sub = ctx.ArgUpper(1);
        if (sub is not ("READ" or "DEL" or "GC")) throw new RedisException($"Unknown subcommand '{ctx.Arg(1)}'");
        if (sub == "GC") return R.Zero;
        if (ctx.Argc < 4) throw new RedisException(Errors.WrongArgs("ft.cursor|" + sub.ToLowerInvariant()));
        SearchCommands.Index(ctx, ctx.Arg(2), true);
        if (!RStr.TryParseLong(ctx.Arg(3), out var id)) throw new RedisException("Bad cursor ID");
        var st = SearchCommands.State(ctx);
        if (!st.Cursors.TryGetValue(id, out var cur) || cur.Index != SearchCommands.Index(ctx, ctx.Arg(2), true).Name)
            throw new RedisException("Cursor not found, id: " + id);
        if (sub == "DEL")
        {
            st.Cursors.Remove(id);
            return R.Ok;
        }
        int count = cur.Count;
        if (ctx.Argc >= 6 && ctx.ArgIs(4, "COUNT")) count = ctx.ArgInt(5);
        return ReadCursor(ctx, cur, count);
    }
}
