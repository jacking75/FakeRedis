using System.Text;
using FakeRedis;
using FakeRedis.Protocol;
using FakeRedis.Server;

// Usage (same style as redis-server):
//   FakeRedis [/path/to/redis.conf] [--port 6379] [--appendonly yes] [--save "60 1"] [--web-port 25199] ... [-]
var config = new ServerConfig();
try
{
    if (args.Length > 0 && args[0] is "-v" or "--version")
    {
        Console.WriteLine($"FakeRedis v={RedisServer.FakeVersion} (compatible with Redis server v={RedisServer.RedisVersion})");
        return 0;
    }
    if (args.Length > 0 && args[0] is "-h" or "--help")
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
catch (System.Net.Sockets.SocketException ex)
{
    // Same lines as Redis (listenToPort / initListeners)
    var reason = ex.SocketErrorCode switch
    {
        System.Net.Sockets.SocketError.AddressAlreadyInUse => "Address already in use",
        System.Net.Sockets.SocketError.AccessDenied => "Permission denied",
        System.Net.Sockets.SocketError.AddressNotAvailable => "Cannot assign requested address",
        _ => ex.Message,
    };
    var bind = config.Get("bind").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimStart('-') ?? "*";
    server.Log("warning", $"Warning: Could not create server TCP listening socket {bind}:{config.Get("port")}: bind: {reason}");
    server.Log("warning", $"Failed listening on port {config.Get("port")} (tcp), aborting.");
    return 1;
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
            Usage: FakeRedis [/path/to/redis.conf] [options] [-]
                   FakeRedis - (read config from stdin)
                   FakeRedis -v or --version
                   FakeRedis -h or --help

            Examples:
                   FakeRedis (run the server with default conf)
                   echo 'maxmemory 128mb' | FakeRedis -
                   FakeRedis /etc/redis/6379.conf
                   FakeRedis --port 7777
                   FakeRedis --dir ./data --save "60 1"
                   FakeRedis /etc/myredis.conf --loglevel verbose -
                   FakeRedis /etc/myredis.conf --loglevel verbose

            FakeRedis specific:
                   --web-port <port>   Web UI / REST API port (default 25199, 0 = disabled)
                   --web-bind <addr>   Web UI bind address (default 127.0.0.1)
            """;

        /// <summary>
        /// Port of redis-server main() argument handling: optional config file (first arg not starting with '-'),
        /// "-" to read config from stdin, and "--name value..." options appended to the config as "name "value"...".
        /// Config file, stdin and options are parsed as one text, like loadServerConfig().
        /// </summary>
        public static void Apply(ServerConfig config, string[] args)
        {
            int j = 0;
            string? configFile = null;
            if (args.Length > 0 && !args[0].StartsWith('-')) configFile = args[j++];

            var options = new StringBuilder();
            bool configFromStdin = false, handledLastConfigArg = true;
            for (; j < args.Length; j++)
            {
                var a = args[j];
                if (a == "-" && (j == 0 || j == args.Length - 1))
                {
                    configFromStdin = true;
                }
                else if (handledLastConfigArg && a.StartsWith("--"))
                {
                    if (options.Length > 0) options.Append('\n');
                    options.Append(a[2..]).Append(' ');
                    if (RespReader.SplitArgs(a) is { Count: 1 })
                    {
                        // Only the option name, like "--port": the next argument is its value even if it starts with "--".
                        handledLastConfigArg = false;
                        bool nextIsOption = j != args.Length - 1 && args[j + 1].StartsWith("--");
                        if (a.Equals("--save", StringComparison.OrdinalIgnoreCase) && (nextIsOption || j == args.Length - 1))
                        {
                            // "--save --port 6380" and a trailing "--save" mean save "" (pre 7.0 compatibility in Redis).
                            options.Append("\"\"");
                            handledLastConfigArg = true;
                        }
                    }
                    else handledLastConfigArg = true; // name and value in one argument, like "--port 6380"
                }
                else
                {
                    options.Append(Repr(a)).Append(' ');
                    handledLastConfigArg = true;
                }
            }

            var text = new StringBuilder();
            if (configFile != null)
            {
                configFile = Path.GetFullPath(configFile);
                try { text.Append(File.ReadAllText(configFile)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"Fatal error, can't open config file '{configFile}': {ServerConfig.StrError(ex)}");
                }
                config.ConfigFile = configFile;
            }
            if (configFromStdin) text.Append(Console.In.ReadToEnd());
            if (options.Length > 0) text.Append('\n').Append(options);
            config.LoadConfigText(text.ToString(), configFile);
        }

        /// <summary>sdscatrepr: double-quoted with escapes. Non-ASCII characters are kept as-is (SplitArgs reads them back unchanged).</summary>
        private static string Repr(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s)
            {
                sb.Append(c switch
                {
                    '\\' => @"\\", '"' => @"\""", '\n' => @"\n", '\r' => @"\r", '\t' => @"\t", '\a' => @"\a", '\b' => @"\b",
                    < ' ' or '\x7f' => $@"\x{(int)c:x2}",
                    _ => c.ToString(),
                });
            }
            return sb.Append('"').ToString();
        }
    }
}
