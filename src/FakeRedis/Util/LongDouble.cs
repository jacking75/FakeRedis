using System.Numerics;

namespace FakeRedis;

/// <summary>
/// x87 80-bit long double (64-bit mantissa) as used by Redis INCRBYFLOAT / HINCRBYFLOAT on x86-64:
/// strtold parsing, one rounded addition and printf("%.17Lf") output, all done exactly with BigInteger.
/// Value = Mantissa * 2^Exponent (Mantissa signed), or infinity.
/// </summary>
public readonly struct LongDouble
{
    const int MantBits = 64;
    const int MinExp = -16445;   // smallest denormal 2^-16445
    const int MaxExp = 16384;    // values >= 2^16384 overflow

    readonly BigInteger _mant;
    readonly int _exp;
    readonly int _inf;           // 0 = finite, +1 / -1 = +inf / -inf

    LongDouble(BigInteger mant, int exp, int inf) { _mant = mant; _exp = exp; _inf = inf; }

    public bool IsFinite => _inf == 0;
    bool IsZero => _inf == 0 && _mant.IsZero;

    /// <summary>Rounds sign * num / den (num, den > 0) to the nearest long double (ties to even).</summary>
    static LongDouble Round(int sign, BigInteger num, BigInteger den)
    {
        if (num.IsZero) return new LongDouble(BigInteger.Zero, 0, 0);
        // choose e so that num / (den * 2^e) has exactly MantBits integer bits
        long e = (long)(num.GetBitLength() - den.GetBitLength()) - MantBits;
        BigInteger q, r, d;
        while (true)
        {
            if (e < MinExp) e = MinExp;
            var n = e < 0 ? num << (int)-e : num;
            d = e > 0 ? den << (int)e : den;
            q = BigInteger.DivRem(n, d, out r);
            if (q.GetBitLength() > MantBits) { e++; continue; }
            if (q.GetBitLength() < MantBits && e > MinExp) { e--; continue; }
            break;
        }
        var twice = r * 2;
        if (twice > d || (twice == d && !q.IsEven)) q++;
        if (q.GetBitLength() > MantBits) { q >>= 1; e++; }
        if (e + MantBits > MaxExp) return new LongDouble(BigInteger.Zero, 0, sign);
        return new LongDouble(sign < 0 ? -q : q, (int)e, 0);
    }

    /// <summary>Redis string2ld: strtold with no leading space, whole string consumed, no NaN, no overflow/underflow to zero.</summary>
    public static bool TryParse(string s, out LongDouble value)
    {
        value = default;
        if (s.Length == 0 || s.Length >= 5 * 1024 || IsCSpace(s[0])) return false;
        int i = 0, sign = 1;
        if (s[i] == '+' || s[i] == '-') { if (s[i] == '-') sign = -1; i++; }
        var rest = s[i..].ToLowerInvariant();
        if (rest is "inf" or "infinity") { value = new LongDouble(BigInteger.Zero, 0, sign); return true; }
        bool hex = rest.StartsWith("0x") && rest.Length > 2 && (IsHex(rest[2]) || (rest[2] == '.' && rest.Length > 3 && IsHex(rest[3])));
        int radix = hex ? 16 : 10;
        int p = hex ? 2 : 0;
        BigInteger digits = BigInteger.Zero;
        int nDigits = 0, fracDigits = 0;
        bool dot = false;
        for (; p < rest.Length; p++)
        {
            char c = rest[p];
            if (c == '.' && !dot) { dot = true; continue; }
            int dv = hex ? HexVal(c) : (c >= '0' && c <= '9' ? c - '0' : -1);
            if (dv < 0) break;
            digits = digits * radix + dv;
            nDigits++;
            if (dot) fracDigits++;
        }
        if (nDigits == 0) return false;
        long exp = 0;
        if (p < rest.Length && rest[p] == (hex ? 'p' : 'e'))
        {
            int q = p + 1;
            int esign = 1;
            if (q < rest.Length && (rest[q] == '+' || rest[q] == '-')) { if (rest[q] == '-') esign = -1; q++; }
            if (q >= rest.Length || rest[q] < '0' || rest[q] > '9') return false;
            for (; q < rest.Length && rest[q] >= '0' && rest[q] <= '9'; q++) exp = Math.Min(exp * 10 + (rest[q] - '0'), 1_000_000);
            exp *= esign;
            p = q;
        }
        if (p != rest.Length) return false;
        if (digits.IsZero) { value = new LongDouble(BigInteger.Zero, 0, 0); return true; }
        BigInteger num = digits, den = BigInteger.One;
        if (hex)
        {
            long e2 = Math.Clamp(exp - 4L * fracDigits, -40000, 40000);
            if (e2 >= 0) num <<= (int)e2; else den <<= (int)-e2;
        }
        else
        {
            long e10 = Math.Clamp(exp - fracDigits, -20000, 20000);
            if (e10 >= 0) num *= BigInteger.Pow(10, (int)e10); else den = BigInteger.Pow(10, (int)-e10);
        }
        value = Round(sign, num, den);
        return value.IsFinite && !value.IsZero;   // ERANGE: HUGE_VAL or underflow to zero
    }

    public static LongDouble operator +(LongDouble a, LongDouble b)
    {
        if (a._inf != 0 || b._inf != 0)
            return new LongDouble(BigInteger.Zero, 0, a._inf + b._inf == 0 ? 2 : Math.Sign(a._inf + b._inf));
        if (a.IsZero) return b;
        if (b.IsZero) return a;
        int e = Math.Min(a._exp, b._exp);
        var sum = (a._mant << (a._exp - e)) + (b._mant << (b._exp - e));
        if (sum.IsZero) return new LongDouble(BigInteger.Zero, 0, 0);
        var mag = BigInteger.Abs(sum);
        return e >= 0 ? Round(sum.Sign, mag << e, BigInteger.One) : Round(sum.Sign, mag, BigInteger.One << -e);
    }

    /// <summary>Redis ld2string(LD_STR_HUMAN): "%.17Lf", trailing zeros and dot removed, "-0" -> "0".</summary>
    public string ToHumanString()
    {
        var scale = BigInteger.Pow(10, 17);
        var mag = BigInteger.Abs(_mant) * scale;
        BigInteger q;
        if (_exp >= 0) q = mag << _exp;
        else
        {
            var d = BigInteger.One << -_exp;
            q = BigInteger.DivRem(mag, d, out var r);
            var twice = r * 2;
            if (twice > d || (twice == d && !q.IsEven)) q++;
        }
        var digits = q.ToString().PadLeft(18, '0');
        var s = (_mant.Sign < 0 ? "-" : "") + digits[..^17] + "." + digits[^17..];
        s = s.TrimEnd('0').TrimEnd('.');
        return s == "-0" ? "0" : s;
    }

    static bool IsCSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';
    static bool IsHex(char c) => HexVal(c) >= 0;
    static int HexVal(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
}
