using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>
/// Bitmap commands (bitops.c). Bitmaps are plain <see cref="RString"/> values; bit 0 is the MSB of byte 0.
/// </summary>
public static class BitmapCommands
{
    private const string BitOffsetError = "ERR bit offset is not an integer or out of range";

    /// <summary>getBitOffsetFromArgument: supports "#n" (multiplied by bits) when <paramref name="hash"/> is set.</summary>
    private static long ParseBitOffset(CommandContext ctx, string arg, bool hash, int bits)
    {
        bool useHash = hash && bits > 0 && arg.Length > 0 && arg[0] == '#';
        if (!RStr.TryParseLong(useHash ? arg[1..] : arg, out var off)) throw new RedisException(BitOffsetError);
        if (useHash)
        {
            try { off = checked(off * bits); } catch (OverflowException) { throw new RedisException(BitOffsetError); }
        }
        long maxBulk = ctx.Server.Config.GetLong("proto-max-bulk-len");
        if (maxBulk <= 0) maxBulk = 512L * 1024 * 1024;
        if (off < 0 || (off >> 3) >= maxBulk) throw new RedisException(BitOffsetError);
        return off;
    }

    /// <summary>lookupStringForBitCommand: returns the string grown to contain <paramref name="maxBit"/> (creating it).</summary>
    private static char[] LookupForBitWrite(CommandContext ctx, string key, long maxBit, out bool dirty)
    {
        long byteLen = (maxBit >> 3) + 1;
        var rs = ctx.Db.Get<RString>(key);
        dirty = false;
        if (rs == null)
        {
            dirty = true;
            return new char[byteLen];
        }
        var v = rs.Value;
        if (v.Length >= byteLen) return v.ToCharArray();
        dirty = true;
        var buf = new char[byteLen];
        v.CopyTo(0, buf, 0, v.Length);
        return buf;
    }

    private static void StoreBits(CommandContext ctx, string key, char[] buf)
    {
        var s = new string(buf);
        var existing = ctx.Db.Get<RString>(key);
        if (existing != null)
        {
            existing.Value = s;
            existing.Raw = true;
            ctx.Db.Touch(key);
        }
        else ctx.Db.Set(key, new RString(s) { Raw = true });
    }

    [RedisCommand("setbit", 4, "write denyoom", 1, 1, 1, Group = "bitmap", Since = "2.2.0",
        Summary = "Sets or clears the bit at offset of the string value. Creates the key if it doesn't exist.")]
    public static Reply SetBit(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        long off = ParseBitOffset(ctx, ctx.Arg(2), false, 0);
        if (!RStr.TryParseLong(ctx.Arg(3), out var on) || (on & ~1L) != 0)
            throw new RedisException("ERR bit is not an integer or out of range");
        var buf = LookupForBitWrite(ctx, key, off, out bool dirty);
        long b = off >> 3;
        int bit = 7 - (int)(off & 7);
        int byteval = buf[b];
        int bitval = (byteval >> bit) & 1;
        if (dirty || bitval != on)
        {
            byteval &= ~(1 << bit);
            byteval |= (int)on << bit;
            buf[b] = (char)byteval;
            StoreBits(ctx, key, buf);
            ctx.Notify(NotifyFlags.String, "setbit", key);
        }
        return R.Int(bitval);
    }

    [RedisCommand("getbit", 3, "readonly fast", 1, 1, 1, Group = "bitmap", Since = "2.2.0",
        Summary = "Returns a bit value by offset.")]
    public static Reply GetBit(CommandContext ctx)
    {
        long off = ParseBitOffset(ctx, ctx.Arg(2), false, 0);
        var v = ctx.Db.Get<RString>(ctx.Arg(1))?.Value;
        if (v == null) return R.Zero;
        long b = off >> 3;
        if (b >= v.Length) return R.Zero;
        return R.Int((v[(int)b] >> (7 - (int)(off & 7))) & 1);
    }

    private static int PopCount(int b) => System.Numerics.BitOperations.PopCount((uint)b);

    [RedisCommand("bitcount", -2, "readonly", 1, 1, 1, Group = "bitmap", Since = "2.6.0", Complexity = "O(N)",
        Summary = "Counts the number of set bits (population counting) in a string.")]
    public static Reply BitCount(CommandContext ctx)
    {
        long start, end;
        bool isBit = false;
        string? v;
        if (ctx.Argc == 4 || ctx.Argc == 5)
        {
            start = ctx.ArgLong(2);
            end = ctx.ArgLong(3);
            if (ctx.Argc == 5)
            {
                if (ctx.ArgIs(4, "BIT")) isBit = true;
                else if (!ctx.ArgIs(4, "BYTE")) throw new RedisException(Errors.Syntax);
            }
            v = ctx.Db.Get<RString>(ctx.Arg(1))?.Value;
            long totlen = v?.Length ?? 0;
            if (start < 0 && end < 0 && start > end) return R.Zero;
            if (isBit) totlen <<= 3;
            if (start < 0) start = totlen + start;
            if (end < 0) end = totlen + end;
            if (start < 0) start = 0;
            if (end < 0) end = 0;
            if (end >= totlen) end = totlen - 1;
        }
        else if (ctx.Argc == 2)
        {
            v = ctx.Db.Get<RString>(ctx.Arg(1))?.Value;
            start = 0;
            end = (v?.Length ?? 0) - 1;
        }
        else throw new RedisException(Errors.Syntax);

        if (v == null) return R.Zero;
        if (start > end) return R.Zero;
        long count = 0;
        if (isBit)
        {
            for (long i = start; i <= end; i++)
                if (((v[(int)(i >> 3)] >> (7 - (int)(i & 7))) & 1) != 0) count++;
        }
        else
        {
            for (long i = start; i <= end; i++) count += PopCount(v[(int)i]);
        }
        return R.Int(count);
    }

    [RedisCommand("bitpos", -3, "readonly", 1, 1, 1, Group = "bitmap", Since = "2.8.7", Complexity = "O(N)",
        Summary = "Finds the first set (1) or clear (0) bit in a string.")]
    public static Reply BitPos(CommandContext ctx)
    {
        long bit = ctx.ArgLong(2);
        if (bit != 0 && bit != 1) throw new RedisException("ERR The bit argument must be 1 or 0.");
        long start, end;
        bool isBit = false, endGiven = false;
        string? v;
        if (ctx.Argc is 4 or 5 or 6)
        {
            start = ctx.ArgLong(3);
            if (ctx.Argc == 6)
            {
                if (ctx.ArgIs(5, "BIT")) isBit = true;
                else if (!ctx.ArgIs(5, "BYTE")) throw new RedisException(Errors.Syntax);
            }
            end = 0;
            if (ctx.Argc >= 5) { end = ctx.ArgLong(4); endGiven = true; }
            v = ctx.Db.Get<RString>(ctx.Arg(1))?.Value;
            long totlen = v?.Length ?? 0;
            if (ctx.Argc < 5) end = isBit ? (totlen << 3) + 7 : totlen - 1;
            if (isBit) totlen <<= 3;
            if (start < 0) start = totlen + start;
            if (end < 0) end = totlen + end;
            if (start < 0) start = 0;
            if (end < 0) end = 0;
            if (end >= totlen) end = totlen - 1;
        }
        else if (ctx.Argc == 3)
        {
            v = ctx.Db.Get<RString>(ctx.Arg(1))?.Value;
            start = 0;
            end = (v?.Length ?? 0) - 1;
        }
        else throw new RedisException(Errors.Syntax);

        if (v == null) return R.Int(bit == 1 ? -1 : 0);
        if (start > end) return R.MinusOne;

        long sb = isBit ? start : start * 8, eb = isBit ? end : end * 8 + 7;
        for (long i = sb; i <= eb; i++)
            if (((v[(int)(i >> 3)] >> (7 - (int)(i & 7))) & 1) == bit) return R.Int(i);
        if (bit == 1) return R.MinusOne;
        // Looking for a clear bit and none found: with an explicit end there is none; otherwise the string
        // is considered zero padded on the right.
        if (endGiven) return R.MinusOne;
        return R.Int(isBit ? eb + 1 : (end + 1) * 8);
    }

    [RedisCommand("bitop", -4, "write denyoom", 2, -1, 1, Group = "bitmap", Since = "2.6.0", Complexity = "O(N)",
        Summary = "Performs bitwise operations on multiple strings, and stores the result.")]
    public static Reply BitOp(CommandContext ctx)
    {
        var op = ctx.ArgUpper(1);
        if (op is not ("AND" or "OR" or "XOR" or "NOT" or "DIFF" or "DIFF1" or "ANDOR" or "ONE"))
            throw new RedisException(Errors.Syntax);
        if (op == "NOT" && ctx.Argc != 4)
            throw new RedisException("ERR BITOP NOT must be called with a single source key.");
        if (op is "DIFF" or "DIFF1" or "ANDOR" && ctx.Argc < 5)
            throw new RedisException($"ERR BITOP {op} must be called with at least two source keys.");
        var dest = ctx.Arg(2);
        var srcs = new List<string>();
        for (int i = 3; i < ctx.Argc; i++) srcs.Add(ctx.Db.Get<RString>(ctx.Arg(i))?.Value ?? "");
        int maxlen = srcs.Max(s => s.Length);
        if (maxlen == 0)
        {
            if (ctx.Db.Delete(dest)) ctx.Notify(NotifyFlags.Generic, "del", dest);
            return R.Zero;
        }
        static int At(string s, int i) => i < s.Length ? s[i] : 0;
        var res = new char[maxlen];
        for (int i = 0; i < maxlen; i++)
        {
            int r;
            switch (op)
            {
                case "AND": r = 0xFF; foreach (var s in srcs) r &= At(s, i); break;
                case "OR": r = 0; foreach (var s in srcs) r |= At(s, i); break;
                case "XOR": r = 0; foreach (var s in srcs) r ^= At(s, i); break;
                case "NOT": r = ~At(srcs[0], i); break;
                case "ONE":
                {
                    int seen = 0, multi = 0;
                    foreach (var s in srcs) { int b = At(s, i); multi |= seen & b; seen |= b; }
                    r = seen & ~multi;
                    break;
                }
                default:
                {
                    int others = 0;
                    for (int j = 1; j < srcs.Count; j++) others |= At(srcs[j], i);
                    int x = At(srcs[0], i);
                    r = op switch { "DIFF" => x & ~others, "DIFF1" => ~x & others, _ => x & others };
                    break;
                }
            }
            res[i] = (char)(r & 0xFF);
        }
        ctx.Db.Set(dest, new RString(new string(res)) { Raw = true });
        ctx.Notify(NotifyFlags.String, "set", dest);
        return R.Int(maxlen);
    }

    // ---------------- BITFIELD ----------------

    private enum BfOp { Get, Set, IncrBy }
    private enum Overflow { Wrap, Sat, Fail }

    private sealed record BfOperation(BfOp Op, bool Signed, int Bits, long Offset, long Value, Overflow Ow);

    private static void ParseBitfieldType(string p, out bool signed, out int bits)
    {
        const string err = "ERR Invalid bitfield type. Use something like i16 u8. Note that u64 is not supported but i64 is.";
        if (p.Length == 0) throw new RedisException(err);
        if (p[0] is 'i' or 'I') signed = true;
        else if (p[0] is 'u' or 'U') signed = false;
        else throw new RedisException(err);
        if (!RStr.TryParseLong(p[1..], out var b) || b < 1 || (signed && b > 64) || (!signed && b > 63))
            throw new RedisException(err);
        bits = (int)b;
    }

    private static ulong GetUnsigned(char[] p, long offset, int bits)
    {
        ulong value = 0;
        for (int j = 0; j < bits; j++)
        {
            long b = offset >> 3;
            int bit = 7 - (int)(offset & 7);
            ulong bitval = b < p.Length ? (ulong)((p[b] >> bit) & 1) : 0;
            value = (value << 1) | bitval;
            offset++;
        }
        return value;
    }

    private static long GetSigned(char[] p, long offset, int bits)
    {
        ulong value = GetUnsigned(p, offset, bits);
        if (bits < 64 && (value & (1UL << (bits - 1))) != 0) value |= ulong.MaxValue << bits;
        return unchecked((long)value);
    }

    private static void SetUnsigned(char[] p, long offset, int bits, ulong value)
    {
        for (int j = 0; j < bits; j++)
        {
            int bitval = (value & (1UL << (bits - 1 - j))) != 0 ? 1 : 0;
            long b = offset >> 3;
            int bit = 7 - (int)(offset & 7);
            int byteval = p[b];
            byteval &= ~(1 << bit);
            byteval |= bitval << bit;
            p[b] = (char)(byteval & 0xFF);
            offset++;
        }
    }

    /// <summary>checkUnsignedBitfieldOverflow. Returns 1 / -1 on overflow (and sets limit), 0 otherwise.</summary>
    private static int CheckUnsignedOverflow(ulong value, long incr, int bits, Overflow ow, out ulong limit)
    {
        unchecked
        {
            limit = 0;
            ulong max = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
            long maxincr = (long)(max - value);
            long minincr = -(long)value;
            if (value > max || (incr > 0 && incr > maxincr))
            {
                if (ow == Overflow.Wrap) goto wrap;
                if (ow == Overflow.Sat) limit = max;
                return 1;
            }
            if (incr < 0 && incr < minincr)
            {
                if (ow == Overflow.Wrap) goto wrap;
                if (ow == Overflow.Sat) limit = 0;
                return -1;
            }
            return 0;
        wrap:
            ulong mask = ulong.MaxValue << bits;
            ulong res = value + (ulong)incr;
            res &= ~mask;
            limit = res;
            return 1;
        }
    }

    /// <summary>checkSignedBitfieldOverflow.</summary>
    private static int CheckSignedOverflow(long value, long incr, int bits, Overflow ow, out long limit)
    {
        unchecked
        {
            limit = 0;
            long max = bits == 64 ? long.MaxValue : (1L << (bits - 1)) - 1;
            long min = -max - 1;
            long maxincr = (long)((ulong)max - (ulong)value);
            long minincr = min - value;
            if (value > max || (bits != 64 && incr > maxincr) || (value >= 0 && incr > 0 && incr > maxincr))
            {
                if (ow == Overflow.Wrap) goto wrap;
                if (ow == Overflow.Sat) limit = max;
                return 1;
            }
            if (value < min || (bits != 64 && incr < minincr) || (value < 0 && incr < 0 && incr < minincr))
            {
                if (ow == Overflow.Wrap) goto wrap;
                if (ow == Overflow.Sat) limit = min;
                return -1;
            }
            return 0;
        wrap:
            ulong msb = 1UL << (bits - 1);
            ulong c = (ulong)value + (ulong)incr;
            if (bits < 64)
            {
                ulong mask = ulong.MaxValue << bits;
                if ((c & msb) != 0) c |= mask; else c &= ~mask;
            }
            limit = (long)c;
            return 1;
        }
    }

    [RedisCommand("bitfield", -2, "write denyoom", 1, 1, 1, Group = "bitmap", Since = "3.2.0",
        Summary = "Performs arbitrary bitfield integer operations on strings.")]
    public static Reply BitField(CommandContext ctx) => BitFieldGeneric(ctx, readOnly: false);

    [RedisCommand("bitfield_ro", -2, "readonly fast", 1, 1, 1, Group = "bitmap", Since = "6.0.0",
        Summary = "Performs arbitrary read-only bitfield integer operations on strings.")]
    public static Reply BitFieldRo(CommandContext ctx) => BitFieldGeneric(ctx, readOnly: true);

    private static Reply BitFieldGeneric(CommandContext ctx, bool readOnly)
    {
        var key = ctx.Arg(1);
        var ops = new List<BfOperation>();
        var ow = Overflow.Wrap;
        bool onlyGets = true;
        long highestWrite = 0;
        for (int j = 2; j < ctx.Argc; j++)
        {
            int remargs = ctx.Argc - j - 1;
            var sub = ctx.ArgUpper(j);
            BfOp op;
            if (sub == "GET" && remargs >= 2) op = BfOp.Get;
            else if (sub == "SET" && remargs >= 3) op = BfOp.Set;
            else if (sub == "INCRBY" && remargs >= 3) op = BfOp.IncrBy;
            else if (sub == "OVERFLOW" && remargs >= 1)
            {
                var t = ctx.ArgUpper(++j);
                ow = t switch
                {
                    "WRAP" => Overflow.Wrap,
                    "SAT" => Overflow.Sat,
                    "FAIL" => Overflow.Fail,
                    _ => throw new RedisException("ERR Invalid OVERFLOW type specified"),
                };
                continue;
            }
            else throw new RedisException(Errors.Syntax);

            ParseBitfieldType(ctx.Arg(j + 1), out bool signed, out int bits);
            long offset = ParseBitOffset(ctx, ctx.Arg(j + 2), true, bits);
            long val = 0;
            if (op != BfOp.Get)
            {
                onlyGets = false;
                if (highestWrite < offset + bits - 1) highestWrite = offset + bits - 1;
                val = ctx.ArgLong(j + 3);
            }
            ops.Add(new BfOperation(op, signed, bits, offset, val, ow));
            j += op == BfOp.Get ? 2 : 3;
        }

        char[]? buf;
        bool dirty = false;
        if (onlyGets)
        {
            buf = ctx.Db.Get<RString>(key)?.Value.ToCharArray();
        }
        else
        {
            if (readOnly) throw new RedisException("ERR BITFIELD_RO only supports the GET subcommand");
            buf = LookupForBitWrite(ctx, key, highestWrite, out dirty);
        }

        var replies = new List<Reply>();
        long changes = 0;
        foreach (var op in ops)
        {
            if (op.Op == BfOp.Get)
            {
                var src = buf ?? Array.Empty<char>();
                replies.Add(R.Int(op.Signed ? GetSigned(src, op.Offset, op.Bits) : unchecked((long)GetUnsigned(src, op.Offset, op.Bits))));
                continue;
            }
            if (op.Signed)
            {
                long oldval = GetSigned(buf!, op.Offset, op.Bits), newval, retval;
                int overflow;
                if (op.Op == BfOp.IncrBy)
                {
                    overflow = CheckSignedOverflow(oldval, op.Value, op.Bits, op.Ow, out var wrapped);
                    newval = overflow != 0 ? wrapped : unchecked(oldval + op.Value);
                    retval = newval;
                }
                else
                {
                    newval = op.Value;
                    overflow = CheckSignedOverflow(newval, 0, op.Bits, op.Ow, out var wrapped);
                    if (overflow != 0) newval = wrapped;
                    retval = oldval;
                }
                if (!(overflow != 0 && op.Ow == Overflow.Fail))
                {
                    replies.Add(R.Int(retval));
                    SetUnsigned(buf!, op.Offset, op.Bits, unchecked((ulong)newval));
                    if (dirty || oldval != newval) changes++;
                }
                else replies.Add(R.Null);
            }
            else
            {
                ulong oldval = GetUnsigned(buf!, op.Offset, op.Bits), newval, retval;
                int overflow;
                if (op.Op == BfOp.IncrBy)
                {
                    newval = unchecked(oldval + (ulong)op.Value);
                    overflow = CheckUnsignedOverflow(oldval, op.Value, op.Bits, op.Ow, out var wrapped);
                    if (overflow != 0) newval = wrapped;
                    retval = newval;
                }
                else
                {
                    newval = unchecked((ulong)op.Value);
                    overflow = CheckUnsignedOverflow(newval, 0, op.Bits, op.Ow, out var wrapped);
                    if (overflow != 0) newval = wrapped;
                    retval = oldval;
                }
                if (!(overflow != 0 && op.Ow == Overflow.Fail))
                {
                    replies.Add(R.Int(unchecked((long)retval)));
                    SetUnsigned(buf!, op.Offset, op.Bits, newval);
                    if (dirty || oldval != newval) changes++;
                }
                else replies.Add(R.Null);
            }
        }

        if (changes > 0)
        {
            StoreBits(ctx, key, buf!);
            ctx.Notify(NotifyFlags.String, "setbit", key);
        }
        else if (!onlyGets)
        {
            // Nothing changed (e.g. every op failed): no write happens, don't propagate.
            ctx.PreventPropagation();
        }
        return R.Arr(replies);
    }
}
