using System.Globalization;
using System.Text;
using DummyRedis.Server;

namespace DummyRedis.Modules.Search;

/// <summary>Evaluation environment of a query.</summary>
public sealed class QEnv
{
    public required SearchIndex Index;
    public bool Verbatim;
    public List<string>? InFields;
}

/// <summary>Query AST node. Evaluated per document (brute force).</summary>
public abstract class QNode
{
    public abstract bool Match(SearchDoc d, QEnv env);
    public virtual double Score(SearchDoc d, QEnv env) => 0;
    public abstract void Explain(StringBuilder sb, int indent);
    public virtual void CollectTerms(List<string> terms) { }
    public virtual bool IsStopword => false;

    protected static void Line(StringBuilder sb, int indent, string text) => sb.Append(' ', indent * 2).Append(text).Append('\n');
}

public sealed class AllNode : QNode
{
    public override bool Match(SearchDoc d, QEnv env) => true;
    public override void Explain(StringBuilder sb, int indent) => Line(sb, indent, "<WILDCARD>");
}

public sealed class EmptyNode : QNode
{
    public override bool Match(SearchDoc d, QEnv env) => false;
    public override void Explain(StringBuilder sb, int indent) => Line(sb, indent, "<empty>");
}

public sealed class AndNode(List<QNode> children) : QNode
{
    public readonly List<QNode> Children = children;
    public override bool Match(SearchDoc d, QEnv env) => Children.All(c => c.Match(d, env));
    public override double Score(SearchDoc d, QEnv env) => Children.Sum(c => c.Score(d, env));
    public override void CollectTerms(List<string> t) { foreach (var c in Children) c.CollectTerms(t); }
    public override void Explain(StringBuilder sb, int indent)
    {
        Line(sb, indent, "INTERSECT {");
        foreach (var c in Children) c.Explain(sb, indent + 1);
        Line(sb, indent, "}");
    }
}

public sealed class OrNode(List<QNode> children) : QNode
{
    public readonly List<QNode> Children = children;
    public override bool Match(SearchDoc d, QEnv env) => Children.Any(c => c.Match(d, env));
    public override double Score(SearchDoc d, QEnv env) => Children.Where(c => c.Match(d, env)).Sum(c => c.Score(d, env));
    public override void CollectTerms(List<string> t) { foreach (var c in Children) c.CollectTerms(t); }
    public override void Explain(StringBuilder sb, int indent)
    {
        Line(sb, indent, "UNION {");
        foreach (var c in Children) c.Explain(sb, indent + 1);
        Line(sb, indent, "}");
    }
}

public sealed class NotNode(QNode child) : QNode
{
    public override bool Match(SearchDoc d, QEnv env) => !child.Match(d, env);
    public override void Explain(StringBuilder sb, int indent)
    {
        Line(sb, indent, "NOT{");
        child.Explain(sb, indent + 1);
        Line(sb, indent, "}");
    }
}

public sealed class OptionalNode(QNode child) : QNode
{
    public override bool Match(SearchDoc d, QEnv env) => true;
    public override double Score(SearchDoc d, QEnv env) => child.Match(d, env) ? child.Score(d, env) : 0;
    public override void CollectTerms(List<string> t) => child.CollectTerms(t);
    public override void Explain(StringBuilder sb, int indent)
    {
        Line(sb, indent, "OPTIONAL{");
        child.Explain(sb, indent + 1);
        Line(sb, indent, "}");
    }
}

public enum TermKind { Exact, Prefix, Suffix, Infix, Fuzzy }

/// <summary>Text term on one or more TEXT fields (null = all text fields).</summary>
public sealed class TermNode(string term, TermKind kind, int fuzzy, List<SchemaField>? fields, bool stop) : QNode
{
    public readonly string Term = term;
    public override bool IsStopword => stop;

    internal static IEnumerable<SchemaField> TextFields(SearchDoc d, QEnv env, List<SchemaField>? fields)
    {
        IEnumerable<SchemaField> fs = fields ?? d.Index.Fields.Where(f => f.Type == FieldType.Text);
        if (env.InFields != null) fs = fs.Where(f => env.InFields.Contains(f.Name));
        return fs.Where(f => f.Type == FieldType.Text && !f.NoIndex);
    }

    public bool TokenMatches(string token, SchemaField f, QEnv env, SearchIndex idx)
    {
        switch (kind)
        {
            case TermKind.Prefix: return token.StartsWith(Term, StringComparison.Ordinal);
            case TermKind.Suffix: return token.EndsWith(Term, StringComparison.Ordinal);
            case TermKind.Infix: return token.Contains(Term, StringComparison.Ordinal);
            case TermKind.Fuzzy: return TextUtil.Levenshtein(token, Term) <= fuzzy;
        }
        if (token == Term) return true;
        if (!env.Verbatim && !f.NoStem && TextUtil.Stem(token) == TextUtil.Stem(Term)) return true;
        if (idx.Synonyms.Count > 0 && idx.SynonymsOf(Term).Contains(token)) return true;
        return false;
    }

    private int Freq(SearchDoc d, QEnv env, out double weight)
    {
        int n = 0;
        weight = 0;
        foreach (var f in TextFields(d, env, fields))
        {
            foreach (var text in d.Texts(f))
                foreach (var tok in TextUtil.Tokenize(text))
                    if (TokenMatches(tok, f, env, d.Index)) { n++; weight = Math.Max(weight, f.Weight); }
        }
        return n;
    }

    public override bool Match(SearchDoc d, QEnv env) => Freq(d, env, out _) > 0;
    public override double Score(SearchDoc d, QEnv env) { int n = Freq(d, env, out var w); return n * w; }
    public override void CollectTerms(List<string> t) => t.Add(Term);

    public override void Explain(StringBuilder sb, int indent)
    {
        var prefix = fields == null ? "" : "@" + string.Join("|", fields.Select(f => f.Name)) + ":";
        var text = kind switch
        {
            TermKind.Prefix => $"PREFIX{{{Term}*}}",
            TermKind.Suffix => $"SUFFIX{{*{Term}}}",
            TermKind.Infix => $"INFIX{{*{Term}*}}",
            TermKind.Fuzzy => $"FUZZY{{{Term}}}",
            _ => Term,
        };
        Line(sb, indent, prefix + text);
    }
}

public sealed class PhraseNode(List<string> terms, List<SchemaField>? fields) : QNode
{
    private int Count(SearchDoc d, QEnv env, out double weight)
    {
        int n = 0;
        weight = 0;
        foreach (var f in TermNode.TextFields(d, env, fields))
        {
            foreach (var text in d.Texts(f))
            {
                var toks = TextUtil.Tokenize(text).Where(t => !d.Index.IsStopword(t)).ToList();
                for (int i = 0; i + terms.Count <= toks.Count; i++)
                {
                    bool ok = true;
                    for (int k = 0; k < terms.Count && ok; k++)
                    {
                        var a = toks[i + k];
                        var b = terms[k];
                        ok = a == b || (!env.Verbatim && !f.NoStem && TextUtil.Stem(a) == TextUtil.Stem(b));
                    }
                    if (ok) { n++; weight = Math.Max(weight, f.Weight); }
                }
            }
        }
        return n;
    }

    public override bool Match(SearchDoc d, QEnv env) => terms.Count == 0 || Count(d, env, out _) > 0;
    public override double Score(SearchDoc d, QEnv env) { int n = Count(d, env, out var w); return n * w * terms.Count; }
    public override void CollectTerms(List<string> t) => t.AddRange(terms);

    public override void Explain(StringBuilder sb, int indent)
    {
        var prefix = fields == null ? "" : "@" + string.Join("|", fields.Select(f => f.Name)) + ":";
        Line(sb, indent, prefix + "EXACT {");
        foreach (var t in terms) Line(sb, indent + 1, t);
        Line(sb, indent, "}");
    }
}

public sealed record TagPattern(string Value, bool Prefix, bool Suffix);

public sealed class TagNode(SchemaField field, List<TagPattern> patterns) : QNode
{
    public override bool Match(SearchDoc d, QEnv env)
    {
        var tags = d.Tags(field);
        foreach (var t in tags)
            foreach (var p in patterns)
            {
                bool ok = p.Prefix && p.Suffix ? t.Contains(p.Value, StringComparison.Ordinal)
                    : p.Prefix ? t.StartsWith(p.Value, StringComparison.Ordinal)
                    : p.Suffix ? t.EndsWith(p.Value, StringComparison.Ordinal)
                    : t == p.Value;
                if (ok) return true;
            }
        return false;
    }

    public override void Explain(StringBuilder sb, int indent)
    {
        Line(sb, indent, $"TAG:@{field.Name} {{");
        foreach (var p in patterns) Line(sb, indent + 1, (p.Suffix ? "*" : "") + p.Value + (p.Prefix ? "*" : ""));
        Line(sb, indent, "}");
    }
}

public sealed class NumericNode(SchemaField field, double lo, bool loEx, double hi, bool hiEx) : QNode
{
    public override bool Match(SearchDoc d, QEnv env)
    {
        var nums = d.Numbers(field);
        if (nums == null) return false;
        foreach (var v in nums)
            if ((loEx ? v > lo : v >= lo) && (hiEx ? v < hi : v <= hi)) return true;
        return false;
    }

    private static string F(double v) => double.IsInfinity(v) ? (v > 0 ? "inf" : "-inf") : v.ToString("F6", CultureInfo.InvariantCulture);

    public override void Explain(StringBuilder sb, int indent)
        => Line(sb, indent, $"NUMERIC {{{F(lo)} {(loEx ? "<" : "<=")} @{field.Name} {(hiEx ? "<" : "<=")} {F(hi)}}}");
}

public sealed class GeoNode(SchemaField field, double lon, double lat, double radiusMeters, string desc) : QNode
{
    public override bool Match(SearchDoc d, QEnv env)
    {
        var pts = d.Geos(field);
        return pts != null && pts.Any(p => Geo.Distance(lon, lat, p.Lon, p.Lat) <= radiusMeters);
    }

    public override void Explain(StringBuilder sb, int indent) => Line(sb, indent, $"GEO @{field.Name}:{{{desc}}}");
}

public sealed class MissingNode(SchemaField field) : QNode
{
    public override bool Match(SearchDoc d, QEnv env) => !d.Has(field);
    public override void Explain(StringBuilder sb, int indent) => Line(sb, indent, $"ISMISSING{{{field.Name}}}");
}

public sealed class VectorRangeNode(SchemaField field, double radius, double[] vec, string? yieldAs) : QNode
{
    public override bool Match(SearchDoc d, QEnv env)
    {
        var v = d.Vector(field);
        if (v == null || v.Length != vec.Length) return false;
        var dist = VectorMath.Distance(field.Metric, v, vec);
        if (dist > radius) return false;
        if (yieldAs != null && !d.Extra.Any(e => e.Key == yieldAs)) d.Extra.Add(new(yieldAs, TextUtil.Num(dist)));
        d.SortDistance = dist;
        return true;
    }

    public override void Explain(StringBuilder sb, int indent)
        => Line(sb, indent, $"VECTOR {{@{field.Name} RANGE {TextUtil.Num(radius)}}}");
}

public sealed class KnnSpec
{
    public int K;
    public required SchemaField Field;
    public required double[] Vector;
    public string ScoreName = "";
}

public static class VectorMath
{
    /// <summary>Distance as reported by RediSearch (computed in float precision like VecSim).</summary>
    public static double Distance(string metric, double[] a, double[] b)
    {
        float dot = 0, na = 0, nb = 0, l2 = 0;
        for (int i = 0; i < a.Length; i++)
        {
            float x = (float)a[i], y = (float)b[i];
            dot += x * y; na += x * x; nb += y * y;
            float diff = x - y;
            l2 += diff * diff;
        }
        return metric switch
        {
            "IP" => 1f - dot,
            "COSINE" => na == 0 || nb == 0 ? 1.0 : (double)(1f - dot / (MathF.Sqrt(na) * MathF.Sqrt(nb))),
            _ => l2,
        };
    }
}

/// <summary>Result of parsing a query string.</summary>
public sealed class ParsedQuery
{
    public required QNode Root;
    public KnnSpec? Knn;
}

/// <summary>Recursive descent parser for the RediSearch query language (dialects 1-4; dialect 1 binds OR tighter).</summary>
public sealed class QueryParser
{
    private readonly string _s;
    private int _pos;
    private readonly SearchIndex _idx;
    private readonly int _dialect;
    private readonly Dictionary<string, string> _params;

    private QueryParser(string s, SearchIndex idx, int dialect, Dictionary<string, string> prms)
    {
        _s = s; _idx = idx; _dialect = dialect; _params = prms;
    }

    /// <summary>Parses a query (text already decoded from the binary argument).</summary>
    public static ParsedQuery Parse(string query, SearchIndex idx, int dialect, Dictionary<string, string> prms)
    {
        var p = new QueryParser(query, idx, dialect, prms);
        p.SkipWs();
        if (p._pos >= p._s.Length) return new ParsedQuery { Root = new EmptyNode() };
        var root = p.ParseUnion(null);
        p.SkipWs();
        KnnSpec? knn = null;
        if (p.At("=>"))
        {
            p._pos += 2;
            p.SkipWs();
            if (p.Peek() != '[') throw p.Error();
            knn = p.ParseKnn();
            p.SkipWs();
            if (p.At("=>")) { p._pos += 2; p.SkipWs(); var yieldAs = p.ParseAttributes(); if (yieldAs != null) knn.ScoreName = yieldAs; }
        }
        p.SkipWs();
        if (p._pos < p._s.Length) throw p.Error();
        if (root.IsStopword) root = new EmptyNode();
        return new ParsedQuery { Root = root, Knn = knn };
    }

    private RedisException Error()
    {
        int end = _pos;
        while (end < _s.Length && !char.IsWhiteSpace(_s[end])) end++;
        var near = _pos < _s.Length ? _s[_pos..end] : "";
        if (near.Length == 0 && _pos < _s.Length) near = _s[_pos].ToString();
        return new RedisException($"Syntax error at offset {_pos} near {RStr.FromUtf8(near)}");
    }

    private char Peek(int off = 0) => _pos + off < _s.Length ? _s[_pos + off] : '\0';
    private bool At(string tok) => string.CompareOrdinal(_s, _pos, tok, 0, tok.Length) == 0;
    private bool AtEnd => _pos >= _s.Length;

    private const string Special = "()|@{}[]\"~-*%$=:\\";

    private void SkipWs()
    {
        while (_pos < _s.Length)
        {
            char c = _s[_pos];
            if (char.IsWhiteSpace(c) || (!TextUtil.IsTokenChar(c) && !Special.Contains(c))) _pos++;
            else break;
        }
    }

    private bool AtGroupEnd()
    {
        SkipWs();
        return AtEnd || Peek() == ')' || Peek() == '|' || At("=>");
    }

    private QNode ParseUnion(List<SchemaField>? fields)
    {
        if (_dialect >= 2)
        {
            var list = new List<QNode> { ParseIntersect(fields) };
            while (true)
            {
                SkipWs();
                if (Peek() == '|') { _pos++; list.Add(ParseIntersect(fields)); }
                else break;
            }
            return list.Count == 1 ? list[0] : new OrNode(list);
        }
        return ParseIntersect(fields);
    }

    private QNode ParseIntersect(List<SchemaField>? fields)
    {
        var items = new List<QNode>();
        while (!AtGroupEnd())
            items.Add(_dialect >= 2 ? ParseUnary(fields) : ParseOrChain(fields));
        if (items.Count == 0) throw Error();
        var nonStop = items.Where(i => !i.IsStopword).ToList();
        if (nonStop.Count == 0) return items[0];
        return nonStop.Count == 1 ? nonStop[0] : new AndNode(nonStop);
    }

    private QNode ParseOrChain(List<SchemaField>? fields)
    {
        var list = new List<QNode> { ParseUnary(fields) };
        while (true)
        {
            SkipWs();
            if (Peek() == '|') { _pos++; SkipWs(); list.Add(ParseUnary(fields)); }
            else break;
        }
        var nonStop = list.Where(i => !i.IsStopword).ToList();
        if (nonStop.Count == 0) return list[0];
        return nonStop.Count == 1 ? nonStop[0] : new OrNode(nonStop);
    }

    private QNode ParseUnary(List<SchemaField>? fields)
    {
        SkipWs();
        if (Peek() == '-' && !char.IsAsciiDigit(Peek(1))) { _pos++; return new NotNode(ParseUnary(fields)); }
        if (Peek() == '~') { _pos++; return new OptionalNode(ParseUnary(fields)); }
        var n = ParseAtom(fields);
        SkipWsOnly();
        if (At("=>{")) { _pos += 2; ParseAttributes(); }
        return n;
    }

    private void SkipWsOnly() { while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++; }

    /// <summary>Parses {$attr: value; ...}. Returns $yield_distance_as if present.</summary>
    private string? ParseAttributes()
    {
        if (Peek() != '{') throw Error();
        int end = _s.IndexOf('}', _pos);
        if (end < 0) throw Error();
        var body = _s[(_pos + 1)..end];
        _pos = end + 1;
        string? yieldAs = null;
        foreach (var part in body.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split(':', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals("$yield_distance_as", StringComparison.OrdinalIgnoreCase))
                yieldAs = RStr.FromUtf8(kv[1].Trim());
        }
        return yieldAs;
    }

    private string Param(string name)
    {
        if (!_params.TryGetValue(name, out var v)) throw new RedisException($"No such parameter `{name}`");
        return v;
    }

    private string ReadWord()
    {
        var sb = new StringBuilder();
        while (!AtEnd)
        {
            char c = _s[_pos];
            if (c == '\\' && _pos + 1 < _s.Length) { sb.Append(_s[_pos + 1]); _pos += 2; continue; }
            if (!TextUtil.IsTokenChar(c)) break;
            sb.Append(c);
            _pos++;
        }
        return sb.ToString();
    }

    private QNode MakeTerm(string word, TermKind kind, int fuzzy, List<SchemaField>? fields)
    {
        var w = word.ToLowerInvariant();
        bool stop = kind == TermKind.Exact && _idx.IsStopword(w);
        return new TermNode(w, kind, fuzzy, fields, stop);
    }

    private QNode ParseAtom(List<SchemaField>? fields)
    {
        SkipWs();
        char c = Peek();
        if (c == '(')
        {
            _pos++;
            var n = ParseUnion(fields);
            SkipWs();
            if (Peek() != ')') throw Error();
            _pos++;
            return n;
        }
        if (c == '@') return ParseFieldModifier();
        if (c == '"')
        {
            char q = c;
            _pos++;
            int start = _pos;
            var sb = new StringBuilder();
            while (!AtEnd && _s[_pos] != q)
            {
                if (_s[_pos] == '\\' && _pos + 1 < _s.Length) { sb.Append(_s[_pos + 1]); _pos += 2; continue; }
                sb.Append(_s[_pos++]);
            }
            if (AtEnd) { _pos = start - 1; throw Error(); }
            _pos++;
            var terms = TextUtil.Tokenize(sb.ToString()).Where(t => !_idx.IsStopword(t)).ToList();
            if (terms.Count == 1) return new TermNode(terms[0], TermKind.Exact, 0, fields, false);
            return new PhraseNode(terms, fields);
        }
        if (c == '%')
        {
            int n = 0;
            while (Peek() == '%') { n++; _pos++; }
            var w = ReadWord();
            for (int k = 0; k < n; k++) { if (Peek() != '%') throw Error(); _pos++; }
            if (w.Length == 0) throw Error();
            return MakeTerm(w, TermKind.Fuzzy, n, fields);
        }
        if (c == '*')
        {
            _pos++;
            if (TextUtil.IsTokenChar(Peek()) || Peek() == '\\')
            {
                var w = ReadWord();
                if (Peek() == '*') { _pos++; return MakeTerm(w, TermKind.Infix, 0, fields); }
                return MakeTerm(w, TermKind.Suffix, 0, fields);
            }
            return new AllNode();
        }
        if (c == '$')
        {
            _pos++;
            var name = ReadWord();
            var val = RStr.ToUtf8(Param(name));
            var toks = TextUtil.Tokenize(val);
            if (toks.Count == 0) return new EmptyNode();
            if (toks.Count == 1) return MakeTerm(toks[0], TermKind.Exact, 0, fields);
            return new AndNode(toks.Select(t => MakeTerm(t, TermKind.Exact, 0, fields)).ToList());
        }
        if (TextUtil.IsTokenChar(c) || c == '\\' || (c == '-' && char.IsAsciiDigit(Peek(1))))
        {
            int start = _pos;
            if (c == '-') _pos++;
            var w = (c == '-' ? "-" : "") + ReadWord();
            if (Peek() == '(' && w.Equals("ismissing", StringComparison.OrdinalIgnoreCase))
            {
                _pos++;
                SkipWs();
                if (Peek() != '@') throw Error();
                _pos++;
                var fname = ReadFieldName();
                SkipWs();
                if (Peek() != ')') throw Error();
                _pos++;
                var f = _idx.FindField(fname);
                return f == null ? new EmptyNode() : new MissingNode(f);
            }
            if (Peek() == '*') { _pos++; return MakeTerm(w, TermKind.Prefix, 0, fields); }
            if (w.Length == 0) { _pos = start; throw Error(); }
            return MakeTerm(w, TermKind.Exact, 0, fields);
        }
        throw Error();
    }

    private string ReadFieldName()
    {
        var sb = new StringBuilder();
        while (!AtEnd)
        {
            char ch = _s[_pos];
            if (ch == '\\' && _pos + 1 < _s.Length) { sb.Append(_s[_pos + 1]); _pos += 2; continue; }
            if (TextUtil.IsTokenChar(ch) || ch == '.' || ch == '$') { sb.Append(ch); _pos++; continue; }
            break;
        }
        return RStr.FromUtf8(sb.ToString());
    }

    private QNode ParseFieldModifier()
    {
        int atPos = _pos;
        _pos++; // @
        var names = new List<string> { ReadFieldName() };
        while (Peek() == '|') { _pos++; names.Add(ReadFieldName()); }
        SkipWsOnly();
        if (Peek() != ':') { _pos = atPos; throw Error(); }
        _pos++;
        SkipWsOnly();
        var fields = names.Select(n => _idx.FindField(n)).ToList();
        bool unknown = fields.Any(f => f == null);
        var first = fields.FirstOrDefault();
        char c = Peek();
        if (c == '{')
        {
            var pats = ParseTagBody(first);
            if (unknown || first!.Type != FieldType.Tag) return new EmptyNode();
            return new TagNode(first, pats);
        }
        if (c == '[')
        {
            int start = _pos;
            int end = _s.IndexOf(']', _pos);
            if (end < 0) throw Error();
            var body = _s[(_pos + 1)..end];
            _pos = end + 1;
            var toks = body.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.StartsWith('$') ? RStr.ToUtf8(Param(t[1..])) : t).ToList();
            if (unknown) return new EmptyNode();
            if (toks.Count > 0 && toks[0].Equals("VECTOR_RANGE", StringComparison.OrdinalIgnoreCase))
            {
                var rawToks = body.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (rawToks.Length < 3 || first!.Type != FieldType.Vector || !RStr.TryParseDouble(toks[1], out var radius)) { _pos = start; throw Error(); }
                var blob = rawToks[2].StartsWith('$') ? Param(rawToks[2][1..]) : RStr.FromUtf8(rawToks[2]);
                var vec = SearchDoc.DecodeBlob(blob, first) ?? throw new RedisException("Error parsing vector similarity query: query vector blob size (" + RStr.ToBytes(blob).Length + ") does not match index's expected size (" + first.Dim * 4 + ").");
                SkipWsOnly();
                string? yieldAs = null;
                if (At("=>{")) { _pos += 2; yieldAs = ParseAttributes(); }
                return new VectorRangeNode(first, radius, vec, yieldAs);
            }
            if (first!.Type == FieldType.Geo)
            {
                if (toks.Count != 4 || !RStr.TryParseDouble(toks[0], out var lon) || !RStr.TryParseDouble(toks[1], out var lat)
                    || !RStr.TryParseDouble(toks[2], out var rad) || Geo.UnitToMeters(toks[3]) is not { } mul)
                    throw new RedisException("Syntax error at offset " + start + " near " + RStr.FromUtf8(body));
                return new GeoNode(first, lon, lat, rad * mul, $"{lon},{lat} --> {toks[2]} {toks[3]}");
            }
            if (first.Type != FieldType.Numeric) return new EmptyNode();
            if (toks.Count is < 1 or > 2) { _pos = start; throw Error(); }
            var (lo, loEx) = ParseBound(toks[0], start);
            var (hi, hiEx) = toks.Count == 2 ? ParseBound(toks[1], start) : (lo, loEx);
            return new NumericNode(first, lo, loEx, hi, hiEx);
        }
        var textFields = unknown ? null : fields.Where(f => f!.Type == FieldType.Text).Select(f => f!).ToList();
        var inner = ParseUnaryForField(textFields ?? new List<SchemaField>());
        if (unknown) return new EmptyNode();
        if (first!.Type == FieldType.Tag && inner is TermNode tn)
            return new TagNode(first, [new TagPattern(first.CaseSensitive ? tn.Term : tn.Term.ToLowerInvariant(), false, false)]);
        return inner;
    }

    private QNode ParseUnaryForField(List<SchemaField> fields)
    {
        SkipWsOnly();
        if (Peek() == '-' && !char.IsAsciiDigit(Peek(1))) { _pos++; return new NotNode(ParseUnaryForField(fields)); }
        if (Peek() == '~') { _pos++; return new OptionalNode(ParseUnaryForField(fields)); }
        return ParseAtom(fields);
    }

    private (double v, bool ex) ParseBound(string tok, int errPos)
    {
        bool ex = tok.StartsWith('(');
        if (ex) tok = tok[1..];
        if (tok.StartsWith('$')) tok = RStr.ToUtf8(Param(tok[1..]));
        if (!RStr.TryParseDouble(tok, out var v)) { _pos = errPos; throw Error(); }
        return (v, ex);
    }

    private List<TagPattern> ParseTagBody(SchemaField? field)
    {
        int start = _pos;
        _pos++; // {
        var pats = new List<TagPattern>();
        var sb = new StringBuilder();
        bool quoted = false;
        bool cs = field?.CaseSensitive ?? false;
        void Flush()
        {
            var raw = sb.ToString();
            sb.Clear();
            var v = raw.Trim();
            if (v.Length == 0) return;
            if (v.StartsWith('$') && !v.Contains(' ')) v = RStr.ToUtf8(Param(v[1..]));
            bool isQuoted = v.Length >= 2 && v[0] == '"' && v[^1] == '"';
            bool prefix = false, suffix = false;
            if (isQuoted) v = v[1..^1];
            else
            {
                if (v.EndsWith('*') && !v.EndsWith("\\*")) { prefix = true; v = v[..^1]; }
                if (v.StartsWith('*')) { suffix = true; v = v[1..]; }
            }
            v = v.Replace("\u0001", "*");
            pats.Add(new TagPattern(cs ? v : v.ToLowerInvariant(), prefix, suffix));
        }
        while (true)
        {
            if (AtEnd) { _pos = start; throw Error(); }
            char c = _s[_pos++];
            if (c == '\\' && !AtEnd) { char e = _s[_pos++]; sb.Append(e == '*' ? '\u0001' : e); continue; }
            if (c == '"') { quoted = !quoted; sb.Append(c); continue; }
            if (quoted) { sb.Append(c); continue; }
            if (c == '|') { Flush(); continue; }
            if (c == '}') { Flush(); break; }
            sb.Append(c);
        }
        return pats;
    }

    private KnnSpec ParseKnn()
    {
        int start = _pos;
        int end = _s.IndexOf(']', _pos);
        if (end < 0) throw Error();
        var toks = _s[(_pos + 1)..end].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        _pos = end + 1;
        if (toks.Length < 4 || !toks[0].Equals("KNN", StringComparison.OrdinalIgnoreCase)) { _pos = start; throw Error(); }
        var kTok = toks[1].StartsWith('$') ? RStr.ToUtf8(Param(toks[1][1..])) : toks[1];
        if (!int.TryParse(kTok, NumberStyles.None, CultureInfo.InvariantCulture, out var k)) { _pos = start; throw Error(); }
        if (!toks[2].StartsWith('@')) { _pos = start; throw Error(); }
        var fname = RStr.FromUtf8(toks[2][1..]);
        var field = _idx.FindField(fname);
        if (field == null || field.Type != FieldType.Vector)
            throw new RedisException($"Unknown field `{fname}`");
        var blob = toks[3].StartsWith('$') ? Param(toks[3][1..]) : RStr.FromUtf8(toks[3]);
        var vec = SearchDoc.DecodeBlob(blob, field) ?? throw new RedisException(
            $"Error parsing vector similarity query: query vector blob size ({RStr.ToBytes(blob).Length}) does not match index's expected size ({field.Dim * BlobElemSize(field)}).");
        var spec = new KnnSpec { K = k, Field = field, Vector = vec, ScoreName = "__" + field.Name + "_score" };
        for (int i = 4; i < toks.Length; i++)
        {
            var t = toks[i].ToUpperInvariant();
            if ((t == "AS" || t == "YIELD_DISTANCE_AS") && i + 1 < toks.Length) spec.ScoreName = RStr.FromUtf8(toks[++i]);
            else if (t is "EF_RUNTIME" or "EPSILON" or "HYBRID_POLICY" or "BATCH_SIZE" or "SHARD_K_RATIO" or "SEARCH_WINDOW_SIZE" or "USE_SEARCH_HISTORY" && i + 1 < toks.Length) i++;
            else { _pos = start; throw Error(); }
        }
        return spec;
    }

    private static int BlobElemSize(SchemaField f) => f.VecType switch { "FLOAT64" => 8, "FLOAT16" or "BFLOAT16" => 2, "INT8" or "UINT8" => 1, _ => 4 };
}
