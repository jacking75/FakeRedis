using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeRedis.Commands;
using FakeRedis.Protocol;
using FakeRedis.Server;
using FakeRedis.Storage;

namespace FakeRedis.Web;

/// <summary>
/// Built-in web UI and REST API for inspecting and editing data (FakeRedis specific, not part of Redis).
/// All modifications are executed as regular Redis commands through an internal client, so WATCH,
/// keyspace notifications, blocked clients and AOF persistence behave exactly as if a client had sent them.
/// </summary>
public static class WebUiHost
{
    private const string JsonType = "application/json; charset=utf-8";

    /// <summary>{"error": ...} bodies keep the relaxed escaping ASP.NET Core used for them (the other bodies use the default encoder).</summary>
    private static readonly JsonSerializerOptions ErrorJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Starts the web UI if web-port != 0. Returns the running server (dispose to stop) or null.
    /// If the port can't be bound (e.g. a second instance) only a warning is logged: the Redis server keeps running.
    /// </summary>
    public static HttpServer? Start(RedisServer server, int? portOverride = null)
    {
        int port = portOverride ?? server.Config.GetInt("web-port");
        if (port == 0 && portOverride == null) return null;
        var bind = server.Config.Get("web-bind");
        var host = bind is "*" or "0.0.0.0" ? "0.0.0.0" : bind;
        // As before with Kestrel: "localhost" is loopback, a name that is not an IP address listens on all interfaces.
        var ip = bind == "localhost" ? IPAddress.Loopback : IPAddress.TryParse(host, out var a) ? a : IPAddress.Any;
        HttpServer http;
        try { http = new HttpServer(new IPEndPoint(ip, port), Routes(server)); }
        catch (SocketException ex)
        {
            var reason = ex.SocketErrorCode == SocketError.AddressAlreadyInUse ? $"Failed to bind to address http://{host}:{port}: address already in use." : ex.Message;
            server.Log("warning", $"Web UI disabled, could not listen on {bind}:{port}: {reason} (use --web-port <port> or --web-port 0)");
            return null;
        }
        var url = $"http://{host}:{http.Port}";
        server.Extensions["web-url"] = url;
        server.Log("notice", $"Web UI available at {url}");
        return http;
    }

    private static List<(string, string, Func<HttpRequest, HttpResponse>)> Routes(RedisServer server) =>
    [
        ("GET", "/", _ => new HttpResponse { ContentType = "text/html; charset=utf-8", Body = Encoding.UTF8.GetBytes(WebUiPage.Html) }),

        ("GET", "/api/server", _ => Json(ServerSummary(server))),

        ("GET", "/api/keys", req =>
        {
            int db = IntQ(req, "db", 0);
            string pattern = Q(req, "pattern") ?? "*";
            string? type = Q(req, "type");
            int limit = Math.Clamp(IntQ(req, "limit", 1000), 1, 100000);
            lock (server.Lock)
            {
                var d = GetDb(server, db);
                var pat = RStr.FromUtf8(pattern);
                var keys = d.KeysSnapshot()
                    .Where(k => pat == "*" || RStr.GlobMatch(pat, k))
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                var arr = new JsonArray();
                int total = 0;
                foreach (var k in keys)
                {
                    var o = d.RawDict[k];
                    if (type != null && type != "" && o.TypeName != type) continue;
                    total++;
                    if (arr.Count >= limit) continue;
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["key"] = Text(k),
                        ["binary"] = !RStr.IsValidUtf8(k),
                        ["type"] = o.TypeName,
                        ["ttlMs"] = TtlMs(server, d, k),
                        ["size"] = SizeOf(o),
                    });
                }
                return Json(new JsonObject { ["db"] = db, ["total"] = total, ["truncated"] = total > arr.Count, ["keys"] = arr });
            }
        }),

        ("GET", "/api/key", req =>
        {
            int db = IntQ(req, "db", 0);
            var key = KeyQ(req);
            lock (server.Lock)
            {
                var d = GetDb(server, db);
                var o = d.Peek(key);
                if (o == null) return Error(404, "no such key");
                if (o is RHash h) server.ExpireHashFields(d, key, h);
                o = d.Peek(key);
                if (o == null) return Error(404, "no such key");
                return Json(DescribeKey(server, d, key, o));
            }
        }),

        // Replace the whole value of a key (create or overwrite).
        ("PUT", "/api/key", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            var key = BodyKey(body, "key");
            var type = body["type"]?.GetValue<string>() ?? "string";
            var value = body["value"];
            long? ttlMs = body["ttlMs"]?.GetValue<long>();
            var cmds = BuildReplaceCommands(key, type, value);
            lock (server.Lock)
            {
                var d = GetDb(server, db);
                long keepTtl = d.Peek(key) != null ? d.GetExpire(key) : -1;
                var errors = Run(server, db, cmds);
                if (errors != null) return Error(400, errors);
                if (ttlMs is > 0) Run(server, db, [["PEXPIRE", key, ttlMs.Value.ToString(CultureInfo.InvariantCulture)]]);
                else if (ttlMs == null && keepTtl > 0) Run(server, db, [["PEXPIREAT", key, keepTtl.ToString(CultureInfo.InvariantCulture)]]);
                var o = d.Peek(key);
                return o == null ? Json(new JsonObject { ["deleted"] = true }) : Json(DescribeKey(server, d, key, o));
            }
        }),

        ("DELETE", "/api/key", req =>
        {
            int db = IntQ(req, "db", 0);
            var key = KeyQ(req);
            lock (server.Lock) return Json(new JsonObject { ["deleted"] = ExecToJson(server, db, ["DEL", key]) });
        }),

        ("POST", "/api/key/ttl", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            var key = BodyKey(body, "key");
            long ttl = body["ttlMs"]?.GetValue<long>() ?? -1;
            lock (server.Lock)
            {
                var r = ttl < 0
                    ? server.Execute(Fake(server, db), ["PERSIST", key])
                    : server.Execute(Fake(server, db), ["PEXPIRE", key, ttl.ToString(CultureInfo.InvariantCulture)]);
                return r is ErrorReply e ? Error(400, e.Message) : Json(new JsonObject { ["ok"] = true, ["ttlMs"] = TtlMs(server, GetDb(server, db), key) });
            }
        }),

        ("POST", "/api/key/rename", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            var key = BodyKey(body, "key");
            var newKey = BodyKey(body, "newKey");
            lock (server.Lock)
            {
                var r = server.Execute(Fake(server, db), ["RENAME", key, newKey]);
                return r is ErrorReply e ? Error(400, e.Message) : Json(new JsonObject { ["ok"] = true });
            }
        }),

        // Run any Redis command (convenience console). Body: { db, args: [...] } or { db, line: "SET a b" }.
        ("POST", "/api/command", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            int proto = body["resp"]?.GetValue<int>() ?? 2;
            List<string>? args = body["args"] is JsonArray a
                ? a.Select(x => RStr.FromUtf8(x?.ToString() ?? "")).ToList()
                : RespReader.SplitArgs(RStr.FromUtf8(body["line"]?.GetValue<string>() ?? ""));
            if (args == null) return Error(400, "Invalid argument(s): unbalanced quotes");
            if (args.Count == 0) return Error(400, "empty command");
            var name = args[0].ToLowerInvariant();
            if (name is "subscribe" or "psubscribe" or "ssubscribe" or "monitor" or "multi" or "exec" or "watch" or "shutdown" or "quit" or "hello")
                return Error(400, $"'{name}' is not supported from the web console");
            lock (server.Lock)
            {
                var fake = Fake(server, db);
                fake.Protocol = proto;
                var r = server.Execute(fake, args);
                return Json(new JsonObject { ["db"] = fake.DbIndex, ["output"] = RenderCli(r), ["json"] = ReplyToJson(r) });
            }
        }),

        ("POST", "/api/flushdb", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            lock (server.Lock) return Json(new JsonObject { ["result"] = ExecToJson(server, db, ["FLUSHDB"]) });
        }),

        // Export a database as JSON (FakeRedis format), re-importable with POST /api/import.
        ("GET", "/api/export", req =>
        {
            int db = IntQ(req, "db", 0);
            lock (server.Lock)
            {
                var d = GetDb(server, db);
                var arr = new JsonArray();
                foreach (var k in d.KeysSnapshot().OrderBy(k => k, StringComparer.Ordinal))
                {
                    var o = d.Peek(k);
                    if (o == null) continue;
                    var desc = DescribeKey(server, d, k, o);
                    arr.Add((JsonNode)new JsonObject { ["key"] = Text(k), ["type"] = o.TypeName, ["ttlMs"] = desc["ttlMs"]?.DeepClone(), ["value"] = desc["value"]?.DeepClone() });
                }
                return Json(new JsonObject { ["db"] = db, ["keys"] = arr }, Indented);
            }
        }),

        ("POST", "/api/import", req =>
        {
            var body = ReadBody(req);
            int db = body["db"]?.GetValue<int>() ?? 0;
            var keys = body["keys"] as JsonArray ?? new JsonArray();
            int imported = 0;
            var errors = new JsonArray();
            lock (server.Lock)
            {
                foreach (var item in keys)
                {
                    if (item is not JsonObject o) continue;
                    var key = BodyKey(o, "key");
                    var type = o["type"]?.GetValue<string>() ?? "string";
                    try
                    {
                        var err = Run(server, db, BuildReplaceCommands(key, type, o["value"]));
                        if (err != null) { errors.Add((JsonNode)$"{Text(key)}: {err}"); continue; }
                        long ttl = o["ttlMs"]?.GetValue<long>() ?? -1;
                        if (ttl > 0) Run(server, db, [["PEXPIRE", key, ttl.ToString(CultureInfo.InvariantCulture)]]);
                        imported++;
                    }
                    catch (Exception ex) { errors.Add((JsonNode)$"{Text(key)}: {ex.Message}"); }
                }
            }
            return Json(new JsonObject { ["imported"] = imported, ["errors"] = errors });
        }),

        // Live feed of executed commands (Server-Sent Events).
        ("GET", "/api/monitor", _ => new HttpResponse { ContentType = "text/event-stream", CacheControl = "no-cache", Stream = (write, ct) => Monitor(server, write, ct) }),
    ];

    private static async Task Monitor(RedisServer server, Func<string, Task> write, CancellationToken ct)
    {
        var channel = System.Threading.Channels.Channel.CreateBounded<string>(new System.Threading.Channels.BoundedChannelOptions(1000) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
        Action<Client, CommandInfo, IReadOnlyList<string>, Reply, long> handler = (c, cmd, args, reply, usec) =>
        {
            if (c.Extensions.ContainsKey("web")) return;
            var line = new JsonObject
            {
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["db"] = c.DbIndex,
                ["client"] = c.IsFake ? "internal" : c.Addr,
                ["name"] = c.Name,
                ["args"] = new JsonArray(args.Take(64).Select(a => (JsonNode?)Shorten(Text(a))).ToArray()),
                ["error"] = reply is ErrorReply e ? e.Message : null,
                ["usec"] = usec,
            }.ToJsonString();
            channel.Writer.TryWrite(line);
        };
        lock (server.Lock) server.CommandExecuted += handler;
        try
        {
            await write(": connected\n\n");
            await foreach (var line in channel.Reader.ReadAllAsync(ct))
                await write("data: " + line + "\n\n");
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (server.Lock) server.CommandExecuted -= handler;
        }
    }

    // ---------------------------------------------------------------- helpers

    private static HttpResponse Json(JsonNode node, JsonSerializerOptions? options = null) =>
        new() { ContentType = JsonType, Body = Encoding.UTF8.GetBytes(node.ToJsonString(options)) };

    private static HttpResponse Error(int status, string message) =>
        new() { Status = status, ContentType = JsonType, Body = Encoding.UTF8.GetBytes(new JsonObject { ["error"] = message }.ToJsonString(ErrorJson)) };

    private static string? Q(HttpRequest req, string name) => req.Query.TryGetValue(name, out var v) ? v : null;

    private static int IntQ(HttpRequest req, string name, int def) => int.TryParse(Q(req, name), out var v) ? v : def;

    /// <summary>Key from query: "key" (UTF-8 text) or "keyb64" (raw bytes, base64).</summary>
    private static string KeyQ(HttpRequest req)
    {
        var b64 = Q(req, "keyb64");
        if (!string.IsNullOrEmpty(b64)) return RStr.FromBytes(Convert.FromBase64String(b64));
        return RStr.FromUtf8(Q(req, "key") ?? throw new HttpError("missing key"));
    }

    private static string BodyKey(JsonObject body, string name)
    {
        if (body[name + "b64"] is JsonValue b && b.GetValue<string>() is { Length: > 0 } s) return RStr.FromBytes(Convert.FromBase64String(s));
        return RStr.FromUtf8(body[name]?.GetValue<string>() ?? throw new HttpError($"missing {name}"));
    }

    private static JsonObject ReadBody(HttpRequest req) =>
        JsonNode.Parse(new MemoryStream(req.Body)) as JsonObject ?? throw new HttpError("JSON object expected");

    private static Database GetDb(RedisServer server, int db)
    {
        if (db < 0 || db >= server.Databases.Length) throw new HttpError("DB index is out of range");
        return server.Databases[db];
    }

    private static Client Fake(RedisServer server, int db)
    {
        var c = server.CreateFakeClient(db);
        c.Name = "web-ui";
        c.Extensions["web"] = true;
        return c;
    }

    /// <summary>Executes commands; returns the first error message or null.</summary>
    private static string? Run(RedisServer server, int db, List<List<string>> cmds)
    {
        var c = Fake(server, db);
        foreach (var cmd in cmds)
        {
            var r = server.Execute(c, cmd);
            if (r is ErrorReply e) return e.Message;
        }
        return null;
    }

    private static JsonNode? ExecToJson(RedisServer server, int db, List<string> args) => ReplyToJson(server.Execute(Fake(server, db), args));

    private static string Text(string bin) => RStr.ToUtf8(bin);

    private static string Shorten(string s) => s.Length > 200 ? s[..200] + "…" : s;

    private static long TtlMs(RedisServer server, Database d, string key)
    {
        var e = d.GetExpire(key);
        return e < 0 ? -1 : Math.Max(0, e - server.NowMs);
    }

    private static long SizeOf(RedisObject o) => o switch
    {
        RString s => s.Value.Length,
        RList l => l.Items.Count,
        RHash h => h.Fields.Count,
        RSet s => s.Members.Count,
        RZSet z => z.Count,
        RStream st => st.Entries.Count,
        _ => -1,
    };

    private static JsonObject ServerSummary(RedisServer server)
    {
        lock (server.Lock)
        {
            var dbs = new JsonArray();
            foreach (var d in server.Databases)
                dbs.Add((JsonNode)new JsonObject { ["index"] = d.Index, ["keys"] = d.Count, ["expires"] = d.ExpiresCount });
            return new JsonObject
            {
                ["redisVersion"] = RedisServer.RedisVersion,
                ["fakeVersion"] = RedisServer.FakeVersion,
                ["port"] = server.ActualPort,
                ["uptimeSec"] = (long)(DateTimeOffset.UtcNow - server.StartTime).TotalSeconds,
                ["clients"] = server.Clients.Count,
                ["commands"] = server.Stats.TotalCommands,
                ["usedMemory"] = ServerCommands.UsedMemory(server),
                ["usedMemoryHuman"] = ServerCommands.HumanBytes(ServerCommands.UsedMemory(server)),
                ["appendonly"] = server.Config.GetBool("appendonly"),
                ["save"] = server.Config.Get("save"),
                ["dir"] = server.Config.Get("dir"),
                ["dirty"] = server.Dirty,
                ["databases"] = dbs,
                ["info"] = ServerCommands.BuildInfo(server, ["default"]),
            };
        }
    }

    private static JsonNode TextNode(string bin) => JsonValue.Create(Text(bin))!;

    private static JsonObject DescribeKey(RedisServer server, Database d, string key, RedisObject o)
    {
        var res = new JsonObject
        {
            ["key"] = Text(key),
            ["keyb64"] = Convert.ToBase64String(RStr.ToBytes(key)),
            ["type"] = o.TypeName,
            ["encoding"] = o.Encoding,
            ["ttlMs"] = TtlMs(server, d, key),
            ["size"] = SizeOf(o),
            ["memory"] = o.ApproxMemory,
            ["editable"] = o is RString or RList or RHash or RSet or RZSet || o.TypeName == "ReJSON-RL",
        };
        switch (o)
        {
            case RString s:
                res["value"] = Text(s.Value);
                res["binary"] = !RStr.IsValidUtf8(s.Value);
                if (!RStr.IsValidUtf8(s.Value)) res["base64"] = Convert.ToBase64String(RStr.ToBytes(s.Value));
                res["editable"] = RStr.IsValidUtf8(s.Value);
                break;
            case RList l:
                res["value"] = new JsonArray(l.Items.Select(i => (JsonNode?)TextNode(i)).ToArray());
                break;
            case RSet st:
                res["value"] = new JsonArray(st.Members.OrderBy(m => m, StringComparer.Ordinal).Select(i => (JsonNode?)TextNode(i)).ToArray());
                break;
            case RHash h:
                var fields = new JsonArray();
                foreach (var (f, v) in h.Fields)
                {
                    long fttl = h.FieldExpires.TryGetValue(f, out var fe) ? Math.Max(0, fe - server.NowMs) : -1;
                    fields.Add((JsonNode)new JsonObject { ["field"] = Text(f), ["value"] = Text(v), ["ttlMs"] = fttl });
                }
                res["value"] = fields;
                break;
            case RZSet z:
                res["value"] = new JsonArray(z.Sorted.Select(e => (JsonNode?)new JsonObject { ["member"] = Text(e.Member), ["score"] = ScoreNode(e.Score) }).ToArray());
                break;
            case RStream st:
                res["value"] = new JsonArray(st.Entries.Select(e =>
                {
                    var fv = new JsonObject();
                    for (int i = 0; i + 1 < e.FieldValues.Count; i += 2) fv[Text(e.FieldValues[i])] = Text(e.FieldValues[i + 1]);
                    return (JsonNode?)new JsonObject { ["id"] = e.Id.ToString(), ["fields"] = fv };
                }).ToArray());
                res["groups"] = new JsonArray(st.Groups.Values.Select(g => (JsonNode?)new JsonObject
                {
                    ["name"] = Text(g.Name),
                    ["lastDeliveredId"] = g.LastDeliveredId.ToString(),
                    ["pending"] = g.Pel.Count,
                    ["consumers"] = new JsonArray(g.Consumers.Values.Select(c => (JsonNode?)new JsonObject { ["name"] = Text(c.Name), ["pending"] = c.Pending.Count }).ToArray()),
                }).ToArray());
                res["lastId"] = st.LastId.ToString();
                break;
            default:
                res["value"] = o.ToDisplayJson()?.DeepClone() ?? JsonValue.Create("(no preview available for this type)");
                break;
        }
        return res;
    }

    private static JsonNode ScoreNode(double d) => double.IsFinite(d) ? JsonValue.Create(d)! : JsonValue.Create(RStr.FormatDouble(d))!;

    private static double ParseScore(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) && RStr.TryParseDouble(s, out d)) return d;
        }
        throw new HttpError("invalid score");
    }

    private static string NodeText(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString(),
    };

    /// <summary>Commands that recreate a key with the given value (DEL + type specific writes).</summary>
    public static List<List<string>> BuildReplaceCommands(string key, string type, JsonNode? value)
    {
        var cmds = new List<List<string>>();
        switch (type)
        {
            case "string":
                cmds.Add(["SET", key, RStr.FromUtf8(NodeText(value))]);
                break;
            case "list":
            {
                cmds.Add(["DEL", key]);
                var items = (value as JsonArray ?? new JsonArray()).Select(x => RStr.FromUtf8(NodeText(x))).ToList();
                if (items.Count > 0) cmds.Add(["RPUSH", key, .. items]);
                break;
            }
            case "set":
            {
                cmds.Add(["DEL", key]);
                var items = (value as JsonArray ?? new JsonArray()).Select(x => RStr.FromUtf8(NodeText(x))).ToList();
                if (items.Count > 0) cmds.Add(["SADD", key, .. items]);
                break;
            }
            case "hash":
            {
                cmds.Add(["DEL", key]);
                var hset = new List<string> { "HSET", key };
                var ttls = new List<(string field, long ttl)>();
                if (value is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var f = RStr.FromUtf8(NodeText(item?["field"]));
                        hset.Add(f);
                        hset.Add(RStr.FromUtf8(NodeText(item?["value"])));
                        var t = item?["ttlMs"]?.GetValue<long>() ?? -1;
                        if (t > 0) ttls.Add((f, t));
                    }
                }
                else if (value is JsonObject obj)
                {
                    foreach (var (f, v) in obj) { hset.Add(RStr.FromUtf8(f)); hset.Add(RStr.FromUtf8(NodeText(v))); }
                }
                if (hset.Count > 2) cmds.Add(hset);
                foreach (var (f, t) in ttls) cmds.Add(["HPEXPIRE", key, t.ToString(CultureInfo.InvariantCulture), "FIELDS", "1", f]);
                break;
            }
            case "zset":
            {
                cmds.Add(["DEL", key]);
                var zadd = new List<string> { "ZADD", key };
                if (value is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        zadd.Add(RStr.FormatDouble(ParseScore(item?["score"])));
                        zadd.Add(RStr.FromUtf8(NodeText(item?["member"])));
                    }
                }
                if (zadd.Count > 2) cmds.Add(zadd);
                break;
            }
            case "ReJSON-RL" or "json":
                cmds.Add(["DEL", key]);
                cmds.Add(["JSON.SET", key, "$", RStr.FromUtf8(value is JsonValue jv && jv.TryGetValue<string>(out var js) ? js : value?.ToJsonString() ?? "null")]);
                break;
            case "stream":
            {
                cmds.Add(["DEL", key]);
                foreach (var e in value as JsonArray ?? new JsonArray())
                {
                    var xadd = new List<string> { "XADD", key, e?["id"]?.GetValue<string>() ?? "*" };
                    if (e?["fields"] is JsonObject f)
                        foreach (var (fk, fv) in f) { xadd.Add(RStr.FromUtf8(fk)); xadd.Add(RStr.FromUtf8(NodeText(fv))); }
                    if (xadd.Count > 3) cmds.Add(xadd);
                }
                break;
            }
            default:
                throw new HttpError($"type '{type}' cannot be edited from the web UI; use the command console");
        }
        return cmds;
    }

    // ---------------------------------------------------------------- reply rendering

    /// <summary>redis-cli style rendering.</summary>
    public static string RenderCli(Reply r)
    {
        var sb = new StringBuilder();
        RenderCli(sb, r, "");
        return sb.ToString().TrimEnd('\n');
    }

    private static void RenderCli(StringBuilder sb, Reply r, string indent)
    {
        switch (r)
        {
            case SimpleReply s: sb.Append(Text(s.Value)).Append('\n'); break;
            case ErrorReply e: sb.Append("(error) ").Append(Text(e.Message)).Append('\n'); break;
            case IntReply i: sb.Append("(integer) ").Append(i.Value).Append('\n'); break;
            case BulkReply b: sb.Append(b.Value == null ? "(nil)" : Quote(b.Value)).Append('\n'); break;
            case NullReply: sb.Append("(nil)\n"); break;
            case DoubleReply d: sb.Append("(double) ").Append(RStr.FormatDouble(d.Value)).Append('\n'); break;
            case BoolReply bo: sb.Append(bo.Value ? "(true)\n" : "(false)\n"); break;
            case BigNumberReply bn: sb.Append("(big number) ").Append(bn.Value).Append('\n'); break;
            case VerbatimReply v: sb.Append(Text(v.Text).Replace("\r\n", "\n")).Append('\n'); break;
            case ArrayReply a when a.Items == null: sb.Append("(nil)\n"); break;
            case ArrayReply a: RenderList(sb, a.Items!, indent); break;
            case SetReply st: RenderList(sb, st.Items, indent); break;
            case PushReply p: RenderList(sb, p.Items, indent); break;
            case SequenceReply sq: foreach (var item in sq.Items) RenderCli(sb, item, indent); break;
            case MapReply m:
                if (m.Items.Count == 0) { sb.Append("(empty hash)\n"); break; }
                for (int i = 0; i < m.Items.Count; i++)
                {
                    var prefix = $"{i + 1}# ";
                    if (i > 0) sb.Append(indent);
                    sb.Append(prefix);
                    var key = m.Items[i].Key is BulkReply kb && kb.Value != null ? Quote(kb.Value) : RenderCli(m.Items[i].Key);
                    sb.Append(key).Append(" => ");
                    RenderCli(sb, m.Items[i].Value, indent + new string(' ', prefix.Length + key.Length + 4));
                }
                break;
            case NoReply: sb.Append("(no reply)\n"); break;
            default: sb.Append(r.GetType().Name).Append('\n'); break;
        }
    }

    private static void RenderList(StringBuilder sb, IReadOnlyList<Reply> items, string indent)
    {
        if (items.Count == 0) { sb.Append("(empty array)\n"); return; }
        int width = items.Count.ToString().Length;
        for (int i = 0; i < items.Count; i++)
        {
            var prefix = (i + 1).ToString().PadLeft(width) + ") ";
            if (i > 0) sb.Append(indent);
            sb.Append(prefix);
            RenderCli(sb, items[i], indent + new string(' ', prefix.Length));
        }
    }

    private static string Quote(string bin)
    {
        var text = RStr.IsValidUtf8(bin) ? Text(bin) : null;
        if (text == null) return RStr.Repr(bin);
        var sb = new StringBuilder("\"");
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c < 32 ? $"\\x{(int)c:x2}" : c.ToString()); break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static JsonNode? ReplyToJson(Reply r) => r switch
    {
        SimpleReply s => Text(s.Value),
        ErrorReply e => new JsonObject { ["error"] = Text(e.Message) },
        IntReply i => i.Value,
        BulkReply b => b.Value == null ? null : Text(b.Value),
        NullReply => null,
        DoubleReply d => ScoreNode(d.Value),
        BoolReply bo => bo.Value,
        BigNumberReply bn => bn.Value,
        VerbatimReply v => Text(v.Text),
        ArrayReply a => a.Items == null ? null : new JsonArray(a.Items.Select(ReplyToJson).ToArray()),
        SetReply st => new JsonArray(st.Items.Select(ReplyToJson).ToArray()),
        PushReply p => new JsonArray(p.Items.Select(ReplyToJson).ToArray()),
        MapReply m => MapToJson(m),
        _ => null,
    };

    private static JsonNode MapToJson(MapReply m)
    {
        var o = new JsonObject();
        foreach (var kv in m.Items)
        {
            var k = kv.Key is BulkReply b && b.Value != null ? Text(b.Value) : kv.Key is SimpleReply s ? Text(s.Value) : RenderCli(kv.Key);
            o[k] = ReplyToJson(kv.Value);
        }
        return o;
    }
}
