using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Probabilistic;

/// <summary>Registers the RDB module type loaders of the probabilistic types (RedisBloom).</summary>
public sealed class ProbabilisticFeature : IServerFeature
{
    public void Initialize(RedisServer server)
    {
        ModuleTypeRegistry.Register(BloomFilter.ModuleType, (d, v) => BloomFilter.Load(d, v));
        ModuleTypeRegistry.Register(CuckooFilter.ModuleType, (d, v) => CuckooFilter.Load(d, v));
        ModuleTypeRegistry.Register(CountMinSketch.ModuleType, (d, v) => CountMinSketch.Load(d, v));
        ModuleTypeRegistry.Register(TopK.ModuleType, (d, v) => TopK.Load(d, v));
        ModuleTypeRegistry.Register(TDigest.ModuleType, (d, v) => TDigest.Load(d, v));
    }
}
