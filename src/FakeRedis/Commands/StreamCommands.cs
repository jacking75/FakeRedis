using System.Globalization;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>
/// Stream commands (t_stream.c), Redis 8.2 semantics. Entries are kept in a plain sorted list; consumer groups
/// use the core <see cref="StreamGroup"/> / <see cref="StreamConsumer"/> types.
/// </summary>
public static class StreamCommands
{
    public const string InvalidId = "ERR Invalid stream ID specified as stream command argument";
    private const long InvalidEntriesRead = -1;

    // ======================================================================================
    // ID helpers
    // ======================================================================================

    /// <summary>streamGenericParseIDOrReply. "-"/"+" allowed unless strict; "ms-*" allowed when seqGiven is requested.</summary>
    public static StreamId ParseId(string s, ulong missingSeq, bool strict = false)
        => ParseIdEx(s, missingSeq, strict, allowSeqStar: false, out _);

    private static StreamId ParseIdEx(string s, ulong missingSeq, bool strict, bool allowSeqStar, out bool seqGiven)
    {
        seqGiven = true;
        if (s.Length > 127) throw new RedisException(InvalidId);
        if (s.Length == 1 && (s[0] == '-' || s[0] == '+'))
        {
            if (strict) throw new RedisException(InvalidId);
            return s[0] == '-' ? StreamId.Min : StreamId.Max;
        }
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            var msPart = s[..dash];
            var seqPart = s[(dash + 1)..];
            if (!TryParseU64(msPart, out var ms)) throw new RedisException(InvalidId);
            if (allowSeqStar && seqPart == "*")
            {
                seqGiven = false;
                return new StreamId(ms, 0);
            }
            if (!TryParseU64(seqPart, out var seq)) throw new RedisException(InvalidId);
            return new StreamId(ms, seq);
        }
        if (!TryParseU64(s, out var only)) throw new RedisException(InvalidId);
        return new StreamId(only, missingSeq);
    }

    private static bool TryParseU64(string s, out ulong v)
    {
        v = 0;
        if (s.Length == 0) return false;
        foreach (var c in s) if (c < '0' || c > '9') return false;
        return ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>streamParseIntervalIdOrReply: supports the "(" exclusive prefix.</summary>
    private static StreamId ParseIntervalId(string s, ulong missingSeq, out bool exclude)
    {
        exclude = s.Length > 1 && s[0] == '(';
        return exclude ? ParseId(s[1..], missingSeq, strict: true) : ParseId(s, missingSeq);
    }

    public static bool TryIncr(ref StreamId id)
    {
        if (id.Seq == ulong.MaxValue)
        {
            if (id.Ms == ulong.MaxValue) return false;
            id = new StreamId(id.Ms + 1, 0);
        }
        else id = new StreamId(id.Ms, id.Seq + 1);
        return true;
    }

    public static bool TryDecr(ref StreamId id)
    {
        if (id.Seq == 0)
        {
            if (id.Ms == 0) return false;
            id = new StreamId(id.Ms - 1, ulong.MaxValue);
        }
        else id = new StreamId(id.Ms, id.Seq - 1);
        return true;
    }

    private static Reply IdReply(StreamId id) => R.Bulk(id.ToString());

    // ======================================================================================
    // Stream helpers
    // ======================================================================================

    private static int LowerBound(RStream s, StreamId id)
    {
        int lo = 0, hi = s.Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (s.Entries[mid].Id < id) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static StreamEntry? FindEntry(RStream s, StreamId id)
    {
        int i = LowerBound(s, id);
        return i < s.Entries.Count && s.Entries[i].Id == id ? s.Entries[i] : null;
    }

    private static List<StreamEntry> Range(RStream s, StreamId start, StreamId end, long count, bool rev)
    {
        var res = new List<StreamEntry>();
        if (start > end) return res;
        if (!rev)
        {
            for (int i = LowerBound(s, start); i < s.Entries.Count && s.Entries[i].Id <= end; i++)
            {
                res.Add(s.Entries[i]);
                if (count > 0 && res.Count >= count) break;
            }
        }
        else
        {
            int i = LowerBound(s, end);
            if (i >= s.Entries.Count || s.Entries[i].Id > end) i--;
            for (; i >= 0 && s.Entries[i].Id >= start; i--)
            {
                res.Add(s.Entries[i]);
                if (count > 0 && res.Count >= count) break;
            }
        }
        return res;
    }

    public static Reply EntryReply(StreamEntry e) => R.Arr(IdReply(e.Id), R.BulkArr(e.FieldValues));

    private static Reply EntriesReply(IEnumerable<StreamEntry> entries) => R.Arr(entries.Select(EntryReply));

    private static StreamId LastValidId(RStream s) => s.Entries.Count > 0 ? s.Entries[^1].Id : default;

    private static void RemoveNack(StreamGroup g, StreamId id)
    {
        if (g.Pel.Remove(id, out var nack) && g.Consumers.TryGetValue(nack.Consumer, out var c))
            c.Pending.Remove(id);
    }

    /// <summary>True if the entry is still needed by some consumer group (not delivered yet or pending).</summary>
    private static bool IsReferenced(RStream s, StreamId id)
    {
        foreach (var g in s.Groups.Values)
        {
            if (id > g.LastDeliveredId) return true;
            if (g.Pel.ContainsKey(id)) return true;
        }
        return false;
    }

    private static void DropReferences(RStream s, StreamId id)
    {
        foreach (var g in s.Groups.Values) RemoveNack(g, id);
    }

    private enum DeleteStrategy { KeepRef, DelRef, Acked }

    private static bool TryParseDeleteStrategy(string arg, out DeleteStrategy ds)
    {
        switch (arg.ToUpperInvariant())
        {
            case "KEEPREF": ds = DeleteStrategy.KeepRef; return true;
            case "DELREF": ds = DeleteStrategy.DelRef; return true;
            case "ACKED": ds = DeleteStrategy.Acked; return true;
            default: ds = DeleteStrategy.KeepRef; return false;
        }
    }

    /// <summary>XDEL-style deletion of one entry (updates max-deleted-entry-id). Returns true if removed.</summary>
    private static bool DeleteEntry(RStream s, StreamId id)
    {
        int i = LowerBound(s, id);
        if (i >= s.Entries.Count || s.Entries[i].Id != id) return false;
        s.Entries.RemoveAt(i);
        if (id > s.MaxDeletedId) s.MaxDeletedId = id;
        return true;
    }

    /// <summary>
    /// Deletes one ID according to a KEEPREF/DELREF/ACKED strategy (XDELEX / XACKDEL).
    /// Returns -1 (no such entry), 1 (deleted) or 2 (not deleted: still referenced, ACKED).
    /// </summary>
    private static int DeleteWithStrategy(RStream s, StreamId id, DeleteStrategy ds)
    {
        if (FindEntry(s, id) == null) return -1;
        if (ds == DeleteStrategy.Acked && IsReferenced(s, id)) return 2;
        DeleteEntry(s, id);
        if (ds == DeleteStrategy.DelRef) DropReferences(s, id);
        return 1;
    }

    // ---------------- lag / entries-read ----------------

    private static bool RangeHasTombstones(RStream s, StreamId? start, StreamId? end)
    {
        if (s.Entries.Count == 0 || s.MaxDeletedId == default) return false;
        if (s.FirstId > s.MaxDeletedId) return false;
        var st = start ?? StreamId.Min;
        var en = end ?? StreamId.Max;
        return st <= s.MaxDeletedId && s.MaxDeletedId <= en;
    }

    private static long EstimateDistanceFromFirstEverEntry(RStream s, StreamId id)
    {
        if (s.EntriesAdded == 0) return 0;
        if (s.Entries.Count == 0 && id <= s.LastId) return s.EntriesAdded;
        int cmpLast = id.CompareTo(s.LastId);
        if (cmpLast == 0) return s.EntriesAdded;
        if (cmpLast > 0) return InvalidEntriesRead;
        int cmpIdFirst = id.CompareTo(s.FirstId);
        int cmpXdelFirst = s.MaxDeletedId.CompareTo(s.FirstId);
        if (s.MaxDeletedId == default || cmpXdelFirst < 0)
        {
            if (cmpIdFirst < 0) return s.EntriesAdded - s.Entries.Count;
            if (cmpIdFirst == 0) return s.EntriesAdded - s.Entries.Count + 1;
        }
        return InvalidEntriesRead;
    }

    private static Reply LagReply(RStream s, StreamGroup g)
    {
        if (s.EntriesAdded == 0) return R.Zero;
        if (g.EntriesRead != InvalidEntriesRead && !RangeHasTombstones(s, g.LastDeliveredId, null))
            return R.Int(s.EntriesAdded - g.EntriesRead);
        long er = EstimateDistanceFromFirstEverEntry(s, g.LastDeliveredId);
        return er != InvalidEntriesRead ? R.Int(s.EntriesAdded - er) : R.Null;
    }

    private static Reply EntriesReadReply(StreamGroup g) => g.EntriesRead != InvalidEntriesRead ? R.Int(g.EntriesRead) : R.Null;

    // ---------------- groups / consumers ----------------

    private static StreamConsumer? CreateConsumer(CommandContext ctx, string key, StreamGroup g, string name)
    {
        if (g.Consumers.ContainsKey(name)) return null;
        var c = new StreamConsumer(name) { SeenTimeMs = ctx.NowMs, ActiveTimeMs = -1 };
        g.Consumers[name] = c;
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xgroup-createconsumer", key);
        return c;
    }

    private static List<string> XClaimPropagation(string key, string group, StreamGroup g, StreamId id, StreamPendingEntry nack) =>
    [
        "XCLAIM", key, group, nack.Consumer, "0", id.ToString(),
        "TIME", nack.DeliveryTimeMs.ToString(CultureInfo.InvariantCulture),
        "RETRYCOUNT", nack.DeliveryCount.ToString(CultureInfo.InvariantCulture),
        "FORCE", "JUSTID", "LASTID", g.LastDeliveredId.ToString(),
    ];

    private static List<string> SetIdPropagation(string key, string group, StreamGroup g) =>
        ["XGROUP", "SETID", key, group, g.LastDeliveredId.ToString(), "ENTRIESREAD", g.EntriesRead.ToString(CultureInfo.InvariantCulture)];

    private static RedisException NoGroup(string key, string group) => new($"NOGROUP No such key '{key}' or consumer group '{group}'");

    // ======================================================================================
    // Trimming
    // ======================================================================================

    private enum TrimStrategy { None, MaxLen, MinId }

    private sealed class AddTrimArgs
    {
        public TrimStrategy Strategy = TrimStrategy.None;
        public int StrategyArgIdx;
        public bool Approx;
        public long MaxLen;
        public StreamId MinId;
        public long Limit;
        public bool LimitGiven;
        public int LimitArgIdx = -1;
        public bool NoMkStream;
        public DeleteStrategy Delete = DeleteStrategy.KeepRef;
        public bool IdGiven;
        public bool SeqGiven = true;
        public StreamId Id;
    }

    /// <summary>streamParseAddOrTrimArgsOrReply. Returns the index of the ID argument for XADD.</summary>
    private static int ParseAddOrTrimArgs(CommandContext ctx, AddTrimArgs a, bool xadd)
    {
        int i = 2;
        for (; i < ctx.Argc; i++)
        {
            int moreargs = ctx.Argc - 1 - i;
            var opt = ctx.Arg(i);
            if (xadd && opt == "*") break;
            var up = opt.ToUpperInvariant();
            if (up == "MAXLEN" && moreargs > 0)
            {
                if (a.Strategy != TrimStrategy.None)
                    throw new RedisException("ERR syntax error, MAXLEN and MINID options at the same time are not compatible");
                a.Approx = false;
                var next = ctx.Arg(i + 1);
                if (moreargs >= 2 && next == "~") { a.Approx = true; i++; }
                else if (moreargs >= 2 && next == "=") i++;
                a.MaxLen = ctx.ArgLong(i + 1);
                if (a.MaxLen < 0) throw new RedisException("ERR The MAXLEN argument must be >= 0.");
                i++;
                a.Strategy = TrimStrategy.MaxLen;
                a.StrategyArgIdx = i;
            }
            else if (up == "MINID" && moreargs > 0)
            {
                if (a.Strategy != TrimStrategy.None)
                    throw new RedisException("ERR syntax error, MAXLEN and MINID options at the same time are not compatible");
                a.Approx = false;
                var next = ctx.Arg(i + 1);
                if (moreargs >= 2 && next == "~") { a.Approx = true; i++; }
                else if (moreargs >= 2 && next == "=") i++;
                a.MinId = ParseId(ctx.Arg(i + 1), 0, strict: true);
                i++;
                a.Strategy = TrimStrategy.MinId;
                a.StrategyArgIdx = i;
            }
            else if (up == "LIMIT" && moreargs > 0)
            {
                a.Limit = ctx.ArgLong(i + 1);
                if (a.Limit < 0) throw new RedisException("ERR The LIMIT argument must be >= 0.");
                a.LimitGiven = true;
                a.LimitArgIdx = i;
                i++;
            }
            else if (xadd && up == "NOMKSTREAM") a.NoMkStream = true;
            else if (TryParseDeleteStrategy(up, out var ds)) a.Delete = ds;
            else if (xadd)
            {
                a.Id = ParseIdEx(opt, 0, strict: true, allowSeqStar: true, out a.SeqGiven);
                a.IdGiven = true;
                break;
            }
            else throw new RedisException(Errors.Syntax);
        }

        if (a.Limit != 0 && a.Strategy == TrimStrategy.None)
            throw new RedisException("ERR syntax error, LIMIT cannot be used without specifying a trimming strategy");
        if (!xadd && a.Strategy == TrimStrategy.None)
            throw new RedisException("ERR syntax error, XTRIM must be called with a trimming strategy");

        if (ctx.Client.IsFake && ctx.Server.Loading)
        {
            a.Limit = 0;
        }
        else if (a.LimitGiven)
        {
            if (!a.Approx) throw new RedisException("ERR syntax error, LIMIT cannot be used without the special ~ option");
        }
        else if (a.Approx)
        {
            a.Limit = 100L * NodeMaxEntries(ctx);
            if (a.Limit <= 0) a.Limit = 10000;
            if (a.Limit > 1000000) a.Limit = 1000000;
        }
        else a.Limit = 0;
        return i;
    }

    private static int NodeMaxEntries(CommandContext ctx)
    {
        int n = ctx.Server.Config.GetInt("stream-node-max-entries");
        return n <= 0 ? 100 : n;
    }

    /// <summary>
    /// streamTrim. Approximate trimming only removes whole "nodes"; nodes are modelled as consecutive chunks of
    /// stream-node-max-entries entries counted from the head of the stream.
    /// </summary>
    private static long Trim(CommandContext ctx, RStream s, AddTrimArgs a)
    {
        long deleted = 0;
        if (a.Strategy == TrimStrategy.None) return 0;

        bool NeedsTrim(StreamEntry e, long length) =>
            a.Strategy == TrimStrategy.MaxLen ? length > a.MaxLen : e.Id < a.MinId;

        void RemoveAtHead(int idx)
        {
            var id = s.Entries[idx].Id;
            s.Entries.RemoveAt(idx);
            if (a.Delete == DeleteStrategy.DelRef) DropReferences(s, id);
            deleted++;
        }

        if (a.Delete == DeleteStrategy.Acked)
        {
            // Only entries read and acknowledged by every group can go; referenced ones are skipped.
            int i = 0;
            while (i < s.Entries.Count)
            {
                if (a.Limit > 0 && deleted >= a.Limit) break;
                var e = s.Entries[i];
                if (!NeedsTrim(e, s.Entries.Count)) break;
                if (IsReferenced(s, e.Id)) { i++; continue; }
                RemoveAtHead(i);
            }
            return deleted;
        }

        if (a.Approx)
        {
            int node = NodeMaxEntries(ctx);
            while (s.Entries.Count > 0)
            {
                if (a.Limit > 0 && deleted + node > a.Limit) break;
                int chunk = Math.Min(node, s.Entries.Count);
                bool remove = a.Strategy == TrimStrategy.MaxLen
                    ? s.Entries.Count - chunk >= a.MaxLen
                    : s.Entries[chunk - 1].Id < a.MinId;
                if (!remove) break;
                for (int k = 0; k < chunk; k++) RemoveAtHead(0);
            }
            return deleted;
        }

        while (s.Entries.Count > 0 && NeedsTrim(s.Entries[0], s.Entries.Count))
        {
            if (a.Limit > 0 && deleted >= a.Limit) break;
            RemoveAtHead(0);
        }
        return deleted;
    }

    /// <summary>Rewrites approximate trimming as exact trimming for AOF propagation (like Redis).</summary>
    private static void RewriteApproxTrim(List<string> argv, RStream s, AddTrimArgs a)
    {
        argv[a.StrategyArgIdx - 1] = "=";
        argv[a.StrategyArgIdx] = a.Strategy == TrimStrategy.MaxLen
            ? s.Entries.Count.ToString(CultureInfo.InvariantCulture)
            : s.FirstId.ToString();
        if (a.LimitArgIdx >= 0)
        {
            argv.RemoveAt(a.LimitArgIdx + 1);
            argv.RemoveAt(a.LimitArgIdx);
        }
    }

    // ======================================================================================
    // XADD / XLEN / XRANGE / XDEL / XTRIM / XSETID
    // ======================================================================================

    [RedisCommand("xadd", -5, "write denyoom fast", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(1) when adding a new entry, O(N) when trimming where N being the number of entries evicted.",
        Summary = "Appends a new message to a stream. Creates the key if it doesn't exist.")]
    public static Reply XAdd(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var a = new AddTrimArgs();
        int idpos = ParseAddOrTrimArgs(ctx, a, xadd: true);
        int fieldPos = idpos + 1;
        if (ctx.Argc - fieldPos < 2 || (ctx.Argc - fieldPos) % 2 == 1)
            throw new RedisException(Errors.WrongArgs("xadd"));
        if (a.IdGiven && a.SeqGiven && a.Id.Ms == 0 && a.Id.Seq == 0)
            throw new RedisException("ERR The ID specified in XADD must be greater than 0-0");

        var s = ctx.Db.Get<RStream>(key);
        if (s == null)
        {
            if (a.NoMkStream) return R.Null;
            s = new RStream();
            ctx.Db.Set(key, s);
        }
        if (s.LastId.Ms == ulong.MaxValue && s.LastId.Seq == ulong.MaxValue)
            throw new RedisException("ERR The stream has exhausted the last possible ID, unable to add more items");

        StreamId id;
        if (!a.IdGiven)
        {
            ulong now = (ulong)ctx.NowMs;
            if (now > s.LastId.Ms) id = new StreamId(now, 0);
            else
            {
                id = s.LastId;
                if (!TryIncr(ref id)) throw new RedisException("ERR The ID specified in XADD is equal or smaller than the target stream top item");
            }
        }
        else if (!a.SeqGiven)
        {
            if (s.LastId.Ms == a.Id.Ms)
            {
                if (s.LastId.Seq == ulong.MaxValue) throw new RedisException("ERR The ID specified in XADD is equal or smaller than the target stream top item");
                id = new StreamId(s.LastId.Ms, s.LastId.Seq + 1);
            }
            else id = a.Id;
        }
        else id = a.Id;
        if (id <= s.LastId) throw new RedisException("ERR The ID specified in XADD is equal or smaller than the target stream top item");

        var fields = new List<string>();
        for (int i = fieldPos; i < ctx.Argc; i++) fields.Add(ctx.Arg(i));
        s.Entries.Add(new StreamEntry(id, fields));
        s.LastId = id;
        s.EntriesAdded++;
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xadd", key);

        var argv = ctx.Args.ToList();
        if (a.Strategy != TrimStrategy.None)
        {
            if (Trim(ctx, s, a) > 0) ctx.Notify(NotifyFlags.Stream, "xtrim", key);
            if (a.Approx) RewriteApproxTrim(argv, s, a);
        }
        // ID argument index is unchanged unless LIMIT (which always precedes the ID) was removed.
        int idArg = idpos - (a.Approx && a.LimitArgIdx >= 0 ? 2 : 0);
        argv[idArg] = id.ToString();
        ctx.PropagateAsList(argv);
        return IdReply(id);
    }

    [RedisCommand("xlen", 2, "readonly fast", 1, 1, 1, Group = "stream", Since = "5.0.0",
        Summary = "Return the number of messages in a stream.")]
    public static Reply XLen(CommandContext ctx) => R.Int(ctx.Db.Get<RStream>(ctx.Arg(1))?.Entries.Count ?? 0);

    [RedisCommand("xrange", -4, "readonly", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(N) with N being the number of elements being returned. If N is constant (e.g. always asking for the first 10 elements with COUNT), you can consider it O(1).",
        Summary = "Returns the messages from a stream within a range of IDs.")]
    public static Reply XRange(CommandContext ctx) => XRangeGeneric(ctx, rev: false);

    [RedisCommand("xrevrange", -4, "readonly", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(N) with N being the number of elements returned. If N is constant (e.g. always asking for the first 10 elements with COUNT), you can consider it O(1).",
        Summary = "Returns the messages from a stream within a range of IDs in reverse order.")]
    public static Reply XRevRange(CommandContext ctx) => XRangeGeneric(ctx, rev: true);

    private static Reply XRangeGeneric(CommandContext ctx, bool rev)
    {
        var startArg = rev ? ctx.Arg(3) : ctx.Arg(2);
        var endArg = rev ? ctx.Arg(2) : ctx.Arg(3);
        var start = ParseIntervalId(startArg, 0, out bool startEx);
        if (startEx && !TryIncr(ref start)) throw new RedisException("ERR invalid start ID for the interval");
        var end = ParseIntervalId(endArg, ulong.MaxValue, out bool endEx);
        if (endEx && !TryDecr(ref end)) throw new RedisException("ERR invalid end ID for the interval");
        long count = -1;
        for (int j = 4; j < ctx.Argc; j++)
        {
            if (ctx.ArgIs(j, "COUNT") && j + 1 < ctx.Argc)
            {
                count = ctx.ArgLong(j + 1);
                if (count < 0) count = 0;
                j++;
            }
            else throw new RedisException(Errors.Syntax);
        }
        var s = ctx.Db.Get<RStream>(ctx.Arg(1));
        if (s == null) return R.EmptyArray;
        if (count == 0) return R.NilArray;
        return EntriesReply(Range(s, start, end, count == -1 ? 0 : count, rev));
    }

    [RedisCommand("xdel", -3, "write fast", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(1) for each single item to delete in the stream, regardless of the stream size.",
        Summary = "Returns the number of messages after removing them from a stream.")]
    public static Reply XDel(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = ctx.Db.Get<RStream>(key);
        if (s == null) return R.Zero;
        var ids = new List<StreamId>();
        for (int j = 2; j < ctx.Argc; j++) ids.Add(ParseId(ctx.Arg(j), 0, strict: true));
        long deleted = 0;
        foreach (var id in ids) if (DeleteEntry(s, id)) deleted++;
        if (deleted > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Stream, "xdel", key);
        }
        return R.Int(deleted);
    }

    /// <summary>Parses "[KEEPREF|DELREF|ACKED] IDS numids id..." starting at <paramref name="i"/>.</summary>
    private static List<StreamId> ParseIdsWithStrategy(CommandContext ctx, int i, out DeleteStrategy ds)
    {
        ds = DeleteStrategy.KeepRef;
        bool strategyGiven = false;
        List<StreamId>? ids = null;
        while (i < ctx.Argc)
        {
            var up = ctx.ArgUpper(i);
            if (up == "IDS" && i + 1 < ctx.Argc)
            {
                if (!RStr.TryParseLong(ctx.Arg(i + 1), out var numids) || numids <= 0)
                    throw new RedisException("ERR Number of IDs must be a positive integer");
                if (ctx.Argc - (i + 2) != numids)
                    throw new RedisException("ERR The `numids` parameter must match the number of arguments");
                ids = new List<StreamId>();
                for (int j = i + 2; j < ctx.Argc; j++) ids.Add(ParseId(ctx.Arg(j), 0, strict: true));
                break;
            }
            if (!strategyGiven && TryParseDeleteStrategy(up, out ds)) { strategyGiven = true; i++; continue; }
            throw new RedisException(Errors.Syntax);
        }
        return ids ?? throw new RedisException(Errors.Syntax);
    }

    [RedisCommand("xdelex", -5, "write fast", 1, 1, 1, Group = "stream", Since = "8.2.0", Complexity = "O(1) for each single item to delete in the stream, regardless of the stream size.",
        Summary = "Deletes one or multiple entries from the stream.")]
    public static Reply XDelEx(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = ctx.Db.Get<RStream>(key);
        var ids = ParseIdsWithStrategy(ctx, 2, out var ds);
        if (s == null) return R.Arr(ids.Select(_ => R.MinusOne));
        var res = new List<Reply>();
        bool any = false;
        foreach (var id in ids)
        {
            int r = DeleteWithStrategy(s, id, ds);
            if (r == 1) any = true;
            res.Add(R.Int(r));
        }
        if (any)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Stream, "xdel", key);
        }
        return R.Arr(res);
    }

    [RedisCommand("xtrim", -4, "write", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(N), with N being the number of evicted entries. Constant times are very small however, since entries are organized in macro nodes containing multiple entries that can be released with a single deallocation.",
        Summary = "Deletes messages from the beginning of a stream.")]
    public static Reply XTrim(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var a = new AddTrimArgs();
        ParseAddOrTrimArgs(ctx, a, xadd: false);
        var s = ctx.Db.Get<RStream>(key);
        if (s == null) return R.Zero;
        long deleted = Trim(ctx, s, a);
        if (deleted > 0)
        {
            ctx.Notify(NotifyFlags.Stream, "xtrim", key);
            if (a.Approx)
            {
                var argv = ctx.Args.ToList();
                RewriteApproxTrim(argv, s, a);
                ctx.PropagateAsList(argv);
            }
            ctx.Db.Touch(key);
        }
        return R.Int(deleted);
    }

    [RedisCommand("xsetid", -3, "write denyoom fast", 1, 1, 1, Group = "stream", Since = "5.0.0",
        Summary = "An internal command for replicating stream values.")]
    public static Reply XSetId(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var id = ParseId(ctx.Arg(2), 0, strict: true);
        long entriesAdded = -1;
        StreamId maxXdel = default;
        int i = 3;
        while (i < ctx.Argc)
        {
            int moreargs = ctx.Argc - 1 - i;
            var opt = ctx.ArgUpper(i);
            if (opt == "ENTRIESADDED" && moreargs > 0)
            {
                entriesAdded = ctx.ArgLong(i + 1);
                if (entriesAdded < 0) throw new RedisException("ERR entries_added must be positive");
                i += 2;
            }
            else if (opt == "MAXDELETEDID" && moreargs > 0)
            {
                maxXdel = ParseId(ctx.Arg(i + 1), 0, strict: true);
                if (id < maxXdel) throw new RedisException("ERR The ID specified in XSETID is smaller than the provided max_deleted_entry_id");
                i += 2;
            }
            else throw new RedisException(Errors.Syntax);
        }
        var s = ctx.Db.Get<RStream>(key) ?? throw new RedisException(Errors.NoSuchKey);
        if (id < s.MaxDeletedId) throw new RedisException("ERR The ID specified in XSETID is smaller than current max_deleted_entry_id");
        if (s.Entries.Count > 0)
        {
            if (id < LastValidId(s)) throw new RedisException("ERR The ID specified in XSETID is smaller than the target stream top item");
            if (entriesAdded != -1 && s.Entries.Count > entriesAdded)
                throw new RedisException("ERR The entries_added specified in XSETID is smaller than the target stream length");
        }
        s.LastId = id;
        if (entriesAdded != -1) s.EntriesAdded = entriesAdded;
        if (maxXdel != default) s.MaxDeletedId = maxXdel;
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xsetid", key);
        return R.Ok;
    }

    // ======================================================================================
    // XREAD / XREADGROUP
    // ======================================================================================

    private static IEnumerable<int> XReadKeys(IReadOnlyList<string> args)
    {
        for (int i = 1; i < args.Count; i++)
        {
            if (args[i].Equals("STREAMS", StringComparison.OrdinalIgnoreCase))
            {
                int n = (args.Count - i - 1) / 2;
                for (int k = 0; k < n; k++) yield return i + 1 + k;
                yield break;
            }
        }
    }

    [RedisCommand("xread", -4, "readonly blocking", KeysMethod = nameof(XReadKeys), Group = "stream", Since = "5.0.0", Complexity = "",
        Summary = "Returns messages from multiple streams with IDs greater than the ones requested. Blocks until a message is available otherwise.")]
    public static Reply XRead(CommandContext ctx) => XReadGeneric(ctx, xreadgroup: false);

    [RedisCommand("xreadgroup", -7, "write blocking", KeysMethod = nameof(XReadKeys), Group = "stream", Since = "5.0.0", Complexity = "For each stream mentioned: O(M) with M being the number of elements returned. If M is constant (e.g. always asking for the first 10 elements with COUNT), you can consider it O(1). On the other side when XREADGROUP blocks, XADD will pay the O(N) time in order to serve the N clients blocked on the stream getting new data.",
        Summary = "Returns new or historical messages from a stream for a consumer in a group. Blocks until a message is available otherwise.")]
    public static Reply XReadGroup(CommandContext ctx) => XReadGeneric(ctx, xreadgroup: true);

    private static Reply XReadGeneric(CommandContext ctx, bool xreadgroup)
    {
        long timeout = -1, count = 0;
        int streamsArg = 0, streamsCount = 0;
        string? groupName = null, consumerName = null;
        bool noack = false;
        long claimMinIdle = -1;
        string cmdName = xreadgroup ? "xreadgroup" : "xread";
        for (int i = 1; i < ctx.Argc; i++)
        {
            int moreargs = ctx.Argc - i - 1;
            var o = ctx.ArgUpper(i);
            if (o == "BLOCK" && moreargs > 0)
            {
                i++;
                if (!RStr.TryParseLong(ctx.Arg(i), out timeout)) throw new RedisException("ERR timeout is not an integer or out of range");
                if (timeout < 0) throw new RedisException(Errors.TimeoutNegative);
            }
            else if (o == "COUNT" && moreargs > 0)
            {
                i++;
                count = ctx.ArgLong(i);
                if (count < 0) count = 0;
            }
            else if (o == "STREAMS" && moreargs > 0)
            {
                streamsArg = i + 1;
                streamsCount = ctx.Argc - streamsArg;
                if (streamsCount % 2 != 0)
                    throw new RedisException($"ERR Unbalanced '{cmdName}' list of streams: for each stream key an ID or '{(xreadgroup ? '>' : '$')}' must be specified.");
                streamsCount /= 2;
                break;
            }
            else if (o == "GROUP" && moreargs >= 2)
            {
                if (!xreadgroup) throw new RedisException("ERR The GROUP option is only supported by XREADGROUP. You called XREAD instead.");
                groupName = ctx.Arg(i + 1);
                consumerName = ctx.Arg(i + 2);
                i += 2;
            }
            else if (o == "NOACK")
            {
                if (!xreadgroup) throw new RedisException("ERR The NOACK option is only supported by XREADGROUP. You called XREAD instead.");
                noack = true;
            }
            else if (o == "CLAIM" && moreargs > 0)
            {
                // Redis 8.4. Error texts below are assumptions (not documented).
                if (!xreadgroup) throw new RedisException("ERR The CLAIM option is only supported by XREADGROUP. You called XREAD instead.");
                claimMinIdle = ctx.ArgLong(++i);
                if (claimMinIdle < 0) throw new RedisException(Errors.NotInteger);
            }
            else throw new RedisException(Errors.Syntax);
        }
        if (streamsArg == 0) throw new RedisException(Errors.Syntax);
        if (xreadgroup && groupName == null) throw new RedisException("ERR Missing GROUP option for XREADGROUP");

        var keys = new string[streamsCount];
        var ids = new StreamId[streamsCount];
        var groups = new StreamGroup?[streamsCount];
        var retryIds = ctx.IsRetry ? ctx.BlockState as StreamId[] : null;
        for (int k = 0; k < streamsCount; k++)
        {
            var key = keys[k] = ctx.Arg(streamsArg + k);
            var idArg = ctx.Arg(streamsArg + streamsCount + k);
            var s = ctx.Db.Get<RStream>(key);
            if (groupName != null)
            {
                StreamGroup? g = null;
                if (s == null || !s.Groups.TryGetValue(groupName, out g))
                    throw new RedisException($"NOGROUP No such key '{key}' or consumer group '{groupName}' in XREADGROUP with GROUP option");
                groups[k] = g;
            }
            if (idArg == "$")
            {
                if (xreadgroup)
                    throw new RedisException("ERR The $ ID is meaningless in the context of XREADGROUP: you want to read the history of this consumer by specifying a proper ID, or use the > ID to get new messages. The $ ID would just return an empty result set.");
                ids[k] = retryIds != null ? retryIds[k] : s?.LastId ?? default;
            }
            else if (idArg == "+")
            {
                if (xreadgroup)
                    throw new RedisException("ERR The + ID is meaningless in the context of XREADGROUP: you want to read the history of this consumer by specifying a proper ID, or use the > ID to get new messages. The + ID would just return an empty result set.");
                if (retryIds != null) ids[k] = retryIds[k];
                else if (s != null)
                {
                    var last = s.LastId;
                    if (!TryDecr(ref last)) throw new RedisException("ERR the stream last element ID is 0-0");
                    ids[k] = last;
                }
                else ids[k] = default;
            }
            else if (idArg == ">")
            {
                if (!xreadgroup) throw new RedisException("ERR The > ID can be specified only when calling XREADGROUP using the GROUP <group> <consumer> option.");
                ids[k] = StreamId.Max;
            }
            else ids[k] = ParseId(idArg, 0, strict: true);
        }

        var results = new List<(string key, Reply entries)>();
        if (xreadgroup) ctx.PreventPropagation();
        for (int k = 0; k < streamsCount; k++)
        {
            var key = keys[k];
            var s = ctx.Db.Get<RStream>(key);
            if (s == null) continue;
            var gt = ids[k];
            bool serveSync = false, serveHistory = false;
            StreamConsumer? consumer = null;
            var g = groups[k];
            var claimable = new List<StreamId>();
            if (g != null)
            {
                if (gt != StreamId.Max) { serveSync = true; serveHistory = true; }
                else
                {
                    // CLAIM: idle pending entries (longest idle first) are served before new ones
                    if (claimMinIdle >= 0)
                        claimable = g.Pel.Where(p => ctx.NowMs - p.Value.DeliveryTimeMs >= claimMinIdle)
                            .OrderBy(p => p.Value.DeliveryTimeMs).ThenBy(p => p.Key).Select(p => p.Key).ToList();
                    gt = g.LastDeliveredId;
                    serveSync = claimable.Count > 0 || (s.Entries.Count > 0 && LastValidId(s) > g.LastDeliveredId);
                }
                if (!g.Consumers.TryGetValue(consumerName!, out consumer))
                {
                    consumer = CreateConsumer(ctx, key, g, consumerName!)!;
                    ctx.PropagateAs("XGROUP", "CREATECONSUMER", key, groupName!, consumerName!);
                }
                consumer.SeenTimeMs = ctx.NowMs;
            }
            else if (s.Entries.Count > 0 && LastValidId(s) > gt) serveSync = true;

            if (!serveSync) continue;
            var start = gt;
            TryIncr(ref start);
            if (g == null)
            {
                results.Add((key, EntriesReply(Range(s, start, StreamId.Max, count, false))));
            }
            else if (serveHistory)
            {
                results.Add((key, ServeHistory(ctx, s, g, consumer!, start, count)));
            }
            else
            {
                var claimed = ServeClaim(ctx, key, groupName!, s, g, consumer!, claimable, count);
                var fresh = (ArrayReply)ServeNew(ctx, key, groupName!, s, g, consumer!, start, count > 0 ? count - claimed.Count : 0, noack, count > 0 && claimed.Count >= count);
                results.Add((key, R.Arr(claimed.Concat(fresh.Items!))));
            }
        }

        if (results.Count > 0)
        {
            if (ctx.Client.Protocol >= 3) return R.Map(results.Select(r => new KeyValuePair<Reply, Reply>(R.Bulk(r.key), r.entries)));
            return R.Arr(results.Select(r => R.Arr(R.Bulk(r.key), r.entries)));
        }

        if (timeout != -1)
        {
            // Resolve "$" / "+" once and keep them for retries.
            return ctx.Block(keys, timeout, R.NilArray, ids);
        }
        return R.NilArray;
    }

    private static Reply ServeHistory(CommandContext ctx, RStream s, StreamGroup g, StreamConsumer consumer, StreamId start, long count)
    {
        var res = new List<Reply>();
        foreach (var id in consumer.Pending.GetViewBetween(start, StreamId.Max).ToList())
        {
            if (count > 0 && res.Count >= count) break;
            var e = FindEntry(s, id);
            if (e == null)
            {
                res.Add(R.Arr(IdReply(id), R.NilArray));
            }
            else
            {
                res.Add(EntryReply(e));
                if (g.Pel.TryGetValue(id, out var nack))
                {
                    nack.DeliveryTimeMs = ctx.NowMs;
                    nack.DeliveryCount++;
                }
            }
        }
        return R.Arr(res);
    }

    /// <summary>
    /// XREADGROUP ... CLAIM: moves idle pending entries to the consumer. Each reply entry is
    /// [id, fields, ms since last delivery, previous delivery count] (docs list these items; exact layout assumed).
    /// Deleted entries are dropped from the PEL like XAUTOCLAIM does (assumption).
    /// </summary>
    private static List<Reply> ServeClaim(CommandContext ctx, string key, string groupName, RStream s, StreamGroup g, StreamConsumer consumer, List<StreamId> ids, long count)
    {
        var res = new List<Reply>();
        foreach (var id in ids)
        {
            if (count > 0 && res.Count >= count) break;
            var nack = g.Pel[id];
            var entry = FindEntry(s, id);
            if (entry == null)
            {
                ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
                RemoveNack(g, id);
                continue;
            }
            long idle = ctx.NowMs - nack.DeliveryTimeMs, delivered = nack.DeliveryCount;
            if (nack.Consumer != consumer.Name && g.Consumers.TryGetValue(nack.Consumer, out var old)) old.Pending.Remove(id);
            nack.Consumer = consumer.Name;
            nack.DeliveryTimeMs = ctx.NowMs;
            nack.DeliveryCount++;
            consumer.Pending.Add(id);
            consumer.ActiveTimeMs = ctx.NowMs;
            res.Add(R.Arr(IdReply(id), R.BulkArr(entry.FieldValues), R.Int(idle), R.Int(delivered)));
            ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
        }
        if (ids.Count > 0) ctx.Db.Touch(key);
        return res;
    }

    private static Reply ServeNew(CommandContext ctx, string key, string groupName, RStream s, StreamGroup g, StreamConsumer consumer, StreamId start, long count, bool noack, bool countExhausted = false)
    {
        var res = new List<Reply>();
        var entries = countExhausted ? new List<StreamEntry>() : Range(s, start, StreamId.Max, count, false);
        bool propagateLastId = false;
        foreach (var e in entries)
        {
            var id = e.Id;
            if (id > g.LastDeliveredId)
            {
                if (g.EntriesRead != InvalidEntriesRead && !RangeHasTombstones(s, g.LastDeliveredId, null)) g.EntriesRead++;
                else if (s.EntriesAdded != 0) g.EntriesRead = EstimateDistanceFromFirstEverEntry(s, id);
                g.LastDeliveredId = id;
                propagateLastId = true;
            }
            res.Add(EntryReply(e));
            if (!noack)
            {
                if (g.Pel.TryGetValue(id, out var nack))
                {
                    if (g.Consumers.TryGetValue(nack.Consumer, out var old)) old.Pending.Remove(id);
                    nack.Consumer = consumer.Name;
                    nack.DeliveryTimeMs = ctx.NowMs;
                    nack.DeliveryCount = 1;
                }
                else
                {
                    nack = new StreamPendingEntry { Consumer = consumer.Name, DeliveryTimeMs = ctx.NowMs, DeliveryCount = 1 };
                    g.Pel[id] = nack;
                }
                consumer.Pending.Add(id);
                consumer.ActiveTimeMs = ctx.NowMs;
                ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
            }
        }
        if (propagateLastId) ctx.PropagateAsList(SetIdPropagation(key, groupName, g));
        if (entries.Count > 0) ctx.Db.Touch(key);
        return R.Arr(res);
    }

    // ======================================================================================
    // XGROUP
    // ======================================================================================

    private static (RStream? s, StreamGroup? g) XGroupLookup(CommandContext ctx, bool requireGroup, bool mkstream)
    {
        var key = ctx.Arg(2);
        var s = ctx.Db.Get<RStream>(key);
        var groupName = ctx.Arg(3);
        StreamGroup? g = null;
        s?.Groups.TryGetValue(groupName, out g);
        if (!mkstream && s == null)
            throw new RedisException("ERR The XGROUP subcommand requires the key to exist. Note that for CREATE you may want to use the MKSTREAM option to create an empty stream automatically.");
        if (requireGroup && g == null)
            throw new RedisException($"NOGROUP No such consumer group '{groupName}' for key name '{key}'");
        return (s, g);
    }

    private static Reply SubcommandSyntaxError(CommandContext ctx)
        => R.Err($"ERR unknown subcommand or wrong number of arguments for '{(ctx.Argc > 1 ? ctx.Arg(1) : "")}'. Try XGROUP HELP.");

    [RedisCommand("xgroup|create", -5, "write denyoom", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Creates a consumer group.")]
    public static Reply XGroupCreate(CommandContext ctx)
    {
        if (ctx.Argc > 8) return SubcommandSyntaxError(ctx);
        bool mkstream = false;
        long entriesRead = InvalidEntriesRead;
        int i = 5;
        while (i < ctx.Argc)
        {
            if (ctx.ArgIs(i, "MKSTREAM")) { mkstream = true; i++; }
            else if (ctx.ArgIs(i, "ENTRIESREAD") && i + 1 < ctx.Argc)
            {
                entriesRead = ctx.ArgLong(i + 1);
                if (entriesRead < 0 && entriesRead != InvalidEntriesRead)
                    throw new RedisException("ERR value for ENTRIESREAD must be positive or -1");
                i += 2;
            }
            else return SubcommandSyntaxError(ctx);
        }
        var key = ctx.Arg(2);
        var groupName = ctx.Arg(3);
        var (s, g) = XGroupLookup(ctx, false, mkstream);
        StreamId id = ctx.Arg(4) == "$" ? s?.LastId ?? default : ParseId(ctx.Arg(4), 0, strict: true);
        if (g != null) throw new RedisException("BUSYGROUP Consumer Group name already exists");
        if (s == null)
        {
            s = new RStream();
            ctx.Db.Set(key, s);
        }
        s.Groups[groupName] = new StreamGroup(groupName) { LastDeliveredId = id, EntriesRead = entriesRead };
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xgroup-create", key);
        return R.Ok;
    }

    [RedisCommand("xgroup|setid", -5, "write", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Sets the last-delivered ID of a consumer group.")]
    public static Reply XGroupSetId(CommandContext ctx)
    {
        long entriesRead = InvalidEntriesRead;
        if (ctx.Argc == 7)
        {
            if (!ctx.ArgIs(5, "ENTRIESREAD")) return SubcommandSyntaxError(ctx);
            entriesRead = ctx.ArgLong(6);
            if (entriesRead < 0 && entriesRead != InvalidEntriesRead)
                throw new RedisException("ERR value for ENTRIESREAD must be positive or -1");
        }
        else if (ctx.Argc != 5) return SubcommandSyntaxError(ctx);
        var key = ctx.Arg(2);
        var (s, g) = XGroupLookup(ctx, true, false);
        StreamId id = ctx.Arg(4) == "$" ? s!.LastId : ParseId(ctx.Arg(4), 0);
        g!.LastDeliveredId = id;
        g.EntriesRead = entriesRead;
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xgroup-setid", key);
        return R.Ok;
    }

    [RedisCommand("xgroup|destroy", 4, "write", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Destroys a consumer group.")]
    public static Reply XGroupDestroy(CommandContext ctx)
    {
        var key = ctx.Arg(2);
        var (s, g) = XGroupLookup(ctx, false, false);
        if (g == null) return R.Zero;
        s!.Groups.Remove(g.Name);
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xgroup-destroy", key);
        return R.One;
    }

    [RedisCommand("xgroup|createconsumer", 5, "write denyoom", 2, 2, 1, Group = "stream", Since = "6.2.0",
        Summary = "Creates a consumer in a consumer group.")]
    public static Reply XGroupCreateConsumer(CommandContext ctx)
    {
        var (_, g) = XGroupLookup(ctx, true, false);
        return R.Int(CreateConsumer(ctx, ctx.Arg(2), g!, ctx.Arg(4)) != null);
    }

    [RedisCommand("xgroup|delconsumer", 5, "write", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Deletes a consumer from a consumer group.")]
    public static Reply XGroupDelConsumer(CommandContext ctx)
    {
        var key = ctx.Arg(2);
        var (_, g) = XGroupLookup(ctx, true, false);
        if (!g!.Consumers.Remove(ctx.Arg(4), out var c)) return R.Zero;
        long pending = c.Pending.Count;
        foreach (var id in c.Pending) g.Pel.Remove(id);
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Stream, "xgroup-delconsumer", key);
        return R.Int(pending);
    }

    [RedisCommand("xgroup|help", 2, "loading stale", Group = "stream", Since = "5.0.0",
        Summary = "Returns helpful text about the different subcommands.")]
    public static Reply XGroupHelp(CommandContext ctx) => ConnectionCommands.Help("XGROUP",
        "CREATE <key> <groupname> <id|$> [option]",
        "    Create a new consumer group. Options are:",
        "    * MKSTREAM",
        "      Create the empty stream if it does not exist.",
        "    * ENTRIESREAD entries_read",
        "      Set the group's entries_read counter (internal use).",
        "CREATECONSUMER <key> <groupname> <consumer>",
        "    Create a new consumer in the specified group.",
        "DELCONSUMER <key> <groupname> <consumer>",
        "    Remove the specified consumer.",
        "DESTROY <key> <groupname>",
        "    Remove the specified group.",
        "SETID <key> <groupname> <id|$> [ENTRIESREAD entries_read]",
        "    Set the current group ID and entries_read counter.");

    // ======================================================================================
    // XACK / XACKDEL / XPENDING / XCLAIM / XAUTOCLAIM
    // ======================================================================================

    [RedisCommand("xack", -4, "write fast", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(1) for each message ID processed.",
        Summary = "Returns the number of messages that were successfully acknowledged by the consumer group member of a stream.")]
    public static Reply XAck(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = ctx.Db.Get<RStream>(key);
        StreamGroup? g = null;
        s?.Groups.TryGetValue(ctx.Arg(2), out g);
        if (s == null || g == null) return R.Zero; // Redis checks key/group before parsing the IDs
        var ids = new List<StreamId>();
        for (int j = 3; j < ctx.Argc; j++) ids.Add(ParseId(ctx.Arg(j), 0, strict: true));
        long acked = 0;
        foreach (var id in ids)
        {
            if (g.Pel.ContainsKey(id)) { RemoveNack(g, id); acked++; }
        }
        if (acked > 0) ctx.Db.Touch(key);
        return R.Int(acked);
    }

    [RedisCommand("xackdel", -6, "write fast", 1, 1, 1, Group = "stream", Since = "8.2.0", Complexity = "O(1) for each message ID processed.",
        Summary = "Acknowledges and deletes one or multiple messages for a stream consumer group.")]
    public static Reply XAckDel(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var s = ctx.Db.Get<RStream>(key);
        StreamGroup? g = null;
        s?.Groups.TryGetValue(ctx.Arg(2), out g);
        var ids = ParseIdsWithStrategy(ctx, 3, out var ds);
        if (s == null || g == null) return R.Arr(ids.Select(_ => R.MinusOne));
        var res = new List<Reply>();
        bool changed = false, deleted = false;
        foreach (var id in ids)
        {
            if (g.Pel.ContainsKey(id)) { RemoveNack(g, id); changed = true; }
            int r = DeleteWithStrategy(s, id, ds);
            if (r == 1) deleted = true;
            res.Add(R.Int(r));
        }
        if (changed || deleted) ctx.Db.Touch(key);
        if (deleted) ctx.Notify(NotifyFlags.Stream, "xdel", key);
        return R.Arr(res);
    }

    [RedisCommand("xpending", -3, "readonly", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(N) with N being the number of elements returned, so asking for a small fixed number of entries per call is O(1). O(M), where M is the total number of entries scanned when used with the IDLE filter. When the command returns just the summary and the list of consumers is small, it runs in O(1) time; otherwise, an additional O(N) time for iterating every consumer.",
        Summary = "Returns the information and entries from a stream consumer group's pending entries list.")]
    public static Reply XPending(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var groupName = ctx.Arg(2);
        bool justInfo = ctx.Argc == 3;
        if (ctx.Argc != 3 && (ctx.Argc < 6 || ctx.Argc > 9)) throw new RedisException(Errors.Syntax);
        long minIdle = 0, count = 0;
        StreamId start = default, end = default;
        string? consumerName = null;
        if (ctx.Argc >= 6)
        {
            int startIdx = 3;
            if (ctx.ArgIs(3, "IDLE"))
            {
                minIdle = ctx.ArgLong(4);
                if (ctx.Argc < 8) throw new RedisException(Errors.Syntax);
                startIdx += 2;
            }
            count = ctx.ArgLong(startIdx + 2);
            if (count < 0) count = 0;
            start = ParseIntervalId(ctx.Arg(startIdx), 0, out bool sex);
            if (sex && !TryIncr(ref start)) throw new RedisException("ERR invalid start ID for the interval");
            end = ParseIntervalId(ctx.Arg(startIdx + 1), ulong.MaxValue, out bool eex);
            if (eex && !TryDecr(ref end)) throw new RedisException("ERR invalid end ID for the interval");
            if (startIdx + 3 < ctx.Argc) consumerName = ctx.Arg(startIdx + 3);
        }
        var s = ctx.Db.Get<RStream>(key);
        StreamGroup? g = null;
        if (s == null || !s.Groups.TryGetValue(groupName, out g)) throw NoGroup(key, groupName);

        if (justInfo)
        {
            if (g.Pel.Count == 0) return R.Arr(R.Zero, R.Null, R.Null, R.NilArray);
            var consumers = g.Consumers.Values.Where(c => c.Pending.Count > 0)
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .Select(c => R.Arr(R.Bulk(c.Name), R.Bulk(c.Pending.Count.ToString(CultureInfo.InvariantCulture))));
            return R.Arr(R.Int(g.Pel.Count), IdReply(g.Pel.Keys.First()), IdReply(g.Pel.Keys.Last()), R.Arr(consumers));
        }

        IEnumerable<StreamId> pel;
        if (consumerName != null)
        {
            if (!g.Consumers.TryGetValue(consumerName, out var c)) return R.EmptyArray;
            pel = c.Pending.ToList();
        }
        else pel = g.Pel.Keys.ToList();
        var res = new List<Reply>();
        long now = ctx.NowMs;
        foreach (var id in pel)
        {
            if (count <= 0) break;
            if (id < start) continue;
            if (id > end) break;
            var nack = g.Pel[id];
            long idle = now - nack.DeliveryTimeMs;
            if (minIdle > 0 && idle < minIdle) continue;
            res.Add(R.Arr(IdReply(id), R.Bulk(nack.Consumer), R.Int(idle), R.Int(nack.DeliveryCount)));
            count--;
        }
        return R.Arr(res);
    }

    [RedisCommand("xclaim", -6, "write fast", 1, 1, 1, Group = "stream", Since = "5.0.0", Complexity = "O(log N) with N being the number of messages in the PEL of the consumer group.",
        Summary = "Changes, or acquires, ownership of a message in a consumer group, as if the message was delivered a consumer group member.")]
    public static Reply XClaim(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var groupName = ctx.Arg(2);
        var consumerName = ctx.Arg(3);
        var s = ctx.Db.Get<RStream>(key);
        StreamGroup? g = null;
        if (s == null || !s.Groups.TryGetValue(groupName, out g)) throw NoGroup(key, groupName);

        long minIdle = ctx.ArgLong(4, "ERR Invalid min-idle-time argument for XCLAIM");
        if (minIdle < 0) minIdle = 0;

        var ids = new List<StreamId>();
        int j = 5;
        for (; j < ctx.Argc; j++)
        {
            try { ids.Add(ParseId(ctx.Arg(j), 0, strict: true)); }
            catch (RedisException) { break; }
        }
        long now = ctx.NowMs;
        long retryCount = -1, deliveryTime = -1;
        bool force = false, justId = false;
        StreamId lastId = default;
        for (; j < ctx.Argc; j++)
        {
            int moreargs = ctx.Argc - 1 - j;
            var opt = ctx.ArgUpper(j);
            if (opt == "FORCE") force = true;
            else if (opt == "JUSTID") justId = true;
            else if (opt == "IDLE" && moreargs > 0)
            {
                j++;
                deliveryTime = now - ctx.ArgLong(j, "ERR Invalid IDLE option argument for XCLAIM");
            }
            else if (opt == "TIME" && moreargs > 0)
            {
                j++;
                deliveryTime = ctx.ArgLong(j, "ERR Invalid TIME option argument for XCLAIM");
            }
            else if (opt == "RETRYCOUNT" && moreargs > 0)
            {
                j++;
                retryCount = ctx.ArgLong(j, "ERR Invalid RETRYCOUNT option argument for XCLAIM");
            }
            else if (opt == "LASTID" && moreargs > 0)
            {
                j++;
                lastId = ParseId(ctx.Arg(j), 0, strict: true);
            }
            else throw new RedisException($"ERR Unrecognized XCLAIM option '{ctx.Arg(j)}'");
        }

        ctx.PreventPropagation();
        bool propagateLastId = false;
        bool changed = false;
        if (lastId > g.LastDeliveredId)
        {
            g.LastDeliveredId = lastId;
            propagateLastId = true;
            changed = true;
        }
        if (deliveryTime != -1)
        {
            if (deliveryTime < 0 || deliveryTime > now) deliveryTime = now;
        }
        else deliveryTime = now;

        if (!g.Consumers.TryGetValue(consumerName, out var consumer))
        {
            consumer = CreateConsumer(ctx, key, g, consumerName)!;
            changed = true;
        }
        consumer.SeenTimeMs = now;

        var res = new List<Reply>();
        foreach (var id in ids)
        {
            g.Pel.TryGetValue(id, out var nack);
            var entry = FindEntry(s, id);
            if (entry == null)
            {
                if (nack != null)
                {
                    ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
                    propagateLastId = false;
                    RemoveNack(g, id);
                    changed = true;
                }
                continue;
            }
            bool created = false;
            if (force && nack == null)
            {
                nack = new StreamPendingEntry { Consumer = "", DeliveryTimeMs = now, DeliveryCount = 1 };
                g.Pel[id] = nack;
                created = true;
            }
            if (nack == null) continue;
            if (!created && minIdle > 0)
            {
                long thisIdle = now - nack.DeliveryTimeMs;
                if (thisIdle < minIdle) continue;
            }
            if (nack.Consumer != consumer.Name && g.Consumers.TryGetValue(nack.Consumer, out var old))
                old.Pending.Remove(id);
            nack.DeliveryTimeMs = deliveryTime;
            if (retryCount >= 0) nack.DeliveryCount = retryCount;
            else if (!justId) nack.DeliveryCount++;
            nack.Consumer = consumer.Name;
            consumer.Pending.Add(id);
            res.Add(justId ? IdReply(id) : EntryReply(entry));
            consumer.ActiveTimeMs = now;
            ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
            propagateLastId = false;
            changed = true;
        }
        if (propagateLastId) ctx.PropagateAsList(SetIdPropagation(key, groupName, g));
        if (changed) ctx.Db.Touch(key);
        return R.Arr(res);
    }

    [RedisCommand("xautoclaim", -6, "write fast", 1, 1, 1, Group = "stream", Since = "6.2.0", Complexity = "O(1) if COUNT is small.",
        Summary = "Changes, or acquires, ownership of messages in a consumer group, as if the messages were delivered to as consumer group member.")]
    public static Reply XAutoClaim(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var groupName = ctx.Arg(2);
        var consumerName = ctx.Arg(3);
        long minIdle = ctx.ArgLong(4, "ERR Invalid min-idle-time argument for XAUTOCLAIM");
        if (minIdle < 0) minIdle = 0;
        var start = ParseIntervalId(ctx.Arg(5), 0, out bool startEx);
        if (startEx && !TryIncr(ref start)) throw new RedisException("ERR invalid start ID for the interval");
        long count = 100;
        bool justId = false;
        const long attemptsFactor = 10;
        for (int j = 6; j < ctx.Argc; j++)
        {
            int moreargs = ctx.Argc - 1 - j;
            var opt = ctx.ArgUpper(j);
            if (opt == "COUNT" && moreargs > 0)
            {
                long maxCount = long.MaxValue / Math.Max(16, attemptsFactor);
                if (!RStr.TryParseLong(ctx.Arg(j + 1), out count) || count < 1 || count > maxCount)
                    throw new RedisException("ERR COUNT must be > 0");
                j++;
            }
            else if (opt == "JUSTID") justId = true;
            else throw new RedisException(Errors.Syntax);
        }
        var s = ctx.Db.Get<RStream>(key);
        StreamGroup? g = null;
        if (s == null || !s.Groups.TryGetValue(groupName, out g)) throw NoGroup(key, groupName);

        ctx.PreventPropagation();
        bool changed = false;
        if (!g.Consumers.TryGetValue(consumerName, out var consumer))
        {
            consumer = CreateConsumer(ctx, key, g, consumerName)!;
            changed = true;
        }
        long now = ctx.NowMs;
        consumer.SeenTimeMs = now;

        long attempts = count * attemptsFactor;
        var keys = g.Pel.Keys.Where(k => k >= start).ToList();
        var claimed = new List<Reply>();
        var deletedIds = new List<StreamId>();
        int i = -1;
        while (attempts-- != 0 && count > 0 && ++i < keys.Count)
        {
            var id = keys[i];
            var nack = g.Pel[id];
            var entry = FindEntry(s, id);
            if (entry == null)
            {
                ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
                RemoveNack(g, id);
                deletedIds.Add(id);
                count--;
                changed = true;
                continue;
            }
            if (minIdle > 0 && now - nack.DeliveryTimeMs < minIdle) continue;
            if (nack.Consumer != consumer.Name && g.Consumers.TryGetValue(nack.Consumer, out var old))
                old.Pending.Remove(id);
            nack.DeliveryTimeMs = now;
            if (!justId) nack.DeliveryCount++;
            nack.Consumer = consumer.Name;
            consumer.Pending.Add(id);
            claimed.Add(justId ? IdReply(id) : EntryReply(entry));
            count--;
            consumer.ActiveTimeMs = now;
            ctx.PropagateAsList(XClaimPropagation(key, groupName, g, id, nack));
            changed = true;
        }
        i++;
        var endId = i < keys.Count ? keys[i] : default;
        if (changed) ctx.Db.Touch(key);
        return R.Arr(IdReply(endId), R.Arr(claimed), R.Arr(deletedIds.Select(IdReply)));
    }

    // ======================================================================================
    // XINFO
    // ======================================================================================

    private static (long keys, long nodes) RaxStats(CommandContext ctx, RStream s)
    {
        int node = NodeMaxEntries(ctx);
        long keys = (s.Entries.Count + node - 1) / node;
        return (keys, keys + 1);
    }

    [RedisCommand("xinfo|stream", -3, "readonly", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Returns information about a stream.")]
    public static Reply XInfoStream(CommandContext ctx)
    {
        bool full = false;
        long count = 10;
        if (ctx.Argc > 3)
        {
            if (!ctx.ArgIs(3, "FULL")) throw new RedisException(Errors.Syntax);
            if (ctx.Argc > 4)
            {
                if (ctx.Argc != 6 || !ctx.ArgIs(4, "COUNT")) throw new RedisException(Errors.Syntax);
                count = ctx.ArgLong(5);
                if (count < 0) count = 0;
            }
            full = true;
        }
        var s = ctx.Db.Get<RStream>(ctx.Arg(2)) ?? throw new RedisException(Errors.NoSuchKey);
        var (rk, rn) = RaxStats(ctx, s);
        var items = new List<(string, Reply)>
        {
            ("length", R.Int(s.Entries.Count)),
            ("radix-tree-keys", R.Int(rk)),
            ("radix-tree-nodes", R.Int(rn)),
            ("last-generated-id", IdReply(s.LastId)),
            ("max-deleted-entry-id", IdReply(s.MaxDeletedId)),
            ("entries-added", R.Int(s.EntriesAdded)),
            ("recorded-first-entry-id", IdReply(s.FirstId)),
        };
        if (!full)
        {
            items.Add(("groups", R.Int(s.Groups.Count)));
            items.Add(("first-entry", s.Entries.Count > 0 ? EntryReply(s.Entries[0]) : R.Null));
            items.Add(("last-entry", s.Entries.Count > 0 ? EntryReply(s.Entries[^1]) : R.Null));
            return R.Map(items.ToArray());
        }
        IEnumerable<T> Limit<T>(IEnumerable<T> src) => count == 0 ? src : src.Take((int)Math.Min(count, int.MaxValue));
        items.Add(("entries", EntriesReply(Limit(s.Entries))));
        var groups = new List<Reply>();
        foreach (var g in s.Groups.Values.OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            var pending = Limit(g.Pel).Select(kv => R.Arr(IdReply(kv.Key), R.Bulk(kv.Value.Consumer), R.Int(kv.Value.DeliveryTimeMs), R.Int(kv.Value.DeliveryCount)));
            var consumers = new List<Reply>();
            foreach (var c in g.Consumers.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                var cp = Limit(c.Pending).Select(id =>
                {
                    var nack = g.Pel[id];
                    return R.Arr(IdReply(id), R.Int(nack.DeliveryTimeMs), R.Int(nack.DeliveryCount));
                });
                consumers.Add(R.Map(
                    ("name", R.Bulk(c.Name)),
                    ("seen-time", R.Int(c.SeenTimeMs)),
                    ("active-time", R.Int(c.ActiveTimeMs)),
                    ("pel-count", R.Int(c.Pending.Count)),
                    ("pending", R.Arr(cp))));
            }
            groups.Add(R.Map(
                ("name", R.Bulk(g.Name)),
                ("last-delivered-id", IdReply(g.LastDeliveredId)),
                ("entries-read", EntriesReadReply(g)),
                ("lag", LagReply(s, g)),
                ("pel-count", R.Int(g.Pel.Count)),
                ("pending", R.Arr(pending)),
                ("consumers", R.Arr(consumers))));
        }
        items.Add(("groups", R.Arr(groups)));
        return R.Map(items.ToArray());
    }

    [RedisCommand("xinfo|groups", 3, "readonly", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Returns a list of the consumer groups of a stream.")]
    public static Reply XInfoGroups(CommandContext ctx)
    {
        var s = ctx.Db.Get<RStream>(ctx.Arg(2)) ?? throw new RedisException(Errors.NoSuchKey);
        return R.Arr(s.Groups.Values.OrderBy(g => g.Name, StringComparer.Ordinal).Select(g => R.Map(
            ("name", R.Bulk(g.Name)),
            ("consumers", R.Int(g.Consumers.Count)),
            ("pending", R.Int(g.Pel.Count)),
            ("last-delivered-id", IdReply(g.LastDeliveredId)),
            ("entries-read", EntriesReadReply(g)),
            ("lag", LagReply(s, g)))));
    }

    [RedisCommand("xinfo|consumers", 4, "readonly", 2, 2, 1, Group = "stream", Since = "5.0.0",
        Summary = "Returns a list of the consumers in a consumer group.")]
    public static Reply XInfoConsumers(CommandContext ctx)
    {
        var key = ctx.Arg(2);
        var groupName = ctx.Arg(3);
        var s = ctx.Db.Get<RStream>(key) ?? throw new RedisException(Errors.NoSuchKey);
        if (!s.Groups.TryGetValue(groupName, out var g))
            throw new RedisException($"NOGROUP No such consumer group '{groupName}' for key name '{key}'");
        long now = ctx.NowMs;
        return R.Arr(g.Consumers.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => R.Map(
            ("name", R.Bulk(c.Name)),
            ("pending", R.Int(c.Pending.Count)),
            ("idle", R.Int(Math.Max(0, now - c.SeenTimeMs))),
            ("inactive", R.Int(c.ActiveTimeMs == -1 ? -1 : Math.Max(0, now - c.ActiveTimeMs))))));
    }

    [RedisCommand("xinfo|help", 2, "loading stale", Group = "stream", Since = "5.0.0",
        Summary = "Returns helpful text about the different subcommands.")]
    public static Reply XInfoHelp(CommandContext ctx) => ConnectionCommands.Help("XINFO",
        "CONSUMERS <key> <groupname>",
        "    Show consumers of <groupname>.",
        "GROUPS <key>",
        "    Show the stream consumer groups.",
        "STREAM <key> [FULL [COUNT <count>]",
        "    Show information about the stream.");
}
