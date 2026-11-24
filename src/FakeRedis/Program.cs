using FakeRedis;
using FakeRedis.Server;

// Usage (same style as redis-server):
//   FakeRedis [/path/to/redis.conf] [--port 6379] [--appendonly yes] [--save "60 1"] [--web-port 7379] ...
var config = new ServerConfig();
try
{
    if (args.Length == 1 && args[0] is "-v" or "--version")
    {
        Console.WriteLine($"FakeRedis v={RedisServer.FakeVersion} (compatible with Redis server v={RedisServer.RedisVersion})");
        return 0;
    }
    if (args.Length == 1 && args[0] is "-h" or "--help")
    {
        Console.WriteLine(StartupOptions.Usage);
        return 0;
    }
    StartupOptions.Apply(config, args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var server = new RedisServer(config);
try
{
    server.Start();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Failed to start: {ex.Message}");
    return 1;
}

var web = FakeRedis.Web.WebUiHost.Start(server);

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    server.Log("warning", "Received SIGINT scheduling shutdown...");
    lock (server.Lock) server.Shutdown(null);
};

try { await Task.Delay(Timeout.Infinite, server.ShutdownToken.Token); } catch (OperationCanceledException) { }
if (web != null) await web.DisposeAsync();
return 0;

namespace FakeRedis
{
    public static class StartupOptions
    {
        public const string Usage = """
            Usage: FakeRedis [/path/to/redis.conf] [options]
                   FakeRedis -v or --version
                   FakeRedis -h or --help

            Options are any redis.conf directive prefixed by "--", e.g.
                   FakeRedis --port 7777
                   FakeRedis --appendonly yes --dir ./data
                   FakeRedis /etc/redis/6379.conf --loglevel verbose

            FakeRedis specific:
                   --web-port <port>   Web UI / REST API port (default 7379, 0 = disabled)
                   --web-bind <addr>   Web UI bind address (default 127.0.0.1)
            """;

        /// <summary>Applies a config file (first non-option arg) and "--name value..." options.</summary>
        public static void Apply(ServerConfig config, string[] args)
        {
            int i = 0;
            if (args.Length > 0 && !args[0].StartsWith("--"))
            {
                var path = Path.GetFullPath(args[0]);
                config.ConfigFile = path;
                config.LoadConfigText(File.ReadAllText(path), path);
                i = 1;
            }
            var lines = new List<string>();
            for (; i < args.Length; i++)
            {
                if (args[i].StartsWith("--"))
                {
                    var name = args[i][2..];
                    var values = new List<string>();
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("--")) values.Add(Quote(args[++i]));
                    lines.Add(name + " " + string.Join(" ", values));
                }
                else throw new InvalidOperationException($"Invalid argument '{args[i]}'");
            }
            if (lines.Count > 0) config.LoadConfigText(string.Join("\n", lines));
        }

        private static string Quote(string s) => s.Length == 0 || s.Contains(' ') && !IsNumericList(s) ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : s;

        private static bool IsNumericList(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(p => p.All(char.IsDigit));
    }
}
