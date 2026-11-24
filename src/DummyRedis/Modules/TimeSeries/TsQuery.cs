using DummyRedis.Protocol;
using DummyRedis.Server;

namespace DummyRedis.Modules.TimeSeries;

public static class Aggregation
{
    public static readonly string[] Names = ["avg", "sum", "min", "max", "range", "count", "first", "last", "std.p", "std.s", "var.p", "var.s", "twa"];
    public static readonly string[] Reducers = ["avg", "sum", "min", "max", "range", "count", "std.p", "std.s", "var.p", "var.s"];

    public static string? Parse(string s)
    {
        var l = s.ToLowerInvariant();
        return Array.IndexOf(Names, l) >= 0 ? l : null;
    }

    public static long BucketStart(long ts, long duration, long align)
    {
        long diff = ts - align;
        return ts - ((diff % duration + duration) % duration);
    }

    /// <summary>Reduces plain values (all aggregators except twa).</summary>
    public static double Reduce(string agg, IReadOnlyList<double> v)
    {
        int n = v.Count;
        switch (agg)
        {
            case "count": return n;
            case "sum": return v.Sum();
            case "first": return v[0];
            case "last": return v[^1];
        }
        if (n == 0) return double.NaN;
        switch (agg)
        {
            case "avg": return v.Sum() / n;
            case "min": return v.Min();
            case "max": return v.Max();
            case "range": return v.Max() - v.Min();
        }
        double mean = v.Sum() / n;
        double sq = v.Sum(x => (x - mean) * (x - mean));
        return agg switch
        {
            "var.p" => sq / n,
            "var.s" => n == 1 ? 0 : sq / (n - 1),
            "std.p" => Math.Sqrt(sq / n),
            "std.s" => n == 1 ? 0 : Math.Sqrt(sq / (n - 1)),
            _ => double.NaN,
        };
    }

    /// <summary>Aggregates the samples of one bucket [start, end). prev/next are the neighbours outside the bucket (twa).</summary>
    public static double Compute(string agg, List<Sample> s, long start, long end, Sample? prev, Sample? next)
    {
        if (agg != "twa") return Reduce(agg, s.Select(x => x.Val).ToList());
        return Twa(s, start, end, prev, next);
    }

    private static double Interp(Sample a, Sample b, long t)
        => b.Ts == a.Ts ? a.Val : a.Val + (b.Val - a.Val) * (t - a.Ts) / (double)(b.Ts - a.Ts);

    private static double Twa(List<Sample> s, long start, long end, Sample? prev, Sample? next)
    {
        if (s.Count == 0) return double.NaN;
        var pts = new List<(double t, double v)>();
        if (prev is { } p && s[0].Ts > start) pts.Add((start, Interp(p, s[0], start)));
        foreach (var x in s) pts.Add((x.Ts, x.Val));
        if (next is { } q && s[^1].Ts < end) pts.Add((end, Interp(s[^1], q, end)));
        if (pts.Count == 1) return pts[0].v;
        double area = 0;
        for (int i = 1; i < pts.Count; i++) area += (pts[i].t - pts[i - 1].t) * (pts[i].v + pts[i - 1].v) / 2;
        double span = pts[^1].t - pts[0].t;
        return span == 0 ? pts.Average(x => x.v) : area / span;
    }
}

/// <summary>Parsed TS.RANGE / TS.MRANGE / TS.MGET options.</summary>
public sealed class RangeOptions
{
    public long From, To = long.MaxValue;
    public bool FromMinus, ToPlus;
    public bool Latest;
    public HashSet<long>? FilterTs;
    public double? MinValue, MaxValue;
    public long? Count;
    public string? Agg;
    public long Bucket;
    public long Align;
    /// <summary>0 = start, 1 = end, 2 = mid.</summary>
    public int BucketTs;
    public bool Empty;
    public bool WithLabels;
    public List<string>? SelectedLabels;
    public List<string> Filters = new();
    public string? GroupBy, Reducer;

    public static long ParseTs(string s, bool start)
    {
        if (start && s == "-") return 0;
        if (!start && s == "+") return long.MaxValue;
        if (!RStr.TryParseLong(s, out var v) || v < 0)
            throw new RedisException(start ? "ERR TSDB: wrong fromTimestamp" : "ERR TSDB: wrong toTimestamp");
        return v;
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "LATEST", "FILTER_BY_TS", "FILTER_BY_VALUE", "COUNT", "ALIGN", "AGGREGATION", "WITHLABELS", "SELECTED_LABELS",
        "FILTER", "GROUPBY", "BUCKETTIMESTAMP", "EMPTY",
    };

    /// <summary>
    /// Parses options in args[start..]. When <paramref name="multi"/> is true FILTER/GROUPBY/labels options are accepted
    /// (TS.MRANGE, TS.MGET).
    /// </summary>
    public static RangeOptions Parse(CommandContext ctx, int start, bool multi, bool hasRange = true)
    {
        var o = new RangeOptions();
        var a = ctx.Args;
        int i = start;
        if (hasRange)
        {
            o.FromMinus = a[i] == "-";
            o.ToPlus = a[i + 1] == "+";
            o.From = ParseTs(a[i], true);
            o.To = ParseTs(a[i + 1], false);
            i += 2;
        }
        string? alignArg = null;
        bool sawFilter = false;
        while (i < a.Count)
        {
            var kw = a[i].ToUpperInvariant();
            switch (kw)
            {
                case "LATEST": o.Latest = true; i++; break;
                case "FILTER_BY_TS":
                {
                    i++;
                    var set = new HashSet<long>();
                    while (i < a.Count && RStr.TryParseLong(a[i], out var t)) { set.Add(t); i++; }
                    if (set.Count == 0) throw new RedisException("ERR TSDB: FILTER_BY_TS one or more arguments are missing");
                    o.FilterTs = set;
                    break;
                }
                case "FILTER_BY_VALUE":
                    if (i + 2 >= a.Count) throw new RedisException("ERR TSDB: FILTER_BY_VALUE one or more arguments are missing");
                    if (!RStr.TryParseDouble(a[i + 1], out var mn)) throw new RedisException("ERR TSDB: Couldn't parse MIN");
                    if (!RStr.TryParseDouble(a[i + 2], out var mx)) throw new RedisException("ERR TSDB: Couldn't parse MAX");
                    o.MinValue = mn; o.MaxValue = mx;
                    i += 3;
                    break;
                case "COUNT":
                    if (i + 1 >= a.Count) throw new RedisException("ERR TSDB: COUNT argument is missing");
                    if (!RStr.TryParseLong(a[i + 1], out var c)) throw new RedisException("ERR TSDB: Couldn't parse COUNT");
                    if (c < 1) throw new RedisException("ERR TSDB: Invalid COUNT value");
                    o.Count = c;
                    i += 2;
                    break;
                case "ALIGN":
                    if (i + 1 >= a.Count) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                    alignArg = a[i + 1];
                    i += 2;
                    break;
                case "AGGREGATION":
                {
                    if (i + 2 >= a.Count) throw new RedisException("ERR TSDB: Couldn't parse AGGREGATION");
                    o.Agg = Aggregation.Parse(a[i + 1]) ?? throw new RedisException("ERR TSDB: Unknown aggregation type");
                    if (!RStr.TryParseLong(a[i + 2], out var b)) throw new RedisException("ERR TSDB: Couldn't parse AGGREGATION");
                    if (b <= 0) throw new RedisException("ERR TSDB: bucketDuration must be greater than zero");
                    o.Bucket = b;
                    i += 3;
                    for (int k = 0; k < 2 && i < a.Count; k++)
                    {
                        if (a[i].Equals("BUCKETTIMESTAMP", StringComparison.OrdinalIgnoreCase))
                        {
                            if (i + 1 >= a.Count) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                            o.BucketTs = a[i + 1].ToLowerInvariant() switch
                            {
                                "-" or "start" => 0,
                                "+" or "end" => 1,
                                "~" or "mid" => 2,
                                _ => throw new RedisException("ERR TSDB: unknown BUCKETTIMESTAMP parameter"),
                            };
                            i += 2;
                        }
                        else if (a[i].Equals("EMPTY", StringComparison.OrdinalIgnoreCase)) { o.Empty = true; i++; }
                    }
                    break;
                }
                case "BUCKETTIMESTAMP":
                    throw new RedisException("ERR TSDB: BUCKETTIMESTAMP flag should be the 3rd or 4th flag after AGGREGATION flag");
                case "EMPTY":
                    throw new RedisException("ERR TSDB: EMPTY flag should be the 3rd or 5th flag after AGGREGATION flag");
                case "WITHLABELS" when multi:
                    o.WithLabels = true; i++; break;
                case "SELECTED_LABELS" when multi:
                {
                    i++;
                    var list = new List<string>();
                    while (i < a.Count && !Keywords.Contains(a[i])) list.Add(a[i++]);
                    if (list.Count == 0) throw new RedisException("ERR TSDB: SELECT_LABELS should have at least 1 parameter");
                    o.SelectedLabels = list;
                    break;
                }
                case "FILTER" when multi:
                {
                    sawFilter = true;
                    i++;
                    while (i < a.Count && !a[i].Equals("GROUPBY", StringComparison.OrdinalIgnoreCase)) o.Filters.Add(a[i++]);
                    if (o.Filters.Count == 0) throw new RedisException("ERR TSDB: missing labels for filter argument");
                    break;
                }
                case "GROUPBY" when multi:
                    if (!sawFilter) throw new RedisException("ERR TSDB: GROUPBY should always come after filter");
                    if (i + 4 != a.Count || !a[i + 2].Equals("REDUCE", StringComparison.OrdinalIgnoreCase))
                        throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                    o.GroupBy = a[i + 1];
                    o.Reducer = a[i + 3].ToLowerInvariant();
                    if (Array.IndexOf(Aggregation.Reducers, o.Reducer) < 0) throw new RedisException("ERR TSDB: Invalid reducer type");
                    i = a.Count;
                    break;
                default:
                    i++; // unknown arguments are ignored, like RedisTimeSeries' keyword search
                    break;
            }
        }
        if (o.WithLabels && o.SelectedLabels != null) throw new RedisException("ERR TSDB: cannot accept WITHLABELS and SELECT_LABELS together");
        if (alignArg != null)
        {
            if (o.Agg == null) throw new RedisException("ERR TSDB: ALIGN parameter can only be used with AGGREGATION");
            switch (alignArg.ToLowerInvariant())
            {
                case "-" or "start":
                    if (o.FromMinus) throw new RedisException("ERR TSDB: start alignment can only be used with explicit start timestamp");
                    o.Align = o.From;
                    break;
                case "+" or "end":
                    if (o.ToPlus) throw new RedisException("ERR TSDB: end alignment can only be used with explicit end timestamp");
                    o.Align = o.To;
                    break;
                default:
                    if (!RStr.TryParseLong(alignArg, out var al) || al < 0) throw new RedisException("ERR TSDB: unknown ALIGN parameter");
                    o.Align = al;
                    break;
            }
        }
        if (multi && !sawFilter) throw new RedisException("ERR TSDB: missing FILTER argument");
        return o;
    }

    /// <summary>Runs the range query on a list of samples already restricted to [From, To].</summary>
    public List<Sample> Apply(List<Sample> samples, bool reverse, bool applyCount = true)
    {
        IEnumerable<Sample> q = samples;
        if (FilterTs != null) q = q.Where(s => FilterTs.Contains(s.Ts));
        if (MinValue != null) q = q.Where(s => s.Val >= MinValue && s.Val <= MaxValue);
        var list = q.ToList();
        if (Agg != null) list = Aggregate(list, Agg, Bucket, Align, BucketTs, Empty);
        if (reverse) list.Reverse();
        if (applyCount && Count != null && list.Count > Count) list = list.Take((int)Count.Value).ToList();
        return list;
    }

    public static List<Sample> Aggregate(List<Sample> list, string agg, long bucket, long align, int bucketTs, bool empty)
    {
        var res = new List<Sample>();
        if (list.Count == 0) return res;
        // group consecutive samples by bucket start; remember the index of the first sample of each group
        var groups = new List<(long start, int firstIdx, List<Sample> items)>();
        for (int i = 0; i < list.Count; i++)
        {
            long b = Aggregation.BucketStart(list[i].Ts, bucket, align);
            if (groups.Count == 0 || groups[^1].start != b) groups.Add((b, i, new List<Sample>()));
            groups[^1].items.Add(list[i]);
        }
        double? lastValue = null;
        long? prevStart = null;
        foreach (var (start, firstIdx, items) in groups)
        {
            if (empty && prevStart != null)
            {
                for (long e = prevStart.Value + bucket; e < start; e += bucket)
                {
                    double ev = agg switch { "sum" or "count" => 0, "last" => lastValue ?? double.NaN, _ => double.NaN };
                    res.Add(new Sample(Report(e, bucket, bucketTs), ev));
                }
            }
            Sample? prevS = firstIdx > 0 ? list[firstIdx - 1] : null;
            int lastIdx = firstIdx + items.Count - 1;
            Sample? nextS = lastIdx + 1 < list.Count ? list[lastIdx + 1] : null;
            res.Add(new Sample(Report(start, bucket, bucketTs), Aggregation.Compute(agg, items, start, start + bucket, prevS, nextS)));
            lastValue = items[^1].Val;
            prevStart = start;
        }
        return res;
    }

    private static long Report(long start, long bucket, int mode)
    {
        long t = mode switch { 1 => start + bucket, 2 => start + bucket / 2, _ => start };
        return Math.Max(0, t);
    }
}

/// <summary>Label filter expressions (TS.MGET / TS.MRANGE / TS.QUERYINDEX).</summary>
public sealed class LabelFilter
{
    public required string Label;
    public bool Negated;
    /// <summary>Allowed values; an empty string means "label absent".</summary>
    public required List<string> Values;

    public static List<LabelFilter> ParseAll(IEnumerable<string> exprs)
    {
        var res = new List<LabelFilter>();
        foreach (var e in exprs) res.Add(Parse(e));
        if (!res.Any(f => !f.Negated && f.Values.Any(v => v.Length > 0)))
            throw new RedisException("ERR TSDB: please provide at least one matcher");
        return res;
    }

    public static LabelFilter Parse(string e)
    {
        int eq = e.IndexOf('=');
        if (eq <= 0) throw new RedisException("ERR TSDB: failed parsing labels");
        bool neg = e[eq - 1] == '!';
        string label = neg ? e[..(eq - 1)] : e[..eq];
        if (label.Length == 0) throw new RedisException("ERR TSDB: failed parsing labels");
        string val = e[(eq + 1)..];
        List<string> values;
        if (val.StartsWith('(') && val.EndsWith(')') && val.Length >= 2)
            values = val[1..^1].Split(',').ToList();
        else values = [val];
        return new LabelFilter { Label = label, Negated = neg, Values = values };
    }

    public bool Matches(TimeSeriesObject ts)
    {
        var v = ts.Label(Label) ?? "";
        bool inList = Values.Contains(v);
        return Negated ? !inList : inList;
    }
}
