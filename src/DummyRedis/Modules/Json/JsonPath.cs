using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DummyRedis.Modules.Json;

/// <summary>A value found by a path, with enough context to replace or delete it.</summary>
public readonly record struct JMatch(JNode Value, JNode? Parent, string? Key, int Index);

public sealed class JsonPathException(string message) : Exception(message);

/// <summary>
/// JSONPath subset (as supported by RedisJSON) plus the legacy RedisJSON v1 path syntax (".a.b", "a[0]").
/// Evaluation is a plain recursive walk; good enough for development data sets.
/// </summary>
public sealed class JsonPath
{
    public string Original { get; }
    public bool IsLegacy { get; }
    internal List<Segment> Segments { get; }

    private JsonPath(string original, bool legacy, List<Segment> segments)
    {
        Original = original; IsLegacy = legacy; Segments = segments;
    }

    public bool IsRoot => Segments.Count == 0;

    /// <summary>Parses a path given as normal (UTF-16) text.</summary>
    public static JsonPath Parse(string path)
    {
        bool legacy = !path.StartsWith('$');
        string p = path;
        if (legacy)
        {
            if (p == "." || p.Length == 0) p = "$";
            else if (p.StartsWith('.') || p.StartsWith('[')) p = "$" + p;
            else p = "$." + p;
        }
        var parser = new PathParser(p, 0);
        var segs = parser.ParseRootPath();
        if (parser.Pos != p.Length) throw new JsonPathException(path);
        return new JsonPath(path, legacy, segs);
    }

    /// <summary>Evaluates the path. Matches are returned in document order.</summary>
    public List<JMatch> Evaluate(JNode root) => Eval(Segments, new List<JMatch> { new(root, null, null, -1) }, root);

    internal static List<JMatch> Eval(List<Segment> segments, List<JMatch> start, JNode root)
    {
        var current = start;
        foreach (var seg in segments)
        {
            var next = new List<JMatch>();
            foreach (var m in current)
            {
                if (seg.Descendant)
                {
                    foreach (var d in Descendants(m)) ApplySelectors(seg, d, next, root);
                }
                else ApplySelectors(seg, m, next, root);
            }
            current = next;
        }
        return current;
    }

    private static IEnumerable<JMatch> Descendants(JMatch m)
    {
        yield return m;
        switch (m.Value)
        {
            case JObject o:
                foreach (var kv in o.Props.ToList())
                    foreach (var d in Descendants(new JMatch(kv.Value, o, kv.Key, -1))) yield return d;
                break;
            case JArray a:
                for (int i = 0; i < a.Items.Count; i++)
                    foreach (var d in Descendants(new JMatch(a.Items[i], a, null, i))) yield return d;
                break;
        }
    }

    private static void ApplySelectors(Segment seg, JMatch m, List<JMatch> output, JNode root)
    {
        foreach (var sel in seg.Selectors)
        {
            switch (sel)
            {
                case NameSel ns:
                    if (m.Value is JObject o)
                    {
                        var v = o.Get(ns.Name);
                        if (v != null) output.Add(new JMatch(v, o, ns.Name, -1));
                    }
                    break;
                case IndexSel ix:
                    if (m.Value is JArray a)
                    {
                        int i = ix.Index < 0 ? a.Items.Count + ix.Index : ix.Index;
                        if (i >= 0 && i < a.Items.Count) output.Add(new JMatch(a.Items[i], a, null, i));
                    }
                    break;
                case WildSel:
                    if (m.Value is JObject wo) foreach (var kv in wo.Props) output.Add(new JMatch(kv.Value, wo, kv.Key, -1));
                    else if (m.Value is JArray wa) for (int i = 0; i < wa.Items.Count; i++) output.Add(new JMatch(wa.Items[i], wa, null, i));
                    break;
                case SliceSel sl:
                    if (m.Value is JArray sa)
                    {
                        int n = sa.Items.Count;
                        int step = sl.Step ?? 1;
                        if (step == 0) break;
                        if (step > 0)
                        {
                            int s = Norm(sl.Start ?? 0, n), e = Norm(sl.End ?? n, n);
                            for (int i = s; i < e; i += step) output.Add(new JMatch(sa.Items[i], sa, null, i));
                        }
                        else
                        {
                            int s = sl.Start == null ? n - 1 : NormNeg(sl.Start.Value, n);
                            int e = sl.End == null ? -1 : NormNeg(sl.End.Value, n);
                            for (int i = s; i > e; i += step) if (i >= 0 && i < n) output.Add(new JMatch(sa.Items[i], sa, null, i));
                        }
                    }
                    break;
                case FilterSel f:
                    if (m.Value is JArray fa)
                    {
                        for (int i = 0; i < fa.Items.Count; i++)
                            if (f.Expr.Eval(fa.Items[i], root)) output.Add(new JMatch(fa.Items[i], fa, null, i));
                    }
                    else if (m.Value is JObject fo)
                    {
                        foreach (var kv in fo.Props)
                            if (f.Expr.Eval(kv.Value, root)) output.Add(new JMatch(kv.Value, fo, kv.Key, -1));
                    }
                    break;
            }
        }
    }

    private static int Norm(int i, int n) { if (i < 0) i += n; return Math.Clamp(i, 0, n); }
    private static int NormNeg(int i, int n) { if (i < 0) i += n; return Math.Clamp(i, -1, n - 1); }

    /// <summary>
    /// For adding a new object member: if the last segment is a single name selector, returns the parent path
    /// segments and the new key name.
    /// </summary>
    public bool TrySplitLastKey(out List<Segment> parent, out string key)
    {
        parent = new(); key = "";
        if (Segments.Count == 0) return false;
        var last = Segments[^1];
        if (last.Descendant || last.Selectors.Count != 1 || last.Selectors[0] is not NameSel ns) return false;
        parent = Segments.Take(Segments.Count - 1).ToList();
        key = ns.Name;
        return true;
    }

    public static List<JMatch> EvaluateSegments(List<Segment> segments, JNode root) => Eval(segments, new List<JMatch> { new(root, null, null, -1) }, root);

    // ----------------- AST -----------------
    internal abstract class Selector;
    internal sealed class NameSel(string name) : Selector { public string Name = name; }
    internal sealed class IndexSel(int index) : Selector { public int Index = index; }
    internal sealed class WildSel : Selector;
    internal sealed class SliceSel : Selector { public int? Start, End, Step; }
    internal sealed class FilterSel(FExpr expr) : Selector { public FExpr Expr = expr; }

    public sealed class Segment
    {
        internal bool Descendant;
        internal List<Selector> Selectors = new();
    }

    internal abstract class FExpr { public abstract bool Eval(JNode current, JNode root); }

    internal sealed class OrExpr(FExpr a, FExpr b) : FExpr
    {
        public override bool Eval(JNode c, JNode r) => a.Eval(c, r) || b.Eval(c, r);
    }

    internal sealed class AndExpr(FExpr a, FExpr b) : FExpr
    {
        public override bool Eval(JNode c, JNode r) => a.Eval(c, r) && b.Eval(c, r);
    }

    internal sealed class NotExpr(FExpr a) : FExpr
    {
        public override bool Eval(JNode c, JNode r) => !a.Eval(c, r);
    }

    internal abstract class Operand { public abstract List<JNode> Values(JNode current, JNode root); }

    internal sealed class LiteralOp(JNode v) : Operand
    {
        public override List<JNode> Values(JNode c, JNode r) => [v];
    }

    internal sealed class PathOp(bool relative, List<Segment> segs) : Operand
    {
        public override List<JNode> Values(JNode c, JNode r)
            => Eval(segs, [new JMatch(relative ? c : r, null, null, -1)], r).Select(m => m.Value).ToList();
    }

    internal sealed class ExistsExpr(Operand op) : FExpr
    {
        public override bool Eval(JNode c, JNode r)
        {
            var v = op.Values(c, r);
            if (op is LiteralOp) return v.Count > 0 && v[0] is not JNull && !(v[0] is JBool b && !b.Value);
            return v.Count > 0;
        }
    }

    internal sealed class CompareExpr(Operand left, string op, Operand right) : FExpr
    {
        public override bool Eval(JNode c, JNode r)
        {
            var lv = left.Values(c, r);
            var rv = right.Values(c, r);
            foreach (var a in lv)
                foreach (var b in rv)
                    if (Cmp(a, b)) return true;
            return false;
        }

        private bool Cmp(JNode a, JNode b)
        {
            if (op == "=~")
            {
                if (a is not JString s || b is not JString p) return false;
                try { return Regex.IsMatch(s.Value, p.Value); }
                catch (ArgumentException) { return false; }
            }
            int? c = Compare(a, b);
            return op switch
            {
                "==" => JsonEquals(a, b),
                "!=" => !JsonEquals(a, b),
                "<" => c < 0,
                "<=" => c <= 0,
                ">" => c > 0,
                ">=" => c >= 0,
                _ => false,
            };
        }

        private static int? Compare(JNode a, JNode b)
        {
            if (a is JNumber x && b is JNumber y) return x.Value.CompareTo(y.Value);
            if (a is JString s && b is JString t) return string.CompareOrdinal(s.Value, t.Value);
            if (a is JBool p && b is JBool q) return p.Value.CompareTo(q.Value);
            return null;
        }
    }

    public static bool JsonEquals(JNode a, JNode b)
    {
        switch (a)
        {
            case JNumber x when b is JNumber y: return x.IsInt && y.IsInt ? x.L == y.L : x.Value == y.Value;
            case JString s when b is JString t: return s.Value == t.Value;
            case JBool p when b is JBool q: return p.Value == q.Value;
            case JNull when b is JNull: return true;
            case JArray aa when b is JArray ba:
                if (aa.Items.Count != ba.Items.Count) return false;
                for (int i = 0; i < aa.Items.Count; i++) if (!JsonEquals(aa.Items[i], ba.Items[i])) return false;
                return true;
            case JObject ao when b is JObject bo:
                if (ao.Props.Count != bo.Props.Count) return false;
                foreach (var kv in ao.Props)
                {
                    var other = bo.Get(kv.Key);
                    if (other == null || !JsonEquals(kv.Value, other)) return false;
                }
                return true;
        }
        return false;
    }

    // ----------------- parser -----------------
    private sealed class PathParser(string s, int pos)
    {
        public int Pos = pos;
        private readonly string _s = s;

        private char Peek(int off = 0) => Pos + off < _s.Length ? _s[Pos + off] : '\0';
        private bool AtEnd => Pos >= _s.Length;
        private JsonPathException Err() => new("JSON Path error: path error: \n" + _s + "\n" + new string(' ', Math.Min(Pos, _s.Length)) + "^---\n");

        private void SkipWs() { while (!AtEnd && char.IsWhiteSpace(_s[Pos])) Pos++; }

        public List<Segment> ParseRootPath()
        {
            if (Peek() != '$') throw Err();
            Pos++;
            return ParseSegments(inFilter: false);
        }

        public List<Segment> ParseSegments(bool inFilter)
        {
            var segs = new List<Segment>();
            while (!AtEnd)
            {
                char c = Peek();
                if (c == '.')
                {
                    if (Peek(1) == '.')
                    {
                        Pos += 2;
                        var seg = new Segment { Descendant = true };
                        if (Peek() == '[') seg.Selectors = ParseBracket();
                        else if (Peek() == '*') { Pos++; seg.Selectors.Add(new WildSel()); }
                        else seg.Selectors.Add(new NameSel(ReadName(inFilter)));
                        segs.Add(seg);
                    }
                    else
                    {
                        Pos++;
                        var seg = new Segment();
                        if (Peek() == '*') { Pos++; seg.Selectors.Add(new WildSel()); }
                        else if (Peek() == '[') { seg.Selectors = ParseBracket(); }
                        else seg.Selectors.Add(new NameSel(ReadName(inFilter)));
                        segs.Add(seg);
                    }
                }
                else if (c == '[')
                {
                    segs.Add(new Segment { Selectors = ParseBracket() });
                }
                else if (inFilter) break;
                else throw Err();
            }
            return segs;
        }

        private string ReadName(bool inFilter)
        {
            int start = Pos;
            while (!AtEnd)
            {
                char c = _s[Pos];
                if (c == '.' || c == '[') break;
                if (inFilter && (char.IsWhiteSpace(c) || "=!<>&|)(,]'\"~".Contains(c))) break;
                if (!inFilter && (c == ']' || c == '(' || c == ')' || c == '\'' || c == '"' || char.IsWhiteSpace(c))) throw Err();
                Pos++;
            }
            if (Pos == start) throw Err();
            return _s[start..Pos];
        }

        private List<Selector> ParseBracket()
        {
            Pos++; // [
            var list = new List<Selector>();
            while (true)
            {
                SkipWs();
                char c = Peek();
                if (c == '\'' || c == '"') list.Add(new NameSel(ReadQuoted()));
                else if (c == '*') { Pos++; list.Add(new WildSel()); }
                else if (c == '?')
                {
                    Pos++;
                    SkipWs();
                    FExpr e;
                    if (Peek() == '(')
                    {
                        Pos++;
                        e = ParseOr();
                        SkipWs();
                        if (Peek() != ')') throw Err();
                        Pos++;
                    }
                    else e = ParseOr();
                    list.Add(new FilterSel(e));
                }
                else if (c == '-' || c == ':' || char.IsAsciiDigit(c))
                {
                    int? a = c == ':' ? null : ReadInt();
                    SkipWs();
                    if (Peek() == ':')
                    {
                        Pos++;
                        var sl = new SliceSel { Start = a };
                        SkipWs();
                        if (Peek() == '-' || char.IsAsciiDigit(Peek())) sl.End = ReadInt();
                        SkipWs();
                        if (Peek() == ':')
                        {
                            Pos++; SkipWs();
                            if (Peek() == '-' || char.IsAsciiDigit(Peek())) sl.Step = ReadInt();
                        }
                        list.Add(sl);
                    }
                    else list.Add(new IndexSel(a!.Value));
                }
                else throw Err();
                SkipWs();
                if (Peek() == ',') { Pos++; continue; }
                if (Peek() == ']') { Pos++; break; }
                throw Err();
            }
            return list;
        }

        private int ReadInt()
        {
            int start = Pos;
            if (Peek() == '-') Pos++;
            while (char.IsAsciiDigit(Peek())) Pos++;
            if (!int.TryParse(_s.AsSpan(start, Pos - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)) throw Err();
            return v;
        }

        private string ReadQuoted()
        {
            char q = _s[Pos++];
            var sb = new StringBuilder();
            while (true)
            {
                if (AtEnd) throw Err();
                char c = _s[Pos++];
                if (c == q) break;
                if (c == '\\' && !AtEnd)
                {
                    char e = _s[Pos++];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private FExpr ParseOr()
        {
            var l = ParseAnd();
            while (true)
            {
                SkipWs();
                if (Peek() == '|' && Peek(1) == '|') { Pos += 2; l = new OrExpr(l, ParseAnd()); }
                else return l;
            }
        }

        private FExpr ParseAnd()
        {
            var l = ParseUnary();
            while (true)
            {
                SkipWs();
                if (Peek() == '&' && Peek(1) == '&') { Pos += 2; l = new AndExpr(l, ParseUnary()); }
                else return l;
            }
        }

        private FExpr ParseUnary()
        {
            SkipWs();
            if (Peek() == '!' && Peek(1) != '=') { Pos++; return new NotExpr(ParseUnary()); }
            if (Peek() == '(')
            {
                Pos++;
                var e = ParseOr();
                SkipWs();
                if (Peek() != ')') throw Err();
                Pos++;
                return e;
            }
            var left = ParseOperand();
            SkipWs();
            string? op = null;
            foreach (var cand in new[] { "==", "!=", "<=", ">=", "=~", "<", ">" })
                if (string.CompareOrdinal(_s, Pos, cand, 0, cand.Length) == 0) { op = cand; break; }
            if (op == null) return new ExistsExpr(left);
            Pos += op.Length;
            SkipWs();
            var right = ParseOperand();
            return new CompareExpr(left, op, right);
        }

        private Operand ParseOperand()
        {
            SkipWs();
            char c = Peek();
            if (c == '@' || c == '$')
            {
                Pos++;
                return new PathOp(c == '@', ParseSegments(inFilter: true));
            }
            if (c == '\'' || c == '"') return new LiteralOp(new JString(ReadQuoted()));
            if (c == '-' || char.IsAsciiDigit(c))
            {
                int start = Pos;
                Pos++;
                while (!AtEnd && (char.IsAsciiDigit(_s[Pos]) || _s[Pos] is '.' or 'e' or 'E' or '+' or '-')) Pos++;
                try { return new LiteralOp(JsonParser.Parse(_s[start..Pos])); }
                catch (JsonParseException) { throw Err(); }
            }
            foreach (var word in new[] { "true", "false", "null" })
            {
                if (string.CompareOrdinal(_s, Pos, word, 0, word.Length) == 0)
                {
                    Pos += word.Length;
                    return new LiteralOp(JsonParser.Parse(word));
                }
            }
            if (c == '[' || c == '{')
            {
                // array/object literal: find matching bracket
                int depth = 0, start = Pos;
                bool inStr = false;
                for (; Pos < _s.Length; Pos++)
                {
                    char ch = _s[Pos];
                    if (inStr) { if (ch == '\\') Pos++; else if (ch == '"') inStr = false; continue; }
                    if (ch == '"') inStr = true;
                    else if (ch == '[' || ch == '{') depth++;
                    else if (ch == ']' || ch == '}') { depth--; if (depth == 0) { Pos++; break; } }
                }
                try { return new LiteralOp(JsonParser.Parse(_s[start..Pos])); }
                catch (JsonParseException) { throw Err(); }
            }
            throw Err();
        }
    }
}
