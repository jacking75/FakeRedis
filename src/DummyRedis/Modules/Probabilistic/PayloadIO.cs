using System.Text;

namespace DummyRedis.Modules;

/// <summary>
/// Tiny binary writer/reader used by the module-like types (bloom, cuckoo, cms, topk, t-digest, timeseries,
/// vector sets) to implement <see cref="Storage.IModuleValue.SaveModule"/> and their loaders.
/// The format is private to DummyRedis (it only has to round-trip).
/// </summary>
public sealed class PayloadWriter
{
    private readonly MemoryStream _ms = new();
    private readonly BinaryWriter _w;

    public PayloadWriter() => _w = new BinaryWriter(_ms, Encoding.Latin1, leaveOpen: true);

    public PayloadWriter Long(long v) { _w.Write(v); return this; }
    public PayloadWriter Int(int v) { _w.Write(v); return this; }
    public PayloadWriter Double(double v) { _w.Write(v); return this; }
    public PayloadWriter Float(float v) { _w.Write(v); return this; }
    public PayloadWriter Bool(bool v) { _w.Write(v); return this; }

    /// <summary>Binary string (chars are bytes).</summary>
    public PayloadWriter Str(string? s)
    {
        if (s == null) { _w.Write(-1); return this; }
        _w.Write(s.Length);
        _w.Write(RStr.ToBytes(s));
        return this;
    }

    public byte[] ToArray()
    {
        _w.Flush();
        return _ms.ToArray();
    }
}

public sealed class PayloadReader(byte[] data)
{
    private readonly BinaryReader _r = new(new MemoryStream(data), Encoding.Latin1);

    public long Long() => _r.ReadInt64();
    public int Int() => _r.ReadInt32();
    public double Double() => _r.ReadDouble();
    public float Float() => _r.ReadSingle();
    public bool Bool() => _r.ReadBoolean();

    public string? StrOrNull()
    {
        int n = _r.ReadInt32();
        if (n < 0) return null;
        return RStr.FromBytes(_r.ReadBytes(n));
    }

    public string Str() => StrOrNull() ?? "";
}

/// <summary>Helpers shared by the module command families.</summary>
public static class ModuleUtil
{
    /// <summary>Strict integer parsing (Redis rules).</summary>
    public static bool TryLong(string s, out long v) => RStr.TryParseLong(s, out v);

    /// <summary>Double parsing like RedisModule_StringToDouble (accepts inf, rejects nan).</summary>
    public static bool TryDouble(string s, out double v) => RStr.TryParseDouble(s, out v);

    /// <summary>C printf("%f") formatting (6 decimals).</summary>
    public static string F6(double d) => d.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
}
