using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Commands;

/// <summary>List commands (t_list.c). Index 0 of <see cref="RList.Items"/> is the head (LEFT).</summary>
public static class ListCommands
{
    // ---------------- push ----------------

    private static Reply PushGeneric(CommandContext ctx, bool left, bool onlyExisting)
    {
        var key = ctx.Arg(1);
        RList list;
        if (onlyExisting)
        {
            var existing = ctx.Db.GetForWrite<RList>(key);
            if (existing == null) return R.Zero;
            list = existing;
        }
        else list = ctx.Db.GetOrCreate(key, () => new RList());
        for (int i = 2; i < ctx.Argc; i++)
        {
            if (left) list.Items.Insert(0, ctx.Arg(i));
            else list.Items.Add(ctx.Arg(i));
        }
        ctx.Notify(NotifyFlags.List, left ? "lpush" : "rpush", key);
        return R.Int(list.Items.Count);
    }

    [RedisCommand("lpush", -3, "write denyoom fast", 1, 1, 1, Group = "list", Summary = "Prepends one or more elements to a list. Creates the key if it doesn't exist.", Complexity = "O(1) for each element added")]
    public static Reply LPush(CommandContext ctx) => PushGeneric(ctx, true, false);

    [RedisCommand("rpush", -3, "write denyoom fast", 1, 1, 1, Group = "list", Summary = "Appends one or more elements to a list. Creates the key if it doesn't exist.", Complexity = "O(1) for each element added")]
    public static Reply RPush(CommandContext ctx) => PushGeneric(ctx, false, false);

    [RedisCommand("lpushx", -3, "write denyoom fast", 1, 1, 1, Group = "list", Since = "2.2.0", Summary = "Prepends one or more elements to a list only when the list exists.", Complexity = "O(1) for each element added")]
    public static Reply LPushX(CommandContext ctx) => PushGeneric(ctx, true, true);

    [RedisCommand("rpushx", -3, "write denyoom fast", 1, 1, 1, Group = "list", Since = "2.2.0", Summary = "Appends an element to a list only when the list exists.", Complexity = "O(1) for each element added")]
    public static Reply RPushX(CommandContext ctx) => PushGeneric(ctx, false, true);

    // ---------------- pop ----------------

    /// <summary>Pops up to count elements from a non-empty list, notifies and removes the key if empty.</summary>
    internal static List<string> PopElements(CommandContext ctx, string key, RList list, bool left, long count)
    {
        var res = new List<string>();
        while (count-- > 0 && list.Items.Count > 0)
        {
            int idx = left ? 0 : list.Items.Count - 1;
            res.Add(list.Items[idx]);
            list.Items.RemoveAt(idx);
        }
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.List, left ? "lpop" : "rpop", key);
        ctx.Db.RemoveIfEmpty(key);
        return res;
    }

    private static Reply PopGeneric(CommandContext ctx, bool left)
    {
        if (ctx.Argc > 3) throw new RedisException(Errors.WrongArgs(ctx.Command.Name));
        bool hasCount = ctx.Argc == 3;
        long count = 1;
        if (hasCount) count = Coll.PositiveLong(ctx, 2, Coll.PositiveErr);
        var key = ctx.Arg(1);
        var list = ctx.Db.Get<RList>(key);
        if (list == null) return hasCount ? R.NilArray : R.Nil;
        if (hasCount && count == 0) return R.EmptyArray;
        var items = PopElements(ctx, key, list, left, count);
        return hasCount ? R.BulkArr(items) : R.Bulk(items[0]);
    }

    [RedisCommand("lpop", -2, "write fast", 1, 1, 1, Group = "list", Summary = "Returns the first elements in a list after removing it. Deletes the list if the last element was popped.", Complexity = "O(N) where N is the number of elements returned")]
    public static Reply LPop(CommandContext ctx) => PopGeneric(ctx, true);

    [RedisCommand("rpop", -2, "write fast", 1, 1, 1, Group = "list", Summary = "Returns and removes the last elements of a list. Deletes the list if the last element was popped.", Complexity = "O(N) where N is the number of elements returned")]
    public static Reply RPop(CommandContext ctx) => PopGeneric(ctx, false);

    // ---------------- read ----------------

    [RedisCommand("llen", 2, "readonly fast", 1, 1, 1, Group = "list", Summary = "Returns the length of a list.")]
    public static Reply LLen(CommandContext ctx) => R.Int(ctx.Db.Get<RList>(ctx.Arg(1))?.Items.Count ?? 0);

    [RedisCommand("lrange", 4, "readonly", 1, 1, 1, Group = "list", Summary = "Returns a range of elements from a list.", Complexity = "O(S+N)")]
    public static Reply LRange(CommandContext ctx)
    {
        long start = ctx.ArgLong(2), end = ctx.ArgLong(3);
        var list = ctx.Db.Get<RList>(ctx.Arg(1));
        if (list == null || !Coll.Range(start, end, list.Items.Count, out var s, out var e)) return R.EmptyArray;
        return R.BulkArr(list.Items.GetRange(s, e - s + 1));
    }

    [RedisCommand("lindex", 3, "readonly", 1, 1, 1, Group = "list", Summary = "Returns an element from a list by its index.", Complexity = "O(N)")]
    public static Reply LIndex(CommandContext ctx)
    {
        var list = ctx.Db.Get<RList>(ctx.Arg(1));
        if (list == null) return R.Nil;
        long idx = ctx.ArgLong(2);
        if (idx < 0) idx += list.Items.Count;
        if (idx < 0 || idx >= list.Items.Count) return R.Nil;
        return R.Bulk(list.Items[(int)idx]);
    }

    [RedisCommand("lpos", -3, "readonly", 1, 1, 1, Group = "list", Since = "6.0.6", Summary = "Returns the index of matching elements in a list.", Complexity = "O(N)")]
    public static Reply LPos(CommandContext ctx)
    {
        long rank = 1, count = -1, maxlen = 0;
        for (int i = 3; i < ctx.Argc; i++)
        {
            bool more = i + 1 < ctx.Argc;
            if (ctx.ArgIs(i, "RANK") && more)
            {
                rank = Coll.RangeLong(ctx, ++i, -long.MaxValue, long.MaxValue);
                if (rank == 0)
                    throw new RedisException("ERR RANK can't be zero: use 1 to start from the first match, 2 from the second ... or use negative to start from the end of the list");
            }
            else if (ctx.ArgIs(i, "COUNT") && more)
                count = Coll.PositiveLong(ctx, ++i, "ERR COUNT can't be negative");
            else if (ctx.ArgIs(i, "MAXLEN") && more)
                maxlen = Coll.PositiveLong(ctx, ++i, "ERR MAXLEN can't be negative");
            else throw new RedisException(Errors.Syntax);
        }
        var list = ctx.Db.Get<RList>(ctx.Arg(1));
        if (list == null) return count != -1 ? R.EmptyArray : R.Nil;
        var ele = ctx.Arg(2);
        var matches = new List<Reply>();
        int n = list.Items.Count;
        long skip = Math.Abs(rank) - 1;
        long limit = count == -1 ? 1 : count == 0 ? long.MaxValue : count;
        for (int k = 0; k < n && (maxlen == 0 || k < maxlen); k++)
        {
            int idx = rank > 0 ? k : n - 1 - k;
            if (list.Items[idx] != ele) continue;
            if (skip > 0) { skip--; continue; }
            matches.Add(R.Int(idx));
            if (matches.Count >= limit) break;
        }
        if (count == -1) return matches.Count > 0 ? matches[0] : R.Nil;
        return R.Arr(matches);
    }

    // ---------------- modify ----------------

    [RedisCommand("lset", 4, "write denyoom", 1, 1, 1, Group = "list", Summary = "Sets the value of an element in a list by its index.", Complexity = "O(N)")]
    public static Reply LSet(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var list = ctx.Db.Get<RList>(key) ?? throw new RedisException(Errors.NoSuchKey);
        long idx = ctx.ArgLong(2);
        if (idx < 0) idx += list.Items.Count;
        if (idx < 0 || idx >= list.Items.Count) throw new RedisException(Errors.IndexOutOfRange);
        list.Items[(int)idx] = ctx.Arg(3);
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.List, "lset", key);
        return R.Ok;
    }

    [RedisCommand("linsert", 5, "write denyoom", 1, 1, 1, Group = "list", Since = "2.2.0", Summary = "Inserts an element before or after another element in a list.", Complexity = "O(N)")]
    public static Reply LInsert(CommandContext ctx)
    {
        bool after;
        if (ctx.ArgIs(2, "AFTER")) after = true;
        else if (ctx.ArgIs(2, "BEFORE")) after = false;
        else throw new RedisException(Errors.Syntax);
        var key = ctx.Arg(1);
        var list = ctx.Db.Get<RList>(key);
        if (list == null) return R.Zero;
        int idx = list.Items.IndexOf(ctx.Arg(3));
        if (idx < 0) return R.MinusOne;
        list.Items.Insert(after ? idx + 1 : idx, ctx.Arg(4));
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.List, "linsert", key);
        return R.Int(list.Items.Count);
    }

    [RedisCommand("lrem", 4, "write", 1, 1, 1, Group = "list", Summary = "Removes elements from a list. Deletes the list if the last element was removed.", Complexity = "O(N+M)")]
    public static Reply LRem(CommandContext ctx)
    {
        long count = ctx.ArgLong(2);
        var key = ctx.Arg(1);
        var list = ctx.Db.Get<RList>(key);
        if (list == null) return R.Zero;
        var ele = ctx.Arg(3);
        long removed = 0;
        if (count >= 0)
        {
            for (int i = 0; i < list.Items.Count && (count == 0 || removed < count);)
            {
                if (list.Items[i] == ele) { list.Items.RemoveAt(i); removed++; }
                else i++;
            }
        }
        else
        {
            for (int i = list.Items.Count - 1; i >= 0 && removed < -count; i--)
                if (list.Items[i] == ele) { list.Items.RemoveAt(i); removed++; }
        }
        if (removed > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.List, "lrem", key);
            ctx.Db.RemoveIfEmpty(key);
        }
        return R.Int(removed);
    }

    [RedisCommand("ltrim", 4, "write", 1, 1, 1, Group = "list", Summary = "Removes elements from both ends a list. Deletes the list if all elements were trimmed.", Complexity = "O(N)")]
    public static Reply LTrim(CommandContext ctx)
    {
        long start = ctx.ArgLong(2), end = ctx.ArgLong(3);
        var key = ctx.Arg(1);
        var list = ctx.Db.Get<RList>(key);
        if (list == null) return R.Ok;
        if (Coll.Range(start, end, list.Items.Count, out var s, out var e))
            list.Items = list.Items.GetRange(s, e - s + 1);
        else
            list.Items.Clear();
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.List, "ltrim", key);
        ctx.Db.RemoveIfEmpty(key);
        return R.Ok;
    }

    // ---------------- move ----------------

    private static bool ParseWhere(CommandContext ctx, int i)
    {
        if (ctx.ArgIs(i, "LEFT")) return true;
        if (ctx.ArgIs(i, "RIGHT")) return false;
        throw new RedisException(Errors.Syntax);
    }

    /// <summary>LMOVE core. Returns null when the source is missing/empty (or of another type while not strict).</summary>
    private static Reply? TryMove(CommandContext ctx, string src, string dst, bool fromLeft, bool toLeft, bool strict)
    {
        var sl = Coll.Lookup<RList>(ctx, src, strict);
        if (sl == null || sl.Items.Count == 0) return null;
        var existingDst = ctx.Db.Get<RList>(dst); // WRONGTYPE for dst even when retrying
        int idx = fromLeft ? 0 : sl.Items.Count - 1;
        var value = sl.Items[idx];
        sl.Items.RemoveAt(idx);
        ctx.Db.Touch(src);
        var dl = existingDst ?? ctx.Db.GetOrCreate(dst, () => new RList());
        if (toLeft) dl.Items.Insert(0, value); else dl.Items.Add(value);
        ctx.Db.Touch(dst);
        ctx.Notify(NotifyFlags.List, toLeft ? "lpush" : "rpush", dst);
        ctx.Notify(NotifyFlags.List, fromLeft ? "lpop" : "rpop", src);
        if (src != dst) ctx.Db.RemoveIfEmpty(src);
        return R.Bulk(value);
    }

    [RedisCommand("lmove", 5, "write denyoom", 1, 2, 1, Group = "list", Since = "6.2.0", Summary = "Returns an element after popping it from one list and pushing it to another. Deletes the list if the last element was moved.")]
    public static Reply LMove(CommandContext ctx)
    {
        bool from = ParseWhere(ctx, 3), to = ParseWhere(ctx, 4);
        return TryMove(ctx, ctx.Arg(1), ctx.Arg(2), from, to, true) ?? R.Nil;
    }

    [RedisCommand("rpoplpush", 3, "write denyoom", 1, 2, 1, Group = "list", Since = "1.2.0", Summary = "Returns the last element of a list after removing and pushing it to another list. Deletes the list if the last element was popped.")]
    public static Reply RPopLPush(CommandContext ctx) => TryMove(ctx, ctx.Arg(1), ctx.Arg(2), false, true, true) ?? R.Nil;

    private static Reply BlockingMove(CommandContext ctx, bool from, bool to, int timeoutIdx)
    {
        long timeout = ctx.ArgTimeoutSeconds(timeoutIdx);
        string src = ctx.Arg(1), dst = ctx.Arg(2);
        var r = TryMove(ctx, src, dst, from, to, !ctx.IsRetry);
        if (r != null)
        {
            ctx.PropagateAs("LMOVE", src, dst, from ? "LEFT" : "RIGHT", to ? "LEFT" : "RIGHT");
            return r;
        }
        if (!ctx.CanBlock) return R.Nil;
        return ctx.Block([src], timeout, R.NilArray);
    }

    [RedisCommand("blmove", 6, "write denyoom blocking", 1, 2, 1, Group = "list", Since = "6.2.0", Summary = "Pops an element from a list, pushes it to another list and returns it. Blocks until an element is available otherwise. Deletes the list if the last element was moved.")]
    public static Reply BLMove(CommandContext ctx)
    {
        bool from = ParseWhere(ctx, 3), to = ParseWhere(ctx, 4);
        return BlockingMove(ctx, from, to, 5);
    }

    [RedisCommand("brpoplpush", 4, "write denyoom blocking", 1, 2, 1, Group = "list", Since = "2.2.0", Summary = "Pops an element from a list, pushes it to another list and returns it. Block until an element is available otherwise. Deletes the list if the last element was popped.")]
    public static Reply BRPopLPush(CommandContext ctx) => BlockingMove(ctx, false, true, 3);

    // ---------------- blocking pop ----------------

    private static Reply BlockingPop(CommandContext ctx, bool left)
    {
        long timeout = ctx.ArgTimeoutSeconds(ctx.Argc - 1);
        var keys = new List<string>();
        for (int i = 1; i < ctx.Argc - 1; i++)
        {
            var key = ctx.Arg(i);
            keys.Add(key);
            var list = Coll.Lookup<RList>(ctx, key, !ctx.IsRetry);
            if (list == null || list.Items.Count == 0) continue;
            var v = PopElements(ctx, key, list, left, 1)[0];
            ctx.PropagateAs(left ? "LPOP" : "RPOP", key);
            return R.Arr(R.Bulk(key), R.Bulk(v));
        }
        return ctx.Block(keys, timeout, R.NilArray);
    }

    [RedisCommand("blpop", -3, "write blocking", 1, -2, 1, Group = "list", Since = "2.0.0", Summary = "Removes and returns the first element in a list. Blocks until an element is available otherwise. Deletes the list if the last element was popped.", Complexity = "O(N) where N is the number of provided keys.")]
    public static Reply BLPop(CommandContext ctx) => BlockingPop(ctx, true);

    [RedisCommand("brpop", -3, "write blocking", 1, -2, 1, Group = "list", Since = "2.0.0", Summary = "Removes and returns the last element in a list. Blocks until an element is available otherwise. Deletes the list if the last element was popped.", Complexity = "O(N) where N is the number of provided keys.")]
    public static Reply BRPop(CommandContext ctx) => BlockingPop(ctx, false);

    // ---------------- LMPOP / BLMPOP ----------------

    private static IEnumerable<int> LMPopKeys(IReadOnlyList<string> args) => Coll.NumKeys(args, 1);
    private static IEnumerable<int> BLMPopKeys(IReadOnlyList<string> args) => Coll.NumKeys(args, 2);

    private static Reply MPopGeneric(CommandContext ctx, int numkeysIdx, long timeout, bool blocking)
    {
        long numkeys = Coll.RangeLong(ctx, numkeysIdx, 1, long.MaxValue, "ERR numkeys should be greater than 0");
        long whereIdx = numkeysIdx + numkeys + 1;
        if (whereIdx >= ctx.Argc) throw new RedisException(Errors.Syntax);
        bool left = ParseWhere(ctx, (int)whereIdx);
        long count = -1;
        for (int j = (int)whereIdx + 1; j < ctx.Argc; j++)
        {
            bool more = j + 1 < ctx.Argc;
            if (count == -1 && ctx.ArgIs(j, "COUNT") && more)
                count = Coll.RangeLong(ctx, ++j, 1, long.MaxValue, "ERR count should be greater than 0");
            else throw new RedisException(Errors.Syntax);
        }
        if (count == -1) count = 1;
        var keys = new List<string>();
        for (int i = 0; i < numkeys; i++)
        {
            var key = ctx.Arg(numkeysIdx + 1 + i);
            keys.Add(key);
            var list = Coll.Lookup<RList>(ctx, key, !ctx.IsRetry);
            if (list == null || list.Items.Count == 0) continue;
            var items = PopElements(ctx, key, list, left, count);
            ctx.PropagateAs(left ? "LPOP" : "RPOP", key, items.Count.ToString());
            return R.Arr(R.Bulk(key), R.BulkArr(items));
        }
        if (!blocking) return R.NilArray;
        return ctx.Block(keys, timeout, R.NilArray);
    }

    [RedisCommand("lmpop", -4, "write", Group = "list", Since = "7.0.0", KeysMethod = nameof(LMPopKeys), Summary = "Returns multiple elements from a list after removing them. Deletes the list if the last element was popped.", Complexity = "O(N+M)")]
    public static Reply LMPop(CommandContext ctx) => MPopGeneric(ctx, 1, 0, false);

    [RedisCommand("blmpop", -5, "write blocking", Group = "list", Since = "7.0.0", KeysMethod = nameof(BLMPopKeys), Summary = "Pops the first element from one of multiple lists. Blocks until an element is available otherwise. Deletes the list if the last element was popped.", Complexity = "O(N+M)")]
    public static Reply BLMPop(CommandContext ctx)
    {
        long timeout = ctx.ArgTimeoutSeconds(1);
        return MPopGeneric(ctx, 2, timeout, true);
    }
}
