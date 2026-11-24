using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.TimeSeries;

/// <summary>RedisTimeSeries commands (TS.*).</summary>
public static class TimeSeriesCommands
{
    public const string NoKey = "ERR TSDB: the key does not exist";
    public const string NotTsdb = "ERR TSDB: the key is not a TSDB key";
    private static readonly string[] Policies = ["block", "first", "last", "min", "max", "sum"];

    // ------------------------------------------------------------------ helpers

    public static TimeSeriesObject GetSeries(CommandContext ctx, string key, bool write = false)
    {
        var o = ctx.Db.Lookup(key) ?? throw new RedisException(NoKey);
        if (o is not TimeSeriesObject ts) throw new RedisException(NotTsdb);
        if (write) ctx.Db.Touch(key);
        return ts;
    }

    /// <summary>Sample values: simple string in RESP2, double in RESP3 (RedisTimeSeries' ReplyWithDoubleOrString).</summary>
    public static Reply Val(CommandContext ctx, double d)
        => ctx.Client.Protocol >= 3 ? R.Dbl(d) : R.Simple(RStr.FormatDouble(d));

    public static Reply SampleReply(CommandContext ctx, Sample s) => R.Arr(R.Int(s.Ts), Val(ctx, s.Val));

    private static Reply SamplesReply(CommandContext ctx, IEnumerable<Sample> samples) => R.Arr(samples.Select(s => SampleReply(ctx, s)));

    private static bool TryParseValue(string s, out double v)
    {
        if (s.Equals("nan", StringComparison.OrdinalIgnoreCase) || s.Equals("-nan", StringComparison.OrdinalIgnoreCase)) { v = double.NaN; return true; }
        return RStr.TryParseDouble(s, out v);
    }

    private static long ParseAddTimestamp(CommandContext ctx, string s)
    {
        if (s == "*") return ctx.NowMs;
        if (!RStr.TryParseLong(s, out var ts)) throw new RedisException("ERR TSDB: invalid timestamp");
        if (ts < 0) throw new RedisException("ERR TSDB: invalid timestamp, must be a nonnegative integer");
        return ts;
    }

    private sealed class CreateArgs
    {
        public long? Retention;
        public bool? Uncompressed;
        public long? ChunkSize;
        public string? DuplicatePolicy;
        public string? OnDuplicate;
        public long? IgnoreTime;
        public double? IgnoreVal;
        public List<KeyValuePair<string, string>>? Labels;
        public string? Timestamp;
        public int TimestampAt = -1;
    }

    private static string ParsePolicy(string s, string errorIfUnknown)
    {
        var l = s.ToLowerInvariant();
        if (Array.IndexOf(Policies, l) < 0) throw new RedisException(errorIfUnknown);
        return l;
    }

    private static CreateArgs ParseCreateArgs(CommandContext ctx, int start, bool allowOnDuplicate = false, bool allowTimestamp = false)
    {
        var o = new CreateArgs();
        var a = ctx.Args;
        int i = start;
        while (i < a.Count)
        {
            var kw = a[i].ToUpperInvariant();
            bool hasNext = i + 1 < a.Count;
            switch (kw)
            {
                case "RETENTION":
                    if (!hasNext || !RStr.TryParseLong(a[i + 1], out var ret) || ret < 0) throw new RedisException("ERR TSDB: Couldn't parse RETENTION");
                    o.Retention = ret; i += 2; break;
                case "ENCODING":
                    if (!hasNext) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
                    o.Uncompressed = a[i + 1].ToUpperInvariant() switch
                    {
                        "COMPRESSED" => false,
                        "UNCOMPRESSED" => true,
                        _ => throw new RedisException("ERR TSDB: unknown ENCODING parameter"),
                    };
                    i += 2; break;
                case "UNCOMPRESSED":
                    o.Uncompressed = true; i++; break;
                case "COMPRESSED":
                    o.Uncompressed = false; i++; break;
                case "CHUNK_SIZE":
                    if (!hasNext || !RStr.TryParseLong(a[i + 1], out var cs)) throw new RedisException("ERR TSDB: Couldn't parse CHUNK_SIZE");
                    if (cs < 48 || cs > 1048576 || cs % 8 != 0)
                        throw new RedisException("ERR TSDB: CHUNK_SIZE value must be a multiple of 8 in the range [48 .. 1048576]");
                    o.ChunkSize = cs; i += 2; break;
                case "DUPLICATE_POLICY":
                    if (!hasNext) throw new RedisException("ERR TSDB: Couldn't parse DUPLICATE_POLICY");
                    o.DuplicatePolicy = ParsePolicy(a[i + 1], "ERR TSDB: Unknown DUPLICATE_POLICY");
                    i += 2; break;
                case "ON_DUPLICATE" when allowOnDuplicate:
                    if (!hasNext) throw new RedisException("ERR TSDB: Couldn't parse ON_DUPLICATE");
                    o.OnDuplicate = ParsePolicy(a[i + 1], "ERR TSDB: Unknown ON_DUPLICATE policy");
                    i += 2; break;
                case "IGNORE":
                    if (i + 2 >= a.Count || !RStr.TryParseLong(a[i + 1], out var it) || !RStr.TryParseDouble(a[i + 2], out var iv))
                        throw new RedisException("ERR TSDB: Couldn't parse IGNORE");
                    if (it < 0 || iv < 0) throw new RedisException("ERR TSDB: IGNORE arguments cannot be negative");
                    o.IgnoreTime = it; o.IgnoreVal = iv; i += 3; break;
                case "TIMESTAMP" when allowTimestamp:
                    if (!hasNext) throw new RedisException("ERR TSDB: invalid timestamp");
                    o.Timestamp = a[i + 1]; o.TimestampAt = i; i += 2; break;
                case "LABELS":
                {
                    int n = a.Count - i - 1;
                    if (n % 2 != 0) throw new RedisException("ERR TSDB: Couldn't parse LABELS");
                    var labels = new List<KeyValuePair<string, string>>();
                    for (int j = i + 1; j < a.Count; j += 2)
                    {
                        string k = a[j], v = a[j + 1];
                        if (k.Length == 0 || v.Length == 0 || v.IndexOfAny(['(', ')', ',']) >= 0)
                            throw new RedisException("ERR TSDB: Couldn't parse LABELS");
                        labels.RemoveAll(x => x.Key == k);
                        labels.Add(new(k, v));
                    }
                    o.Labels = labels;
                    i = a.Count;
                    break;
                }
                default:
                    i++;
                    break;
            }
        }
        return o;
    }

    private static TimeSeriesObject NewSeries(CommandContext ctx, CreateArgs o)
    {
        var cfg = ctx.Server.Config;
        string? globalDup = null;
        return new TimeSeriesObject
        {
            Retention = o.Retention ?? Math.Max(0, cfg.GetLong("ts-retention-policy")),
            Uncompressed = o.Uncompressed ?? cfg.Get("ts-encoding").Equals("uncompressed", StringComparison.OrdinalIgnoreCase),
            ChunkSize = o.ChunkSize ?? (cfg.GetLong("ts-chunk-size-bytes") is var c and >= 48 ? c : 4096),
            DuplicatePolicy = o.DuplicatePolicy ?? globalDup,
            IgnoreMaxTimeDiff = o.IgnoreTime ?? Math.Max(0, cfg.GetLong("ts-ignore-max-time-diff")),
            IgnoreMaxValDiff = o.IgnoreVal ?? Math.Max(0, cfg.GetDouble("ts-ignore-max-val-diff")),
            Labels = o.Labels ?? new List<KeyValuePair<string, string>>(),
        };
    }

    private static string EffectivePolicy(CommandContext ctx, TimeSeriesObject s)
    {
        if (s.DuplicatePolicy != null) return s.DuplicatePolicy;
        var g = ctx.Server.Config.Get("ts-duplicate-policy").ToLowerInvariant();
        return Array.IndexOf(Policies, g) >= 0 ? g : "block";
    }

    /// <summary>Inserts / upserts a sample, applies retention and compaction rules. Returns the reply timestamp.</summary>
    private static long AddSample(CommandContext ctx, string key, TimeSeriesObject s, long ts, double val, string? onDuplicate)
    {
        if (s.Retention > 0 && s.HasSamples && ts < s.LastTs - s.Retention)
            throw new RedisException("ERR TSDB: Timestamp is older than retention");
        string seriesPolicy = EffectivePolicy(ctx, s);
        if (s.HasSamples && seriesPolicy == "last" && ts >= s.LastTs && ts - s.LastTs <= s.IgnoreMaxTimeDiff
            && Math.Abs(val - s.Samples[^1].Val) <= s.IgnoreMaxValDiff)
            return s.LastTs; // ignored (IGNORE filter)
        string policy = onDuplicate ?? seriesPolicy;
        int idx = s.Find(ts);
        if (idx >= 0)
        {
            double old = s.Samples[idx].Val;
            double nv;
            switch (policy)
            {
                case "block":
                    throw new RedisException("ERR TSDB: Error at upsert, update is not supported when DUPLICATE_POLICY is set to BLOCK mode");
                case "first": nv = old; break;
                case "last": nv = val; break;
                case "min": nv = Math.Min(old, val); break;
                case "max": nv = Math.Max(old, val); break;
                case "sum": nv = old + val; break;
                default: nv = val; break;
            }
            s.Samples[idx] = new Sample(ts, nv);
        }
        else s.Samples.Insert(~idx, new Sample(ts, val));
        s.Trim();
        ctx.Db.Touch(key);
        ApplyRules(ctx, key, s, ts);
        return ts;
    }

    /// <summary>Rules whose destination still exists and points back to this source (stale rules are dropped).</summary>
    private static List<(CompactionRule rule, TimeSeriesObject dst)> ValidRules(Database db, string key, TimeSeriesObject s)
    {
        var res = new List<(CompactionRule, TimeSeriesObject)>();
        foreach (var r in s.Rules.ToList())
        {
            if (db.Peek(r.DestKey) is TimeSeriesObject d && d.SourceKey == key) res.Add((r, d));
            else s.Rules.Remove(r);
        }
        return res;
    }

    /// <summary>The source series and rule of a compaction destination (null if none / stale).</summary>
    private static (TimeSeriesObject src, CompactionRule rule)? ValidSource(Database db, string key, TimeSeriesObject s)
    {
        if (s.SourceKey == null) return null;
        if (db.Peek(s.SourceKey) is TimeSeriesObject src)
        {
            var rule = src.Rules.FirstOrDefault(r => r.DestKey == key);
            if (rule != null) return (src, rule);
        }
        s.SourceKey = null;
        return null;
    }

    private static double? ComputeBucket(TimeSeriesObject src, CompactionRule rule, long bucketStart)
    {
        long end = bucketStart + rule.BucketDuration;
        var items = src.Range(bucketStart, end - 1);
        if (items.Count == 0) return null;
        Sample? prev = null, next = null;
        int i = src.Find(items[0].Ts);
        if (i > 0) prev = src.Samples[i - 1];
        int j = i + items.Count;
        if (j < src.Samples.Count) next = src.Samples[j];
        return Aggregation.Compute(rule.Agg, items, bucketStart, end, prev, next);
    }

    private static void UpsertDest(CommandContext ctx, string dstKey, TimeSeriesObject dst, long ts, double? val)
    {
        int idx = dst.Find(ts);
        if (val == null)
        {
            if (idx >= 0) dst.Samples.RemoveAt(idx);
        }
        else if (idx >= 0) dst.Samples[idx] = new Sample(ts, val.Value);
        else dst.Samples.Insert(~idx, new Sample(ts, val.Value));
        dst.Trim();
        ctx.Db.Touch(dstKey);
    }

    private static void ApplyRules(CommandContext ctx, string key, TimeSeriesObject s, long ts)
    {
        foreach (var (rule, dst) in ValidRules(ctx.Db, key, s))
        {
            long b = rule.BucketStart(ts);
            if (rule.CurrentBucket == null) rule.CurrentBucket = b;
            else if (b > rule.CurrentBucket)
            {
                long cur = rule.CurrentBucket.Value;
                var v = ComputeBucket(s, rule, cur);
                if (v != null) UpsertDest(ctx, rule.DestKey, dst, Math.Max(0, cur), v);
                rule.CurrentBucket = b;
            }
            else if (b < rule.CurrentBucket)
                UpsertDest(ctx, rule.DestKey, dst, Math.Max(0, b), ComputeBucket(s, rule, b));
        }
    }

    /// <summary>LATEST: the partial bucket of a compaction destination, computed from its source.</summary>
    private static Sample? LatestSample(CommandContext ctx, string key, TimeSeriesObject s)
    {
        var src = ValidSource(ctx.Db, key, s);
        if (src == null) return null;
        var (series, rule) = src.Value;
        if (rule.CurrentBucket == null) return null;
        var v = ComputeBucket(series, rule, rule.CurrentBucket.Value);
        return v == null ? null : new Sample(Math.Max(0, rule.CurrentBucket.Value), v.Value);
    }

    private static List<Sample> RangeWithLatest(CommandContext ctx, string key, TimeSeriesObject s, RangeOptions o)
    {
        var samples = s.Range(o.From, o.To);
        if (o.Latest && LatestSample(ctx, key, s) is { } latest && latest.Ts >= o.From && latest.Ts <= o.To
            && (!s.HasSamples || latest.Ts > s.LastTs))
            samples.Add(latest);
        return samples;
    }

    private static Reply Pairs(CommandContext ctx, IEnumerable<(string k, string? v)> pairs)
    {
        var list = pairs.ToList();
        if (ctx.Client.Protocol >= 3)
            return R.Map(list.Select(p => new KeyValuePair<Reply, Reply>(R.Bulk(p.k), p.v == null ? R.Null : R.Bulk(p.v))));
        return R.Arr(list.Select(p => R.Arr(R.Bulk(p.k), R.Bulk(p.v))));
    }

    private static Reply LabelsReply(CommandContext ctx, TimeSeriesObject s, RangeOptions o)
    {
        if (o.WithLabels) return Pairs(ctx, s.Labels.Select(kv => (kv.Key, (string?)kv.Value)));
        if (o.SelectedLabels != null) return Pairs(ctx, o.SelectedLabels.Select(l => (l, s.Label(l))));
        return Pairs(ctx, []);
    }

    private static List<(string key, TimeSeriesObject series)> QueryIndex(CommandContext ctx, List<LabelFilter> filters)
    {
        var res = new List<(string, TimeSeriesObject)>();
        foreach (var key in ctx.Db.KeysSnapshot().OrderBy(k => k, StringComparer.Ordinal))
            if (ctx.Db.Peek(key) is TimeSeriesObject ts && filters.All(f => f.Matches(ts)))
                res.Add((key, ts));
        return res;
    }

    // ------------------------------------------------------------------ commands

    [RedisCommand("ts.create", -2, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Create a new time series")]
    public static Reply Create(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var o = ParseCreateArgs(ctx, 2);
        if (ctx.Db.Lookup(key) != null) return R.Err("ERR TSDB: key already exists");
        ctx.Db.Set(key, NewSeries(ctx, o));
        ctx.Notify(NotifyFlags.Module, "ts.create", key);
        return R.Ok;
    }

    [RedisCommand("ts.alter", -2, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Update the retention, chunk size, duplicate policy, and labels of an existing time series")]
    public static Reply Alter(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var o = ParseCreateArgs(ctx, 2);
        if (o.Uncompressed != null) return R.Err("ERR TSDB: ENCODING cannot be altered");
        var s = GetSeries(ctx, key, true);
        if (o.Retention != null) { s.Retention = o.Retention.Value; s.Trim(); }
        if (o.ChunkSize != null) s.ChunkSize = o.ChunkSize.Value;
        if (o.DuplicatePolicy != null) s.DuplicatePolicy = o.DuplicatePolicy;
        if (o.IgnoreTime != null) { s.IgnoreMaxTimeDiff = o.IgnoreTime.Value; s.IgnoreMaxValDiff = o.IgnoreVal!.Value; }
        if (o.Labels != null) s.Labels = o.Labels;
        ctx.Notify(NotifyFlags.Module, "ts.alter", key);
        return R.Ok;
    }

    [RedisCommand("ts.add", -4, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Append a sample to a time series")]
    public static Reply Add(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        long ts = ParseAddTimestamp(ctx, ctx.Arg(2));
        if (!TryParseValue(ctx.Arg(3), out var val)) return R.Err("ERR TSDB: invalid value");
        var o = ParseCreateArgs(ctx, 4, allowOnDuplicate: true);
        var existing = ctx.Db.Lookup(key);
        TimeSeriesObject s;
        if (existing == null)
        {
            s = NewSeries(ctx, o);
            ctx.Db.Set(key, s);
            ctx.Notify(NotifyFlags.Module, "ts.create", key);
        }
        else s = existing as TimeSeriesObject ?? throw new RedisException(NotTsdb);
        long res = AddSample(ctx, key, s, ts, val, o.OnDuplicate);
        if (ctx.Arg(2) == "*")
        {
            var args = ctx.Args.ToList();
            args[2] = RStr.FormatLong(ts);
            ctx.PropagateAsList(args);
        }
        ctx.Notify(NotifyFlags.Module, "ts.add", key);
        return R.Int(res);
    }

    [RedisCommand("ts.madd", -4, "write denyoom", 1, -1, 3, Group = "module", Since = "1.0.0",
        Summary = "Append new samples to one or more time series")]
    public static Reply MAdd(CommandContext ctx)
    {
        if ((ctx.Argc - 1) % 3 != 0) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        var res = new List<Reply>();
        var prop = new List<string> { ctx.Arg(0) };
        for (int i = 1; i < ctx.Argc; i += 3)
        {
            try
            {
                var key = ctx.Arg(i);
                long ts = ParseAddTimestamp(ctx, ctx.Arg(i + 1));
                if (!TryParseValue(ctx.Arg(i + 2), out var val)) throw new RedisException("ERR TSDB: invalid value");
                var o = ctx.Db.Lookup(key) ?? throw new RedisException(NoKey);
                var s = o as TimeSeriesObject ?? throw new RedisException(NotTsdb);
                long r = AddSample(ctx, key, s, ts, val, null);
                prop.AddRange([key, RStr.FormatLong(ts), ctx.Arg(i + 2)]);
                ctx.Notify(NotifyFlags.Module, "ts.add", key);
                res.Add(R.Int(r));
            }
            catch (RedisException e) { res.Add(R.Err(e.Message)); }
        }
        if (prop.Count > 1) ctx.PropagateAsList(prop); else ctx.PreventPropagation();
        return R.Arr(res);
    }

    private static Reply IncrDecr(CommandContext ctx, bool decr)
    {
        var key = ctx.Arg(1);
        if (!RStr.TryParseDouble(ctx.Arg(2), out var addend)) return R.Err("ERR TSDB: invalid increase/decrease value");
        var o = ParseCreateArgs(ctx, 3, allowTimestamp: true);
        long ts = o.Timestamp == null ? ctx.NowMs : ParseAddTimestamp(ctx, o.Timestamp);
        var existing = ctx.Db.Lookup(key);
        TimeSeriesObject s;
        if (existing == null)
        {
            s = NewSeries(ctx, o);
            ctx.Db.Set(key, s);
            ctx.Notify(NotifyFlags.Module, "ts.create", key);
        }
        else s = existing as TimeSeriesObject ?? throw new RedisException(NotTsdb);
        if (s.HasSamples && ts < s.LastTs)
            return R.Err("ERR TSDB: timestamp must be equal to or higher than the maximum existing timestamp");
        double last = s.HasSamples ? s.Samples[^1].Val : 0;
        if (double.IsNaN(last)) return R.Err("ERR TSDB: cannot increment/decrement NaN value");
        double nv = decr ? last - addend : last + addend;
        long res = AddSample(ctx, key, s, ts, nv, "last");
        if (o.Timestamp == null || o.Timestamp == "*")
        {
            var args = ctx.Args.ToList();
            if (o.TimestampAt >= 0) args[o.TimestampAt + 1] = RStr.FormatLong(ts);
            else args.InsertRange(3, ["TIMESTAMP", RStr.FormatLong(ts)]);
            ctx.PropagateAsList(args);
        }
        ctx.Notify(NotifyFlags.Module, decr ? "ts.decrby" : "ts.incrby", key);
        return R.Int(res);
    }

    [RedisCommand("ts.incrby", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Increase the value of the latest sample")]
    public static Reply IncrBy(CommandContext ctx) => IncrDecr(ctx, false);

    [RedisCommand("ts.decrby", -3, "write denyoom", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Decrease the value of the latest sample")]
    public static Reply DecrBy(CommandContext ctx) => IncrDecr(ctx, true);

    [RedisCommand("ts.del", 4, "write", 1, 1, 1, Group = "module", Since = "1.6.0",
        Summary = "Delete all samples between two timestamps for a given time series")]
    public static Reply Del(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = GetSeries(ctx, key);
        long from = RangeOptions.ParseTs(ctx.Arg(2), true);
        long to = RangeOptions.ParseTs(ctx.Arg(3), false);
        int removed = s.Samples.RemoveAll(x => x.Ts >= from && x.Ts <= to);
        if (removed > 0)
        {
            ctx.Db.Touch(key);
            foreach (var (rule, dst) in ValidRules(ctx.Db, key, s))
            {
                long bFrom = Math.Max(0, rule.BucketStart(from));
                foreach (var d in dst.Range(bFrom, to).ToList())
                {
                    if (rule.CurrentBucket != null && d.Ts >= rule.CurrentBucket) continue;
                    UpsertDest(ctx, rule.DestKey, dst, d.Ts, ComputeBucket(s, rule, d.Ts));
                }
            }
            ctx.Notify(NotifyFlags.Module, "ts.del", key);
        }
        return R.Int(removed);
    }

    [RedisCommand("ts.get", -2, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Get the sample with the highest timestamp from a given time series")]
    public static Reply Get(CommandContext ctx)
    {
        if (ctx.Argc > 3) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        bool latest = false;
        if (ctx.Argc == 3)
        {
            if (!ctx.ArgIs(2, "LATEST")) return R.Err("ERR TSDB: wrong 3rd argument");
            latest = true;
        }
        var key = ctx.Arg(1);
        var s = GetSeries(ctx, key);
        return LastSampleReply(ctx, key, s, latest);
    }

    private static Reply LastSampleReply(CommandContext ctx, string key, TimeSeriesObject s, bool latest)
    {
        if (latest && LatestSample(ctx, key, s) is { } l && (!s.HasSamples || l.Ts > s.LastTs)) return SampleReply(ctx, l);
        if (!s.HasSamples) return R.EmptyArray;
        return SampleReply(ctx, s.Samples[^1]);
    }

    [RedisCommand("ts.mget", -3, "readonly", 0, 0, 0, Group = "module", Since = "1.0.0",
        Summary = "Get the sample with the highest timestamp from each time series matching a specific filter")]
    public static Reply MGet(CommandContext ctx)
    {
        var o = RangeOptions.Parse(ctx, 1, true, hasRange: false);
        var filters = LabelFilter.ParseAll(o.Filters);
        var entries = new List<(string key, Reply labels, Reply sample)>();
        foreach (var (key, s) in QueryIndex(ctx, filters))
            entries.Add((key, LabelsReply(ctx, s, o), LastSampleReply(ctx, key, s, o.Latest)));
        if (ctx.Client.Protocol >= 3)
            return R.Map(entries.Select(e => new KeyValuePair<Reply, Reply>(R.Bulk(e.key), R.Arr(e.labels, e.sample))));
        return R.Arr(entries.Select(e => R.Arr(R.Bulk(e.key), e.labels, e.sample)));
    }

    private static Reply Range(CommandContext ctx, bool reverse)
    {
        var key = ctx.Arg(1);
        var s = GetSeries(ctx, key);
        var o = RangeOptions.Parse(ctx, 2, false);
        return SamplesReply(ctx, o.Apply(RangeWithLatest(ctx, key, s, o), reverse));
    }

    [RedisCommand("ts.range", -4, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Query a range in forward direction")]
    public static Reply RangeCmd(CommandContext ctx) => Range(ctx, false);

    [RedisCommand("ts.revrange", -4, "readonly", 1, 1, 1, Group = "module", Since = "1.4.0",
        Summary = "Query a range in reverse direction")]
    public static Reply RevRangeCmd(CommandContext ctx) => Range(ctx, true);

    private static Reply MRange(CommandContext ctx, bool reverse)
    {
        var o = RangeOptions.Parse(ctx, 1, true);
        var filters = LabelFilter.ParseAll(o.Filters);
        var matched = QueryIndex(ctx, filters);
        bool r3 = ctx.Client.Protocol >= 3;
        if (o.GroupBy == null)
        {
            var aggs = o.Agg == null ? R.EmptyArray : R.Arr(R.Bulk(o.Agg));
            var entries = new List<(string key, Reply labels, Reply samples)>();
            foreach (var (key, s) in matched)
                entries.Add((key, LabelsReply(ctx, s, o), SamplesReply(ctx, o.Apply(RangeWithLatest(ctx, key, s, o), reverse))));
            if (r3)
                return R.Map(entries.Select(e => new KeyValuePair<Reply, Reply>(R.Bulk(e.key),
                    R.Arr(e.labels, R.Map(("aggregators", aggs)), e.samples))));
            return R.Arr(entries.Select(e => R.Arr(R.Bulk(e.key), e.labels, e.samples)));
        }

        var groups = matched.Where(m => m.series.Label(o.GroupBy) != null)
            .GroupBy(m => m.series.Label(o.GroupBy)!)
            .OrderBy(g => g.Key, StringComparer.Ordinal);
        var result = new List<(string name, List<(string, string?)> labels, List<string> sources, List<Sample> samples)>();
        foreach (var g in groups)
        {
            var byTs = new SortedDictionary<long, List<double>>();
            var sources = new List<string>();
            foreach (var (key, s) in g)
            {
                sources.Add(key);
                foreach (var smp in o.Apply(RangeWithLatest(ctx, key, s, o), false, applyCount: false))
                {
                    if (!byTs.TryGetValue(smp.Ts, out var l)) byTs[smp.Ts] = l = new List<double>();
                    l.Add(smp.Val);
                }
            }
            var samples = byTs.Select(kv => new Sample(kv.Key, Aggregation.Reduce(o.Reducer!, kv.Value))).ToList();
            if (reverse) samples.Reverse();
            if (o.Count != null && samples.Count > o.Count) samples = samples.Take((int)o.Count.Value).ToList();
            var labels = new List<(string, string?)> { (o.GroupBy, g.Key), ("__reducer__", o.Reducer), ("__source__", string.Join(",", sources)) };
            result.Add(($"{o.GroupBy}={g.Key}", labels, sources, samples));
        }
        if (r3)
            return R.Map(result.Select(e => new KeyValuePair<Reply, Reply>(R.Bulk(e.name), R.Arr(
                Pairs(ctx, e.labels), R.Map(("reducers", R.Arr(R.Bulk(o.Reducer)))), R.Map(("sources", R.BulkArr(e.sources))),
                SamplesReply(ctx, e.samples)))));
        return R.Arr(result.Select(e => R.Arr(R.Bulk(e.name), Pairs(ctx, e.labels), SamplesReply(ctx, e.samples))));
    }

    [RedisCommand("ts.mrange", -4, "readonly", 0, 0, 0, Group = "module", Since = "1.0.0",
        Summary = "Query a range across multiple time series by filters in forward direction")]
    public static Reply MRangeCmd(CommandContext ctx) => MRange(ctx, false);

    [RedisCommand("ts.mrevrange", -4, "readonly", 0, 0, 0, Group = "module", Since = "1.4.0",
        Summary = "Query a range across multiple time-series by filters in reverse direction")]
    public static Reply MRevRangeCmd(CommandContext ctx) => MRange(ctx, true);

    [RedisCommand("ts.queryindex", -2, "readonly", 0, 0, 0, Group = "module", Since = "1.0.0",
        Summary = "Get all time series keys matching a filter list")]
    public static Reply QueryIndexCmd(CommandContext ctx)
    {
        var filters = LabelFilter.ParseAll(ctx.Args.Skip(1));
        return R.BulkSet(QueryIndex(ctx, filters).Select(x => x.key));
    }

    [RedisCommand("ts.createrule", -6, "write", 1, 2, 1, Group = "module", Since = "1.0.0",
        Summary = "Create a compaction rule")]
    public static Reply CreateRule(CommandContext ctx)
    {
        if (ctx.Argc > 7) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        string srcKey = ctx.Arg(1), dstKey = ctx.Arg(2);
        if (!ctx.ArgIs(3, "AGGREGATION")) return R.Err("ERR TSDB: Unknown aggregation type");
        var agg = Aggregation.Parse(ctx.Arg(4));
        if (agg == null) return R.Err("ERR TSDB: Unknown aggregation type");
        if (!RStr.TryParseLong(ctx.Arg(5), out var bucket)) return R.Err("ERR TSDB: Couldn't parse AGGREGATION");
        if (bucket <= 0) return R.Err("ERR TSDB: bucketDuration must be greater than zero");
        long align = 0;
        if (ctx.Argc == 7)
        {
            if (!RStr.TryParseLong(ctx.Arg(6), out align)) return R.Err("ERR TSDB: Couldn't parse alignTimestamp");
            if (align < 0) return R.Err("ERR TSDB: alignTimestamp should be greater or equal to 0");
        }
        if (srcKey == dstKey) return R.Err("ERR TSDB: the source key and destination key should be different");
        var src = GetSeries(ctx, srcKey);
        var dst = GetSeries(ctx, dstKey);
        ValidRules(ctx.Db, srcKey, src);
        ValidRules(ctx.Db, dstKey, dst);
        if (ValidSource(ctx.Db, srcKey, src) != null) return R.Err("ERR TSDB: the source key already has a source rule");
        if (dst.Rules.Count > 0) return R.Err("ERR TSDB: the destination key already has a dst rule");
        if (ValidSource(ctx.Db, dstKey, dst) != null) return R.Err("ERR TSDB: the destination key already has a src rule");
        src.Rules.Add(new CompactionRule { DestKey = dstKey, BucketDuration = bucket, Agg = agg, Align = align });
        dst.SourceKey = srcKey;
        ctx.Db.Touch(srcKey);
        ctx.Db.Touch(dstKey);
        ctx.Notify(NotifyFlags.Module, "ts.createrule:src", srcKey);
        ctx.Notify(NotifyFlags.Module, "ts.createrule:dest", dstKey);
        return R.Ok;
    }

    [RedisCommand("ts.deleterule", 3, "write", 1, 2, 1, Group = "module", Since = "1.0.0",
        Summary = "Delete a compaction rule")]
    public static Reply DeleteRule(CommandContext ctx)
    {
        string srcKey = ctx.Arg(1), dstKey = ctx.Arg(2);
        var src = GetSeries(ctx, srcKey);
        var dst = GetSeries(ctx, dstKey);
        var rule = src.Rules.FirstOrDefault(r => r.DestKey == dstKey);
        if (rule == null || dst.SourceKey != srcKey) return R.Err("ERR TSDB: compaction rule does not exist");
        src.Rules.Remove(rule);
        dst.SourceKey = null;
        ctx.Db.Touch(srcKey);
        ctx.Db.Touch(dstKey);
        ctx.Notify(NotifyFlags.Module, "ts.deleterule:src", srcKey);
        ctx.Notify(NotifyFlags.Module, "ts.deleterule:dest", dstKey);
        return R.Ok;
    }

    [RedisCommand("ts.info", -2, "readonly", 1, 1, 1, Group = "module", Since = "1.0.0",
        Summary = "Returns information and statistics for a time series")]
    public static Reply Info(CommandContext ctx)
    {
        if (ctx.Argc > 3) return R.Err(Errors.WrongArgs(ctx.Command.Name));
        bool debug = false;
        if (ctx.Argc == 3)
        {
            if (!ctx.ArgIs(2, "DEBUG")) return R.Err("ERR TSDB: wrong 3rd argument");
            debug = true;
        }
        var key = ctx.Arg(1);
        var s = GetSeries(ctx, key);
        bool r3 = ctx.Client.Protocol >= 3;
        var rules = ValidRules(ctx.Db, key, s);
        var source = ValidSource(ctx.Db, key, s);
        Reply rulesReply = r3
            ? R.Map(rules.Select(x => new KeyValuePair<Reply, Reply>(R.Bulk(x.rule.DestKey),
                R.Arr(R.Int(x.rule.BucketDuration), R.Simple(x.rule.Agg.ToUpperInvariant()), R.Int(x.rule.Align)))))
            : R.Arr(rules.Select(x => R.Arr(R.Bulk(x.rule.DestKey), R.Int(x.rule.BucketDuration),
                R.Simple(x.rule.Agg.ToUpperInvariant()), R.Int(x.rule.Align))));
        var fields = new List<(string, Reply)>
        {
            ("totalSamples", R.Int(s.Samples.Count)),
            ("memoryUsage", R.Int(s.MemoryUsage)),
            ("firstTimestamp", R.Int(s.FirstTs)),
            ("lastTimestamp", R.Int(s.LastTs)),
            ("retentionTime", R.Int(s.Retention)),
            ("chunkCount", R.Int(s.ChunkCount)),
            ("chunkSize", R.Int(s.ChunkSize)),
            ("chunkType", R.Simple(s.Uncompressed ? "uncompressed" : "compressed")),
            ("duplicatePolicy", s.DuplicatePolicy == null ? R.Null : R.Simple(s.DuplicatePolicy)),
            ("labels", Pairs(ctx, s.Labels.Select(kv => (kv.Key, (string?)kv.Value)))),
            ("sourceKey", source == null ? R.Null : R.Bulk(s.SourceKey)),
            ("rules", rulesReply),
            ("ignoreMaxTimeDiff", R.Int(s.IgnoreMaxTimeDiff)),
            ("ignoreMaxValDiff", R.Dbl(s.IgnoreMaxValDiff)),
        };
        if (debug)
        {
            fields.Add(("keySelfName", R.Bulk(key)));
            var chunks = new List<Reply>();
            long perChunk = Math.Max(1, s.ChunkSize / 16);
            for (int c = 0; c < s.ChunkCount; c++)
            {
                var part = s.Samples.Skip((int)(c * perChunk)).Take((int)perChunk).ToList();
                chunks.Add(R.Map(
                    ("startTimestamp", R.Int(part.Count == 0 ? -1 : part[0].Ts)),
                    ("endTimestamp", R.Int(part.Count == 0 ? -1 : part[^1].Ts)),
                    ("samples", R.Int(part.Count)),
                    ("size", R.Int(s.ChunkSize)),
                    ("bytesPerSample", R.Dbl(part.Count == 0 ? 0 : (double)s.ChunkSize / part.Count))));
            }
            fields.Add(("Chunks", R.Arr(chunks)));
        }
        return R.Map(fields.ToArray());
    }
}
