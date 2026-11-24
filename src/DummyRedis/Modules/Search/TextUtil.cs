using System.Globalization;
using System.Text;

namespace DummyRedis.Modules.Search;

/// <summary>Naive text processing: tokenization, stemming, stopwords, number formatting.</summary>
public static class TextUtil
{
    public static readonly string[] DefaultStopwords =
    [
        "a", "is", "the", "an", "and", "are", "as", "at", "be", "but", "by", "for", "if", "in", "into", "it",
        "no", "not", "of", "on", "or", "such", "that", "their", "then", "there", "these", "they", "this", "to",
        "was", "will", "with",
    ];

    public static bool IsTokenChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Splits text into lowercase tokens (letters, digits and '_').</summary>
    public static List<string> Tokenize(string text)
    {
        var res = new List<string>();
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (IsTokenChar(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0) { res.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) res.Add(sb.ToString());
        return res;
    }

    /// <summary>Very small suffix-stripping stemmer (not Snowball; just good enough for plurals/-ing/-ed).</summary>
    public static string Stem(string w)
    {
        if (w.Length <= 3) return w;
        if (w.EndsWith("ies") && w.Length > 4) return w[..^3] + "y";
        if (w.EndsWith("sses")) return w[..^2];
        if (w.EndsWith("es") && (w.EndsWith("shes") || w.EndsWith("ches") || w.EndsWith("xes") || w.EndsWith("zes"))) return w[..^2];
        if (w.EndsWith("ing") && w.Length > 5) return Undouble(w[..^3]);
        if (w.EndsWith("ed") && w.Length > 4) return Undouble(w[..^2]);
        if (w.EndsWith("ly") && w.Length > 4) return w[..^2];
        if (w.EndsWith('s') && !w.EndsWith("ss") && !w.EndsWith("us") && !w.EndsWith("is")) return w[..^1];
        return w;
    }

    private static string Undouble(string w)
        => w.Length > 2 && w[^1] == w[^2] && !"lsz".Contains(w[^1]) ? w[..^1] : w;

    public static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    /// <summary>Formats a number like RediSearch does in replies (%.12g style; integers without decimals).</summary>
    public static string Num(double d)
    {
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (double.IsNaN(d)) return "nan";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e15) return ((long)d).ToString(CultureInfo.InvariantCulture);
        var s = d.ToString("G12", CultureInfo.InvariantCulture);
        int e = s.IndexOf('E');
        if (e >= 0)
        {
            var mant = s[..e];
            var exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
            s = mant + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
        }
        return s;
    }

    /// <summary>Simple glob matching used for FT.CONFIG GET.</summary>
    public static bool Glob(string pattern, string s) => RStr.GlobMatch(pattern, s, true);
}
