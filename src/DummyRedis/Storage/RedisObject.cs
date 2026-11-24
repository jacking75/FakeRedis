namespace DummyRedis.Storage;

/// <summary>
/// Base class of every value stored in a database.
/// Implementations favour simplicity over performance (this is a development server).
/// </summary>
public abstract class RedisObject
{
    /// <summary>Name returned by TYPE (e.g. "string", "list", "ReJSON-RL").</summary>
    public abstract string TypeName { get; }

    /// <summary>Name returned by OBJECT ENCODING (mimics what real Redis would report).</summary>
    public abstract string Encoding { get; }

    /// <summary>Last access time (unix ms) for OBJECT IDLETIME.</summary>
    public long LastAccessMs;

    /// <summary>Access frequency counter for OBJECT FREQ.</summary>
    public int Frequency;

    /// <summary>Deep copy (COPY command, DUMP/RESTORE...).</summary>
    public abstract RedisObject Clone();

    /// <summary>True if the collection is empty and the key should be removed.</summary>
    public virtual bool IsEmpty => false;

    /// <summary>Rough memory usage in bytes (MEMORY USAGE).</summary>
    public virtual long ApproxMemory => 64;

    /// <summary>
    /// Read-only JSON view used by the web UI for types it does not know natively (module types).
    /// Core types (string/list/hash/set/zset/stream) are rendered by the web UI itself.
    /// </summary>
    public virtual System.Text.Json.Nodes.JsonNode? ToDisplayJson() => null;
}

/// <summary>
/// Implemented by module-like types (JSON, Bloom, TimeSeries...) so the persistence layer can store them
/// inside RDB files as module values. <see cref="ModuleTypeRegistry"/> maps the 9 char module type name back to a loader.
/// </summary>
public interface IModuleValue
{
    /// <summary>Exactly 9 characters, e.g. "ReJSON-RL", "MBbloom--".</summary>
    string ModuleTypeName { get; }
    int EncodingVersion { get; }
    /// <summary>Serialize the value into an opaque byte payload.</summary>
    byte[] SaveModule();
}

public static class ModuleTypeRegistry
{
    private static readonly Dictionary<string, Func<byte[], int, RedisObject>> Loaders = new();

    public static void Register(string moduleTypeName, Func<byte[], int, RedisObject> loader)
    {
        lock (Loaders) Loaders[moduleTypeName] = loader;
    }

    public static bool TryGet(string moduleTypeName, out Func<byte[], int, RedisObject> loader)
    {
        lock (Loaders) return Loaders.TryGetValue(moduleTypeName, out loader!);
    }

    public static IReadOnlyCollection<string> Names { get { lock (Loaders) return Loaders.Keys.ToList(); } }
}
