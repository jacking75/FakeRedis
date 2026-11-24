using System.Globalization;
using System.Text.Json;
using DummyRedis.Server;

namespace DummyRedis.Modules.VectorSet;

/// <summary>
/// VSIM FILTER expressions: <c>.year &gt; 1950 and .genre == "action"</c>. Selectors access top level fields of the
/// element JSON attributes. Elements with missing attributes / invalid JSON / wrong types never match.
/// Operators (lowest to highest precedence): or ||, and &amp;&amp;, == != &gt; &gt;= &lt; &lt;= in, + -, * / %, **, unary ! not -.
/// </summary>
public sealed class FilterExpression
{
    private abstract class Node;
    private sealed class Lit(object value) : Node { public object Value = value; }
    private sealed class Sel(string name) : Node { public string Name = name; }
    private sealed class Arr(List<Node> items) : Node { public List<Node> Items = items; }
    private sealed class Un(string op, Node a) : Node { public string Op = op; public Node A = a; }
    private sealed class Bin(string op, Node a, Node b) : Node { public string Op = op; public Node A = a; public Node B = b; }

    private sealed class NoMatch : Exception;

    private readonly Node _root;

    private FilterExpression(Node root) => _root = root;

    // ---------------------------------------------------------------- tokenizer / parser

    private enum TT { Num, Str, Sel, Op, LParen, RParen, LBrack, RBrack, Comma, End }
    private readonly record struct Tok(TT Type, string Text, object? Value, int Pos);

    private sealed class Parser
    {
        private readonly string _s;
        private readonly List<Tok> _toks = new();
        private int _p;

        public Parser(string s)
        {
            _s = s;
            Tokenize();
        }

        private RedisException Error(int pos) => new($"ERR syntax error in FILTER expression near: {(pos < _s.Length ? _s[pos..] : "")}");

        private void Tokenize()
        {
            int i = 0;
            while (true)
            {
                while (i < _s.Length && char.IsWhiteSpace(_s[i])) i++;
                if (i >= _s.Length) { _toks.Add(new Tok(TT.End, "", null, i)); return; }
                char c = _s[i];
                int start = i;
                if (char.IsDigit(c) || (c == '.' && i + 1 < _s.Length && char.IsDigit(_s[i + 1])))
                {
                    while (i < _s.Length && (char.IsDigit(_s[i]) || _s[i] == '.' || _s[i] == 'e' || _s[i] == 'E'
                                             || ((_s[i] == '-' || _s[i] == '+') && (_s[i - 1] == 'e' || _s[i - 1] == 'E')))) i++;
                    if (!double.TryParse(_s[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) throw Error(start);
                    _toks.Add(new Tok(TT.Num, _s[start..i], d, start));
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    i++;
                    var sb = new System.Text.StringBuilder();
                    while (i < _s.Length && _s[i] != c)
                    {
                        if (_s[i] == '\\' && i + 1 < _s.Length) i++;
                        sb.Append(_s[i++]);
                    }
                    if (i >= _s.Length) throw Error(start);
                    i++;
                    _toks.Add(new Tok(TT.Str, _s[start..i], sb.ToString(), start));
                    continue;
                }
                if (c == '.')
                {
                    i++;
                    while (i < _s.Length && (char.IsLetterOrDigit(_s[i]) || _s[i] == '_')) i++;
                    if (i == start + 1) throw Error(start);
                    _toks.Add(new Tok(TT.Sel, _s[start..i], _s[(start + 1)..i], start));
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    while (i < _s.Length && (char.IsLetterOrDigit(_s[i]) || _s[i] == '_')) i++;
                    var word = _s[start..i].ToLowerInvariant();
                    switch (word)
                    {
                        case "and": case "or": case "not": case "in": _toks.Add(new Tok(TT.Op, word, null, start)); break;
                        case "true": _toks.Add(new Tok(TT.Num, word, 1.0, start)); break;
                        case "false": _toks.Add(new Tok(TT.Num, word, 0.0, start)); break;
                        default: throw Error(start);
                    }
                    continue;
                }
                switch (c)
                {
                    case '(': _toks.Add(new Tok(TT.LParen, "(", null, i++)); continue;
                    case ')': _toks.Add(new Tok(TT.RParen, ")", null, i++)); continue;
                    case '[': _toks.Add(new Tok(TT.LBrack, "[", null, i++)); continue;
                    case ']': _toks.Add(new Tok(TT.RBrack, "]", null, i++)); continue;
                    case ',': _toks.Add(new Tok(TT.Comma, ",", null, i++)); continue;
                }
                string[] ops = ["**", "&&", "||", "==", "!=", ">=", "<=", ">", "<", "+", "-", "*", "/", "%", "!"];
                var op = ops.FirstOrDefault(o => string.CompareOrdinal(_s, i, o, 0, o.Length) == 0);
                if (op == null) throw Error(start);
                i += op.Length;
                op = op switch { "&&" => "and", "||" => "or", "!" => "not", _ => op };
                _toks.Add(new Tok(TT.Op, op, null, start));
            }
        }

        private Tok Peek => _toks[_p];
        private Tok Next() => _toks[_p++];
        private bool IsOp(params string[] ops) => Peek.Type == TT.Op && ops.Contains(Peek.Text);

        public Node ParseAll()
        {
            var n = ParseOr();
            if (Peek.Type != TT.End) throw Error(Peek.Pos);
            return n;
        }

        private Node ParseOr()
        {
            var a = ParseAnd();
            while (IsOp("or")) { Next(); a = new Bin("or", a, ParseAnd()); }
            return a;
        }

        private Node ParseAnd()
        {
            var a = ParseCmp();
            while (IsOp("and")) { Next(); a = new Bin("and", a, ParseCmp()); }
            return a;
        }

        private Node ParseCmp()
        {
            var a = ParseAdd();
            while (IsOp("==", "!=", ">", ">=", "<", "<=", "in")) { var op = Next().Text; a = new Bin(op, a, ParseAdd()); }
            return a;
        }

        private Node ParseAdd()
        {
            var a = ParseMul();
            while (IsOp("+", "-")) { var op = Next().Text; a = new Bin(op, a, ParseMul()); }
            return a;
        }

        private Node ParseMul()
        {
            var a = ParsePow();
            while (IsOp("*", "/", "%")) { var op = Next().Text; a = new Bin(op, a, ParsePow()); }
            return a;
        }

        private Node ParsePow()
        {
            var a = ParseUnary();
            if (IsOp("**")) { Next(); return new Bin("**", a, ParsePow()); }
            return a;
        }

        private Node ParseUnary()
        {
            if (IsOp("not")) { Next(); return new Un("not", ParseUnary()); }
            if (IsOp("-")) { Next(); return new Un("-", ParseUnary()); }
            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            var t = Next();
            switch (t.Type)
            {
                case TT.Num: return new Lit(t.Value!);
                case TT.Str: return new Lit(t.Value!);
                case TT.Sel: return new Sel((string)t.Value!);
                case TT.LParen:
                {
                    var n = ParseOr();
                    if (Peek.Type != TT.RParen) throw Error(Peek.Pos);
                    Next();
                    return n;
                }
                case TT.LBrack:
                {
                    var items = new List<Node>();
                    if (Peek.Type == TT.RBrack) { Next(); return new Arr(items); }
                    while (true)
                    {
                        var it = Next();
                        if (it.Type is not (TT.Num or TT.Str)) throw Error(it.Pos);
                        items.Add(new Lit(it.Value!));
                        if (Peek.Type == TT.Comma) { Next(); continue; }
                        if (Peek.Type == TT.RBrack) { Next(); return new Arr(items); }
                        throw Error(Peek.Pos);
                    }
                }
                default:
                    throw Error(t.Pos);
            }
        }
    }

    /// <summary>Compiles an expression (throws the Redis syntax error on failure). The text is a UTF-8 binary string.</summary>
    public static FilterExpression Compile(string binaryText)
        => new(new Parser(RStr.ToUtf8(binaryText)).ParseAll());

    // ---------------------------------------------------------------- evaluation

    /// <summary>Evaluates against the element attributes (JSON text, binary string). Returns false on missing data.</summary>
    public bool Matches(string? attributes)
    {
        if (attributes == null) return false;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(RStr.ToUtf8(attributes)); }
        catch { return false; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            try { return Truthy(Eval(_root, doc.RootElement)); }
            catch (NoMatch) { return false; }
        }
    }

    private static bool Truthy(object v) => v switch
    {
        double d => d != 0,
        string s => s.Length > 0,
        List<object> l => l.Count > 0,
        _ => false,
    };

    private static object FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.True => 1.0,
        JsonValueKind.False => 0.0,
        JsonValueKind.Array when e.EnumerateArray().All(x => x.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            => e.EnumerateArray().Select(FromJson).ToList(),
        _ => throw new NoMatch(),
    };

    private static double Num(object v) => v is double d ? d : throw new NoMatch();

    private static bool ValueEquals(object a, object b) => (a, b) switch
    {
        (double x, double y) => x == y,
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        _ => false,
    };

    private static object Eval(Node n, JsonElement attrs)
    {
        switch (n)
        {
            case Lit l: return l.Value;
            case Sel s:
                if (!attrs.TryGetProperty(s.Name, out var e)) throw new NoMatch();
                return FromJson(e);
            case Arr a: return a.Items.Select(x => Eval(x, attrs)).ToList();
            case Un u:
                var v = Eval(u.A, attrs);
                return u.Op == "not" ? (Truthy(v) ? 0.0 : 1.0) : -Num(v);
            case Bin b:
                if (b.Op == "and") return Truthy(Eval(b.A, attrs)) && Truthy(Eval(b.B, attrs)) ? 1.0 : 0.0;
                if (b.Op == "or") return Truthy(Eval(b.A, attrs)) || Truthy(Eval(b.B, attrs)) ? 1.0 : 0.0;
                var x = Eval(b.A, attrs);
                var y = Eval(b.B, attrs);
                switch (b.Op)
                {
                    case "==": return ValueEquals(x, y) ? 1.0 : 0.0;
                    case "!=": return ValueEquals(x, y) ? 0.0 : 1.0;
                    case "in":
                        if (y is List<object> list) return list.Any(it => ValueEquals(x, it)) ? 1.0 : 0.0;
                        if (x is string xs && y is string ys) return ys.Contains(xs, StringComparison.Ordinal) ? 1.0 : 0.0;
                        return 0.0;
                    case ">" or ">=" or "<" or "<=":
                    {
                        int cmp;
                        if (x is double dx && y is double dy) cmp = dx.CompareTo(dy);
                        else if (x is string sx && y is string sy) cmp = string.CompareOrdinal(sx, sy);
                        else return 0.0;
                        bool r = b.Op switch { ">" => cmp > 0, ">=" => cmp >= 0, "<" => cmp < 0, _ => cmp <= 0 };
                        return r ? 1.0 : 0.0;
                    }
                    case "+": return Num(x) + Num(y);
                    case "-": return Num(x) - Num(y);
                    case "*": return Num(x) * Num(y);
                    case "/": return Num(x) / Num(y);
                    case "%": return Num(x) % Num(y);
                    case "**": return Math.Pow(Num(x), Num(y));
                }
                break;
        }
        throw new NoMatch();
    }
}
