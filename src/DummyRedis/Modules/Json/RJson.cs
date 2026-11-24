using System.Text;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Modules.Json;

/// <summary>JSON document value (RedisJSON "ReJSON-RL" module type).</summary>
public sealed class RJson(JNode root) : RedisObject, IModuleValue
{
    public JNode Root = root;

    public override string TypeName => "ReJSON-RL";
    public override string Encoding => "raw";
    public override RedisObject Clone() => new RJson(Root.DeepClone());
    public override long ApproxMemory => 64 + JsonCommands.MemoryOf(Root);

    public override System.Text.Json.Nodes.JsonNode? ToDisplayJson() => System.Text.Json.Nodes.JsonNode.Parse(Root.ToJson());

    // ---- RDB module value: payload is the serialized JSON text (UTF-8), like RedisJSON's string save ----
    public const string ModuleType = "ReJSON-RL";
    public string ModuleTypeName => ModuleType;
    public int EncodingVersion => 3;
    public byte[] SaveModule() => System.Text.Encoding.UTF8.GetBytes(Root.ToJson());

    public static RJson Load(byte[] payload, int encver) => new(JsonParser.Parse(System.Text.Encoding.UTF8.GetString(payload)));
}

/// <summary>Registers the JSON module type loader at server startup.</summary>
public sealed class JsonModuleFeature : IServerFeature
{
    public void Initialize(RedisServer server) => ModuleTypeRegistry.Register(RJson.ModuleType, RJson.Load);
}
