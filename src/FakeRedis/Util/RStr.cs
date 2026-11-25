using System.Globalization;
using System.Text;

namespace FakeRedis;

/// <summary>
/// Redis strings are binary safe. Inside FakeRedis every Redis string (key, value, field, member...)
/// is held as a .NET string whose chars are the raw bytes (Latin1, 1 char == 1 byte, 0..255).
/// Ordinal comparison of such strings equals Redis' memcmp ordering.
/// Use <see cref="FromUtf8"/>/<see cref="ToUtf8"/> only when converting human text (web UI, Lua source...).
/// </summary>
public static class RStr
{
    public static readonly Encoding Latin1 = Encoding.Latin1;

    public static string FromBytes(ReadOnlySpan<byte> b) => Latin1.GetString(b);
    public static byte[] ToBytes(string s) => Latin1.GetBytes(s);

    /// <summary>Normal .NET text -> binary string holding its UTF-8 bytes.</summary>
    public static string FromUtf8(string text) => Latin1.GetString(Encoding.UTF8.GetBytes(text));

    /// <summary>Binary string -> .NET text by decoding bytes as UTF-8.</summary>
    public static string ToUtf8(string bin) => Encoding.UTF8.GetString(ToBytes(bin));

    public static bool IsValidUtf8(string bin)
    {
        try { new UTF8Encoding(false, true).GetString(ToBytes(bin)); return true; }
        catch { return false; }
    }

    /// <summary>Strict integer parsing identical to Redis string2ll (no spaces, no '+', no leading zeros).</summary>
    public static bool TryParseLong(string s, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 20) return false;
        if (s.Length == 1 && s[0] == '0') return true;
        int i = 0;
        bool neg = false;
        if (s[0] == '-') { neg = true; i = 1; if (s.Length == 1) return false; }
        if (s[i] < '1' || s[i] > '9') return false;
        ulong v = 0;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c < '0' || c > '9') return false;
            ulong d = (ulong)(c - '0');
            if (v > (ulong.MaxValue - d) / 10) return false;
            v = v * 10 + d;
        }
        if (neg)
        {
            if (v > (ulong)long.MaxValue + 1) return false;
            value = v == (ulong)long.MaxValue + 1 ? long.MinValue : -(long)v;
        }
        else
        {
            if (v > long.MaxValue) return false;
            value = (long)v;
        }
        return true;
    }

    /// <summary>
    /// Redis string2d / getDoubleFromObject: strtod over the whole string (decimal or hex, inf/infinity), no leading or
    /// trailing space, no NaN, and no overflow (ERANGE to HUGE_VAL) or underflow to zero.
    /// </summary>
    public static bool TryParseDouble(string s, out double value)
    {
        value = 0;
        if (s.Length == 0 || IsCSpace(s[0]) || IsCSpace(s[^1])) return false;
        var l = s.ToLowerInvariant();
        bool neg = l[0] == '-';
        var body = l[0] is '+' or '-' ? l[1..] : l;
        if (body is "inf" or "infinity") { value = neg ? double.NegativeInfinity : double.PositiveInfinity; return true; }
        if (body.StartsWith("0x")) return TryParseHexDouble(body[2..], neg, out value);
        if (body.Length == 0 || !(char.IsAsciiDigit(body[0]) || body[0] == '.')) return false;
        if (!double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value))
            return false;
        if (double.IsInfinity(value)) return false;                                   // overflow
        if (value == 0 && body.TakeWhile(c => c != 'e').Any(c => c is >= '1' and <= '9')) return false; // underflow
        return true;
    }

    /// <summary>strtod hex form after "0x": hex digits with optional '.', optional binary exponent "p[+-]N".</summary>
    private static bool TryParseHexDouble(string h, bool neg, out double value)
    {
        value = 0;
        System.Numerics.BigInteger mant = 0;
        int i = 0, digits = 0, frac = 0;
        bool dot = false;
        for (; i < h.Length; i++)
        {
            if (h[i] == '.' && !dot) { dot = true; continue; }
            int d = char.IsAsciiHexDigit(h[i]) ? Convert.ToInt32(h[i].ToString(), 16) : -1;
            if (d < 0) break;
            mant = mant * 16 + d;
            digits++;
            if (dot) frac++;
        }
        if (digits == 0) return false;
        long exp = 0;
        if (i < h.Length && h[i] == 'p')
        {
            if (!long.TryParse(h[(i + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exp)) return false;
            i = h.Length;
        }
        if (i != h.Length) return false;
        value = Math.ScaleB((double)mant, (int)Math.Clamp(exp - 4L * frac, -100000, 100000));
        if (neg) value = -value;
        return !double.IsInfinity(value) && (value != 0 || mant.IsZero);
    }

    private static bool IsCSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    /// <summary>
    /// Redis d2string: integers within +-LLONG_MAX/2 printed as integers (double2ll), otherwise fpconv_dtoa layout.
    /// Digits are .NET's shortest round-trip digits; Redis' grisu2 may rarely pick a different last digit (assumption).
    /// </summary>
    public static string FormatDouble(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        if (d >= -4611686018427387903.0 && d <= 4611686018427387903.0 && d == Math.Floor(d))
            return ((long)d).ToString(CultureInfo.InvariantCulture);

        // shortest digits and decimal exponent K: |d| = digits * 10^K
        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        int ePos = r.IndexOf('E');
        int K = ePos < 0 ? 0 : int.Parse(r[(ePos + 1)..], CultureInfo.InvariantCulture);
        var mant = ePos < 0 ? r : r[..ePos];
        int dot = mant.IndexOf('.');
        if (dot >= 0) { K -= mant.Length - dot - 1; mant = mant.Remove(dot, 1); }
        mant = mant.TrimStart('0');
        int trimmed = mant.Length - mant.TrimEnd('0').Length;
        var digits = mant[..^trimmed];
        K += trimmed;
        return (d < 0 ? "-" : "") + FpconvEmitDigits(digits, K);
    }

    /// <summary>emit_digits() of Redis' fpconv_dtoa.c.</summary>
    private static string FpconvEmitDigits(string digits, int K)
    {
        int nd = digits.Length;
        int exp = Math.Abs(K + nd - 1);
        if (K >= 0 && exp < nd + 7) return digits + new string('0', K);
        if (K < 0 && (K > -7 || exp < 4))
        {
            int offset = nd - Math.Abs(K);
            return offset <= 0 ? "0." + new string('0', -offset) + digits : digits[..offset] + "." + digits[offset..];
        }
        var sb = new StringBuilder();
        sb.Append(digits[0]);
        if (nd > 1) sb.Append('.').Append(digits, 1, nd - 1);
        sb.Append('e').Append(K + nd - 1 < 0 ? '-' : '+').Append(exp);
        return sb.ToString();
    }

    public static string FormatLong(long v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>Redis glob-style pattern matching (stringmatchlen).</summary>
    public static bool GlobMatch(string pattern, string str, bool nocase = false)
        => GlobMatch(pattern.AsSpan(), str.AsSpan(), nocase, 0);

    private static bool GlobMatch(ReadOnlySpan<char> p, ReadOnlySpan<char> s, bool nocase, int nesting)
    {
        if (nesting > 1000) return false;
        while (p.Length > 0 && s.Length > 0)
        {
            switch (p[0])
            {
                case '*':
                    while (p.Length > 1 && p[1] == '*') p = p[1..];
                    if (p.Length == 1) return true;
                    for (int i = 0; i <= s.Length; i++)
                        if (GlobMatch(p[1..], s[i..], nocase, nesting + 1)) return true;
                    return false;
                case '?':
                    s = s[1..];
                    break;
                case '[':
                {
                    p = p[1..];
                    bool not = p.Length > 0 && p[0] == '^';
                    if (not) p = p[1..];
                    bool match = false;
                    while (true)
                    {
                        if (p.Length == 0) break;
                        if (p[0] == '\\' && p.Length >= 2)
                        {
                            p = p[1..];
                            if (p[0] == s[0]) match = true; // escaped chars compare case-sensitively in Redis
                        }
                        else if (p[0] == ']') break;
                        else if (p.Length >= 3 && p[1] == '-')
                        {
                            char start = p[0], end = p[2], c = s[0];
                            if (start > end) (start, end) = (end, start);
                            if (nocase) { start = char.ToLowerInvariant(start); end = char.ToLowerInvariant(end); c = char.ToLowerInvariant(c); }
                            p = p[2..];
                            if (c >= start && c <= end) match = true;
                        }
                        else if (Eq(p[0], s[0], nocase)) match = true;
                        p = p[1..];
                    }
                    if (p.Length == 0) p = "]".AsSpan(); // unterminated '[': Redis ends the class at the pattern end
                    if (not) match = !match;
                    if (!match) return false;
                    s = s[1..];
                    break;
                }
                case '\\':
                    if (p.Length >= 2) p = p[1..];
                    goto default;
                default:
                    if (!Eq(p[0], s[0], nocase)) return false;
                    s = s[1..];
                    break;
            }
            p = p[1..];
            if (s.Length == 0)
            {
                while (p.Length > 0 && p[0] == '*') p = p[1..];
                break;
            }
        }
        return p.Length == 0 && s.Length == 0;
    }

    private static bool Eq(char a, char b, bool nocase)
        => nocase ? char.ToLowerInvariant(a) == char.ToLowerInvariant(b) : a == b;

    /// <summary>Hex dump-ish escaping used by redis-cli style quoting (for MONITOR / CLIENT LIST etc).</summary>
    public static string Repr(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\a': sb.Append("\\a"); break;
                case '\b': sb.Append("\\b"); break;
                default:
                    if (c < 32 || c >= 127) sb.Append("\\x").Append(((int)c).ToString("x2"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
