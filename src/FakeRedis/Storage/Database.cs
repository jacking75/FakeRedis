using FakeRedis.Protocol;
using FakeRedis.Server;

namespace FakeRedis.Storage;

/// <summary>
/// One logical database (SELECT n). All access must happen while holding <see cref="RedisServer.Lock"/>.
///
/// Rules for command implementations:
///  * Read:   <see cref="Get{T}"/> / <see cref="Lookup"/> (lazy-expires, throws WRONGTYPE).
///  * Modify an existing value in place: get it with <see cref="GetForWrite{T}"/> or <see cref="GetOrCreate{T}"/>,
///    which mark the key as modified (WATCH, blocked clients, dirty counter). Call <see cref="RemoveIfEmpty"/> afterwards
///    for collections. If you modify a value obtained with Get, call <see cref="Touch"/> yourself.
///  * Replace: <see cref="Set"/>.  Delete: <see cref="Delete"/>.
/// </summary>
public sealed class Database(RedisServer server, int index)
{
    public int Index { get; } = index;
    public RedisServer Server { get; } = server;

    private Dictionary<string, RedisObject> _dict = new(StringComparer.Ordinal);
    private Dictionary<string, long> _expires = new(StringComparer.Ordinal);
    /// <summary>Creation sequence per key, used to implement SCAN cursors with Redis' guarantees.</summary>
    private Dictionary<string, long> _seq = new(StringComparer.Ordinal);
    private long _nextSeq = 1;
    /// <summary>Lower bound of every value in <see cref="_expires"/>: active expiration skips the scan before it.</summary>
    private long _nextExpireMs = long.MaxValue;
    /// <summary>Keys that may hold a hash with field TTLs (superset; stale entries are dropped by <see cref="ActiveExpire"/>).</summary>
    private HashSet<string> _fieldTtlKeys = new(StringComparer.Ordinal);

    public int Count => _dict.Count;
    public int ExpiresCount => _expires.Count;
    public long AvgTtlMs { get; set; }

    /// <summary>Raw dictionaries (no expiry checks). For persistence, SWAPDB and the web UI.</summary>
    public IReadOnlyDictionary<string, RedisObject> RawDict => _dict;
    public IReadOnlyDictionary<string, long> RawExpires => _expires;

    private long Now => Server.NowMs;

    /// <summary>Checks expiration and deletes the key if expired. Returns true if the key was expired (and removed).</summary>
    public bool ExpireIfNeeded(string key)
    {
        if (!_expires.TryGetValue(key, out var when)) return false;
        if (when > Now) return false;
        if (Server.Loading) return false;
        RemoveInternal(key);
        Server.Stats.ExpiredKeys++;
        Server.Notify(this, NotifyFlags.Expired, "expired", key);
        Server.PropagateExpire(this, key);
        Server.SignalKeyModified(this, key);
        return true;
    }

    /// <summary>Lookup with lazy expiration; updates access time. Counts keyspace hits/misses.</summary>
    public RedisObject? Lookup(string key, bool updateStats = true)
    {
        ExpireIfNeeded(key);
        if (_dict.TryGetValue(key, out var obj))
        {
            obj.LastAccessMs = Now;
            if (obj.Frequency < 255) obj.Frequency++;
            if (updateStats) Server.Stats.KeyspaceHits++;
            Server.OnKeyRead?.Invoke(this, key);
            return obj;
        }
        if (updateStats)
        {
            Server.Stats.KeyspaceMisses++;
            Server.Notify(this, NotifyFlags.KeyMiss, "keymiss", key);
        }
        Server.OnKeyRead?.Invoke(this, key);
        return null;
    }

    /// <summary>Lookup without touching access time or statistics (TYPE-like introspection, persistence).</summary>
    public RedisObject? Peek(string key)
    {
        ExpireIfNeeded(key);
        return _dict.GetValueOrDefault(key);
    }

    /// <summary>Typed read. Returns null if missing; throws WRONGTYPE if the key holds another type.</summary>
    public T? Get<T>(string key) where T : RedisObject => Typed<T>(Lookup(key));

    private static T? Typed<T>(RedisObject? o) where T : RedisObject
        => o == null ? null : o as T ?? throw new RedisException(Errors.WrongType);

    /// <summary>Typed read for modification. Marks the key modified if it exists. Like lookupKeyWrite: no hit/miss stats, no keymiss event.</summary>
    public T? GetForWrite<T>(string key) where T : RedisObject
    {
        var o = Typed<T>(Lookup(key, updateStats: false));
        if (o != null) Touch(key);
        return o;
    }

    /// <summary>Returns the existing value (type checked) or creates and stores a new one. Marks the key modified.</summary>
    public T GetOrCreate<T>(string key, Func<T> factory) where T : RedisObject
    {
        var o = Typed<T>(Lookup(key, updateStats: false));
        if (o == null)
        {
            o = factory();
            o.LastAccessMs = Now;
            _dict[key] = o;
            _seq[key] = _nextSeq++;
            Server.Notify(this, NotifyFlags.New, "new", key);
        }
        Touch(key);
        return o;
    }

    public bool Exists(string key) => Peek(key) != null;

    /// <summary>Stores a value. Clears the TTL unless keepTtl.</summary>
    public void Set(string key, RedisObject value, bool keepTtl = false)
    {
        ExpireIfNeeded(key);
        bool isNew = !_dict.ContainsKey(key);
        value.LastAccessMs = Now;
        _dict[key] = value;
        if (isNew) _seq[key] = _nextSeq++;
        if (!keepTtl) _expires.Remove(key);
        if (value is RHash { FieldExpires.Count: > 0 }) _fieldTtlKeys.Add(key);
        if (isNew) Server.Notify(this, NotifyFlags.New, "new", key);
        Touch(key);
    }

    /// <summary>Deletes a key. Returns true if it existed.</summary>
    public bool Delete(string key)
    {
        ExpireIfNeeded(key);
        if (!_dict.ContainsKey(key)) return false;
        RemoveInternal(key);
        Touch(key);
        return true;
    }

    /// <summary>Deletes the key if it holds an empty collection. Returns true if deleted.</summary>
    public bool RemoveIfEmpty(string key)
    {
        if (_dict.TryGetValue(key, out var o) && o.IsEmpty)
        {
            RemoveInternal(key);
            Server.Notify(this, NotifyFlags.Generic, "del", key);
            Touch(key);
            return true;
        }
        return false;
    }

    private void RemoveInternal(string key)
    {
        _dict.Remove(key);
        _expires.Remove(key);
        _seq.Remove(key);
        _fieldTtlKeys.Remove(key);
    }

    /// <summary>Absolute expiration in unix ms, or -1 if none. Key must exist.</summary>
    public long GetExpire(string key) => _expires.TryGetValue(key, out var v) ? v : -1;

    public void SetExpire(string key, long unixMs)
    {
        if (!_dict.ContainsKey(key)) return;
        _expires[key] = unixMs;
        _nextExpireMs = Math.Min(_nextExpireMs, unixMs);
        Touch(key);
    }

    /// <summary>Call after giving a field of the hash stored at <paramref name="key"/> a TTL (active field expiration).</summary>
    public void TrackFieldTtl(string key) => _fieldTtlKeys.Add(key);

    public bool Persist(string key)
    {
        if (_expires.Remove(key)) { Touch(key); return true; }
        return false;
    }

    /// <summary>Marks a key as modified: WATCH invalidation, wake blocked clients, dirty counter, client tracking.</summary>
    public void Touch(string key)
    {
        Server.Dirty++;
        Server.SignalKeyModified(this, key);
    }

    /// <summary>Snapshot of live keys (expired keys are skipped but not deleted).</summary>
    public List<string> KeysSnapshot()
    {
        long now = Now;
        return _dict.Keys.Where(k => !_expires.TryGetValue(k, out var e) || e > now).ToList();
    }

    public string? RandomKey()
    {
        for (int attempt = 0; attempt < 100 && _dict.Count > 0; attempt++)
        {
            var key = _dict.Keys.ElementAt(Random.Shared.Next(_dict.Count));
            if (!ExpireIfNeeded(key)) return key;
        }
        return null;
    }

    /// <summary>Removes everything. Signals all existing keys (only WATCHes on existing keys become dirty, like Redis).</summary>
    public void Clear()
    {
        var keys = _dict.Keys.ToList();
        _dict.Clear();
        _expires.Clear();
        _seq.Clear();
        _fieldTtlKeys.Clear();
        foreach (var k in keys) Server.SignalKeyModified(this, k);
        Server.Dirty += keys.Count;
    }

    /// <summary>Loads a value without notifications (persistence loading, RESTORE internals).</summary>
    public void LoadRaw(string key, RedisObject value, long expireMs)
    {
        if (!_dict.ContainsKey(key)) _seq[key] = _nextSeq++;
        _dict[key] = value;
        if (expireMs >= 0) { _expires[key] = expireMs; _nextExpireMs = Math.Min(_nextExpireMs, expireMs); }
        else _expires.Remove(key);
        if (value is RHash { FieldExpires.Count: > 0 }) _fieldTtlKeys.Add(key);
    }

    /// <summary>Swaps the content with another database (SWAPDB).</summary>
    public void SwapWith(Database other)
    {
        (_dict, other._dict) = (other._dict, _dict);
        (_expires, other._expires) = (other._expires, _expires);
        (_seq, other._seq) = (other._seq, _seq);
        (_nextExpireMs, other._nextExpireMs) = (other._nextExpireMs, _nextExpireMs);
        (_fieldTtlKeys, other._fieldTtlKeys) = (other._fieldTtlKeys, _fieldTtlKeys);
        (_nextSeq, other._nextSeq) = (Math.Max(_nextSeq, other._nextSeq), Math.Max(_nextSeq, other._nextSeq));
    }

    /// <summary>
    /// SCAN support: returns up to <paramref name="count"/> live keys whose creation sequence is &gt;= cursor.
    /// <paramref name="next"/> is 0 when the iteration is complete.
    /// </summary>
    public List<string> ScanKeys(long cursor, int count, out long next)
    {
        long now = Now;
        var batch = _seq.Where(kv => kv.Value >= cursor).OrderBy(kv => kv.Value).Take(count).ToList();
        var keys = batch.Select(kv => kv.Key).Where(k => !_expires.TryGetValue(k, out var e) || e > now).ToList();
        long n = batch.Count < count ? 0 : batch[^1].Value + 1;
        if (n != 0 && !_seq.Any(kv => kv.Value >= n)) n = 0;
        next = n;
        return keys;
    }

    /// <summary>Active expiration: removes expired keys and expired hash fields. Called periodically.</summary>
    public void ActiveExpire()
    {
        long now = Now;
        if (now >= _nextExpireMs)
        {
            var expired = new List<string>();
            long next = long.MaxValue;
            foreach (var (key, when) in _expires)
            {
                if (when <= now) expired.Add(key);
                else next = Math.Min(next, when);
            }
            foreach (var key in expired)
                if (!ExpireIfNeeded(key) && _expires.TryGetValue(key, out var when)) next = Math.Min(next, when);
            _nextExpireMs = next;
        }
        if (_fieldTtlKeys.Count == 0) return;
        foreach (var key in _fieldTtlKeys.ToList())
        {
            if (_dict.GetValueOrDefault(key) is RHash { FieldExpires.Count: > 0 } h)
                Server.ExpireHashFields(this, key, h);
            else
                _fieldTtlKeys.Remove(key);
        }
    }
}
