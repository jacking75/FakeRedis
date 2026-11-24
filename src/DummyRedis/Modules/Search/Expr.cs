using System.Globalization;
using System.Text;
using DummyRedis.Server;

namespace DummyRedis.Modules.Search;

/// <summary>A row of FT.AGGREGATE: ordered field/value pairs plus the source document (for lazy field loading).</summary>
public sealed class AggRow
{
    public readonly List<KeyValuePair<string, object?>> Fields = new();
    public SearchDoc? Doc;

    public bool TryGet(string name, out object? value)
    {
        foreach (var kv in Fields) if (kv.Key == name) { value = kv.Value; return true; }
        value = null;
        return false;
    }

    public void Set(string name, object? value)
    {
        for (int i = 0; i < Fields.Count; i++)
            if (Fields[i].Key == name) { Fields[i] = new(name, value); return; }
        Fields.Add(new(name, value));
    }
}

/// <summary>Resolves @properties for expressions: row values first, then the document.</summary>
public readonly struct ExprContext(SearchDoc? doc, AggRow? row)
{
    public object? Resolve(string name)
    {
        if (row != null && row.TryGet(name, out var v)) return v;
        var d = doc ?? row?.Doc;
        if (d == null) return null;
        if (name == "__score") return d.Score;
        var raw = d.RawValue(name);
        if (raw == null) return null;
        var f = d.Index.FindField(name);
        if (f?.Type == FieldType.Numeric && RStr.TryParseDouble(raw, out var num)) return num;
        return raw;
    }
}

/// <summary>Expression language of APPLY / FILTER (arithmetic, comparisons, logic and a set of functions).</summary>
public abstract class Expr
{
    public abstract object? Eval(ExprContext ctx);

    // ------------------------------------------------------------------ value helpers

    public static bool Truthy(object? v) => v switch
    {
        null => false,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length > 0,
        List<object?> l => l.Count > 0,
        _ => true,
    };

    public static double? ToNum(object? v) => v switch
    {
        double d => d,
        string s when RStr.TryParseDouble(s, out var d) => d,
        _ => null,
    };

    public static string? ToStr(object? v) => v switch
    {
        null => null,
        double d => TextUtil.Num(d),
        string s => s,
        List<object?> l => "[" + string.Join(",", l.Select(ToStr)) + "]",
        _ => v.ToString(),
    };

    public static int CompareValues(object? a, object? b)
    {
        if (a == null && b == null) return 0;
        if (a == null) return 1;
        if (b == null) return -1;
        var x = ToNum(a);
        var y = ToNum(b);
        if (x != null && y != null && (a is double || b is double || (a is string && b is string)))
            return x.Value.CompareTo(y.Value);
        return string.CompareOrdinal(ToStr(a), ToStr(b));
    }

    // ------------------------------------------------------------------ parsing

    public static Expr Parse(string text)
    {
        var p = new Parser(text);
        var e = p.ParseOr();
        p.SkipWs();
        if (p.Pos < text.Length) throw p.Error();
        return e;
    }

    private sealed class Parser(string s)
    {
        public int Pos;
        private readonly string _s = s;

        public RedisException Error()
        {
            var near = Pos < _s.Length ? _s[Pos..] : "";
            return new RedisException($"Syntax error at offset {Pos} near {RStr.FromUtf8(near)}");
        }

        public void SkipWs() { while (Pos < _s.Length && char.IsWhiteSpace(_s[Pos])) Pos++; }

        private bool Eat(string tok)
        {
            SkipWs();
            if (string.CompareOrdinal(_s, Pos, tok, 0, tok.Length) == 0) { Pos += tok.Length; return true; }
            return false;
        }

        private char Peek() { SkipWs(); return Pos < _s.Length ? _s[Pos] : '\0'; }

        public Expr ParseOr()
        {
            var l = ParseAnd();
            while (Eat("||")) l = new Bin("||", l, ParseAnd());
            return l;
        }

        private Expr ParseAnd()
        {
            var l = ParseCmp();
            while (Eat("&&")) l = new Bin("&&", l, ParseCmp());
            return l;
        }

        private Expr ParseCmp()
        {
            var l = ParseAdd();
            foreach (var op in new[] { "==", "!=", "<=", ">=", "<", ">" })
                if (Eat(op)) return new Bin(op, l, ParseAdd());
            return l;
        }

        private Expr ParseAdd()
        {
            var l = ParseMul();
            while (true)
            {
                if (Eat("+")) l = new Bin("+", l, ParseMul());
                else if (Peek() == '-') { Pos++; l = new Bin("-", l, ParseMul()); }
                else return l;
            }
        }

        private Expr ParseMul()
        {
            var l = ParsePow();
            while (true)
            {
                if (Eat("*")) l = new Bin("*", l, ParsePow());
                else if (Eat("/")) l = new Bin("/", l, ParsePow());
                else if (Eat("%")) l = new Bin("%", l, ParsePow());
                else return l;
            }
        }

        private Expr ParsePow()
        {
            var l = ParseUnary();
            if (Eat("^")) return new Bin("^", l, ParsePow());
            return l;
        }

        private Expr ParseUnary()
        {
            if (Peek() == '!' ) { Pos++; return new Not(ParseUnary()); }
            if (Peek() == '-') { Pos++; return new Bin("-", new Lit(0.0), ParseUnary()); }
            if (Peek() == '+') { Pos++; return ParseUnary(); }
            return ParsePrimary();
        }

        private Expr ParsePrimary()
        {
            char c = Peek();
            if (c == '(')
            {
                Pos++;
                var e = ParseOr();
                if (!Eat(")")) throw Error();
                return e;
            }
            if (c == '@')
            {
                Pos++;
                int start = Pos;
                while (Pos < _s.Length && (char.IsLetterOrDigit(_s[Pos]) || _s[Pos] is '_' or '.' or '$')) Pos++;
                if (Pos == start) throw Error();
                return new Prop(_s[start..Pos]);
            }
            if (c == '"' || c == '\'')
            {
                Pos++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (Pos >= _s.Length) throw Error();
                    char ch = _s[Pos++];
                    if (ch == c) break;
                    if (ch == '\\' && Pos < _s.Length)
                    {
                        char e = _s[Pos++];
                        sb.Append(e switch { 'n' => '\n', 't' => '\t', _ => e });
                        continue;
                    }
                    sb.Append(ch);
                }
                return new Lit(RStr.FromUtf8(sb.ToString()));
            }
            if (char.IsAsciiDigit(c) || c == '.')
            {
                int start = Pos;
                while (Pos < _s.Length && (char.IsAsciiDigit(_s[Pos]) || _s[Pos] == '.' ||
                       ((_s[Pos] == 'e' || _s[Pos] == 'E') && Pos + 1 < _s.Length) ||
                       ((_s[Pos] == '+' || _s[Pos] == '-') && Pos > start && (_s[Pos - 1] == 'e' || _s[Pos - 1] == 'E')))) Pos++;
                if (!double.TryParse(_s.AsSpan(start, Pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { Pos = start; throw Error(); }
                return new Lit(d);
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = Pos;
                while (Pos < _s.Length && (char.IsLetterOrDigit(_s[Pos]) || _s[Pos] == '_')) Pos++;
                var name = _s[start..Pos].ToLowerInvariant();
                if (name is "inf") return new Lit(double.PositiveInfinity);
                if (name is "null" or "nil") return new Lit(null);
                if (!Eat("(")) { Pos = start; throw Error(); }
                var args = new List<Expr>();
                if (!Eat(")"))
                {
                    do args.Add(ParseOr()); while (Eat(","));
                    if (!Eat(")")) throw Error();
                }
                if (!Functions.Contains(name)) throw new RedisException($"Unknown function name '{name}'");
                return new Call(name, args);
            }
            throw Error();
        }
    }

    // ------------------------------------------------------------------ nodes

    private sealed class Lit(object? v) : Expr { public override object? Eval(ExprContext ctx) => v; }

    private sealed class Prop(string name) : Expr { public override object? Eval(ExprContext ctx) => ctx.Resolve(name); }

    private sealed class Not(Expr e) : Expr { public override object? Eval(ExprContext ctx) => Truthy(e.Eval(ctx)) ? 0.0 : 1.0; }

    private sealed class Bin(string op, Expr l, Expr r) : Expr
    {
        public override object? Eval(ExprContext ctx)
        {
            if (op == "&&") return Truthy(l.Eval(ctx)) && Truthy(r.Eval(ctx)) ? 1.0 : 0.0;
            if (op == "||") return Truthy(l.Eval(ctx)) || Truthy(r.Eval(ctx)) ? 1.0 : 0.0;
            var a = l.Eval(ctx);
            var b = r.Eval(ctx);
            switch (op)
            {
                case "==": return Eq(a, b) ? 1.0 : 0.0;
                case "!=": return Eq(a, b) ? 0.0 : 1.0;
                case "<": return a != null && b != null && CompareValues(a, b) < 0 ? 1.0 : 0.0;
                case "<=": return a != null && b != null && CompareValues(a, b) <= 0 ? 1.0 : 0.0;
                case ">": return a != null && b != null && CompareValues(a, b) > 0 ? 1.0 : 0.0;
                case ">=": return a != null && b != null && CompareValues(a, b) >= 0 ? 1.0 : 0.0;
            }
            var x = ToNum(a);
            var y = ToNum(b);
            if (x == null || y == null) return null;
            return op switch
            {
                "+" => x + y,
                "-" => x - y,
                "*" => x * y,
                "/" => x / y,
                "%" => (double)((long)x.Value % (long)(y.Value == 0 ? double.NaN : y.Value)),
                "^" => Math.Pow(x.Value, y.Value),
                _ => null,
            };
        }

        private static bool Eq(object? a, object? b)
        {
            if (a == null || b == null) return a == null && b == null;
            var x = ToNum(a);
            var y = ToNum(b);
            if (x != null && y != null) return x.Value == y.Value;
            return ToStr(a) == ToStr(b);
        }
    }

    private static readonly HashSet<string> Functions = new()
    {
        "exists", "upper", "lower", "substr", "strlen", "startswith", "contains", "format", "split", "matched_terms",
        "to_number", "to_str", "abs", "ceil", "floor", "log", "log2", "log10", "exp", "sqrt", "timefmt", "parsetime",
        "hour", "minute", "day", "month", "year", "dayofweek", "dayofmonth", "dayofyear", "monthofyear",
        "geodistance", "case", "isnull",
    };

    private sealed class Call(string name, List<Expr> args) : Expr
    {
        private object? A(ExprContext ctx, int i) => i < args.Count ? args[i].Eval(ctx) : null;
        private double? N(ExprContext ctx, int i) => ToNum(A(ctx, i));
        private string? S(ExprContext ctx, int i) => ToStr(A(ctx, i));

        public override object? Eval(ExprContext ctx)
        {
            switch (name)
            {
                case "exists": return A(ctx, 0) != null ? 1.0 : 0.0;
                case "isnull": return A(ctx, 0) == null ? 1.0 : 0.0;
                case "case": return Truthy(A(ctx, 0)) ? A(ctx, 1) : A(ctx, 2);
                case "upper": return S(ctx, 0) is { } u ? RStr.FromUtf8(RStr.ToUtf8(u).ToUpperInvariant()) : null;
                case "lower": return S(ctx, 0) is { } lo ? RStr.FromUtf8(RStr.ToUtf8(lo).ToLowerInvariant()) : null;
                case "strlen": return S(ctx, 0) is { } sl ? (double)sl.Length : null;
                case "to_str": return S(ctx, 0);
                case "to_number": return N(ctx, 0);
                case "substr":
                {
                    var s = S(ctx, 0);
                    if (s == null) return null;
                    int off = (int)(N(ctx, 1) ?? 0), len = (int)(N(ctx, 2) ?? -1);
                    if (off < 0) off = Math.Max(0, s.Length + off);
                    if (off > s.Length) return "";
                    if (len < 0) len = s.Length - off + len + 1;
                    len = Math.Clamp(len, 0, s.Length - off);
                    return s.Substring(off, len);
                }
                case "startswith": return S(ctx, 0) is { } st && S(ctx, 1) is { } pre && st.StartsWith(pre, StringComparison.Ordinal) ? 1.0 : 0.0;
                case "contains":
                {
                    var s = S(ctx, 0); var sub = S(ctx, 1);
                    if (s == null || sub == null) return 0.0;
                    if (sub.Length == 0) return (double)(s.Length + 1);
                    int count = 0, idx = 0;
                    while ((idx = s.IndexOf(sub, idx, StringComparison.Ordinal)) >= 0) { count++; idx += sub.Length; }
                    return (double)count;
                }
                case "format":
                {
                    var fmt = S(ctx, 0) ?? "";
                    var sb = new StringBuilder();
                    int ai = 1;
                    for (int i = 0; i < fmt.Length; i++)
                    {
                        if (fmt[i] == '%' && i + 1 < fmt.Length)
                        {
                            char t = fmt[++i];
                            if (t == '%') sb.Append('%');
                            else sb.Append(ToStr(A(ctx, ai++)) ?? "(null)");
                        }
                        else sb.Append(fmt[i]);
                    }
                    return sb.ToString();
                }
                case "split":
                {
                    var s = S(ctx, 0);
                    if (s == null) return null;
                    var sep = S(ctx, 1) ?? ",";
                    var strip = S(ctx, 2) ?? " ";
                    return s.Split(sep.ToCharArray()).Select(x => x.Trim(strip.ToCharArray())).Where(x => x.Length > 0).Select(x => (object?)x).ToList();
                }
                case "matched_terms": return new List<object?>();
                case "abs": return N(ctx, 0) is { } ab ? Math.Abs(ab) : null;
                case "ceil": return N(ctx, 0) is { } ce ? Math.Ceiling(ce) : null;
                case "floor": return N(ctx, 0) is { } fl ? Math.Floor(fl) : null;
                case "log": return N(ctx, 0) is { } lg ? Math.Log(lg) : null;
                case "log2": return N(ctx, 0) is { } l2 ? Math.Log2(l2) : null;
                case "log10": return N(ctx, 0) is { } l10 ? Math.Log10(l10) : null;
                case "exp": return N(ctx, 0) is { } ex ? Math.Exp(ex) : null;
                case "sqrt": return N(ctx, 0) is { } sq ? Math.Sqrt(sq) : null;
                case "timefmt":
                {
                    var t = N(ctx, 0);
                    if (t == null) return null;
                    var dt = DateTimeOffset.FromUnixTimeSeconds((long)t.Value).UtcDateTime;
                    return StrfTime(dt, S(ctx, 1) ?? "%FT%TZ");
                }
                case "parsetime":
                {
                    var s = S(ctx, 0);
                    if (s == null) return null;
                    var fmt = ToNetFormat(S(ctx, 1) ?? "%FT%TZ");
                    return DateTime.TryParseExact(s, fmt, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                        ? (double)new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeSeconds() : null;
                }
                case "hour" or "minute" or "day" or "month" or "year" or "dayofweek" or "dayofmonth" or "dayofyear" or "monthofyear":
                {
                    var t = N(ctx, 0);
                    if (t == null) return null;
                    var dt = DateTimeOffset.FromUnixTimeSeconds((long)t.Value).UtcDateTime;
                    DateTime r;
                    switch (name)
                    {
                        case "minute": r = new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0, DateTimeKind.Utc); break;
                        case "hour": r = new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0, DateTimeKind.Utc); break;
                        case "day": r = dt.Date; break;
                        case "month": r = new DateTime(dt.Year, dt.Month, 1, 0, 0, 0, DateTimeKind.Utc); break;
                        case "year": return (double)dt.Year;
                        case "dayofweek": return (double)(int)dt.DayOfWeek;
                        case "dayofmonth": return (double)dt.Day;
                        case "dayofyear": return (double)(dt.DayOfYear - 1);
                        default: return (double)(dt.Month - 1);
                    }
                    return (double)new DateTimeOffset(r, TimeSpan.Zero).ToUnixTimeSeconds();
                }
                case "geodistance":
                {
                    double lon1, lat1, lon2, lat2;
                    if (args.Count == 4) { lon1 = N(ctx, 0) ?? 0; lat1 = N(ctx, 1) ?? 0; lon2 = N(ctx, 2) ?? 0; lat2 = N(ctx, 3) ?? 0; }
                    else
                    {
                        if (!ParseLonLat(S(ctx, 0), out lon1, out lat1) || !ParseLonLat(S(ctx, 1), out lon2, out lat2)) return null;
                    }
                    return Geo.Distance(lon1, lat1, lon2, lat2);
                }
            }
            return null;
        }

        private static bool ParseLonLat(string? s, out double lon, out double lat)
        {
            lon = lat = 0;
            if (s == null) return false;
            var p = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return p.Length == 2 && RStr.TryParseDouble(p[0], out lon) && RStr.TryParseDouble(p[1], out lat);
        }
    }

    private static string ToNetFormat(string fmt)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%' || i + 1 >= fmt.Length) { sb.Append(fmt[i] is 'T' or 'Z' or ':' or '-' ? "'" + fmt[i] + "'" : fmt[i].ToString()); continue; }
            sb.Append(fmt[++i] switch
            {
                'Y' => "yyyy", 'm' => "MM", 'd' => "dd", 'H' => "HH", 'M' => "mm", 'S' => "ss",
                'F' => "yyyy'-'MM'-'dd", 'T' => "HH':'mm':'ss", 'y' => "yy", 'b' => "MMM", 'B' => "MMMM",
                _ => "",
            });
        }
        return sb.ToString();
    }

    private static string StrfTime(DateTime dt, string fmt)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%' || i + 1 >= fmt.Length) { sb.Append(fmt[i]); continue; }
            char c = fmt[++i];
            sb.Append(c switch
            {
                'Y' => dt.ToString("yyyy", CultureInfo.InvariantCulture),
                'm' => dt.ToString("MM", CultureInfo.InvariantCulture),
                'd' => dt.ToString("dd", CultureInfo.InvariantCulture),
                'H' => dt.ToString("HH", CultureInfo.InvariantCulture),
                'M' => dt.ToString("mm", CultureInfo.InvariantCulture),
                'S' => dt.ToString("ss", CultureInfo.InvariantCulture),
                'F' => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                'T' => dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                'y' => dt.ToString("yy", CultureInfo.InvariantCulture),
                'b' => dt.ToString("MMM", CultureInfo.InvariantCulture),
                'B' => dt.ToString("MMMM", CultureInfo.InvariantCulture),
                'a' => dt.ToString("ddd", CultureInfo.InvariantCulture),
                'A' => dt.ToString("dddd", CultureInfo.InvariantCulture),
                'j' => dt.DayOfYear.ToString("000", CultureInfo.InvariantCulture),
                's' => new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                '%' => "%",
                _ => "%" + c,
            });
        }
        return sb.ToString();
    }
}

public static class Geo
{
    /// <summary>Haversine distance in meters (same earth radius as Redis GEO).</summary>
    public static double Distance(double lon1, double lat1, double lon2, double lat2)
    {
        const double R = 6372797.560856;
        double rad(double d) => d * Math.PI / 180;
        double u = Math.Sin((rad(lat2) - rad(lat1)) / 2), v = Math.Sin((rad(lon2) - rad(lon1)) / 2);
        return 2 * R * Math.Asin(Math.Sqrt(u * u + Math.Cos(rad(lat1)) * Math.Cos(rad(lat2)) * v * v));
    }

    public static double? UnitToMeters(string unit) => unit.ToLowerInvariant() switch
    {
        "m" => 1, "km" => 1000, "mi" => 1609.34, "ft" => 0.3048, _ => null,
    };
}
