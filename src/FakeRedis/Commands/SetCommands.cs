using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>Set commands (t_set.c).</summary>
public static class SetCommands
{
    private static readonly Reply EmptySet = R.Set(Array.Empty<Reply>());

    [RedisCommand("sadd", -3, "write denyoom fast", 1, 1, 1, Group = "set", Summary = "Adds one or more members to a set. Creates the key if it doesn't exist.", Complexity = "O(1) for each element added")]
    public static Reply SAdd(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var set = ctx.Db.GetOrCreate(key, () => new RSet());
        long added = 0;
        for (int i = 2; i < ctx.Argc; i++) if (set.Members.Add(ctx.Arg(i))) added++;
        if (added > 0) ctx.Notify(NotifyFlags.Set, "sadd", key);
        return R.Int(added);
    }

    [RedisCommand("srem", -3, "write fast", 1, 1, 1, Group = "set", Summary = "Removes one or more members from a set. Deletes the set if the last member was removed.", Complexity = "O(N)")]
    public static Reply SRem(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var set = ctx.Db.Get<RSet>(key);
        if (set == null) return R.Zero;
        long removed = 0;
        for (int i = 2; i < ctx.Argc; i++) if (set.Members.Remove(ctx.Arg(i))) removed++;
        if (removed > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Set, "srem", key);
            ctx.Db.RemoveIfEmpty(key);
        }
        return R.Int(removed);
    }

    [RedisCommand("smembers", 2, "readonly", 1, 1, 1, Group = "set", Summary = "Returns all members of a set.", Complexity = "O(N)")]
    public static Reply SMembers(CommandContext ctx)
    {
        var set = ctx.Db.Get<RSet>(ctx.Arg(1));
        return set == null ? EmptySet : R.BulkSet(set.InOrder());
    }

    [RedisCommand("sismember", 3, "readonly fast", 1, 1, 1, Group = "set", Summary = "Determines whether a member belongs to a set.")]
    public static Reply SIsMember(CommandContext ctx) => R.Int(ctx.Db.Get<RSet>(ctx.Arg(1))?.Members.Contains(ctx.Arg(2)) ?? false);

    [RedisCommand("smismember", -3, "readonly fast", 1, 1, 1, Group = "set", Since = "6.2.0", Summary = "Determines whether multiple members belong to a set.", Complexity = "O(N)")]
    public static Reply SMIsMember(CommandContext ctx)
    {
        var set = ctx.Db.Get<RSet>(ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++) res.Add(R.Int(set?.Members.Contains(ctx.Arg(i)) ?? false));
        return R.Arr(res);
    }

    [RedisCommand("scard", 2, "readonly fast", 1, 1, 1, Group = "set", Summary = "Returns the number of members in a set.")]
    public static Reply SCard(CommandContext ctx) => R.Int(ctx.Db.Get<RSet>(ctx.Arg(1))?.Members.Count ?? 0);

    [RedisCommand("spop", -2, "write fast", 1, 1, 1, Group = "set", Summary = "Returns one or more random members from a set after removing them. Deletes the set if the last member was popped.", Complexity = "Without the count argument O(1), otherwise O(N) where N is the value of the passed count.")]
    public static Reply SPop(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        if (ctx.Argc > 3) throw new RedisException(Errors.Syntax);
        if (ctx.Argc == 3)
        {
            long count = Coll.PositiveLong(ctx, 2);
            var s = ctx.Db.Get<RSet>(key);
            if (s == null || count == 0) return EmptySet;
            var members = s.Members.ToList();
            ctx.PreventPropagation();
            if (count >= members.Count)
            {
                ctx.Db.Delete(key);
                ctx.Notify(NotifyFlags.Set, "spop", key);
                ctx.Notify(NotifyFlags.Generic, "del", key);
                ctx.PropagateAs("DEL", key);
                return R.BulkSet(members);
            }
            var popped = Coll.RandomDistinct(members.Count, (int)count).Select(i => members[i]).ToList();
            foreach (var m in popped) s.Members.Remove(m);
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.Set, "spop", key);
            ctx.PropagateAsList(["SREM", key, .. popped]);
            return R.BulkSet(popped);
        }
        var set = ctx.Db.Get<RSet>(key);
        if (set == null) return R.Nil;
        var member = set.Members.ElementAt(Random.Shared.Next(set.Members.Count));
        set.Members.Remove(member);
        ctx.Db.Touch(key);
        ctx.Notify(NotifyFlags.Set, "spop", key);
        ctx.PropagateAs("SREM", key, member);
        ctx.Db.RemoveIfEmpty(key);
        return R.Bulk(member);
    }

    [RedisCommand("srandmember", -2, "readonly", 1, 1, 1, Group = "set", Summary = "Get one or multiple random members from a set", Complexity = "Without the count argument O(1), otherwise O(N) where N is the absolute value of the passed count.")]
    public static Reply SRandMember(CommandContext ctx)
    {
        if (ctx.Argc > 3) throw new RedisException(Errors.Syntax);
        if (ctx.Argc == 3)
        {
            long count = Coll.RangeLong(ctx, 2, -long.MaxValue, long.MaxValue);
            var s = ctx.Db.Get<RSet>(ctx.Arg(1));
            if (s == null || count == 0) return R.EmptyArray;
            var members = s.Members.ToList();
            var res = new List<string>();
            if (count < 0)
                for (long i = 0; i < -count; i++) res.Add(members[Random.Shared.Next(members.Count)]);
            else
                res.AddRange(Coll.RandomDistinct(members.Count, (int)Math.Min(count, members.Count)).Select(i => members[i]));
            return R.BulkArr(res);
        }
        var set = ctx.Db.Get<RSet>(ctx.Arg(1));
        if (set == null) return R.Nil;
        return R.Bulk(set.Members.ElementAt(Random.Shared.Next(set.Members.Count)));
    }

    [RedisCommand("smove", 4, "write fast", 1, 2, 1, Group = "set", Summary = "Moves a member from one set to another.")]
    public static Reply SMove(CommandContext ctx)
    {
        string src = ctx.Arg(1), dst = ctx.Arg(2), member = ctx.Arg(3);
        var so = ctx.Db.Lookup(src);
        var dobj = ctx.Db.Lookup(dst);
        if (so == null) return R.Zero;
        if (so is not RSet s || (dobj != null && dobj is not RSet)) throw new RedisException(Errors.WrongType);
        var d = dobj as RSet;
        if (src == dst) return R.Int(s.Members.Contains(member));
        if (!s.Members.Remove(member)) return R.Zero;
        ctx.Db.Touch(src);
        ctx.Notify(NotifyFlags.Set, "srem", src);
        ctx.Db.RemoveIfEmpty(src);
        d ??= ctx.Db.GetOrCreate(dst, () => new RSet());
        if (d.Members.Add(member))
        {
            ctx.Db.Touch(dst);
            ctx.Notify(NotifyFlags.Set, "sadd", dst);
        }
        return R.One;
    }

    // ---------------- algebra ----------------

    /// <summary>Loads all sets (type-checking every key). Missing keys become null.</summary>
    private static List<RSet?> LoadSets(CommandContext ctx, int first, int last)
    {
        var res = new List<RSet?>();
        for (int i = first; i <= last; i++) res.Add(ctx.Db.Get<RSet>(ctx.Arg(i)));
        return res;
    }

    private enum Op { Inter, Union, Diff }

    private static List<string> Compute(List<RSet?> sets, Op op)
    {
        switch (op)
        {
            case Op.Inter:
                if (sets.Any(s => s == null)) return new List<string>();
                var smallest = sets.OrderBy(s => s!.Members.Count).First()!;
                return smallest.InOrder().Where(m => sets.All(s => s!.Members.Contains(m))).ToList();
            case Op.Union:
                var u = new HashSet<string>(StringComparer.Ordinal);
                var order = new List<string>();
                foreach (var s in sets)
                    if (s != null) foreach (var m in s.Members) if (u.Add(m)) order.Add(m);
                return RSet.SortIfIntset(order); // Redis builds the result in a set that starts as an intset
            default:
                if (sets[0] == null) return new List<string>();
                return RSet.SortIfIntset(sets[0]!.Members.Where(m => !sets.Skip(1).Any(s => s != null && s.Members.Contains(m))).ToList());
        }
    }

    private static Reply AlgebraGeneric(CommandContext ctx, Op op, bool store)
    {
        int first = store ? 2 : 1;
        var result = Compute(LoadSets(ctx, first, ctx.Argc - 1), op);
        if (!store) return R.BulkSet(result);
        var dst = ctx.Arg(1);
        string evt = op switch { Op.Inter => "sinterstore", Op.Union => "sunionstore", _ => "sdiffstore" };
        if (result.Count == 0)
        {
            if (ctx.Db.Delete(dst)) ctx.Notify(NotifyFlags.Generic, "del", dst);
            return R.Zero;
        }
        var set = new RSet();
        foreach (var m in result) set.Members.Add(m);
        ctx.Db.Set(dst, set);
        ctx.Notify(NotifyFlags.Set, evt, dst);
        return R.Int(result.Count);
    }

    [RedisCommand("sinter", -2, "readonly", 1, -1, 1, Group = "set", Summary = "Returns the intersect of multiple sets.", Complexity = "O(N*M) worst case where N is the cardinality of the smallest set and M is the number of sets.")]
    public static Reply SInter(CommandContext ctx) => AlgebraGeneric(ctx, Op.Inter, false);

    [RedisCommand("sinterstore", -3, "write denyoom", 1, -1, 1, Group = "set", Summary = "Stores the intersect of multiple sets in a key.", Complexity = "O(N*M) worst case where N is the cardinality of the smallest set and M is the number of sets.")]
    public static Reply SInterStore(CommandContext ctx) => AlgebraGeneric(ctx, Op.Inter, true);

    [RedisCommand("sunion", -2, "readonly", 1, -1, 1, Group = "set", Summary = "Returns the union of multiple sets.", Complexity = "O(N) where N is the total number of elements in all given sets.")]
    public static Reply SUnion(CommandContext ctx) => AlgebraGeneric(ctx, Op.Union, false);

    [RedisCommand("sunionstore", -3, "write denyoom", 1, -1, 1, Group = "set", Summary = "Stores the union of multiple sets in a key.", Complexity = "O(N) where N is the total number of elements in all given sets.")]
    public static Reply SUnionStore(CommandContext ctx) => AlgebraGeneric(ctx, Op.Union, true);

    [RedisCommand("sdiff", -2, "readonly", 1, -1, 1, Group = "set", Summary = "Returns the difference of multiple sets.", Complexity = "O(N) where N is the total number of elements in all given sets.")]
    public static Reply SDiff(CommandContext ctx) => AlgebraGeneric(ctx, Op.Diff, false);

    [RedisCommand("sdiffstore", -3, "write denyoom", 1, -1, 1, Group = "set", Summary = "Stores the difference of multiple sets in a key.", Complexity = "O(N) where N is the total number of elements in all given sets.")]
    public static Reply SDiffStore(CommandContext ctx) => AlgebraGeneric(ctx, Op.Diff, true);

    private static IEnumerable<int> SInterCardKeys(IReadOnlyList<string> args) => Coll.NumKeys(args, 1);

    [RedisCommand("sintercard", -3, "readonly", Group = "set", Since = "7.0.0", KeysMethod = nameof(SInterCardKeys), Summary = "Returns the number of members of the intersect of multiple sets.", Complexity = "O(N*M) worst case where N is the cardinality of the smallest set and M is the number of sets.")]
    public static Reply SInterCard(CommandContext ctx)
    {
        long numkeys = Coll.RangeLong(ctx, 1, 1, long.MaxValue, "ERR numkeys should be greater than 0");
        if (numkeys > ctx.Argc - 2) throw new RedisException("ERR Number of keys can't be greater than number of args");
        long limit = 0;
        for (int j = 2 + (int)numkeys; j < ctx.Argc; j++)
        {
            if (ctx.ArgIs(j, "LIMIT") && j + 1 < ctx.Argc)
                limit = Coll.PositiveLong(ctx, ++j, "ERR LIMIT can't be negative");
            else throw new RedisException(Errors.Syntax);
        }
        var result = Compute(LoadSets(ctx, 2, 1 + (int)numkeys), Op.Inter);
        long n = result.Count;
        if (limit > 0 && n > limit) n = limit;
        return R.Int(n);
    }

    [RedisCommand("sscan", -3, "readonly", 1, 1, 1, Group = "set", Since = "2.8.0", Summary = "Iterates over members of a set.", Complexity = "O(1) for every call. O(N) for a complete iteration.")]
    public static Reply SScan(CommandContext ctx) =>
        Coll.Scan(ctx, () => ctx.Db.Get<RSet>(ctx.Arg(1)), o => ((RSet)o).InOrder().Select(m => (m, (string?)null)).ToList());
}
