using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;

namespace DummyRedis.Scripting;

/// <summary>The C libraries bundled with Redis' Lua: cjson, cmsgpack, bit (LuaBitOp) and struct.</summary>
public static class LuaLibs
{
    private static DynValue Cb(Func<ScriptExecutionContext, CallbackArguments, DynValue> f, string name) => DynValue.NewCallback(f, name);

    private static bool IsNull(LuaEngine e, DynValue v) => v.Type == DataType.UserData && v.UserData?.Object is LuaNullMarker;

    // =============================================================== cjson

    public static Table CreateCjson(LuaEngine e)
    {
        var t = new Table(e.Lua);
        t["encode"] = Cb((c, a) =>
        {
            if (a.Count != 1) throw new ScriptRuntimeException("bad argument #1 to 'encode' (expected 1 argument)");
            var sb = new StringBuilder();
            JsonEncode(e, a[0], sb, 0);
            return DynValue.NewString(sb.ToString());
        }, "encode");
        t["decode"] = Cb((c, a) =>
        {
            if (a.Count != 1) throw new ScriptRuntimeException("bad argument #1 to 'decode' (expected 1 argument)");
            var s = a[0].Type is DataType.String or DataType.Number ? a[0].CastToString() : throw new ScriptRuntimeException($"bad argument #1 to 'decode' (string expected, got {a[0].Type.ToLuaTypeString()})");
            var p = new JsonParser(e, s);
            var v = p.ParseValue(0);
            p.SkipWs();
            if (p.Pos < s.Length) throw new ScriptRuntimeException($"Expected the end but found {p.TokenName()} at character {p.Pos + 1}");
            return v;
        }, "decode");
        t["null"] = e.NullValue;
        // configuration functions: accepted and ignored (return current-ish defaults)
        t["encode_empty_table_as_object"] = Cb((c, a) => DynValue.True, "encode_empty_table_as_object");
        t["decode_array_with_array_mt"] = Cb((c, a) => DynValue.False, "decode_array_with_array_mt");
        t["encode_sparse_array"] = Cb((c, a) => DynValue.NewTuple(DynValue.False, DynValue.NewNumber(2), DynValue.NewNumber(10)), "encode_sparse_array");
        t["encode_max_depth"] = Cb((c, a) => DynValue.NewNumber(1000), "encode_max_depth");
        t["decode_max_depth"] = Cb((c, a) => DynValue.NewNumber(1000), "decode_max_depth");
        t["encode_number_precision"] = Cb((c, a) => DynValue.NewNumber(14), "encode_number_precision");
        t["encode_keep_buffer"] = Cb((c, a) => DynValue.True, "encode_keep_buffer");
        t["encode_invalid_numbers"] = Cb((c, a) => DynValue.False, "encode_invalid_numbers");
        t["decode_invalid_numbers"] = Cb((c, a) => DynValue.True, "decode_invalid_numbers");
        return t;
    }

    private static void JsonEncode(LuaEngine e, DynValue v, StringBuilder sb, int depth)
    {
        switch (v.Type)
        {
            case DataType.Nil:
            case DataType.Void:
                sb.Append("null");
                return;
            case DataType.Boolean:
                sb.Append(v.Boolean ? "true" : "false");
                return;
            case DataType.Number:
                if (double.IsNaN(v.Number) || double.IsInfinity(v.Number))
                    throw new ScriptRuntimeException("Cannot serialise number: must not be NaN or Inf");
                sb.Append(LuaNumbers.FormatLua(v.Number));
                return;
            case DataType.String:
                JsonString(v.String, sb);
                return;
            case DataType.UserData when IsNull(e, v):
                sb.Append("null");
                return;
            case DataType.Table:
                break;
            default:
                throw new ScriptRuntimeException($"Cannot serialise {v.Type.ToLuaTypeString()}: type not supported");
        }
        if (depth >= 1000) throw new ScriptRuntimeException($"Cannot serialise, excessive nesting ({depth + 1})");
        var t = v.Table;
        // array detection (lua_array_length)
        double max = 0;
        int items = 0;
        bool isArray = true;
        foreach (var p in t.Pairs)
        {
            if (p.Key.Type == DataType.Number && p.Key.Number >= 1 && p.Key.Number == Math.Floor(p.Key.Number))
            {
                if (p.Key.Number > max) max = p.Key.Number;
                items++;
            }
            else { isArray = false; break; }
        }
        if (isArray && max > items * 2 && max > 10)
            throw new ScriptRuntimeException("Cannot serialise table: excessively sparse array");
        if (isArray && items > 0)
        {
            sb.Append('[');
            for (int i = 1; i <= (int)max; i++)
            {
                if (i > 1) sb.Append(',');
                JsonEncode(e, t.Get(i), sb, depth + 1);
            }
            sb.Append(']');
            return;
        }
        sb.Append('{');
        bool first = true;
        foreach (var p in t.Pairs)
        {
            string key;
            if (p.Key.Type == DataType.String) key = p.Key.String;
            else if (p.Key.Type == DataType.Number) key = LuaNumbers.FormatLua(p.Key.Number);
            else throw new ScriptRuntimeException("Cannot serialise table: table key must be a number or string");
            if (!first) sb.Append(',');
            first = false;
            JsonString(key, sb);
            sb.Append(':');
            JsonEncode(e, p.Value, sb, depth + 1);
        }
        sb.Append('}');
    }

    private static void JsonString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '/': sb.Append("\\/"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20 || ch == 0x7f) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }

    private sealed class JsonParser(LuaEngine e, string s)
    {
        public int Pos;

        public void SkipWs()
        {
            while (Pos < s.Length && s[Pos] is ' ' or '\t' or '\n' or '\r') Pos++;
        }

        public string TokenName()
        {
            if (Pos >= s.Length) return "T_END";
            return s[Pos] switch
            {
                '{' => "T_OBJ_BEGIN", '}' => "T_OBJ_END", '[' => "T_ARR_BEGIN", ']' => "T_ARR_END",
                ',' => "T_COMMA", ':' => "T_COLON", '"' => "T_STRING",
                _ => char.IsAsciiDigit(s[Pos]) || s[Pos] == '-' ? "T_NUMBER" : "invalid token",
            };
        }

        private ScriptRuntimeException Expected(string what) => new($"Expected {what} but found {TokenName()} at character {Pos + 1}");

        public DynValue ParseValue(int depth)
        {
            if (depth > 1000) throw new ScriptRuntimeException($"Found too many nested data structures ({depth}) at character {Pos + 1}");
            SkipWs();
            if (Pos >= s.Length) throw Expected("value");
            char ch = s[Pos];
            if (ch == '{')
            {
                Pos++;
                var t = new Table(e.Lua);
                SkipWs();
                if (Pos < s.Length && s[Pos] == '}') { Pos++; return DynValue.NewTable(t); }
                while (true)
                {
                    SkipWs();
                    if (Pos >= s.Length || s[Pos] != '"') throw Expected("object key string");
                    var key = ParseString();
                    SkipWs();
                    if (Pos >= s.Length || s[Pos] != ':') throw Expected("colon");
                    Pos++;
                    var val = ParseValue(depth + 1);
                    t.Set(key, val);
                    SkipWs();
                    if (Pos < s.Length && s[Pos] == ',') { Pos++; continue; }
                    if (Pos < s.Length && s[Pos] == '}') { Pos++; return DynValue.NewTable(t); }
                    throw Expected("comma or object end");
                }
            }
            if (ch == '[')
            {
                Pos++;
                var t = new Table(e.Lua);
                SkipWs();
                if (Pos < s.Length && s[Pos] == ']') { Pos++; return DynValue.NewTable(t); }
                int i = 1;
                while (true)
                {
                    t.Set(i++, ParseValue(depth + 1));
                    SkipWs();
                    if (Pos < s.Length && s[Pos] == ',') { Pos++; continue; }
                    if (Pos < s.Length && s[Pos] == ']') { Pos++; return DynValue.NewTable(t); }
                    throw Expected("comma or array end");
                }
            }
            if (ch == '"') return DynValue.NewString(ParseString());
            if (string.CompareOrdinal(s, Pos, "true", 0, 4) == 0) { Pos += 4; return DynValue.True; }
            if (string.CompareOrdinal(s, Pos, "false", 0, 5) == 0) { Pos += 5; return DynValue.False; }
            if (string.CompareOrdinal(s, Pos, "null", 0, 4) == 0) { Pos += 4; return e.NullValue; }
            if (ch == '-' || char.IsAsciiDigit(ch))
            {
                int start = Pos;
                Pos++;
                while (Pos < s.Length && (char.IsAsciiDigit(s[Pos]) || s[Pos] is '.' or 'e' or 'E' or '+' or '-')) Pos++;
                var num = s[start..Pos];
                if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return DynValue.NewNumber(d);
                Pos = start;
            }
            throw Expected("value");
        }

        private string ParseString()
        {
            Pos++; // opening quote
            var sb = new StringBuilder();
            while (true)
            {
                if (Pos >= s.Length) throw new ScriptRuntimeException($"Expected object key string but found invalid token at character {Pos + 1}");
                char ch = s[Pos++];
                if (ch == '"') break;
                if (ch != '\\') { sb.Append(ch); continue; }
                if (Pos >= s.Length) break;
                char esc = s[Pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                    {
                        int cp = Hex4();
                        if (cp >= 0xD800 && cp <= 0xDBFF && Pos + 1 < s.Length && s[Pos] == '\\' && s[Pos + 1] == 'u')
                        {
                            Pos += 2;
                            int lo = Hex4();
                            cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                        }
                        // UTF-8 encode into binary string
                        sb.Append(RStr.FromBytes(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(cp is >= 0xD800 and <= 0xDFFF ? 0xFFFD : cp))));
                        break;
                    }
                    default:
                        throw new ScriptRuntimeException($"Expected value but found invalid escape code at character {Pos}");
                }
            }
            return sb.ToString();
        }

        private int Hex4()
        {
            if (Pos + 4 > s.Length || !int.TryParse(s.AsSpan(Pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
                throw new ScriptRuntimeException($"Expected value but found invalid unicode escape code at character {Pos}");
            Pos += 4;
            return v;
        }
    }

    // =============================================================== cmsgpack

    public static Table CreateCmsgpack(LuaEngine e)
    {
        var t = new Table(e.Lua);
        t["pack"] = Cb((c, a) =>
        {
            if (a.Count == 0) throw new ScriptRuntimeException("MessagePack pack needs input.");
            var buf = new List<byte>();
            for (int i = 0; i < a.Count; i++) MpEncode(e, a[i], buf, 0);
            return DynValue.NewString(RStr.FromBytes(buf.ToArray()));
        }, "pack");
        t["unpack"] = Cb((c, a) =>
        {
            var s = a.Count > 0 && a[0].Type == DataType.String ? a[0].String : throw new ScriptRuntimeException("MessagePack unpack needs input.");
            int pos = 0;
            var res = new List<DynValue>();
            while (pos < s.Length) res.Add(MpDecode(e, s, ref pos));
            return res.Count == 1 ? res[0] : DynValue.NewTuple(res.ToArray());
        }, "unpack");
        t["unpack_one"] = Cb((c, a) =>
        {
            var s = a.Count > 0 && a[0].Type == DataType.String ? a[0].String : throw new ScriptRuntimeException("MessagePack unpack needs input.");
            int pos = a.Count > 1 && a[1].Type == DataType.Number ? (int)a[1].Number : 0;
            var v = MpDecode(e, s, ref pos);
            return DynValue.NewTuple(DynValue.NewNumber(pos >= s.Length ? -1 : pos), v);
        }, "unpack_one");
        return t;
    }

    private static void BE(List<byte> b, ulong v, int bytes)
    {
        for (int i = bytes - 1; i >= 0; i--) b.Add((byte)(v >> (i * 8)));
    }

    private static void MpEncode(LuaEngine e, DynValue v, List<byte> b, int depth)
    {
        switch (v.Type)
        {
            case DataType.Boolean:
                b.Add(v.Boolean ? (byte)0xc3 : (byte)0xc2);
                return;
            case DataType.Number:
            {
                double d = v.Number;
                if (!double.IsInfinity(d) && !double.IsNaN(d) && d == Math.Floor(d) && d >= -9.2233720368547758E18 && d < 1.8446744073709552E19)
                {
                    if (d >= 0)
                    {
                        ulong u = (ulong)d;
                        if (u < 128) b.Add((byte)u);
                        else if (u <= 0xff) { b.Add(0xcc); BE(b, u, 1); }
                        else if (u <= 0xffff) { b.Add(0xcd); BE(b, u, 2); }
                        else if (u <= 0xffffffff) { b.Add(0xce); BE(b, u, 4); }
                        else { b.Add(0xcf); BE(b, u, 8); }
                    }
                    else
                    {
                        long l = (long)d;
                        if (l >= -32) b.Add((byte)(sbyte)l);
                        else if (l >= -128) { b.Add(0xd0); BE(b, (ulong)l, 1); }
                        else if (l >= -32768) { b.Add(0xd1); BE(b, (ulong)l, 2); }
                        else if (l >= int.MinValue) { b.Add(0xd2); BE(b, (ulong)l, 4); }
                        else { b.Add(0xd3); BE(b, (ulong)l, 8); }
                    }
                }
                else
                {
                    float f = (float)d;
                    if (f == d || double.IsNaN(d)) { b.Add(0xca); BE(b, BitConverter.SingleToUInt32Bits(f), 4); }
                    else { b.Add(0xcb); BE(b, BitConverter.DoubleToUInt64Bits(d), 8); }
                }
                return;
            }
            case DataType.String:
            {
                var s = v.String;
                int n = s.Length;
                if (n < 32) b.Add((byte)(0xa0 | n));
                else if (n <= 0xff) { b.Add(0xd9); BE(b, (ulong)n, 1); }
                else if (n <= 0xffff) { b.Add(0xda); BE(b, (ulong)n, 2); }
                else { b.Add(0xdb); BE(b, (ulong)n, 4); }
                foreach (var ch in s) b.Add((byte)ch);
                return;
            }
            case DataType.Table when depth < 16:
            {
                var t = v.Table;
                int count = 0;
                double max = 0;
                bool arr = true;
                foreach (var p in t.Pairs)
                {
                    count++;
                    if (p.Key.Type == DataType.Number && p.Key.Number >= 1 && p.Key.Number == Math.Floor(p.Key.Number)) max = Math.Max(max, p.Key.Number);
                    else arr = false;
                }
                if (arr && max == count)
                {
                    if (count < 16) b.Add((byte)(0x90 | count));
                    else if (count <= 0xffff) { b.Add(0xdc); BE(b, (ulong)count, 2); }
                    else { b.Add(0xdd); BE(b, (ulong)count, 4); }
                    for (int i = 1; i <= count; i++) MpEncode(e, t.Get(i), b, depth + 1);
                }
                else
                {
                    if (count < 16) b.Add((byte)(0x80 | count));
                    else if (count <= 0xffff) { b.Add(0xde); BE(b, (ulong)count, 2); }
                    else { b.Add(0xdf); BE(b, (ulong)count, 4); }
                    foreach (var p in t.Pairs) { MpEncode(e, p.Key, b, depth + 1); MpEncode(e, p.Value, b, depth + 1); }
                }
                return;
            }
            default:
                b.Add(0xc0);
                return;
        }
    }

    private static ulong ReadBE(string s, ref int pos, int n)
    {
        if (pos + n > s.Length) throw new ScriptRuntimeException("Missing bytes in input.");
        ulong v = 0;
        for (int i = 0; i < n; i++) v = (v << 8) | (byte)s[pos++];
        return v;
    }

    private static DynValue MpDecode(LuaEngine e, string s, ref int pos)
    {
        if (pos >= s.Length) throw new ScriptRuntimeException("Missing bytes in input.");
        byte b = (byte)s[pos++];
        if (b <= 0x7f) return DynValue.NewNumber(b);
        if (b >= 0xe0) return DynValue.NewNumber((sbyte)b);
        if ((b & 0xe0) == 0xa0) return MpStr(s, ref pos, b & 0x1f);
        if ((b & 0xf0) == 0x90) return MpArr(e, s, ref pos, b & 0x0f);
        if ((b & 0xf0) == 0x80) return MpMap(e, s, ref pos, b & 0x0f);
        switch (b)
        {
            case 0xc0: return DynValue.Nil;
            case 0xc2: return DynValue.False;
            case 0xc3: return DynValue.True;
            case 0xcc: return DynValue.NewNumber(ReadBE(s, ref pos, 1));
            case 0xcd: return DynValue.NewNumber(ReadBE(s, ref pos, 2));
            case 0xce: return DynValue.NewNumber(ReadBE(s, ref pos, 4));
            case 0xcf: return DynValue.NewNumber(ReadBE(s, ref pos, 8));
            case 0xd0: return DynValue.NewNumber((sbyte)ReadBE(s, ref pos, 1));
            case 0xd1: return DynValue.NewNumber((short)ReadBE(s, ref pos, 2));
            case 0xd2: return DynValue.NewNumber((int)ReadBE(s, ref pos, 4));
            case 0xd3: return DynValue.NewNumber((long)ReadBE(s, ref pos, 8));
            case 0xca: return DynValue.NewNumber(BitConverter.UInt32BitsToSingle((uint)ReadBE(s, ref pos, 4)));
            case 0xcb: return DynValue.NewNumber(BitConverter.UInt64BitsToDouble(ReadBE(s, ref pos, 8)));
            case 0xd9: case 0xc4: return MpStr(s, ref pos, (int)ReadBE(s, ref pos, 1));
            case 0xda: case 0xc5: return MpStr(s, ref pos, (int)ReadBE(s, ref pos, 2));
            case 0xdb: case 0xc6: return MpStr(s, ref pos, (int)ReadBE(s, ref pos, 4));
            case 0xdc: return MpArr(e, s, ref pos, (int)ReadBE(s, ref pos, 2));
            case 0xdd: return MpArr(e, s, ref pos, (int)ReadBE(s, ref pos, 4));
            case 0xde: return MpMap(e, s, ref pos, (int)ReadBE(s, ref pos, 2));
            case 0xdf: return MpMap(e, s, ref pos, (int)ReadBE(s, ref pos, 4));
            default: throw new ScriptRuntimeException("Bad data format in input.");
        }
    }

    private static DynValue MpStr(string s, ref int pos, int n)
    {
        if (pos + n > s.Length) throw new ScriptRuntimeException("Missing bytes in input.");
        var r = s.Substring(pos, n);
        pos += n;
        return DynValue.NewString(r);
    }

    private static DynValue MpArr(LuaEngine e, string s, ref int pos, int n)
    {
        var t = new Table(e.Lua);
        for (int i = 1; i <= n; i++) t.Set(i, MpDecode(e, s, ref pos));
        return DynValue.NewTable(t);
    }

    private static DynValue MpMap(LuaEngine e, string s, ref int pos, int n)
    {
        var t = new Table(e.Lua);
        for (int i = 0; i < n; i++)
        {
            var k = MpDecode(e, s, ref pos);
            var v = MpDecode(e, s, ref pos);
            if (!k.IsNil()) t.Set(k, v);
        }
        return DynValue.NewTable(t);
    }

    // =============================================================== bit (LuaBitOp)

    private static int ToBit(CallbackArguments a, int i, string fn)
    {
        var v = i < a.Count ? a[i] : DynValue.Nil;
        var n = v.Type == DataType.Number ? v.Number : v.CastToNumber() ?? throw new ScriptRuntimeException($"bad argument #{i + 1} to '{fn}' (number expected, got {(i >= a.Count ? "no value" : v.Type.ToLuaTypeString())})");
        // LuaBitOp: x + 2^52 + 2^51 trick == round half to even, then take the low 32 bits
        double r = Math.Round(n, MidpointRounding.ToEven);
        if (double.IsNaN(r) || double.IsInfinity(r)) return 0;
        double m = r % 4294967296.0;
        if (m < 0) m += 4294967296.0;
        return unchecked((int)(uint)m);
    }

    private static DynValue N(int v) => DynValue.NewNumber(v);

    public static Table CreateBit(LuaEngine e)
    {
        var t = new Table(e.Lua);
        t["tobit"] = Cb((c, a) => N(ToBit(a, 0, "tobit")), "tobit");
        t["bnot"] = Cb((c, a) => N(~ToBit(a, 0, "bnot")), "bnot");
        t["band"] = Cb((c, a) => { int r = ToBit(a, 0, "band"); for (int i = 1; i < a.Count; i++) r &= ToBit(a, i, "band"); return N(r); }, "band");
        t["bor"] = Cb((c, a) => { int r = ToBit(a, 0, "bor"); for (int i = 1; i < a.Count; i++) r |= ToBit(a, i, "bor"); return N(r); }, "bor");
        t["bxor"] = Cb((c, a) => { int r = ToBit(a, 0, "bxor"); for (int i = 1; i < a.Count; i++) r ^= ToBit(a, i, "bxor"); return N(r); }, "bxor");
        t["lshift"] = Cb((c, a) => N(ToBit(a, 0, "lshift") << (ToBit(a, 1, "lshift") & 31)), "lshift");
        t["rshift"] = Cb((c, a) => N((int)((uint)ToBit(a, 0, "rshift") >> (ToBit(a, 1, "rshift") & 31))), "rshift");
        t["arshift"] = Cb((c, a) => N(ToBit(a, 0, "arshift") >> (ToBit(a, 1, "arshift") & 31)), "arshift");
        t["rol"] = Cb((c, a) => N((int)uint.RotateLeft((uint)ToBit(a, 0, "rol"), ToBit(a, 1, "rol") & 31)), "rol");
        t["ror"] = Cb((c, a) => N((int)uint.RotateRight((uint)ToBit(a, 0, "ror"), ToBit(a, 1, "ror") & 31)), "ror");
        t["bswap"] = Cb((c, a) => N(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(ToBit(a, 0, "bswap"))), "bswap");
        t["tohex"] = Cb((c, a) =>
        {
            int x = ToBit(a, 0, "tohex");
            int n = a.Count > 1 && !a[1].IsNil() ? ToBit(a, 1, "tohex") : 8;
            bool upper = n < 0;
            if (n < 0) n = -n;
            if (n > 8) n = 8;
            var hex = ((uint)x).ToString(upper ? "X8" : "x8");
            return DynValue.NewString(hex[(8 - n)..]);
        }, "tohex");
        return t;
    }

    // =============================================================== struct

    public static Table CreateStruct(LuaEngine e)
    {
        var t = new Table(e.Lua);
        t["pack"] = Cb((c, a) => StructPack(a), "pack");
        t["unpack"] = Cb((c, a) => StructUnpack(a), "unpack");
        t["size"] = Cb((c, a) => DynValue.NewNumber(StructSize(LuaEngine.CheckString(a, 0, "size"))), "size");
        return t;
    }

    private sealed class StructFmt(string fmt)
    {
        public int Pos;
        public bool Little = true;
        public int MaxAlign = 1;
        public bool Done => Pos >= fmt.Length;
        public char Next() => fmt[Pos++];

        public int ReadNum(int def)
        {
            if (Pos >= fmt.Length || !char.IsAsciiDigit(fmt[Pos])) return def;
            int n = 0;
            while (Pos < fmt.Length && char.IsAsciiDigit(fmt[Pos])) n = n * 10 + (fmt[Pos++] - '0');
            return n;
        }

        /// <summary>Handles option characters that do not produce data. Returns item size or -1 for controls.</summary>
        public int OptSize(char opt)
        {
            switch (opt)
            {
                case 'B': case 'b': return 1;
                case 'H': case 'h': return 2;
                case 'L': case 'l': case 'T': return 8;
                case 'f': return 4;
                case 'd': return 8;
                case 'x': return 1;
                case 'c': return ReadNum(1);
                case 'i': case 'I':
                {
                    int sz = ReadNum(4);
                    if (sz > 8) throw new ScriptRuntimeException($"integral size {sz} is larger than limit of 8");
                    return sz;
                }
                default: return 0;
            }
        }

        public int Align(int size, int total)
        {
            int align = Math.Min(size, MaxAlign);
            if (align <= 1 || (align & (align - 1)) != 0) return 0;
            return (align - (total & (align - 1))) & (align - 1);
        }

        public bool Control(char opt)
        {
            switch (opt)
            {
                case ' ': return true;
                case '>': Little = false; return true;
                case '<': Little = true; return true;
                case '=': Little = true; return true;
                case '!': MaxAlign = ReadNum(8); return true;
                default: return false;
            }
        }
    }

    private static void PutInt(List<byte> b, long v, int size, bool little)
    {
        for (int i = 0; i < size; i++)
        {
            int shift = (little ? i : size - 1 - i) * 8;
            b.Add(shift < 64 ? (byte)(v >> shift) : (byte)(v < 0 ? 0xff : 0));
        }
    }

    private static DynValue StructPack(CallbackArguments a)
    {
        var f = new StructFmt(LuaEngine.CheckString(a, 0, "pack"));
        var b = new List<byte>();
        int arg = 1;
        while (!f.Done)
        {
            char opt = f.Next();
            if (f.Control(opt)) continue;
            int size = f.OptSize(opt);
            int pad = f.Align(size, b.Count);
            for (int i = 0; i < pad; i++) b.Add(0);
            switch (opt)
            {
                case 'b': case 'B': case 'h': case 'H': case 'l': case 'L': case 'T': case 'i': case 'I':
                {
                    var n = arg < a.Count ? a[arg].CastToNumber() : null;
                    if (n == null) throw new ScriptRuntimeException($"bad argument #{arg + 1} to 'pack' (number expected, got {(arg < a.Count ? a[arg].Type.ToLuaTypeString() : "no value")})");
                    arg++;
                    PutInt(b, LuaNumbers.ToLong(n.Value), size, f.Little);
                    break;
                }
                case 'x': b.Add(0); break;
                case 'f': case 'd':
                {
                    var n = arg < a.Count ? a[arg].CastToNumber() : null;
                    if (n == null) throw new ScriptRuntimeException($"bad argument #{arg + 1} to 'pack' (number expected, got {(arg < a.Count ? a[arg].Type.ToLuaTypeString() : "no value")})");
                    arg++;
                    var bytes = opt == 'f' ? BitConverter.GetBytes((float)n.Value) : BitConverter.GetBytes(n.Value);
                    if (BitConverter.IsLittleEndian != f.Little) Array.Reverse(bytes);
                    b.AddRange(bytes);
                    break;
                }
                case 'c': case 's':
                {
                    var s = LuaEngine.CheckString(a, arg, "pack");
                    arg++;
                    int l = s.Length;
                    if (opt == 'c' && size == 0) size = l;
                    if (opt == 'c' && l < size) throw new ScriptRuntimeException($"bad argument #{arg} to 'pack' (string too short)");
                    int take = opt == 'c' ? size : l;
                    for (int i = 0; i < take; i++) b.Add((byte)s[i]);
                    if (opt == 's') b.Add(0);
                    break;
                }
                default:
                    throw new ScriptRuntimeException($"invalid format option '{opt}'");
            }
        }
        return DynValue.NewString(RStr.FromBytes(b.ToArray()));
    }

    private static DynValue StructUnpack(CallbackArguments a)
    {
        var f = new StructFmt(LuaEngine.CheckString(a, 0, "unpack"));
        var data = LuaEngine.CheckString(a, 1, "unpack");
        int pos = a.Count > 2 && !a[2].IsNil() ? (int)(a[2].CastToNumber() ?? 1) - 1 : 0;
        if (pos < 0) throw new ScriptRuntimeException("bad argument #3 to 'unpack' (offset must be 1 or greater)");
        var res = new List<DynValue>();
        long lastInt = 0;
        while (!f.Done)
        {
            char opt = f.Next();
            if (f.Control(opt)) continue;
            int size = f.OptSize(opt);
            pos += f.Align(size, pos);
            if (opt == 'c' && size == 0)
            {
                if (res.Count == 0 || res[^1].Type != DataType.Number) throw new ScriptRuntimeException("format 'c0' needs a previous size");
                size = (int)lastInt;
                res.RemoveAt(res.Count - 1);
            }
            if (opt != 's' && pos + size > data.Length) throw new ScriptRuntimeException("bad argument #2 to 'unpack' (data string too short)");
            switch (opt)
            {
                case 'b': case 'B': case 'h': case 'H': case 'l': case 'L': case 'T': case 'i': case 'I':
                {
                    ulong v = 0;
                    for (int i = 0; i < size; i++)
                    {
                        int idx = f.Little ? pos + size - 1 - i : pos + i;
                        v = (v << 8) | (byte)data[idx];
                    }
                    double num;
                    bool signed = opt is 'b' or 'h' or 'l' or 'i';
                    if (signed && size < 8 && (v & (1UL << (size * 8 - 1))) != 0) num = (long)(v | (~0UL << (size * 8)));
                    else if (signed) num = (long)v;
                    else num = v;
                    lastInt = (long)num;
                    res.Add(DynValue.NewNumber(num));
                    pos += size;
                    break;
                }
                case 'x': pos += 1; break;
                case 'f': case 'd':
                {
                    var bytes = RStr.ToBytes(data.Substring(pos, size));
                    if (BitConverter.IsLittleEndian != f.Little) Array.Reverse(bytes);
                    res.Add(DynValue.NewNumber(opt == 'f' ? BitConverter.ToSingle(bytes) : BitConverter.ToDouble(bytes)));
                    pos += size;
                    break;
                }
                case 'c':
                    res.Add(DynValue.NewString(data.Substring(pos, size)));
                    pos += size;
                    break;
                case 's':
                {
                    int end = data.IndexOf('\0', pos);
                    if (end < 0) throw new ScriptRuntimeException("unfinished string in data");
                    res.Add(DynValue.NewString(data[pos..end]));
                    pos = end + 1;
                    break;
                }
                default:
                    throw new ScriptRuntimeException($"invalid format option '{opt}'");
            }
        }
        res.Add(DynValue.NewNumber(pos + 1));
        return DynValue.NewTuple(res.ToArray());
    }

    private static int StructSize(string fmt)
    {
        var f = new StructFmt(fmt);
        int total = 0;
        while (!f.Done)
        {
            char opt = f.Next();
            if (f.Control(opt)) continue;
            int size = f.OptSize(opt);
            if (opt == 's' || (opt == 'c' && size == 0)) throw new ScriptRuntimeException("options 'c0' - 's' have undefined sizes");
            if (size == 0 && opt != 'c') throw new ScriptRuntimeException($"invalid format option '{opt}'");
            total += f.Align(size, total) + size;
        }
        return total;
    }
}
