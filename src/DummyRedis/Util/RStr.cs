using System.Globalization;
using System.Text;

namespace DummyRedis;

/// <summary>
/// Redis strings are binary safe. Inside DummyRedis every Redis string (key, value, field, member...)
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

    /// <summary>Double parsing similar to Redis (strtod; accepts inf/-inf/+inf, rejects nan and spaces).</summary>
    public static bool TryParseDouble(string s, out double value)
    {
        value = 0;
        if (s.Length == 0 || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])) return false;
        var l = s.ToLowerInvariant();
        switch (l)
        {
            case "inf": case "+inf": case "infinity": case "+infinity": value = double.PositiveInfinity; return true;
            case "-inf": case "-infinity": value = double.NegativeInfinity; return true;
        }
        if (l.Contains("nan")) return false;
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        return !double.IsNaN(value);
    }

    /// <summary>Format a double the way Redis replies with it (shortest round-trip, "inf"/"-inf").</summary>
    public static string FormatDouble(double d)
    {
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (double.IsNaN(d)) return "nan";
        if (d == 0) return d.Equals(-0.0) && double.IsNegative(d) ? "-0" : "0";
        if (Math.Abs(d) < 1e17 && d == Math.Floor(d)) return ((long)d).ToString(CultureInfo.InvariantCulture);
        var r = d.ToString("R", CultureInfo.InvariantCulture);
        // .NET uses "E+17" style; Redis uses "e+17"
        if (r.Contains('E'))
        {
            r = r.Replace("E", "e");
            int e = r.IndexOf('e');
            if (e >= 0 && e + 1 < r.Length && r[e + 1] != '-' && r[e + 1] != '+') r = r.Insert(e + 1, "+");
        }
        return r;
    }

    /// <summary>Format for INCRBYFLOAT / HINCRBYFLOAT results (long double %.17Lg, no exponent, trailing zeros removed).</summary>
    public static string FormatLongDouble(double d)
    {
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        if (s.Contains('E'))
        {
            s = ((decimal)d).ToString(CultureInfo.InvariantCulture);
        }
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        if (s == "-0") s = "0";
        return s;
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
                            if (Eq(p[0], s[0], nocase)) match = true;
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
                    if (p.Length == 0) return false; // unterminated: Redis treats as end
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
