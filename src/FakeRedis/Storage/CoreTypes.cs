namespace FakeRedis.Storage;

/// <summary>String value (also used by bitmaps and HyperLogLog, exactly like Redis).</summary>
public sealed class RString(string value) : RedisObject
{
    public string Value = value;
    /// <summary>Modified in place (APPEND, SETRANGE, SETBIT, HLL...): Redis keeps such values "raw" whatever their length.</summary>
    public bool Raw;
    public override string TypeName => "string";
    public override string Encoding =>
        Raw ? "raw" : Value.Length <= 20 && RStr.TryParseLong(Value, out _) ? "int" : Value.Length <= 44 ? "embstr" : "raw";
    public override RedisObject Clone() => new RString(Value) { Raw = Raw };
    public override long ApproxMemory => 56 + Value.Length;
}

/// <summary>List value. Index 0 is the head (LPUSH side).</summary>
public sealed class RList : RedisObject
{
    public List<string> Items = new();
    public override string TypeName => "list";
    public override string Encoding => Items.Count <= 128 && Items.All(x => x.Length <= 64) ? "listpack" : "quicklist";
    public override bool IsEmpty => Items.Count == 0;
    public override RedisObject Clone() => new RList { Items = new List<string>(Items) };
    public override long ApproxMemory => 64 + Items.Sum(x => (long)x.Length + 11);
}

/// <summary>Hash value with optional per-field expiration (HEXPIRE family, Redis 7.4+).</summary>
public sealed class RHash : RedisObject
{
    public Dictionary<string, string> Fields = new(StringComparer.Ordinal);
    /// <summary>field -> absolute unix ms expiration. Only contains fields with a TTL.</summary>
    public Dictionary<string, long> FieldExpires = new(StringComparer.Ordinal);

    public override string TypeName => "hash";
    /// <summary>A field TTL was set once: Redis keeps the listpack hash as "listpackex" from then on.</summary>
    public bool UsedFieldTtl;

    public override string Encoding =>
        Fields.Count <= 128 && Fields.All(kv => kv.Key.Length <= 64 && kv.Value.Length <= 64)
            ? (FieldExpires.Count > 0 || UsedFieldTtl ? "listpackex" : "listpack") : "hashtable";
    public override bool IsEmpty => Fields.Count == 0;
    public override RedisObject Clone() => new RHash
    {
        UsedFieldTtl = UsedFieldTtl,
        Fields = new Dictionary<string, string>(Fields, StringComparer.Ordinal),
        FieldExpires = new Dictionary<string, long>(FieldExpires, StringComparer.Ordinal)
    };
    public override long ApproxMemory => 64 + Fields.Sum(kv => (long)kv.Key.Length + kv.Value.Length + 16);

    /// <summary>Removes expired fields. Returns the removed field names, or null if none expired.</summary>
    public List<string>? RemoveExpiredFields(long nowMs)
    {
        List<string>? removed = null;
        foreach (var (field, at) in FieldExpires)
            if (at <= nowMs) (removed ??= new List<string>()).Add(field);
        if (removed == null) return null;
        foreach (var field in removed)
        {
            FieldExpires.Remove(field);
            Fields.Remove(field);
        }
        return removed;
    }
}

/// <summary>Set value.</summary>
public sealed class RSet : RedisObject
{
    public HashSet<string> Members = new(StringComparer.Ordinal);
    public override string TypeName => "set";
    public override string Encoding
    {
        get
        {
            if (Members.Count <= 512 && Members.All(m => RStr.TryParseLong(m, out _))) return "intset";
            if (Members.Count <= 128 && Members.All(m => m.Length <= 64)) return "listpack";
            return "hashtable";
        }
    }
    public override bool IsEmpty => Members.Count == 0;

    /// <summary>Reply order: an intset is sorted by value in Redis, other small sets keep insertion order.</summary>
    public List<string> InOrder() => SortIfIntset(Members.ToList());

    /// <summary>Sorts integer-only results the way a Redis intset would hold them (at most 512 entries).</summary>
    public static List<string> SortIfIntset(List<string> members)
    {
        var nums = new List<long>(members.Count);
        foreach (var m in members)
        {
            if (!RStr.TryParseLong(m, out var n)) return members;
            nums.Add(n);
        }
        if (members.Count > 512) return members;
        nums.Sort();
        return nums.Select(RStr.FormatLong).ToList();
    }

    public override RedisObject Clone() => new RSet { Members = new HashSet<string>(Members, StringComparer.Ordinal) };
    public override long ApproxMemory => 64 + Members.Sum(m => (long)m.Length + 16);
}

/// <summary>Sorted set member.</summary>
public readonly record struct ZEntry(string Member, double Score);

/// <summary>
/// Sorted set: dictionary for member lookup + list kept sorted by (score, member ordinal).
/// O(n) inserts are fine for a development server.
/// </summary>
public sealed class RZSet : RedisObject
{
    public Dictionary<string, double> Scores = new(StringComparer.Ordinal);
    /// <summary>Always sorted by score then member (ordinal). Do not modify directly; use Add/Remove.</summary>
    public List<ZEntry> Sorted = new();

    public override string TypeName => "zset";
    public override string Encoding => Scores.Count <= 128 && Scores.Keys.All(m => m.Length <= 64) ? "listpack" : "skiplist";
    public override bool IsEmpty => Scores.Count == 0;
    public int Count => Scores.Count;
    public override long ApproxMemory => 64 + Scores.Sum(kv => (long)kv.Key.Length + 24);

    public override RedisObject Clone() => new RZSet
    {
        Scores = new Dictionary<string, double>(Scores, StringComparer.Ordinal),
        Sorted = new List<ZEntry>(Sorted)
    };

    public static int Compare(ZEntry a, ZEntry b)
    {
        int c = a.Score.CompareTo(b.Score);
        return c != 0 ? c : string.CompareOrdinal(a.Member, b.Member);
    }

    private static readonly Comparer<ZEntry> EntryComparer = Comparer<ZEntry>.Create(Compare);

    /// <summary>Adds or updates. Returns true if the member is new.</summary>
    public bool Add(string member, double score)
    {
        if (score == 0) score = 0; // -0 -> 0: Redis stores listpack scores via double2ll (skiplist -0 ignored)
        bool isNew = true;
        if (Scores.TryGetValue(member, out var old))
        {
            isNew = false;
            if (old.Equals(score)) return false;
            RemoveFromSorted(member, old);
        }
        Scores[member] = score;
        var e = new ZEntry(member, score);
        int idx = Sorted.BinarySearch(e, EntryComparer);
        if (idx < 0) idx = ~idx;
        Sorted.Insert(idx, e);
        return isNew;
    }

    public bool Remove(string member)
    {
        if (!Scores.Remove(member, out var score)) return false;
        RemoveFromSorted(member, score);
        return true;
    }

    private void RemoveFromSorted(string member, double score)
    {
        int idx = Sorted.BinarySearch(new ZEntry(member, score), EntryComparer);
        if (idx >= 0) Sorted.RemoveAt(idx);
        else Sorted.RemoveAll(x => x.Member == member);
    }

    public double? GetScore(string member) => Scores.TryGetValue(member, out var s) ? s : null;

    /// <summary>0-based rank in ascending order, or -1.</summary>
    public int Rank(string member)
    {
        if (!Scores.TryGetValue(member, out var s)) return -1;
        int idx = Sorted.BinarySearch(new ZEntry(member, s), EntryComparer);
        return idx < 0 ? -1 : idx;
    }
}

/// <summary>Stream entry ID (ms-seq).</summary>
public readonly record struct StreamId(ulong Ms, ulong Seq) : IComparable<StreamId>
{
    public static readonly StreamId Min = new(0, 0);
    public static readonly StreamId Max = new(ulong.MaxValue, ulong.MaxValue);
    public int CompareTo(StreamId other) => Ms != other.Ms ? Ms.CompareTo(other.Ms) : Seq.CompareTo(other.Seq);
    public static bool operator <(StreamId a, StreamId b) => a.CompareTo(b) < 0;
    public static bool operator >(StreamId a, StreamId b) => a.CompareTo(b) > 0;
    public static bool operator <=(StreamId a, StreamId b) => a.CompareTo(b) <= 0;
    public static bool operator >=(StreamId a, StreamId b) => a.CompareTo(b) >= 0;
    public override string ToString() => $"{Ms}-{Seq}";

    /// <summary>Parses "ms-seq" or "ms" (seq defaults to <paramref name="missingSeq"/>).</summary>
    public static bool TryParse(string s, ulong missingSeq, out StreamId id)
    {
        id = default;
        int dash = s.IndexOf('-');
        if (dash < 0)
        {
            if (!ulong.TryParse(s, System.Globalization.NumberStyles.None, null, out var ms)) return false;
            id = new StreamId(ms, missingSeq);
            return true;
        }
        if (!ulong.TryParse(s.AsSpan(0, dash), System.Globalization.NumberStyles.None, null, out var m)) return false;
        if (!ulong.TryParse(s.AsSpan(dash + 1), System.Globalization.NumberStyles.None, null, out var q)) return false;
        id = new StreamId(m, q);
        return true;
    }
}

public sealed class StreamEntry(StreamId id, List<string> fieldValues)
{
    public StreamId Id = id;
    /// <summary>Flat list: field1, value1, field2, value2 ...</summary>
    public List<string> FieldValues = fieldValues;
}

public sealed class StreamPendingEntry
{
    public string Consumer = "";
    public long DeliveryTimeMs;
    public long DeliveryCount;
}

public sealed class StreamConsumer(string name)
{
    public string Name = name;
    public long SeenTimeMs;
    public long ActiveTimeMs = -1;
    /// <summary>IDs pending for this consumer (subset of the group PEL).</summary>
    public SortedSet<StreamId> Pending = new();
}

public sealed class StreamGroup(string name)
{
    public string Name = name;
    public StreamId LastDeliveredId;
    /// <summary>-1 means invalid/unknown (entries-read lag cannot be computed).</summary>
    public long EntriesRead = -1;
    public SortedDictionary<StreamId, StreamPendingEntry> Pel = new();
    public Dictionary<string, StreamConsumer> Consumers = new(StringComparer.Ordinal);
}

/// <summary>Stream value. Entries kept in ID order in a list.</summary>
public sealed class RStream : RedisObject
{
    public List<StreamEntry> Entries = new();
    public StreamId LastId;
    public StreamId MaxDeletedId;
    public long EntriesAdded;
    public Dictionary<string, StreamGroup> Groups = new(StringComparer.Ordinal);

    public override string TypeName => "stream";
    public override string Encoding => "stream";
    public StreamId FirstId => Entries.Count > 0 ? Entries[0].Id : default;
    public override long ApproxMemory => 128 + Entries.Sum(e => 16 + e.FieldValues.Sum(x => (long)x.Length + 4));

    public override RedisObject Clone()
    {
        var s = new RStream
        {
            Entries = Entries.Select(e => new StreamEntry(e.Id, new List<string>(e.FieldValues))).ToList(),
            LastId = LastId, MaxDeletedId = MaxDeletedId, EntriesAdded = EntriesAdded
        };
        foreach (var (name, g) in Groups)
        {
            var ng = new StreamGroup(name) { LastDeliveredId = g.LastDeliveredId, EntriesRead = g.EntriesRead };
            foreach (var (id, pe) in g.Pel)
                ng.Pel[id] = new StreamPendingEntry { Consumer = pe.Consumer, DeliveryTimeMs = pe.DeliveryTimeMs, DeliveryCount = pe.DeliveryCount };
            foreach (var (cn, c) in g.Consumers)
                ng.Consumers[cn] = new StreamConsumer(cn) { SeenTimeMs = c.SeenTimeMs, ActiveTimeMs = c.ActiveTimeMs, Pending = new SortedSet<StreamId>(c.Pending) };
            s.Groups[name] = ng;
        }
        return s;
    }
}
