using DummyRedis.Server;

namespace DummyRedis.Web;

/// <summary>Web UI / REST API host. Placeholder: implemented by the web UI feature.</summary>
public static class WebUiHost
{
    /// <summary>Starts the web UI if web-port != 0. Returns a disposable host or null.</summary>
    public static IAsyncDisposable? Start(RedisServer server) => null;
}
