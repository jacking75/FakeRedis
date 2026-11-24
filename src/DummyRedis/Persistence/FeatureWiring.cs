using System.Text;
using DummyRedis.Modules.Search;
using DummyRedis.Scripting;
using DummyRedis.Server;

namespace DummyRedis.Persistence;

/// <summary>
/// Connects features that were developed independently: function libraries and search index definitions
/// are stored in RDB files (and therefore in AOF base files / DEBUG RELOAD).
/// Runs before <see cref="PersistenceFeature"/> loads data at startup.
/// </summary>
public sealed class FeatureWiring : IServerFeature
{
    public int Order => 999_000;

    public void Initialize(RedisServer server)
    {
        RdbHooks.FunctionsProvider ??= s => FunctionRegistry.GetLibraries(s).Select(l => l.Code);
        RdbHooks.FunctionLoader ??= (s, code) => FunctionRegistry.LoadLibrary(s, code, replace: true);

        lock (RdbHooks.AuxProviders)
        {
            // Stored as a DummyRedis-specific AUX field; real Redis ignores unknown AUX fields.
            RdbHooks.AuxProviders[SearchPersistence.AuxName] = s =>
            {
                var bytes = SearchPersistence.Save(s);
                var json = Encoding.UTF8.GetString(bytes);
                return json.Contains("\"defs\":[]") && json.Contains("\"aliases\":{}") && json.Contains("\"dicts\":{}") ? null : RStr.FromBytes(bytes);
            };
            RdbHooks.AuxLoaders[SearchPersistence.AuxName] = (s, value) => SearchPersistence.Load(s, RStr.ToBytes(value));
        }
    }
}
