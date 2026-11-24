using System.Globalization;
using System.Text;

namespace DummyRedis.Modules.Json;

/// <summary>
/// Minimal mutable JSON document model used by the JSON module (and by Search for JSON documents).
/// A custom model (instead of System.Text.Json.Nodes) keeps insertion order, int/float distinction and
/// RedisJSON (serde_json) compatible formatting/parsing errors trivial to implement.
/// Strings are normal .NET (UTF-16) text, not binary strings.
/// </summary>
public abstract class JNode
{
    public abstract string TypeName { get; }
    public abstract JNode DeepClone();

    public string ToJson(string indent = "", string newline = "", string space = "")
    {
        var sb = new StringBuilder();
        JsonFormat.Write(sb, this, indent, newline, space, 0);
        return sb.ToString();
    }

    public override string ToString() => ToJson();
}

public sealed class JObject : JNode
{
    public readonly List<KeyValuePair<string, JNode>> Props = new();
    public override string TypeName => "object";

    public int IndexOf(string key)
    {
        for (int i = 0; i < Props.Count; i++) if (Props[i].Key == key) return i;
        return -1;
    }

    public JNode? Get(string key) { int i = IndexOf(key); return i < 0 ? null : Props[i].Value; }

    public void Set(string key, JNode value)
    {
        int i = IndexOf(key);
        if (i < 0) Props.Add(new(key, value)); else Props[i] = new(key, value);
    }

    public bool Remove(string key)
    {
        int i = IndexOf(key);
        if (i < 0) return false;
        Props.RemoveAt(i);
        return true;
    }

    public override JNode DeepClone()
    {
        var o = new JObject();
        foreach (var kv in Props) o.Props.Add(new(kv.Key, kv.Value.DeepClone()));
        return o;
    }
}

public sealed class JArray : JNode
{
    public readonly List<JNode> Items = new();
    public override string TypeName => "array";
    public override JNode DeepClone()
    {
        var a = new JArray();
        foreach (var x in Items) a.Items.Add(x.DeepClone());
        return a;
    }
}

public sealed class JString(string value) : JNode
{
    public string Value = value;
    public override string TypeName => "string";
    public override JNode DeepClone() => new JString(Value);
}

public sealed class JNumber : JNode
{
    public bool IsInt;
    public long L;
    public double D;
    public JNumber(long v) { IsInt = true; L = v; D = v; }
    public JNumber(double v) { IsInt = false; D = v; L = (long)v; }
    public double Value => IsInt ? L : D;
    public override string TypeName => IsInt ? "integer" : "number";
    public override JNode DeepClone() => IsInt ? new JNumber(L) : new JNumber(D);
}

public sealed class JBool(bool value) : JNode
{
    public bool Value = value;
    public override string TypeName => "boolean";
    public override JNode DeepClone() => new JBool(Value);
}

public sealed class JNull : JNode
{
    public static JNull Instance => new();
    public override string TypeName => "null";
    public override JNode DeepClone() => new JNull();
}

public sealed class JsonParseException(string message) : Exception(message);

/// <summary>Serialization helpers compatible with serde_json output.</summary>
public static class JsonFormat
{
    public static void Write(StringBuilder sb, JNode n, string indent, string newline, string space, int level)
    {
        switch (n)
        {
            case JNull: sb.Append("null"); break;
            case JBool b: sb.Append(b.Value ? "true" : "false"); break;
            case JNumber num: sb.Append(FormatNumber(num)); break;
            case JString s: WriteString(sb, s.Value); break;
            case JArray a:
                if (a.Items.Count == 0) { sb.Append("[]"); break; }
                sb.Append('[');
                for (int i = 0; i < a.Items.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(newline); Indent(sb, indent, level + 1);
                    Write(sb, a.Items[i], indent, newline, space, level + 1);
                }
                sb.Append(newline); Indent(sb, indent, level);
                sb.Append(']');
                break;
            case JObject o:
                if (o.Props.Count == 0) { sb.Append("{}"); break; }
                sb.Append('{');
                for (int i = 0; i < o.Props.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(newline); Indent(sb, indent, level + 1);
                    WriteString(sb, o.Props[i].Key);
                    sb.Append(':').Append(space);
                    Write(sb, o.Props[i].Value, indent, newline, space, level + 1);
                }
                sb.Append(newline); Indent(sb, indent, level);
                sb.Append('}');
                break;
        }
    }

    private static void Indent(StringBuilder sb, string indent, int level)
    {
        if (indent.Length == 0) return;
        for (int i = 0; i < level; i++) sb.Append(indent);
    }

    public static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static string FormatNumber(JNumber n) => n.IsInt ? n.L.ToString(CultureInfo.InvariantCulture) : FormatDouble(n.D);

    /// <summary>Formats a double like Rust's ryu (used by serde_json): 1.0, 0.1, 1e20, 1.5e-7.</summary>
    public static string FormatDouble(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        if (d == 0) return double.IsNegative(d) ? "-0.0" : "0.0";
        // shortest round-trip digits
        var shortest = d.ToString("R", CultureInfo.InvariantCulture);
        bool neg = d < 0;
        // extract digits and exponent from shortest representation
        string mant = shortest.TrimStart('-');
        int exp = 0;
        int ei = mant.IndexOfAny(['E', 'e']);
        if (ei >= 0)
        {
            exp = int.Parse(mant[(ei + 1)..], CultureInfo.InvariantCulture);
            mant = mant[..ei];
        }
        int dot = mant.IndexOf('.');
        string intPart = dot < 0 ? mant : mant[..dot];
        string frac = dot < 0 ? "" : mant[(dot + 1)..];
        string digits = (intPart + frac).TrimStart('0');
        int leadingZerosRemoved = (intPart + frac).Length - (intPart + frac).TrimStart('0').Length;
        // decimal point position relative to start of digits
        int point = intPart.Length + exp - leadingZerosRemoved;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        int len = digits.Length;
        int kk = point; // position of decimal point: value = 0.digits * 10^kk
        var sb = new StringBuilder();
        if (neg) sb.Append('-');
        if (len <= kk && kk <= 16)
        {
            sb.Append(digits).Append('0', kk - len).Append(".0");
        }
        else if (0 < kk && kk <= 16)
        {
            sb.Append(digits, 0, kk).Append('.').Append(digits, kk, len - kk);
        }
        else if (-5 < kk && kk <= 0)
        {
            sb.Append("0.").Append('0', -kk).Append(digits);
        }
        else
        {
            int e = kk - 1;
            sb.Append(digits[0]);
            if (len > 1) sb.Append('.').Append(digits, 1, len - 1);
            sb.Append('e').Append(e.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}

/// <summary>JSON parser producing serde_json-like error messages ("expected value at line 1 column 1").</summary>
public sealed class JsonParser
{
    private readonly string _s;
    private int _i;
    private int _depth;

    private JsonParser(string s) { _s = s; }

    public static JNode Parse(string text)
    {
        var p = new JsonParser(text);
        p.SkipWs();
        var v = p.ParseValue();
        p.SkipWs();
        if (p._i < p._s.Length) throw p.Error("trailing characters", p._i + 1);
        return v;
    }

    public static bool TryParse(string text, out JNode? node, out string? error)
    {
        try { node = Parse(text); error = null; return true; }
        catch (JsonParseException e) { node = null; error = e.Message; return false; }
    }

    private JsonParseException Error(string msg, int pos)
    {
        // pos is 1-based char position; compute line/column
        int line = 1, col = 0;
        for (int k = 0; k < Math.Min(pos, _s.Length) ; k++)
        {
            if (_s[k] == '\n') { line++; col = 0; } else col++;
        }
        if (pos > _s.Length) col += 0;
        return new JsonParseException($"{msg} at line {line} column {col}");
    }

    private JsonParseException ErrorHere(string msg) => Error(msg, _i + 1);
    private JsonParseException Eof(string msg) => Error(msg, _s.Length);

    private void SkipWs()
    {
        while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t' || _s[_i] == '\n' || _s[_i] == '\r')) _i++;
    }

    private JNode ParseValue()
    {
        if (_i >= _s.Length) throw Eof("EOF while parsing a value");
        if (++_depth > 128) throw ErrorHere("recursion limit exceeded");
        try
        {
            char c = _s[_i];
            switch (c)
            {
                case '{': return ParseObject();
                case '[': return ParseArray();
                case '"': return new JString(ParseString());
                case 't': Ident("true"); return new JBool(true);
                case 'f': Ident("false"); return new JBool(false);
                case 'n': Ident("null"); return new JNull();
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                    throw ErrorHere("expected value");
            }
        }
        finally { _depth--; }
    }

    private void Ident(string word)
    {
        for (int k = 0; k < word.Length; k++)
        {
            if (_i >= _s.Length) throw Eof("EOF while parsing a value");
            if (_s[_i] != word[k]) throw ErrorHere("expected ident");
            _i++;
        }
    }

    private JNode ParseNumber()
    {
        int start = _i;
        if (_s[_i] == '-') _i++;
        if (_i >= _s.Length) throw Eof("EOF while parsing a value");
        if (_s[_i] == '0') _i++;
        else if (_s[_i] >= '1' && _s[_i] <= '9') while (_i < _s.Length && char.IsAsciiDigit(_s[_i])) _i++;
        else throw ErrorHere("invalid number");
        bool isFloat = false;
        if (_i < _s.Length && _s[_i] == '.')
        {
            isFloat = true; _i++;
            if (_i >= _s.Length) throw Eof("EOF while parsing a value");
            if (!char.IsAsciiDigit(_s[_i])) throw ErrorHere("invalid number");
            while (_i < _s.Length && char.IsAsciiDigit(_s[_i])) _i++;
        }
        if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E'))
        {
            isFloat = true; _i++;
            if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
            if (_i >= _s.Length) throw Eof("EOF while parsing a value");
            if (!char.IsAsciiDigit(_s[_i])) throw ErrorHere("invalid number");
            while (_i < _s.Length && char.IsAsciiDigit(_s[_i])) _i++;
        }
        var text = _s[start.._i];
        if (!isFloat && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
            return new JNumber(l);
        var d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (double.IsInfinity(d)) throw Error("number out of range", _i);
        return new JNumber(d);
    }

    private string ParseString()
    {
        _i++; // opening quote
        var sb = new StringBuilder();
        while (true)
        {
            if (_i >= _s.Length) throw Eof("EOF while parsing a string");
            char c = _s[_i];
            if (c == '"') { _i++; return sb.ToString(); }
            if (c == '\\')
            {
                _i++;
                if (_i >= _s.Length) throw Eof("EOF while parsing a string");
                char e = _s[_i++];
                switch (e)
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
                        if (_i + 4 > _s.Length) throw Eof("EOF while parsing a string");
                        if (!int.TryParse(_s.AsSpan(_i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp))
                            throw ErrorHere("invalid escape");
                        sb.Append((char)cp);
                        _i += 4;
                        break;
                    default: throw Error("invalid escape", _i);
                }
                continue;
            }
            if (c < 0x20) throw ErrorHere("control character (\\u0000-\\u001F) found while parsing a string");
            sb.Append(c);
            _i++;
        }
    }

    private JNode ParseArray()
    {
        _i++;
        var a = new JArray();
        SkipWs();
        if (_i >= _s.Length) throw Eof("EOF while parsing a list");
        if (_s[_i] == ']') { _i++; return a; }
        while (true)
        {
            SkipWs();
            a.Items.Add(ParseValue());
            SkipWs();
            if (_i >= _s.Length) throw Eof("EOF while parsing a list");
            if (_s[_i] == ',') { _i++; SkipWs(); if (_i < _s.Length && _s[_i] == ']') throw ErrorHere("trailing comma"); continue; }
            if (_s[_i] == ']') { _i++; return a; }
            throw ErrorHere("expected `,` or `]`");
        }
    }

    private JNode ParseObject()
    {
        _i++;
        var o = new JObject();
        SkipWs();
        if (_i >= _s.Length) throw Eof("EOF while parsing an object");
        if (_s[_i] == '}') { _i++; return o; }
        while (true)
        {
            SkipWs();
            if (_i >= _s.Length) throw Eof("EOF while parsing an object");
            if (_s[_i] != '"') throw ErrorHere("key must be a string");
            var key = ParseString();
            SkipWs();
            if (_i >= _s.Length) throw Eof("EOF while parsing an object");
            if (_s[_i] != ':') throw ErrorHere("expected `:`");
            _i++;
            SkipWs();
            o.Set(key, ParseValue());
            SkipWs();
            if (_i >= _s.Length) throw Eof("EOF while parsing an object");
            if (_s[_i] == ',') { _i++; SkipWs(); if (_i < _s.Length && _s[_i] == '}') throw ErrorHere("trailing comma"); continue; }
            if (_s[_i] == '}') { _i++; return o; }
            throw ErrorHere("expected `,` or `}`");
        }
    }
}
