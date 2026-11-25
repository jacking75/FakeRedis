using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>Sorted set commands (t_zset.c). Simple linear algorithms over <see cref="RZSet.Sorted"/>.</summary>
public static class SortedSetCommands
{
    private const string ScoreRangeErr = "ERR min or max is not a float";
    private const string LexRangeErr = "ERR min or max not valid string range item";
    private const string NanErr = "ERR resulting score is not a number (NaN)";

    private static bool Resp3(CommandContext ctx) => ctx.Client.Protocol >= 3;

    // ---------------- ranges ----------------

    private readonly record struct ScoreRange(double Min, bool MinEx, double Max, bool MaxEx)
    {
        public bool GteMin(double s) => MinEx ? s > Min : s >= Min;
        public bool LteMax(double s) => MaxEx ? s < Max : s <= Max;
        public bool Contains(double s) => GteMin(s) && LteMax(s);
    }

    private static bool TryParseScoreBound(string s, out double v, out bool ex)
    {
        ex = s.Length > 0 && s[0] == '(';
        return RStr.TryParseDouble(ex ? s[1..] : s, out v) && !double.IsNaN(v);
    }

    private static ScoreRange ParseScoreRange(string min, string max)
    {
        if (!TryParseScoreBound(min, out var a, out var ae) || !TryParseScoreBound(max, out var b, out var be))
            throw new RedisException(ScoreRangeErr);
        return new ScoreRange(a, ae, b, be);
    }

    /// <summary>Lex bound: Kind -1 = "-", 1 = "+", 0 = value.</summary>
    private readonly record struct LexBound(int Kind, string Value, bool Ex);

    private readonly record struct LexRange(LexBound Min, LexBound Max)
    {
        public bool GteMin(string m) => Min.Kind == -1 || (Min.Kind == 0 && (Min.Ex ? string.CompareOrdinal(m, Min.Value) > 0 : string.CompareOrdinal(m, Min.Value) >= 0));
        public bool LteMax(string m) => Max.Kind == 1 || (Max.Kind == 0 && (Max.Ex ? string.CompareOrdinal(m, Max.Value) < 0 : string.CompareOrdinal(m, Max.Value) <= 0));
    }

    private static bool TryParseLexBound(string s, out LexBound b)
    {
        b = default;
        if (s == "-") { b = new LexBound(-1, "", false); return true; }
        if (s == "+") { b = new LexBound(1, "", false); return true; }
        if (s.Length == 0) return false;
        if (s[0] == '[') { b = new LexBound(0, s[1..], false); return true; }
        if (s[0] == '(') { b = new LexBound(0, s[1..], true); return true; }
        return false;
    }

    private static LexRange ParseLexRange(string min, string max)
    {
        if (!TryParseLexBound(min, out var a) || !TryParseLexBound(max, out var b)) throw new RedisException(LexRangeErr);
        return new LexRange(a, b);
    }

    private static List<ZEntry> InScoreRange(RZSet z, ScoreRange r, bool rev)
    {
        var res = z.Sorted.Where(e => r.Contains(e.Score)).ToList();
        if (rev) res.Reverse();
        return res;
    }

    /// <summary>Like Redis: start at the first element inside the range, take while still inside.</summary>
    private static List<ZEntry> InLexRange(RZSet z, LexRange r, bool rev)
    {
        var src = rev ? Enumerable.Reverse(z.Sorted) : z.Sorted;
        var res = new List<ZEntry>();
        bool started = false;
        foreach (var e in src)
        {
            bool inside = r.GteMin(e.Member) && r.LteMax(e.Member);
            if (!started)
            {
                if (!inside) continue;
                started = true;
            }
            else if (!inside) break;
            res.Add(e);
        }
        return res;
    }

    private static List<ZEntry> ByRank(RZSet z, long start, long end, bool rev)
    {
        if (!Coll.Range(start, end, z.Count, out var s, out var e)) return new List<ZEntry>();
        var src = rev ? Enumerable.Reverse(z.Sorted).ToList() : z.Sorted;
        return src.GetRange(s, e - s + 1);
    }

    /// <summary>member/score list: flat in RESP2, nested pairs in RESP3 (when scores are included).</summary>
    private static Reply EntriesReply(CommandContext ctx, IEnumerable<ZEntry> entries, bool withScores) =>
        HashCommands.PairsReply(ctx, entries.Select(e => (e.Member, R.Dbl(e.Score))), withScores);

    private static void StoreResult(CommandContext ctx, string dst, List<ZEntry> entries, string evt)
    {
        if (entries.Count == 0)
        {
            if (ctx.Db.Delete(dst)) ctx.Notify(NotifyFlags.Generic, "del", dst);
            return;
        }
        var z = new RZSet();
        foreach (var e in entries) z.Add(e.Member, e.Score);
        ctx.Db.Set(dst, z);
        ctx.Notify(NotifyFlags.ZSet, evt, dst);
    }

    // ---------------- ZADD / ZINCRBY ----------------

    private static Reply ZAddGeneric(CommandContext ctx, bool incrCmd)
    {
        var key = ctx.Arg(1);
        bool nx = false, xx = false, gt = false, lt = false, ch = false, incr = incrCmd;
        int scoreIdx = 2;
        if (!incrCmd)
        {
            while (scoreIdx < ctx.Argc)
            {
                var o = ctx.ArgUpper(scoreIdx);
                if (o == "NX") nx = true;
                else if (o == "XX") xx = true;
                else if (o == "CH") ch = true;
                else if (o == "INCR") incr = true;
                else if (o == "GT") gt = true;
                else if (o == "LT") lt = true;
                else break;
                scoreIdx++;
            }
        }
        int elements = ctx.Argc - scoreIdx;
        if (elements % 2 != 0 || elements == 0) throw new RedisException(Errors.Syntax);
        elements /= 2;
        if (nx && xx) throw new RedisException("ERR XX and NX options at the same time are not compatible");
        if ((gt && nx) || (lt && nx) || (gt && lt)) throw new RedisException("ERR GT, LT, and/or NX options at the same time are not compatible");
        if (incr && elements > 1) throw new RedisException("ERR INCR option supports a single increment-element pair");
        var scores = new double[elements];
        for (int j = 0; j < elements; j++) scores[j] = ctx.ArgDouble(scoreIdx + j * 2);

        var z = ctx.Db.Get<RZSet>(key);
        long added = 0, updated = 0, processed = 0;
        double score = 0;
        if (z == null && xx) return incr ? R.Nil : R.Zero;
        bool created = false;
        if (z == null) { z = new RZSet(); created = true; }
        try
        {
            for (int j = 0; j < elements; j++)
            {
                score = scores[j];
                var member = ctx.Arg(scoreIdx + 1 + j * 2);
                var cur = z.GetScore(member);
                if (cur != null)
                {
                    if (nx) continue;
                    if (incr)
                    {
                        score += cur.Value;
                        if (double.IsNaN(score)) throw new RedisException(NanErr);
                    }
                    if ((lt && score >= cur.Value) || (gt && score <= cur.Value)) continue;
                    processed++;
                    if (score != cur.Value)
                    {
                        z.Remove(member);
                        z.Add(member, score);
                        updated++;
                    }
                }
                else
                {
                    if (xx) continue;
                    z.Add(member, score);
                    added++;
                    processed++;
                }
            }
        }
        finally
        {
            if (added + updated > 0)
            {
                if (created) ctx.Db.GetOrCreate(key, () => z);
                else ctx.Db.Touch(key);
                ctx.Notify(NotifyFlags.ZSet, incr ? "zincr" : "zadd", key);
            }
        }
        if (incr) return processed > 0 ? R.Dbl(score) : R.Nil;
        return R.Int(ch ? added + updated : added);
    }

    [RedisCommand("zadd", -4, "write denyoom fast", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Adds one or more members to a sorted set, or updates their scores. Creates the key if it doesn't exist.", Complexity = "O(log(N)) for each item added")]
    public static Reply ZAdd(CommandContext ctx) => ZAddGeneric(ctx, false);

    [RedisCommand("zincrby", 4, "write denyoom fast", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Increments the score of a member in a sorted set.", Complexity = "O(log(N))")]
    public static Reply ZIncrBy(CommandContext ctx) => ZAddGeneric(ctx, true);

    // ---------------- simple reads ----------------

    [RedisCommand("zcard", 2, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Returns the number of members in a sorted set.")]
    public static Reply ZCard(CommandContext ctx) => R.Int(ctx.Db.Get<RZSet>(ctx.Arg(1))?.Count ?? 0);

    [RedisCommand("zscore", 3, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Returns the score of a member in a sorted set.")]
    public static Reply ZScore(CommandContext ctx)
    {
        var s = ctx.Db.Get<RZSet>(ctx.Arg(1))?.GetScore(ctx.Arg(2));
        return s == null ? R.Nil : R.Dbl(s.Value);
    }

    [RedisCommand("zmscore", -3, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "6.2.0", Summary = "Returns the score of one or more members in a sorted set.", Complexity = "O(N)")]
    public static Reply ZMScore(CommandContext ctx)
    {
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            var s = z?.GetScore(ctx.Arg(i));
            res.Add(s == null ? R.Nil : R.Dbl(s.Value));
        }
        return R.Arr(res);
    }

    [RedisCommand("zcount", 4, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", Summary = "Returns the count of members in a sorted set that have scores within a range.", Complexity = "O(log(N))")]
    public static Reply ZCount(CommandContext ctx)
    {
        var r = ParseScoreRange(ctx.Arg(2), ctx.Arg(3));
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        return R.Int(z == null ? 0 : z.Sorted.Count(e => r.Contains(e.Score)));
    }

    [RedisCommand("zlexcount", 4, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "2.8.9", Summary = "Returns the number of members in a sorted set within a lexicographical range.", Complexity = "O(log(N))")]
    public static Reply ZLexCount(CommandContext ctx)
    {
        var r = ParseLexRange(ctx.Arg(2), ctx.Arg(3));
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        return R.Int(z == null ? 0 : InLexRange(z, r, false).Count);
    }

    private static Reply ZRankGeneric(CommandContext ctx, bool rev)
    {
        if (ctx.Argc > 4) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
        bool withScore = false;
        if (ctx.Argc == 4)
        {
            if (!ctx.ArgIs(3, "WITHSCORE")) throw new RedisException(Errors.Syntax);
            withScore = true;
        }
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        int rank = z?.Rank(ctx.Arg(2)) ?? -1;
        if (rank < 0) return withScore ? R.NilArray : R.Nil;
        if (rev) rank = z!.Count - 1 - rank;
        if (!withScore) return R.Int(rank);
        return R.Arr(R.Int(rank), R.Dbl(z!.GetScore(ctx.Arg(2))!.Value));
    }

    [RedisCommand("zrank", -3, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", Summary = "Returns the index of a member in a sorted set ordered by ascending scores.", Complexity = "O(log(N))")]
    public static Reply ZRank(CommandContext ctx) => ZRankGeneric(ctx, false);

    [RedisCommand("zrevrank", -3, "readonly fast", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", Summary = "Returns the index of a member in a sorted set ordered by descending scores.", Complexity = "O(log(N))")]
    public static Reply ZRevRank(CommandContext ctx) => ZRankGeneric(ctx, true);

    // ---------------- ZRANGE family ----------------

    private enum RangeType { Auto, Rank, Score, Lex }

    private static Reply ZRangeGeneric(CommandContext ctx, int keyIdx, bool store, RangeType rangeType, bool? reverse)
    {
        string key = ctx.Arg(keyIdx);
        int minIdx = keyIdx + 1, maxIdx = keyIdx + 2;
        bool withScores = false;
        long offset = 0, limit = -1;
        bool rev = reverse ?? false;
        bool dirAuto = reverse == null;
        for (int j = keyIdx + 3; j < ctx.Argc; j++)
        {
            int left = ctx.Argc - j - 1;
            if (!store && ctx.ArgIs(j, "WITHSCORES")) withScores = true;
            else if (ctx.ArgIs(j, "LIMIT") && left >= 2)
            {
                offset = ctx.ArgLong(j + 1);
                limit = ctx.ArgLong(j + 2);
                j += 2;
            }
            else if (dirAuto && ctx.ArgIs(j, "REV")) { rev = true; dirAuto = false; }
            else if (rangeType == RangeType.Auto && ctx.ArgIs(j, "BYLEX")) rangeType = RangeType.Lex;
            else if (rangeType == RangeType.Auto && ctx.ArgIs(j, "BYSCORE")) rangeType = RangeType.Score;
            else throw new RedisException(Errors.Syntax);
        }
        if (rangeType == RangeType.Auto) rangeType = RangeType.Rank;
        if (limit != -1 && rangeType == RangeType.Rank) // Redis checks only the count (LIMIT x -1 is accepted)
            throw new RedisException("ERR syntax error, LIMIT is only supported in combination with either BYSCORE or BYLEX");
        if (withScores && rangeType == RangeType.Lex)
            throw new RedisException("ERR syntax error, WITHSCORES not supported in combination with BYLEX");
        if (rev && rangeType != RangeType.Rank) (minIdx, maxIdx) = (maxIdx, minIdx);

        long start = 0, end = 0;
        ScoreRange sr = default;
        LexRange lr = default;
        switch (rangeType)
        {
            case RangeType.Rank:
                start = ctx.ArgLong(minIdx);
                end = ctx.ArgLong(maxIdx);
                break;
            case RangeType.Score:
                sr = ParseScoreRange(ctx.Arg(minIdx), ctx.Arg(maxIdx));
                break;
            default:
                lr = ParseLexRange(ctx.Arg(minIdx), ctx.Arg(maxIdx));
                break;
        }

        var z = ctx.Db.Get<RZSet>(key);
        List<ZEntry> result;
        if (z == null) result = new List<ZEntry>();
        else
        {
            result = rangeType switch
            {
                RangeType.Rank => ByRank(z, start, end, rev),
                RangeType.Score => InScoreRange(z, sr, rev),
                _ => InLexRange(z, lr, rev),
            };
            if (rangeType != RangeType.Rank)
            {
                if (offset < 0) result.Clear();
                else
                {
                    result = result.Skip((int)Math.Min(offset, int.MaxValue)).ToList();
                    if (limit >= 0) result = result.Take((int)Math.Min(limit, int.MaxValue)).ToList();
                }
            }
        }

        if (store)
        {
            StoreResult(ctx, ctx.Arg(1), result, "zrangestore");
            return R.Int(result.Count);
        }
        return EntriesReply(ctx, result, withScores);
    }

    [RedisCommand("zrange", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Returns members in a sorted set within a range of indexes.", Complexity = "O(log(N)+M)")]
    public static Reply ZRange(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Auto, null);

    [RedisCommand("zrangestore", -5, "write denyoom", 1, 2, 1, Group = "sorted-set", Since = "6.2.0", Summary = "Stores a range of members from sorted set in a key.", Complexity = "O(log(N)+M)")]
    public static Reply ZRangeStore(CommandContext ctx) => ZRangeGeneric(ctx, 2, true, RangeType.Auto, null);

    [RedisCommand("zrevrange", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Returns members in a sorted set within a range of indexes in reverse order.", Complexity = "O(log(N)+M)")]
    public static Reply ZRevRange(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Rank, true);

    [RedisCommand("zrangebyscore", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "1.0.5", Summary = "Returns members in a sorted set within a range of scores.", Complexity = "O(log(N)+M)")]
    public static Reply ZRangeByScore(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Score, false);

    [RedisCommand("zrevrangebyscore", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "2.2.0", Summary = "Returns members in a sorted set within a range of scores in reverse order.", Complexity = "O(log(N)+M)")]
    public static Reply ZRevRangeByScore(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Score, true);

    [RedisCommand("zrangebylex", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "2.8.9", Summary = "Returns members in a sorted set within a lexicographical range.", Complexity = "O(log(N)+M)")]
    public static Reply ZRangeByLex(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Lex, false);

    [RedisCommand("zrevrangebylex", -4, "readonly", 1, 1, 1, Group = "sorted-set", Since = "2.8.9", Summary = "Returns members in a sorted set within a lexicographical range in reverse order.", Complexity = "O(log(N)+M)")]
    public static Reply ZRevRangeByLex(CommandContext ctx) => ZRangeGeneric(ctx, 1, false, RangeType.Lex, true);

    // ---------------- removal ----------------

    [RedisCommand("zrem", -3, "write fast", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Removes one or more members from a sorted set. Deletes the sorted set if all members were removed.", Complexity = "O(M*log(N))")]
    public static Reply ZRem(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var z = ctx.Db.Get<RZSet>(key);
        if (z == null) return R.Zero;
        long n = 0;
        for (int i = 2; i < ctx.Argc; i++) if (z.Remove(ctx.Arg(i))) n++;
        if (n > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.ZSet, "zrem", key);
            ctx.Db.RemoveIfEmpty(key);
        }
        return R.Int(n);
    }

    private static Reply ZRemRangeGeneric(CommandContext ctx, RangeType type)
    {
        var key = ctx.Arg(1);
        long start = 0, end = 0;
        ScoreRange sr = default;
        LexRange lr = default;
        string evt;
        switch (type)
        {
            case RangeType.Rank: start = ctx.ArgLong(2); end = ctx.ArgLong(3); evt = "zremrangebyrank"; break;
            case RangeType.Score: sr = ParseScoreRange(ctx.Arg(2), ctx.Arg(3)); evt = "zremrangebyscore"; break;
            default: lr = ParseLexRange(ctx.Arg(2), ctx.Arg(3)); evt = "zremrangebylex"; break;
        }
        var z = ctx.Db.Get<RZSet>(key);
        if (z == null) return R.Zero;
        var victims = type switch
        {
            RangeType.Rank => ByRank(z, start, end, false),
            RangeType.Score => InScoreRange(z, sr, false),
            _ => InLexRange(z, lr, false),
        };
        foreach (var e in victims) z.Remove(e.Member);
        if (victims.Count > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.ZSet, evt, key);
            ctx.Db.RemoveIfEmpty(key);
        }
        return R.Int(victims.Count);
    }

    [RedisCommand("zremrangebyrank", 4, "write", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", Summary = "Removes members in a sorted set within a range of indexes. Deletes the sorted set if all members were removed.", Complexity = "O(log(N)+M)")]
    public static Reply ZRemRangeByRank(CommandContext ctx) => ZRemRangeGeneric(ctx, RangeType.Rank);

    [RedisCommand("zremrangebyscore", 4, "write", 1, 1, 1, Group = "sorted-set", Since = "1.2.0", Summary = "Removes members in a sorted set within a range of scores. Deletes the sorted set if all members were removed.", Complexity = "O(log(N)+M)")]
    public static Reply ZRemRangeByScore(CommandContext ctx) => ZRemRangeGeneric(ctx, RangeType.Score);

    [RedisCommand("zremrangebylex", 4, "write", 1, 1, 1, Group = "sorted-set", Since = "2.8.9", Summary = "Removes members in a sorted set within a lexicographical range. Deletes the sorted set if all members were removed.", Complexity = "O(log(N)+M)")]
    public static Reply ZRemRangeByLex(CommandContext ctx) => ZRemRangeGeneric(ctx, RangeType.Lex);

    // ---------------- pop ----------------

    /// <summary>Pops up to count entries from a non-empty zset; notifies and deletes the key if emptied.</summary>
    private static List<ZEntry> PopEntries(CommandContext ctx, string key, RZSet z, bool max, long count)
    {
        var res = new List<ZEntry>();
        while (count-- > 0 && z.Count > 0)
        {
            var e = max ? z.Sorted[^1] : z.Sorted[0];
            z.Remove(e.Member);
            res.Add(e);
        }
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.ZSet, max ? "zpopmax" : "zpopmin", key);
        ctx.Db.RemoveIfEmpty(key);
        return res;
    }

    private static Reply ZPopGeneric(CommandContext ctx, bool max)
    {
        if (ctx.Argc > 3) throw new RedisException(Errors.Syntax);
        long count = -1;
        if (ctx.Argc == 3) count = Coll.PositiveLong(ctx, 2);
        if (count == 0) return R.EmptyArray;
        var key = ctx.Arg(1);
        var z = ctx.Db.Get<RZSet>(key);
        if (z == null) return R.EmptyArray;
        var popped = PopEntries(ctx, key, z, max, count == -1 ? 1 : count);
        if (Resp3(ctx) && count != -1) return EntriesReply(ctx, popped, true);
        var flat = new List<Reply>();
        foreach (var e in popped) { flat.Add(R.Bulk(e.Member)); flat.Add(R.Dbl(e.Score)); }
        return R.Arr(flat);
    }

    [RedisCommand("zpopmin", -2, "write fast", 1, 1, 1, Group = "sorted-set", Since = "5.0.0", Summary = "Returns the lowest-scoring members from a sorted set after removing them. Deletes the sorted set if the last member was popped.", Complexity = "O(log(N)*M)")]
    public static Reply ZPopMin(CommandContext ctx) => ZPopGeneric(ctx, false);

    [RedisCommand("zpopmax", -2, "write fast", 1, 1, 1, Group = "sorted-set", Since = "5.0.0", Summary = "Returns the highest-scoring members from a sorted set after removing them. Deletes the sorted set if the last member was popped.", Complexity = "O(log(N)*M)")]
    public static Reply ZPopMax(CommandContext ctx) => ZPopGeneric(ctx, true);

    private static Reply BZPopGeneric(CommandContext ctx, bool max)
    {
        long timeout = ctx.ArgTimeoutSeconds(ctx.Argc - 1);
        var keys = new List<string>();
        for (int i = 1; i < ctx.Argc - 1; i++)
        {
            var key = ctx.Arg(i);
            keys.Add(key);
            var z = Coll.Lookup<RZSet>(ctx, key, !ctx.IsRetry);
            if (z == null || z.Count == 0) continue;
            var e = PopEntries(ctx, key, z, max, 1)[0];
            ctx.PropagateAs(max ? "ZPOPMAX" : "ZPOPMIN", key);
            return R.Arr(R.Bulk(key), R.Bulk(e.Member), R.Dbl(e.Score));
        }
        return ctx.Block(keys, timeout, R.NilArray);
    }

    [RedisCommand("bzpopmin", -3, "write blocking fast", 1, -2, 1, Group = "sorted-set", Since = "5.0.0", Summary = "Removes and returns the member with the lowest score from one or more sorted sets. Blocks until a member is available otherwise. Deletes the sorted set if the last element was popped.", Complexity = "O(log(N))")]
    public static Reply BZPopMin(CommandContext ctx) => BZPopGeneric(ctx, false);

    [RedisCommand("bzpopmax", -3, "write blocking fast", 1, -2, 1, Group = "sorted-set", Since = "5.0.0", Summary = "Removes and returns the member with the highest score from one or more sorted sets. Blocks until a member available otherwise.  Deletes the sorted set if the last element was popped.", Complexity = "O(log(N))")]
    public static Reply BZPopMax(CommandContext ctx) => BZPopGeneric(ctx, true);

    private static IEnumerable<int> ZMPopKeys(IReadOnlyList<string> args) => Coll.NumKeys(args, 1);
    private static IEnumerable<int> BZMPopKeys(IReadOnlyList<string> args) => Coll.NumKeys(args, 2);

    private static Reply ZMPopGeneric(CommandContext ctx, int numkeysIdx, long timeout, bool blocking)
    {
        long numkeys = Coll.RangeLong(ctx, numkeysIdx, 1, long.MaxValue, "ERR numkeys should be greater than 0");
        long whereIdx = numkeysIdx + numkeys + 1;
        if (whereIdx >= ctx.Argc) throw new RedisException(Errors.Syntax);
        bool max;
        if (ctx.ArgIs((int)whereIdx, "MIN")) max = false;
        else if (ctx.ArgIs((int)whereIdx, "MAX")) max = true;
        else throw new RedisException(Errors.Syntax);
        long count = -1;
        for (int j = (int)whereIdx + 1; j < ctx.Argc; j++)
        {
            if (count == -1 && ctx.ArgIs(j, "COUNT") && j + 1 < ctx.Argc)
                count = Coll.RangeLong(ctx, ++j, 1, long.MaxValue, "ERR count should be greater than 0");
            else throw new RedisException(Errors.Syntax);
        }
        if (count == -1) count = 1;
        var keys = new List<string>();
        for (int i = 0; i < numkeys; i++)
        {
            var key = ctx.Arg(numkeysIdx + 1 + i);
            keys.Add(key);
            var z = Coll.Lookup<RZSet>(ctx, key, !ctx.IsRetry);
            if (z == null || z.Count == 0) continue;
            var popped = PopEntries(ctx, key, z, max, count);
            ctx.PropagateAs(max ? "ZPOPMAX" : "ZPOPMIN", key, popped.Count.ToString());
            var pairs = popped.Select(e => R.Arr(R.Bulk(e.Member), R.Dbl(e.Score)));
            return R.Arr(R.Bulk(key), R.Arr(pairs));
        }
        if (!blocking) return R.NilArray;
        return ctx.Block(keys, timeout, R.NilArray);
    }

    [RedisCommand("zmpop", -4, "write", Group = "sorted-set", Since = "7.0.0", KeysMethod = nameof(ZMPopKeys), Summary = "Returns the highest- or lowest-scoring members from one or more sorted sets after removing them. Deletes the sorted set if the last member was popped.", Complexity = "O(K) + O(M*log(N))")]
    public static Reply ZMPop(CommandContext ctx) => ZMPopGeneric(ctx, 1, 0, false);

    [RedisCommand("bzmpop", -5, "write blocking", Group = "sorted-set", Since = "7.0.0", KeysMethod = nameof(BZMPopKeys), Summary = "Removes and returns a member by score from one or more sorted sets. Blocks until a member is available otherwise. Deletes the sorted set if the last element was popped.", Complexity = "O(K) + O(M*log(N))")]
    public static Reply BZMPop(CommandContext ctx)
    {
        long timeout = ctx.ArgTimeoutSeconds(1);
        return ZMPopGeneric(ctx, 2, timeout, true);
    }

    // ---------------- random ----------------

    [RedisCommand("zrandmember", -2, "readonly", 1, 1, 1, Group = "sorted-set", Since = "6.2.0", Summary = "Returns one or more random members from a sorted set.", Complexity = "O(N) where N is the number of members returned")]
    public static Reply ZRandMember(CommandContext ctx)
    {
        if (ctx.Argc == 2)
        {
            var z1 = ctx.Db.Get<RZSet>(ctx.Arg(1));
            if (z1 == null) return R.Nil;
            return R.Bulk(z1.Sorted[Random.Shared.Next(z1.Count)].Member);
        }
        long count = Coll.RangeLong(ctx, 2, -long.MaxValue, long.MaxValue);
        bool withScores = false;
        if (ctx.Argc > 4 || (ctx.Argc == 4 && !ctx.ArgIs(3, "WITHSCORES"))) throw new RedisException(Errors.Syntax);
        if (ctx.Argc == 4)
        {
            withScores = true;
            if (count < -long.MaxValue / 2 || count > long.MaxValue / 2) throw new RedisException("ERR value is out of range");
        }
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        if (z == null || count == 0) return R.EmptyArray;
        var picked = new List<ZEntry>();
        if (count < 0)
            for (long i = 0; i < -count; i++) picked.Add(z.Sorted[Random.Shared.Next(z.Count)]);
        else
            picked.AddRange(Coll.RandomDistinct(z.Count, (int)Math.Min(count, z.Count)).Select(i => z.Sorted[i]));
        return EntriesReply(ctx, picked, withScores);
    }

    // ---------------- union / inter / diff ----------------

    private enum SetOp { Union, Inter, Diff }
    private enum Aggregate { Sum, Min, Max }

    private static IEnumerable<int> NumKeysAt1(IReadOnlyList<string> args) => Coll.NumKeys(args, 1);

    private static IEnumerable<int> NumKeysAt2WithDst(IReadOnlyList<string> args)
    {
        yield return 1;
        foreach (var i in Coll.NumKeys(args, 2)) yield return i;
    }

    private static double Agg(Aggregate a, double target, double v) => a switch
    {
        Aggregate.Sum => double.IsNaN(target + v) ? 0 : target + v,
        Aggregate.Min => Math.Min(target, v),
        _ => Math.Max(target, v),
    };

    private static Reply ZSetOpGeneric(CommandContext ctx, string? dst, int numkeysIdx, SetOp op, bool cardinalityOnly)
    {
        long setnum = ctx.ArgLong(numkeysIdx);
        if (setnum < 1) throw new RedisException($"ERR at least 1 input key is needed for '{ctx.Command.Name}' command");
        if (setnum > ctx.Argc - (numkeysIdx + 1)) throw new RedisException(Errors.Syntax);

        // sources: dictionary member -> score (sets have score 1)
        var sources = new List<List<ZEntry>?>();
        int j = numkeysIdx + 1;
        for (int i = 0; i < setnum; i++, j++)
        {
            var o = ctx.Db.Lookup(ctx.Arg(j));
            if (o == null) { sources.Add(null); continue; }
            if (o is RZSet zs) sources.Add(new List<ZEntry>(zs.Sorted));
            else if (o is RSet ss) sources.Add(ss.Members.Select(m => new ZEntry(m, 1.0)).ToList());
            else throw new RedisException(Errors.WrongType);
        }

        var weights = Enumerable.Repeat(1.0, (int)setnum).ToArray();
        var aggregate = Aggregate.Sum;
        bool withScores = false;
        long limit = 0;
        int remaining = ctx.Argc - j;
        while (remaining > 0)
        {
            if (op != SetOp.Diff && !cardinalityOnly && remaining >= setnum + 1 && ctx.ArgIs(j, "WEIGHTS"))
            {
                j++; remaining--;
                for (int i = 0; i < setnum; i++, j++, remaining--)
                    weights[i] = ctx.ArgDouble(j, "ERR weight value is not a float");
            }
            else if (op != SetOp.Diff && !cardinalityOnly && remaining >= 2 && ctx.ArgIs(j, "AGGREGATE"))
            {
                j++; remaining--;
                aggregate = ctx.ArgUpper(j) switch
                {
                    "SUM" => Aggregate.Sum,
                    "MIN" => Aggregate.Min,
                    "MAX" => Aggregate.Max,
                    _ => throw new RedisException(Errors.Syntax),
                };
                j++; remaining--;
            }
            else if (remaining >= 1 && dst == null && !cardinalityOnly && ctx.ArgIs(j, "WITHSCORES"))
            {
                j++; remaining--;
                withScores = true;
            }
            else if (cardinalityOnly && remaining >= 2 && ctx.ArgIs(j, "LIMIT"))
            {
                j++; remaining--;
                limit = Coll.PositiveLong(ctx, j, "ERR LIMIT can't be negative");
                j++; remaining--;
            }
            else throw new RedisException(Errors.Syntax);
        }

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        static double Weighted(double w, double s) { var v = w * s; return double.IsNaN(v) ? 0 : v; }
        switch (op)
        {
            case SetOp.Union:
                for (int i = 0; i < setnum; i++)
                {
                    if (sources[i] == null) continue;
                    foreach (var e in sources[i]!)
                    {
                        var v = Weighted(weights[i], e.Score);
                        scores[e.Member] = scores.TryGetValue(e.Member, out var cur) ? Agg(aggregate, cur, v) : v;
                    }
                }
                break;
            case SetOp.Inter:
                if (sources.Any(s => s == null)) break;
                var lookups = sources.Select(s => s!.ToDictionary(e => e.Member, e => e.Score, StringComparer.Ordinal)).ToList();
                foreach (var e in sources[0]!)
                {
                    if (!lookups.All(l => l.ContainsKey(e.Member))) continue;
                    double v = Weighted(weights[0], e.Score);
                    for (int i = 1; i < setnum; i++) v = Agg(aggregate, v, Weighted(weights[i], lookups[i][e.Member]));
                    scores[e.Member] = v;
                }
                break;
            default:
                if (sources[0] == null) break;
                var others = new HashSet<string>(sources.Skip(1).Where(s => s != null).SelectMany(s => s!.Select(e => e.Member)), StringComparer.Ordinal);
                foreach (var e in sources[0]!)
                    if (!others.Contains(e.Member)) scores[e.Member] = e.Score;
                break;
        }

        if (cardinalityOnly)
        {
            long n = scores.Count;
            if (limit > 0 && n > limit) n = limit;
            return R.Int(n);
        }
        var result = scores.Select(kv => new ZEntry(kv.Key, kv.Value)).ToList();
        result.Sort(RZSet.Compare);
        if (dst != null)
        {
            string evt = op switch { SetOp.Union => "zunionstore", SetOp.Inter => "zinterstore", _ => "zdiffstore" };
            StoreResult(ctx, dst, result, evt);
            return R.Int(result.Count);
        }
        return EntriesReply(ctx, result, withScores);
    }

    [RedisCommand("zunion", -3, "readonly", Group = "sorted-set", Since = "6.2.0", KeysMethod = nameof(NumKeysAt1), Summary = "Returns the union of multiple sorted sets.", Complexity = "O(N)+O(M*log(M))")]
    public static Reply ZUnion(CommandContext ctx) => ZSetOpGeneric(ctx, null, 1, SetOp.Union, false);

    [RedisCommand("zinter", -3, "readonly", Group = "sorted-set", Since = "6.2.0", KeysMethod = nameof(NumKeysAt1), Summary = "Returns the intersect of multiple sorted sets.", Complexity = "O(N*K)+O(M*log(M))")]
    public static Reply ZInter(CommandContext ctx) => ZSetOpGeneric(ctx, null, 1, SetOp.Inter, false);

    [RedisCommand("zdiff", -3, "readonly", Group = "sorted-set", Since = "6.2.0", KeysMethod = nameof(NumKeysAt1), Summary = "Returns the difference between multiple sorted sets.", Complexity = "O(L + (N-K)log(N))")]
    public static Reply ZDiff(CommandContext ctx) => ZSetOpGeneric(ctx, null, 1, SetOp.Diff, false);

    [RedisCommand("zintercard", -3, "readonly", Group = "sorted-set", Since = "7.0.0", KeysMethod = nameof(NumKeysAt1), Summary = "Returns the number of members of the intersect of multiple sorted sets.", Complexity = "O(N*K)")]
    public static Reply ZInterCard(CommandContext ctx) => ZSetOpGeneric(ctx, null, 1, SetOp.Inter, true);

    [RedisCommand("zunionstore", -4, "write denyoom", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", KeysMethod = nameof(NumKeysAt2WithDst), Summary = "Stores the union of multiple sorted sets in a key.", Complexity = "O(N)+O(M log(M))")]
    public static Reply ZUnionStore(CommandContext ctx) => ZSetOpGeneric(ctx, ctx.Arg(1), 2, SetOp.Union, false);

    [RedisCommand("zinterstore", -4, "write denyoom", 1, 1, 1, Group = "sorted-set", Since = "2.0.0", KeysMethod = nameof(NumKeysAt2WithDst), Summary = "Stores the intersect of multiple sorted sets in a key.", Complexity = "O(N*K)+O(M*log(M))")]
    public static Reply ZInterStore(CommandContext ctx) => ZSetOpGeneric(ctx, ctx.Arg(1), 2, SetOp.Inter, false);

    [RedisCommand("zdiffstore", -4, "write denyoom", 1, 1, 1, Group = "sorted-set", Since = "6.2.0", KeysMethod = nameof(NumKeysAt2WithDst), Summary = "Stores the difference of multiple sorted sets in a key.", Complexity = "O(L + (N-K)log(N))")]
    public static Reply ZDiffStore(CommandContext ctx) => ZSetOpGeneric(ctx, ctx.Arg(1), 2, SetOp.Diff, false);

    // ---------------- scan ----------------

    [RedisCommand("zscan", -3, "readonly", 1, 1, 1, Group = "sorted-set", Since = "2.8.0", Summary = "Iterates over members and scores of a sorted set.", Complexity = "O(1) for every call. O(N) for a complete iteration.")]
    public static Reply ZScan(CommandContext ctx) =>
        Coll.Scan(ctx, () => ctx.Db.Get<RZSet>(ctx.Arg(1)), o => ((RZSet)o).Sorted.Select(e => (e.Member, (string?)RStr.FormatDouble(e.Score))).ToList());
}
