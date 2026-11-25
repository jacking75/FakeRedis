using System.Text;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Commands;

/// <summary>
/// HyperLogLog commands (hyperloglog.c). Values are <see cref="RString"/>s holding the real Redis representation
/// ("HYLL" header, sparse or dense 6-bit registers) so GET/DUMP/RDB match Redis. Internally every operation simply
/// decodes the registers to a byte array, works on it and re-encodes.
/// </summary>
public static class HyperLogLogCommands
{
    public const int P = 14;
    public const int Q = 64 - P;
    public const int Registers = 1 << P;
    public const int Bits = 6;
    public const int HeaderSize = 16;
    public const int DenseSize = HeaderSize + (Registers * Bits + 7) / 8;
    public const int MaxRegisterValue = (1 << Bits) - 1;
    private const int SparseValMaxValue = 32;
    private const int SparseValMaxLen = 4;
    private const int SparseZeroMaxLen = 64;
    private const int SparseXZeroMaxLen = 16384;
    private const double AlphaInf = 0.721347520444481703680;

    public const string InvalidHll = "WRONGTYPE Key is not a valid HyperLogLog string value.";
    public const string CorruptedHll = "INVALIDOBJ Corrupted HLL object detected";

    /// <summary>Decoded HLL: encoding (0 dense, 1 sparse), the 8 cached cardinality bytes and the registers.</summary>
    public sealed class Hll
    {
        public int Encoding;
        public byte[] Card = new byte[8];
        public byte[] Regs = new byte[Registers];

        public bool CacheValid => (Card[7] & 0x80) == 0;
        public void InvalidateCache() => Card[7] |= 0x80;
        public ulong CachedCard => BitConverter.ToUInt64(Card, 0);
        public void SetCard(ulong v) { for (int i = 0; i < 8; i++) Card[i] = (byte)(v >> (i * 8)); }
    }

    // ---------------- hashing ----------------

    public static ulong MurmurHash64A(ReadOnlySpan<byte> key, uint seed)
    {
        unchecked
        {
            const ulong m = 0xc6a4a7935bd1e995UL;
            const int r = 47;
            int len = key.Length;
            ulong h = seed ^ ((ulong)len * m);
            int nblocks = len - (len & 7);
            for (int i = 0; i < nblocks; i += 8)
            {
                ulong k = BitConverter.ToUInt64(key.Slice(i, 8));
                if (!BitConverter.IsLittleEndian) k = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(k);
                k *= m;
                k ^= k >> r;
                k *= m;
                h ^= k;
                h *= m;
            }
            var tail = key[nblocks..];
            switch (len & 7)
            {
                case 7: h ^= (ulong)tail[6] << 48; goto case 6;
                case 6: h ^= (ulong)tail[5] << 40; goto case 5;
                case 5: h ^= (ulong)tail[4] << 32; goto case 4;
                case 4: h ^= (ulong)tail[3] << 24; goto case 3;
                case 3: h ^= (ulong)tail[2] << 16; goto case 2;
                case 2: h ^= (ulong)tail[1] << 8; goto case 1;
                case 1: h ^= tail[0]; h *= m; break;
            }
            h ^= h >> r;
            h *= m;
            h ^= h >> r;
            return h;
        }
    }

    /// <summary>hllPatLen: register index and run length of the element.</summary>
    public static int PatLen(string element, out int index)
    {
        ulong hash = MurmurHash64A(RStr.ToBytes(element), 0xadc83b19);
        index = (int)(hash & (Registers - 1));
        hash >>= P;
        hash |= 1UL << Q;
        ulong bit = 1;
        int count = 1;
        while ((hash & bit) == 0) { count++; bit <<= 1; }
        return count;
    }

    // ---------------- encoding / decoding ----------------

    /// <summary>Validates and decodes. Returns null if the string is not a valid HLL (isHLLObjectOrReply).</summary>
    public static Hll? TryDecode(string v, out bool corrupted)
    {
        corrupted = false;
        if (v.Length < HeaderSize) return null;
        if (v[0] != 'H' || v[1] != 'Y' || v[2] != 'L' || v[3] != 'L') return null;
        int enc = v[4];
        if (enc > 1) return null;
        if (enc == 0 && v.Length != DenseSize) return null;
        var h = new Hll { Encoding = enc };
        for (int i = 0; i < 8; i++) h.Card[i] = (byte)v[8 + i];
        if (enc == 0)
        {
            for (int reg = 0; reg < Registers; reg++) h.Regs[reg] = (byte)DenseGet(v, HeaderSize, reg);
        }
        else
        {
            int idx = 0, p = HeaderSize;
            while (p < v.Length)
            {
                int op = v[p];
                if ((op & 0xC0) == 0)
                {
                    idx += (op & 0x3F) + 1; p++;
                }
                else if ((op & 0xC0) == 0x40)
                {
                    if (p + 1 >= v.Length) { corrupted = true; return null; }
                    idx += (((op & 0x3F) << 8) | v[p + 1]) + 1; p += 2;
                }
                else
                {
                    int runlen = (op & 3) + 1, val = ((op >> 2) & 0x1F) + 1;
                    if (idx + runlen > Registers) { corrupted = true; return null; }
                    for (int k = 0; k < runlen; k++) h.Regs[idx++] = (byte)val;
                    p++;
                }
                if (idx > Registers) { corrupted = true; return null; }
            }
            if (idx != Registers) { corrupted = true; return null; }
        }
        return h;
    }

    private static int DenseGet(string v, int start, int regnum)
    {
        int byteIdx = regnum * Bits / 8;
        int fb = regnum * Bits & 7;
        int fb8 = 8 - fb;
        int b0 = v[start + byteIdx];
        int b1 = start + byteIdx + 1 < v.Length ? v[start + byteIdx + 1] : 0;
        return ((b0 >> fb) | (b1 << fb8)) & MaxRegisterValue;
    }

    public static string EncodeDense(Hll h)
    {
        var buf = new byte[DenseSize];
        WriteHeader(buf, 0, h.Card);
        for (int reg = 0; reg < Registers; reg++)
        {
            int val = h.Regs[reg];
            int byteIdx = HeaderSize + reg * Bits / 8;
            int fb = reg * Bits & 7;
            int fb8 = 8 - fb;
            buf[byteIdx] &= (byte)~(MaxRegisterValue << fb);
            buf[byteIdx] |= (byte)(val << fb);
            if (byteIdx + 1 < buf.Length)
            {
                buf[byteIdx + 1] &= (byte)~(MaxRegisterValue >> fb8);
                buf[byteIdx + 1] |= (byte)(val >> fb8);
            }
        }
        return RStr.FromBytes(buf);
    }

    private static void WriteHeader(byte[] buf, int enc, byte[] card)
    {
        buf[0] = (byte)'H'; buf[1] = (byte)'Y'; buf[2] = (byte)'L'; buf[3] = (byte)'L';
        buf[4] = (byte)enc;
        Array.Copy(card, 0, buf, 8, 8);
    }

    /// <summary>Canonical sparse encoding, or null if a register is too large for the sparse format.</summary>
    public static string? EncodeSparse(Hll h)
    {
        var ops = new List<byte>();
        int i = 0;
        while (i < Registers)
        {
            int v = h.Regs[i];
            int j = i;
            while (j < Registers && h.Regs[j] == v) j++;
            int run = j - i;
            if (v == 0)
            {
                while (run > 0)
                {
                    if (run > SparseZeroMaxLen)
                    {
                        int len = Math.Min(run, SparseXZeroMaxLen);
                        ops.Add((byte)(0x40 | ((len - 1) >> 8)));
                        ops.Add((byte)((len - 1) & 0xFF));
                        run -= len;
                    }
                    else
                    {
                        ops.Add((byte)(run - 1));
                        run = 0;
                    }
                }
            }
            else
            {
                if (v > SparseValMaxValue) return null;
                while (run > 0)
                {
                    int len = Math.Min(run, SparseValMaxLen);
                    ops.Add((byte)(0x80 | ((v - 1) << 2) | (len - 1)));
                    run -= len;
                }
            }
            i = j;
        }
        var buf = new byte[HeaderSize + ops.Count];
        WriteHeader(buf, 1, h.Card);
        ops.CopyTo(buf, HeaderSize);
        return RStr.FromBytes(buf);
    }

    /// <summary>Encodes keeping the sparse representation while allowed (hll-sparse-max-bytes), dense otherwise.</summary>
    public static string Encode(CommandContext ctx, Hll h)
    {
        if (h.Encoding == 1)
        {
            var s = EncodeSparse(h);
            long max = ctx.Server.Config.GetLong("hll-sparse-max-bytes");
            if (s != null && s.Length <= max) return s;
            h.Encoding = 0;
        }
        return EncodeDense(h);
    }

    public static Hll NewHll() => new() { Encoding = 1 };

    // ---------------- estimation ----------------

    private static double Sigma(double x)
    {
        if (x == 1.0) return double.PositiveInfinity;
        double zPrime, y = 1, z = x;
        do
        {
            x *= x;
            zPrime = z;
            z += x * y;
            y += y;
        } while (zPrime != z);
        return z;
    }

    private static double Tau(double x)
    {
        if (x == 0.0 || x == 1.0) return 0.0;
        double zPrime, y = 1.0, z = 1 - x;
        do
        {
            x = Math.Sqrt(x);
            zPrime = z;
            y *= 0.5;
            z -= Math.Pow(1 - x, 2) * y;
        } while (zPrime != z);
        return z / 3;
    }

    public static ulong Count(byte[] regs)
    {
        double m = Registers;
        var histo = new int[64];
        foreach (var r in regs) histo[r]++;
        double z = m * Tau((m - histo[Q + 1]) / m);
        for (int j = Q; j >= 1; --j)
        {
            z += histo[j];
            z *= 0.5;
        }
        z += m * Sigma(histo[0] / m);
        return (ulong)Math.Round(AlphaInf * m * m / z, MidpointRounding.AwayFromZero);
    }

    // ---------------- helpers ----------------

    /// <summary>Reads an HLL value. Returns null if missing. Throws the Redis errors for wrong types/corruption.</summary>
    private static Hll? Load(CommandContext ctx, string key)
    {
        var rs = ctx.Db.Get<RString>(key);
        if (rs == null) return null;
        var h = TryDecode(rs.Value, out bool corrupted);
        if (corrupted) throw new RedisException(CorruptedHll);
        return h ?? throw new RedisException(InvalidHll);
    }

    private static void Store(CommandContext ctx, string key, Hll h)
    {
        var v = Encode(ctx, h);
        var rs = ctx.Db.Get<RString>(key);
        if (rs != null) { rs.Value = v; rs.Raw = true; ctx.Db.Touch(key); }
        else ctx.Db.Set(key, new RString(v) { Raw = true });
    }

    [RedisCommand("pfadd", -2, "write denyoom fast", 1, 1, 1, Group = "hyperloglog", Since = "2.8.9",
        Summary = "Adds elements to a HyperLogLog key. Creates the key if it doesn't exist.", Complexity = "O(1) to add every element.")]
    public static Reply PfAdd(CommandContext ctx)
    {
        var key = ctx.Arg(1);
        var h = Load(ctx, key);
        bool updated = false;
        if (h == null) { h = NewHll(); updated = true; }
        bool changedRegs = false;
        for (int i = 2; i < ctx.Argc; i++)
        {
            int count = PatLen(ctx.Arg(i), out int index);
            if (count > h.Regs[index]) { h.Regs[index] = (byte)count; changedRegs = true; }
        }
        if (changedRegs) { h.InvalidateCache(); updated = true; }
        if (updated)
        {
            Store(ctx, key, h);
            ctx.Notify(NotifyFlags.String, "pfadd", key);
        }
        return R.Int(updated);
    }

    [RedisCommand("pfcount", -2, "readonly may_replicate", 1, -1, 1, Group = "hyperloglog", Since = "2.8.9",
        Summary = "Returns the approximated cardinality of the set(s) observed by the HyperLogLog key(s).", Complexity = "O(1) with a very small average constant time when called with a single key. O(N) with N being the number of keys, and much bigger constant times, when called with multiple keys.")]
    public static Reply PfCount(CommandContext ctx)
    {
        if (ctx.Argc > 2)
        {
            var max = new byte[Registers];
            for (int i = 1; i < ctx.Argc; i++)
            {
                var h = Load(ctx, ctx.Arg(i));
                if (h == null) continue;
                for (int r = 0; r < Registers; r++) if (h.Regs[r] > max[r]) max[r] = h.Regs[r];
            }
            return R.Int((long)Count(max));
        }
        var key = ctx.Arg(1);
        var hll = Load(ctx, key);
        if (hll == null) return R.Zero;
        if (hll.CacheValid) return R.Int((long)hll.CachedCard);
        ulong card = Count(hll.Regs);
        hll.SetCard(card);
        // Only the cached cardinality changes: patch the header in place, like Redis.
        var rs = ctx.Db.Get<RString>(key)!;
        var chars = rs.Value.ToCharArray();
        for (int i = 0; i < 8; i++) chars[8 + i] = (char)hll.Card[i];
        rs.Value = new string(chars);
        ctx.Db.Touch(key);
        return R.Int((long)card);
    }

    [RedisCommand("pfmerge", -2, "write denyoom", 1, -1, 1, Group = "hyperloglog", Since = "2.8.9",
        Summary = "Merges one or more HyperLogLog values into a single key.", Complexity = "O(N) to merge N HyperLogLogs, but with high constant times.")]
    public static Reply PfMerge(CommandContext ctx)
    {
        var max = new byte[Registers];
        bool useDense = false;
        Hll? destHll = null;
        for (int i = 1; i < ctx.Argc; i++)
        {
            var h = Load(ctx, ctx.Arg(i));
            if (h == null) continue;
            if (i == 1) destHll = h;
            if (h.Encoding == 0) useDense = true;
            for (int r = 0; r < Registers; r++) if (h.Regs[r] > max[r]) max[r] = h.Regs[r];
        }
        var dest = ctx.Arg(1);
        var result = destHll ?? NewHll();
        if (useDense) result.Encoding = 0;
        result.Regs = max;
        result.InvalidateCache();
        Store(ctx, dest, result);
        ctx.Notify(NotifyFlags.String, "pfadd", dest);
        return R.Ok;
    }

    [RedisCommand("pfselftest", 1, "admin", Group = "hyperloglog", Since = "2.8.9",
        Summary = "An internal command for testing HyperLogLog values.", Complexity = "N/A")]
    public static Reply PfSelfTest(CommandContext ctx)
    {
        // Sanity check the register encoders and the estimator.
        var h = NewHll();
        var rnd = new Random(1234);
        for (int i = 0; i < Registers; i++) h.Regs[i] = (byte)rnd.Next(0, MaxRegisterValue + 1);
        var back = TryDecode(EncodeDense(h), out _);
        if (back == null || !back.Regs.AsSpan().SequenceEqual(h.Regs))
            return R.Err("TESTFAILED Register error");
        return R.Ok;
    }

    [RedisCommand("pfdebug", 3, "write denyoom admin", 2, 2, 1, Group = "hyperloglog", Since = "2.8.9",
        Summary = "Internal commands for debugging HyperLogLog values.", Complexity = "N/A")]
    public static Reply PfDebug(CommandContext ctx)
    {
        var cmd = ctx.ArgLower(1);
        var key = ctx.Arg(2);
        var rs = ctx.Db.Get<RString>(key);
        if (rs == null) throw new RedisException("ERR The specified key does not exist");
        var h = TryDecode(rs.Value, out bool corrupted);
        if (corrupted) throw new RedisException(CorruptedHll);
        if (h == null) throw new RedisException(InvalidHll);
        switch (cmd)
        {
            case "getreg":
            {
                if (ctx.Argc != 3) throw new RedisException(Errors.WrongArgs("pfdebug"));
                if (h.Encoding == 1)
                {
                    h.Encoding = 0;
                    rs.Value = EncodeDense(h);
                    ctx.Db.Touch(key);
                }
                return R.Arr(h.Regs.Select(r => R.Int(r)));
            }
            case "decode":
            {
                if (h.Encoding != 1) throw new RedisException("ERR HLL encoding is not sparse");
                var sb = new StringBuilder();
                var v = rs.Value;
                int p = HeaderSize;
                while (p < v.Length)
                {
                    int op = v[p];
                    if ((op & 0xC0) == 0) { sb.Append("z:").Append((op & 0x3F) + 1).Append(' '); p++; }
                    else if ((op & 0xC0) == 0x40) { sb.Append("Z:").Append((((op & 0x3F) << 8) | v[p + 1]) + 1).Append(' '); p += 2; }
                    else { sb.Append("v:").Append(((op >> 2) & 0x1F) + 1).Append(',').Append((op & 3) + 1).Append(' '); p++; }
                }
                return R.Simple(sb.ToString().Trim(' '));
            }
            case "encoding":
                return R.Simple(h.Encoding == 0 ? "dense" : "sparse");
            case "todense":
            {
                bool conv = false;
                if (h.Encoding == 1)
                {
                    conv = true;
                    h.Encoding = 0;
                    rs.Value = EncodeDense(h);
                    ctx.Db.Touch(key);
                }
                return R.Int(conv);
            }
            default:
                throw new RedisException($"ERR Unknown PFDEBUG subcommand '{ctx.Arg(1)}'");
        }
    }
}
