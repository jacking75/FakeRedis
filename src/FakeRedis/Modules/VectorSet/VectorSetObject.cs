using System.Text.Json.Nodes;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Modules.VectorSet;

/// <summary>
/// Redis 8 vector set ("vectorset"). Brute force: no HNSW graph, every search is a linear scan.
/// Vectors are stored normalized (plus their L2 norm) after applying the requested quantization, so VEMB returns
/// de-quantized values close to what Redis returns (Q8 rounding is emulated; BIN keeps only the sign).
/// </summary>
public sealed class VectorSetObject : RedisObject, IModuleValue
{
    public const string ModuleType = "vectorset";
    private static long _nextUid;

    public sealed class Node
    {
        /// <summary>Normalized (and de-quantized) vector.</summary>
        public required float[] Unit;
        public float Norm;
        /// <summary>Q8 quantization range (max abs component of the normalized vector).</summary>
        public float Range;
        public string? Attributes;
        public long Uid;
    }

    /// <summary>Stored dimension (after REDUCE).</summary>
    public int Dim;
    /// <summary>Input dimension when a projection (REDUCE) is used, otherwise 0.</summary>
    public int InputDim;
    /// <summary>Projection matrix, Dim rows of InputDim columns.</summary>
    public float[]? Projection;
    /// <summary>"int8" (Q8, default), "f32" (NOQUANT) or "bin".</summary>
    public string Quant = "int8";
    public int M = 16;
    public long Uid = Interlocked.Increment(ref _nextUid);
    public long MaxNodeUid;
    public Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);

    public override string TypeName => ModuleType;
    public override string Encoding => "raw";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 0;
    public override bool IsEmpty => Nodes.Count == 0;
    public override long ApproxMemory => 128 + Nodes.Sum(kv => kv.Key.Length + kv.Value.Unit.Length * 4L + (kv.Value.Attributes?.Length ?? 0) + 64);

    /// <summary>Deterministic random projection (Gaussian, scaled by 1/sqrt(dim)).</summary>
    public static float[] MakeProjection(int inputDim, int dim)
    {
        var rnd = new Random(inputDim * 7919 + dim);
        var m = new float[dim * inputDim];
        double scale = 1.0 / Math.Sqrt(dim);
        for (int i = 0; i < m.Length; i++)
        {
            double u1 = 1.0 - rnd.NextDouble(), u2 = rnd.NextDouble();
            m[i] = (float)(Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2) * scale);
        }
        return m;
    }

    public float[] Project(float[] v)
    {
        if (Projection == null) return v;
        var r = new float[Dim];
        for (int i = 0; i < Dim; i++)
        {
            double s = 0;
            for (int j = 0; j < InputDim; j++) s += Projection[i * InputDim + j] * v[j];
            r[i] = (float)s;
        }
        return r;
    }

    /// <summary>Normalizes and quantizes a (projected) vector.</summary>
    public Node MakeNode(float[] v)
    {
        double n2 = 0;
        foreach (var x in v) n2 += (double)x * x;
        float norm = (float)Math.Sqrt(n2);
        var unit = new float[v.Length];
        for (int i = 0; i < v.Length; i++) unit[i] = norm == 0 ? 0 : v[i] / norm;
        float range = 0;
        if (Quant == "int8")
        {
            foreach (var x in unit) range = Math.Max(range, Math.Abs(x));
            for (int i = 0; i < unit.Length; i++)
                unit[i] = range == 0 ? 0 : (float)(Math.Clamp(Math.Round(unit[i] / range * 127, MidpointRounding.AwayFromZero), -127, 127) * range / 127);
        }
        else if (Quant == "bin")
        {
            float c = (float)(1 / Math.Sqrt(unit.Length));
            for (int i = 0; i < unit.Length; i++) unit[i] = unit[i] > 0 ? c : -c;
        }
        return new Node { Unit = unit, Norm = norm, Range = range };
    }

    public static double Similarity(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++) { dot += (double)a[i] * b[i]; na += (double)a[i] * a[i]; nb += (double)b[i] * b[i]; }
        if (na == 0 || nb == 0) return 0.5;
        double cos = Math.Clamp(dot / Math.Sqrt(na * nb), -1, 1);
        return 1.0 - (1.0 - cos) / 2.0;
    }

    public float[] Embedding(Node n) => n.Unit.Select(x => x * n.Norm).ToArray();

    public sbyte[] Q8Bytes(Node n) => n.Unit.Select(x => (sbyte)(n.Range == 0 ? 0 : Math.Clamp(Math.Round(x / n.Range * 127, MidpointRounding.AwayFromZero), -127, 127))).ToArray();

    public override RedisObject Clone() => new VectorSetObject
    {
        Dim = Dim, InputDim = InputDim, Projection = (float[]?)Projection?.Clone(), Quant = Quant, M = M, MaxNodeUid = MaxNodeUid,
        Nodes = Nodes.ToDictionary(kv => kv.Key, kv => new Node
        {
            Unit = (float[])kv.Value.Unit.Clone(), Norm = kv.Value.Norm, Range = kv.Value.Range, Attributes = kv.Value.Attributes, Uid = kv.Value.Uid,
        }, StringComparer.Ordinal),
    };

    public byte[] SaveModule()
    {
        var w = new PayloadWriter().Int(Dim).Int(InputDim).Str(Quant).Int(M).Long(MaxNodeUid).Bool(Projection != null);
        if (Projection != null) foreach (var f in Projection) w.Float(f);
        w.Int(Nodes.Count);
        foreach (var (name, n) in Nodes.OrderBy(kv => kv.Value.Uid))
        {
            w.Str(name).Float(n.Norm).Float(n.Range).Str(n.Attributes).Long(n.Uid);
            foreach (var f in n.Unit) w.Float(f);
        }
        return w.ToArray();
    }

    public static VectorSetObject Load(byte[] data, int encver)
    {
        var r = new PayloadReader(data);
        var v = new VectorSetObject { Dim = r.Int(), InputDim = r.Int(), Quant = r.Str(), M = r.Int(), MaxNodeUid = r.Long() };
        if (r.Bool())
        {
            v.Projection = new float[v.Dim * v.InputDim];
            for (int i = 0; i < v.Projection.Length; i++) v.Projection[i] = r.Float();
        }
        int count = r.Int();
        for (int i = 0; i < count; i++)
        {
            var name = r.Str();
            float norm = r.Float(), range = r.Float();
            var attrs = r.StrOrNull();
            long uid = r.Long();
            var unit = new float[v.Dim];
            for (int j = 0; j < v.Dim; j++) unit[j] = r.Float();
            v.Nodes[name] = new Node { Unit = unit, Norm = norm, Range = range, Attributes = attrs, Uid = uid };
        }
        return v;
    }

    public override JsonNode? ToDisplayJson()
    {
        var elements = new JsonArray();
        foreach (var (name, n) in Nodes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            elements.Add((JsonNode)new JsonObject
            {
                ["element"] = RStr.ToUtf8(name),
                ["vector"] = new JsonArray(Embedding(n).Select(x => (JsonNode?)JsonValue.Create((double)x)).ToArray()),
                ["attributes"] = n.Attributes == null ? null : RStr.ToUtf8(n.Attributes),
            });
        }
        return new JsonObject
        {
            ["type"] = "vectorset",
            ["quantType"] = Quant,
            ["vectorDim"] = Dim,
            ["projectionInputDim"] = InputDim,
            ["size"] = Nodes.Count,
            ["elements"] = elements,
        };
    }
}

/// <summary>Registers the vectorset loader.</summary>
public sealed class VectorSetFeature : IServerFeature
{
    public void Initialize(RedisServer server)
        => ModuleTypeRegistry.Register(VectorSetObject.ModuleType, (d, v) => VectorSetObject.Load(d, v));
}
