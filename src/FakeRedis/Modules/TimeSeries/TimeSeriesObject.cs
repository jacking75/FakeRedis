using System.Text.Json.Nodes;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Modules.TimeSeries;

public readonly record struct Sample(long Ts, double Val);

/// <summary>Compaction rule stored on the source series.</summary>
public sealed class CompactionRule
{
    public required string DestKey;
    public long BucketDuration;
    /// <summary>Lower case aggregator name (avg, sum, ..., twa).</summary>
    public required string Agg;
    public long Align;
    /// <summary>Start of the bucket currently being filled (not yet written to the destination).</summary>
    public long? CurrentBucket;

    public long BucketStart(long ts) => Aggregation.BucketStart(ts, BucketDuration, Align);
    public CompactionRule Copy() => new() { DestKey = DestKey, BucketDuration = BucketDuration, Agg = Agg, Align = Align, CurrentBucket = CurrentBucket };
}

/// <summary>
/// RedisTimeSeries series ("TSDB-TYPE"). Samples are kept in a plain sorted list; chunks are only simulated
/// for TS.INFO.
/// </summary>
public sealed class TimeSeriesObject : RedisObject, IModuleValue
{
    public const string ModuleType = "TSDB-TYPE";

    public List<Sample> Samples = new();
    public long Retention;
    public bool Uncompressed;
    public long ChunkSize = 4096;
    /// <summary>Lower case policy name, or null when not set (the global ts-duplicate-policy applies).</summary>
    public string? DuplicatePolicy;
    public long IgnoreMaxTimeDiff;
    public double IgnoreMaxValDiff;
    public List<KeyValuePair<string, string>> Labels = new();
    public string? SourceKey;
    public List<CompactionRule> Rules = new();

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 1;

    public bool HasSamples => Samples.Count > 0;
    public long FirstTs => Samples.Count == 0 ? 0 : Samples[0].Ts;
    public long LastTs => Samples.Count == 0 ? 0 : Samples[^1].Ts;

    public string? Label(string name)
    {
        foreach (var kv in Labels) if (kv.Key == name) return kv.Value;
        return null;
    }

    /// <summary>Index of the sample with this timestamp, or ~insertion point.</summary>
    public int Find(long ts)
    {
        int lo = 0, hi = Samples.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            long t = Samples[mid].Ts;
            if (t == ts) return mid;
            if (t < ts) lo = mid + 1; else hi = mid - 1;
        }
        return ~lo;
    }

    /// <summary>Samples with from &lt;= ts &lt;= to.</summary>
    public List<Sample> Range(long from, long to)
    {
        var res = new List<Sample>();
        if (from > to) return res;
        int i = Find(from);
        if (i < 0) i = ~i;
        for (; i < Samples.Count && Samples[i].Ts <= to; i++) res.Add(Samples[i]);
        return res;
    }

    public void Trim()
    {
        if (Retention <= 0 || Samples.Count == 0) return;
        long min = LastTs - Retention;
        int n = 0;
        while (n < Samples.Count && Samples[n].Ts < min) n++;
        if (n > 0) Samples.RemoveRange(0, n);
    }

    public int ChunkCount
    {
        get
        {
            long perChunk = Math.Max(1, ChunkSize / 16);
            return (int)Math.Max(1, (Samples.Count + perChunk - 1) / perChunk);
        }
    }

    public long MemoryUsage => 120 + ChunkCount * (ChunkSize + 48) + Labels.Sum(kv => (long)kv.Key.Length + kv.Value.Length + 32)
                               + Rules.Sum(r => 64L + r.DestKey.Length);

    public override long ApproxMemory => MemoryUsage;

    public override RedisObject Clone() => new TimeSeriesObject
    {
        Samples = new List<Sample>(Samples),
        Retention = Retention, Uncompressed = Uncompressed, ChunkSize = ChunkSize, DuplicatePolicy = DuplicatePolicy,
        IgnoreMaxTimeDiff = IgnoreMaxTimeDiff, IgnoreMaxValDiff = IgnoreMaxValDiff,
        Labels = new List<KeyValuePair<string, string>>(Labels),
        SourceKey = SourceKey,
        Rules = Rules.Select(r => r.Copy()).ToList(),
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Long(Retention).Bool(Uncompressed).Long(ChunkSize).Str(DuplicatePolicy)
            .Long(IgnoreMaxTimeDiff).Double(IgnoreMaxValDiff).Str(SourceKey).Int(Labels.Count);
        foreach (var kv in Labels) w.Str(kv.Key).Str(kv.Value);
        w.Int(Rules.Count);
        foreach (var r in Rules)
            w.Str(r.DestKey).Long(r.BucketDuration).Str(r.Agg).Long(r.Align).Bool(r.CurrentBucket.HasValue).Long(r.CurrentBucket ?? 0);
        w.Int(Samples.Count);
        foreach (var s in Samples) w.Long(s.Ts).Double(s.Val);
        return w.ToArray();
    }

    public static TimeSeriesObject Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var ts = new TimeSeriesObject
        {
            Retention = r.Long(), Uncompressed = r.Bool(), ChunkSize = r.Long(), DuplicatePolicy = r.StrOrNull(),
            IgnoreMaxTimeDiff = r.Long(), IgnoreMaxValDiff = r.Double(), SourceKey = r.StrOrNull(),
        };
        int n = r.Int();
        for (int i = 0; i < n; i++) ts.Labels.Add(new(r.Str(), r.Str()));
        n = r.Int();
        for (int i = 0; i < n; i++)
        {
            var rule = new CompactionRule { DestKey = r.Str(), BucketDuration = r.Long(), Agg = r.Str(), Align = r.Long() };
            bool has = r.Bool();
            long cur = r.Long();
            rule.CurrentBucket = has ? cur : null;
            ts.Rules.Add(rule);
        }
        n = r.Int();
        for (int i = 0; i < n; i++) ts.Samples.Add(new Sample(r.Long(), r.Double()));
        return ts;
    }

    public override JsonNode? ToDisplayJson()
    {
        var labels = new JsonObject();
        foreach (var kv in Labels) labels[RStr.ToUtf8(kv.Key)] = RStr.ToUtf8(kv.Value);
        var rules = new JsonArray();
        foreach (var r in Rules)
            rules.Add((JsonNode)new JsonObject { ["destKey"] = RStr.ToUtf8(r.DestKey), ["bucketDuration"] = r.BucketDuration, ["aggregation"] = r.Agg, ["alignTimestamp"] = r.Align });
        var samples = new JsonArray();
        foreach (var s in Samples)
            samples.Add((JsonNode)new JsonArray(s.Ts, double.IsFinite(s.Val) ? JsonValue.Create(s.Val) : JsonValue.Create(RStr.FormatDouble(s.Val))));
        return new JsonObject
        {
            ["type"] = "timeseries",
            ["totalSamples"] = Samples.Count,
            ["retentionTime"] = Retention,
            ["chunkSize"] = ChunkSize,
            ["chunkType"] = Uncompressed ? "uncompressed" : "compressed",
            ["duplicatePolicy"] = DuplicatePolicy,
            ["labels"] = labels,
            ["sourceKey"] = SourceKey == null ? null : RStr.ToUtf8(SourceKey),
            ["rules"] = rules,
            ["samples"] = samples,
        };
    }
}

/// <summary>Registers the TSDB-TYPE loader.</summary>
public sealed class TimeSeriesFeature : IServerFeature
{
    public void Initialize(RedisServer server)
        => ModuleTypeRegistry.Register(TimeSeriesObject.ModuleType, (d, v) => TimeSeriesObject.Load(d, v));
}
