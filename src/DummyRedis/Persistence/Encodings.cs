using System.Buffers.Binary;
using System.Globalization;

namespace DummyRedis.Persistence;

/// <summary>
/// Redis compact encodings found inside RDB files: listpack (write + read), ziplist, intset and zipmap (read),
/// intset (write). Strings are binary strings (Latin1, see <see cref="RStr"/>).
/// </summary>
public static class Encodings
{
    /// <summary>Exact port of lpStringToInt64 / string2ll: canonical decimal representation of an int64.</summary>
    public static bool TryCanonicalInt(string s, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 20) return false;
        if (!RStr.TryParseLong(s, out value)) return false;
        return value.ToString(CultureInfo.InvariantCulture) == s;
    }

    // ------------------------------------------------------------------ listpack

    /// <summary>Builds a listpack exactly like Redis' lpAppend would (integers encoded as integers).</summary>
    public static byte[] BuildListpack(IEnumerable<string> items)
    {
        var body = new List<byte>(256);
        int count = 0;
        Span<byte> tmp = stackalloc byte[9];
        foreach (var item in items)
        {
            count++;
            int start = body.Count;
            if (TryCanonicalInt(item, out var v))
            {
                if (v >= 0 && v <= 127) body.Add((byte)v);
                else if (v >= -4096 && v <= 4095)
                {
                    long u = v < 0 ? (1 << 13) + v : v;
                    body.Add((byte)((u >> 8) | 0xC0));
                    body.Add((byte)(u & 0xff));
                }
                else if (v >= short.MinValue && v <= short.MaxValue)
                {
                    body.Add(0xF1);
                    BinaryPrimitives.WriteInt16LittleEndian(tmp, (short)v);
                    for (int i = 0; i < 2; i++) body.Add(tmp[i]);
                }
                else if (v >= -8388608 && v <= 8388607)
                {
                    body.Add(0xF2);
                    BinaryPrimitives.WriteInt32LittleEndian(tmp, (int)v);
                    for (int i = 0; i < 3; i++) body.Add(tmp[i]);
                }
                else if (v >= int.MinValue && v <= int.MaxValue)
                {
                    body.Add(0xF3);
                    BinaryPrimitives.WriteInt32LittleEndian(tmp, (int)v);
                    for (int i = 0; i < 4; i++) body.Add(tmp[i]);
                }
                else
                {
                    body.Add(0xF4);
                    BinaryPrimitives.WriteInt64LittleEndian(tmp, v);
                    for (int i = 0; i < 8; i++) body.Add(tmp[i]);
                }
            }
            else
            {
                int len = item.Length;
                if (len < 64) body.Add((byte)(0x80 | len));
                else if (len < 4096)
                {
                    body.Add((byte)(0xE0 | (len >> 8)));
                    body.Add((byte)(len & 0xff));
                }
                else
                {
                    body.Add(0xF0);
                    BinaryPrimitives.WriteUInt32LittleEndian(tmp, (uint)len);
                    for (int i = 0; i < 4; i++) body.Add(tmp[i]);
                }
                foreach (var c in item) body.Add((byte)c);
            }
            AppendBacklen(body, body.Count - start);
        }
        var result = new byte[6 + body.Count + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)result.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), (ushort)Math.Min(count, 65535));
        body.CopyTo(result, 6);
        result[^1] = 0xFF;
        return result;
    }

    private static void AppendBacklen(List<byte> buf, long l)
    {
        if (l <= 127) buf.Add((byte)l);
        else if (l < 16383) { buf.Add((byte)(l >> 7)); buf.Add((byte)((l & 127) | 128)); }
        else if (l < 2097151) { buf.Add((byte)(l >> 14)); buf.Add((byte)(((l >> 7) & 127) | 128)); buf.Add((byte)((l & 127) | 128)); }
        else if (l < 268435455)
        {
            buf.Add((byte)(l >> 21)); buf.Add((byte)(((l >> 14) & 127) | 128));
            buf.Add((byte)(((l >> 7) & 127) | 128)); buf.Add((byte)((l & 127) | 128));
        }
        else
        {
            buf.Add((byte)(l >> 28)); buf.Add((byte)(((l >> 21) & 127) | 128)); buf.Add((byte)(((l >> 14) & 127) | 128));
            buf.Add((byte)(((l >> 7) & 127) | 128)); buf.Add((byte)((l & 127) | 128));
        }
    }

    private static int BacklenSize(long l) => l <= 127 ? 1 : l < 16383 ? 2 : l < 2097151 ? 3 : l < 268435455 ? 4 : 5;

    /// <summary>Decodes all listpack entries as strings (integers rendered in decimal).</summary>
    public static List<string> ReadListpack(byte[] lp)
    {
        if (lp.Length < 7) throw new InvalidDataException("listpack too short");
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(lp);
        if (total != lp.Length) throw new InvalidDataException("listpack size mismatch");
        var res = new List<string>();
        int p = 6;
        while (true)
        {
            if (p >= lp.Length) throw new InvalidDataException("listpack missing terminator");
            byte b = lp[p];
            if (b == 0xFF) break;
            int start = p;
            string value;
            if ((b & 0x80) == 0) { value = b.ToString(CultureInfo.InvariantCulture); p += 1; }
            else if ((b & 0xC0) == 0x80) { int len = b & 0x3F; value = Str(lp, p + 1, len); p += 1 + len; }
            else if ((b & 0xE0) == 0xC0)
            {
                int uv = ((b & 0x1F) << 8) | lp[p + 1];
                long v = uv >= (1 << 12) ? uv - (1 << 13) : uv;
                value = v.ToString(CultureInfo.InvariantCulture); p += 2;
            }
            else if ((b & 0xF0) == 0xE0) { int len = ((b & 0x0F) << 8) | lp[p + 1]; value = Str(lp, p + 2, len); p += 2 + len; }
            else
            {
                switch (b)
                {
                    case 0xF0:
                    {
                        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(lp.AsSpan(p + 1));
                        value = Str(lp, p + 5, len); p += 5 + len; break;
                    }
                    case 0xF1: value = BinaryPrimitives.ReadInt16LittleEndian(lp.AsSpan(p + 1)).ToString(CultureInfo.InvariantCulture); p += 3; break;
                    case 0xF2:
                    {
                        int v = lp[p + 1] | (lp[p + 2] << 8) | (lp[p + 3] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        value = v.ToString(CultureInfo.InvariantCulture); p += 4; break;
                    }
                    case 0xF3: value = BinaryPrimitives.ReadInt32LittleEndian(lp.AsSpan(p + 1)).ToString(CultureInfo.InvariantCulture); p += 5; break;
                    case 0xF4: value = BinaryPrimitives.ReadInt64LittleEndian(lp.AsSpan(p + 1)).ToString(CultureInfo.InvariantCulture); p += 9; break;
                    default: throw new InvalidDataException($"invalid listpack encoding 0x{b:x2}");
                }
            }
            p += BacklenSize(p - start);
            res.Add(value);
        }
        return res;
    }

    private static string Str(byte[] b, int offset, int len)
    {
        if (offset + len > b.Length || len < 0) throw new InvalidDataException("string out of range");
        return RStr.FromBytes(b.AsSpan(offset, len));
    }

    // ------------------------------------------------------------------ ziplist (read only)

    public static List<string> ReadZiplist(byte[] zl)
    {
        if (zl.Length < 11) throw new InvalidDataException("ziplist too short");
        var res = new List<string>();
        int p = 10;
        while (true)
        {
            if (p >= zl.Length) throw new InvalidDataException("ziplist missing terminator");
            if (zl[p] == 0xFF) break;
            // prevlen
            p += zl[p] < 254 ? 1 : 5;
            byte enc = zl[p];
            switch (enc >> 6)
            {
                case 0: { int len = enc & 0x3F; res.Add(Str(zl, p + 1, len)); p += 1 + len; continue; }
                case 1: { int len = ((enc & 0x3F) << 8) | zl[p + 1]; res.Add(Str(zl, p + 2, len)); p += 2 + len; continue; }
                case 2: { int len = (int)BinaryPrimitives.ReadUInt32BigEndian(zl.AsSpan(p + 1)); res.Add(Str(zl, p + 5, len)); p += 5 + len; continue; }
            }
            long v;
            switch (enc)
            {
                case 0xC0: v = BinaryPrimitives.ReadInt16LittleEndian(zl.AsSpan(p + 1)); p += 3; break;
                case 0xD0: v = BinaryPrimitives.ReadInt32LittleEndian(zl.AsSpan(p + 1)); p += 5; break;
                case 0xE0: v = BinaryPrimitives.ReadInt64LittleEndian(zl.AsSpan(p + 1)); p += 9; break;
                case 0xF0:
                {
                    int x = zl[p + 1] | (zl[p + 2] << 8) | (zl[p + 3] << 16);
                    if ((x & 0x800000) != 0) x |= unchecked((int)0xFF000000);
                    v = x; p += 4; break;
                }
                case 0xFE: v = (sbyte)zl[p + 1]; p += 2; break;
                default:
                    if (enc >= 0xF1 && enc <= 0xFD) { v = (enc & 0x0F) - 1; p += 1; break; }
                    throw new InvalidDataException($"invalid ziplist encoding 0x{enc:x2}");
            }
            res.Add(v.ToString(CultureInfo.InvariantCulture));
        }
        return res;
    }

    // ------------------------------------------------------------------ intset

    public static List<string> ReadIntset(byte[] data)
    {
        if (data.Length < 8) throw new InvalidDataException("intset too short");
        uint enc = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        if (enc is not (2 or 4 or 8) || 8 + (long)enc * len != data.Length) throw new InvalidDataException("invalid intset");
        var res = new List<string>((int)len);
        for (int i = 0; i < len; i++)
        {
            var s = data.AsSpan(8 + i * (int)enc);
            long v = enc switch { 2 => BinaryPrimitives.ReadInt16LittleEndian(s), 4 => BinaryPrimitives.ReadInt32LittleEndian(s), _ => BinaryPrimitives.ReadInt64LittleEndian(s) };
            res.Add(v.ToString(CultureInfo.InvariantCulture));
        }
        return res;
    }

    public static byte[] BuildIntset(IEnumerable<long> values)
    {
        var sorted = values.Distinct().OrderBy(x => x).ToList();
        int enc = 2;
        foreach (var v in sorted)
        {
            if (v < int.MinValue || v > int.MaxValue) { enc = 8; break; }
            if (v < short.MinValue || v > short.MaxValue) enc = 4;
        }
        var res = new byte[8 + enc * sorted.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(res, (uint)enc);
        BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(4), (uint)sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            var s = res.AsSpan(8 + i * enc);
            switch (enc)
            {
                case 2: BinaryPrimitives.WriteInt16LittleEndian(s, (short)sorted[i]); break;
                case 4: BinaryPrimitives.WriteInt32LittleEndian(s, (int)sorted[i]); break;
                default: BinaryPrimitives.WriteInt64LittleEndian(s, sorted[i]); break;
            }
        }
        return res;
    }

    // ------------------------------------------------------------------ zipmap (read only, RDB_TYPE_HASH_ZIPMAP)

    public static List<string> ReadZipmap(byte[] zm)
    {
        var res = new List<string>();
        int p = 1; // zmlen
        int ReadLen()
        {
            byte b = zm[p];
            if (b < 254) { p++; return b; }
            if (b == 254) { int l = (int)BinaryPrimitives.ReadUInt32LittleEndian(zm.AsSpan(p + 1)); p += 5; return l; }
            return -1;
        }
        while (p < zm.Length)
        {
            int klen = ReadLen();
            if (klen < 0) return res;
            res.Add(Str(zm, p, klen)); p += klen;
            int vlen = ReadLen();
            if (vlen < 0) throw new InvalidDataException("invalid zipmap");
            int free = zm[p++];
            res.Add(Str(zm, p, vlen)); p += vlen + free;
        }
        throw new InvalidDataException("zipmap missing terminator");
    }
}
