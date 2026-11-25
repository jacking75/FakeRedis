# FakeRedis architecture & conventions

FakeRedis is a **development-only** Redis server written in .NET 11. Goals, in priority order:

1. Same commands, arguments, replies and error messages as the latest Redis (8.x), including the
   modules bundled in Redis 8 (JSON, Search/Query, TimeSeries, probabilistic, vector sets).
2. Runs anywhere (`dotnet` single executable, Windows included), in-memory by default, optional RDB/AOF persistence
   in the real Redis file formats.
3. Easy to inspect and edit data (built-in web UI / REST API).

**Performance is explicitly not a goal.** Data sets are small. Always choose the simplest data structure and
algorithm (linear scans, sorted lists, exact counting instead of sketches, brute-force search...). Only the externally
visible behaviour (replies, errors, file formats) must match Redis. Cluster, replication and sentinel are out of scope
(commands exist only where clients need them to answer sensibly).

**A small footprint on the developer's PC is a goal.** The server runs next to an IDE and the application under
development: no CPU when idle (periodic work must return immediately when there is nothing to do), little memory per
connection, no avoidable allocations or copies on the per-command path, few threads, a small executable. This is about
removing waste, not about throughput: keep the simple data structures.

## Layout

```
src/FakeRedis/
  Program.cs                 entry point, redis-server main() style args (config file, - for stdin, --name value)
  Util/RStr.cs               binary-string helpers, Redis number parsing/formatting, glob matching
  Protocol/                  Reply model (Reply.cs), RESP2/3 writer, request reader
  Server/                    RedisServer (execution pipeline, blocking, watch, notifications), Client, CommandTable,
                             CommandContext, ServerConfig, PubSubHub, ClientConnection
  Storage/                   Database, RedisObject + core types (RString, RList, RHash, RSet, RZSet, RStream)
  Commands/                  command handlers grouped by family (one static class per family)
  Web/                       web UI / REST API: WebUiHost (routes), WebUiPage (inline HTML), HttpServer (small
                             hand-written HTTP/1.1 server on TcpListener; ASP.NET Core is not used)
tests/FakeRedis.Tests/      xUnit tests; TestServer starts an in-process server on a random port
```

## Binary strings

Every Redis string (keys, values, fields, members, channel names...) is a .NET `string` whose chars are the raw
bytes (Latin1, 0..255). `string.CompareOrdinal` == memcmp. Convert human text with `RStr.FromUtf8` / `RStr.ToUtf8`.
Never use culture-sensitive comparison or `ToLower()` on data (only on keywords).

## Writing a command

```csharp
public static class FooCommands
{
    [RedisCommand("lpush", -3, "write denyoom fast", 1, 1, 1, Group = "list", Since = "1.0.0",
        Summary = "Prepends one or more elements to a list. Creates the key if it doesn't exist.")]
    public static Reply LPush(CommandContext ctx)
    {
        var list = ctx.Db.GetOrCreate(ctx.Arg(1), () => new RList());   // WRONGTYPE thrown automatically
        for (int i = 2; i < ctx.Argc; i++) list.Items.Insert(0, ctx.Arg(i));
        ctx.Notify(NotifyFlags.List, "lpush", ctx.Arg(1));
        return R.Int(list.Items.Count);
    }
}
```

* Handlers are discovered by reflection (`[RedisCommand]` on a static method). No central table to edit.
* Subcommands: `"config|get"` (arity counts the parent: `CONFIG GET p` => 3). The container is created automatically.
* Arity/flags/key specs follow `COMMAND INFO` of real Redis. Use `KeysMethod` when keys are not a simple range
  (e.g. `numkeys` commands).
* Key specs and command tips (COMMAND INFO, GETKEYSANDFLAGS, ACL key permissions) come from
  `Server/KeySpecTable.cs`; CONFIG parameter types, bounds and mutability from `Server/ConfigTypeTable.cs`. Both are
  generated from a real Redis by `python tools/gen_redis_tables.py [host] [port]`. Commands or parameters missing from
  the tables (newer than the generating server, modules) fall back to approximations.
* Errors: `throw new RedisException("ERR ...")` or return `R.Err(...)`. Use the exact Redis text. Common texts are in
  `Errors` (`Errors.WrongType`, `Errors.Syntax`, `Errors.NotInteger`, `Errors.NotFloat`...).
* Argument helpers: `ctx.ArgLong(i)`, `ctx.ArgDouble(i)`, `ctx.ArgIs(i, "WITHSCORES")`, `ctx.ArgTimeoutSeconds(i)`.
* Replies: `R.Ok`, `R.Int`, `R.Bulk`, `R.Nil` (nil bulk), `R.NilArray`, `R.Null`, `R.Arr`, `R.BulkArr`, `R.Map`, `R.Set`,
  `R.Dbl`, `R.Bool`, `R.Verbatim`. Use RESP3-aware types (Map/Set/Double) where Redis 7+/8 uses them; the writer
  downgrades to RESP2 automatically. Check `ctx.Client.Protocol` only when Redis replies differently per protocol in
  a way the automatic downgrade does not cover (e.g. ZSCORE-style doubles are bulk strings in RESP2: `R.Dbl` handles that).
* Numbers: `RStr.TryParseLong` (strict like Redis), `RStr.TryParseDouble`, `RStr.FormatDouble` (scores),
  `LongDouble` (exact x87 long double parse/add/print for INCRBYFLOAT-style commands).

### Database access rules (important)

All handler code runs while holding `RedisServer.Lock` (one global lock = Redis' single thread).

* Read: `ctx.Db.Get<T>(key)` (null if missing, WRONGTYPE if other type) or `ctx.Db.Lookup(key)`.
* Modify in place: obtain with `GetForWrite<T>` / `GetOrCreate<T>` — these mark the key modified
  (WATCH, blocked clients, dirty counter, client tracking). If you mutate an object obtained via `Get`, call
  `ctx.Db.Touch(key)`. After removing elements from a collection call `ctx.Db.RemoveIfEmpty(key)`.
* Replace: `ctx.Db.Set(key, obj, keepTtl)`. Delete: `ctx.Db.Delete(key)`.
* Hash field TTLs: call `ctx.Server.ExpireHashFields(db, key, hash)` before using an `RHash`. After giving a field a
  TTL call `ctx.Db.TrackFieldTtl(key)`, otherwise active (cron) expiration never looks at that hash.
* Keyspace notifications: `ctx.Notify(NotifyFlags.List, "lpush", key)` with the same event names as Redis.
* AOF propagation: by default a command that changed data is propagated as-is. For non-deterministic or relative
  commands call `ctx.PropagateAs(...)` (e.g. EXPIRE -> PEXPIREAT, SPOP -> SREM, INCRBYFLOAT -> SET KEEPTTL).
  `ctx.PreventPropagation()` to suppress.

### Blocking commands

Return `ctx.Block(keys, timeoutMs, timeoutReply, state)` when there is nothing to serve. The connection waits
until one of the keys is modified (or timeout / CLIENT UNBLOCK) and calls the handler again with
`ctx.IsRetry = true` and `ctx.BlockState = state`. In MULTI/Lua `Block` returns `timeoutReply` immediately.
Timeouts: `ctx.ArgTimeoutSeconds(i)` (0 = forever).

## Extending the server without editing core files

* `IServerFeature` (any class with a parameterless constructor) is instantiated and `Initialize(server)` is called at
  startup. Use it to subscribe to `server.Propagated`, `server.CommandExecuted`, `server.KeyModified`, `server.Cron`,
  `server.ClientClosed`, `server.ShuttingDown`, set `server.AclCheck`, `server.Authenticator`, `server.RequiresAuth`,
  `server.OnKeyRead`, register module types, add config params (`server.Config.Add(...)`) or INFO sections
  (`ServerCommands.ReplaceInfoSection`).
* Free-form state: `server.Extensions`, `client.Extensions`.
* Module-like value types: derive from `RedisObject`, implement `IModuleValue` (RDB module payload) and register a
  loader in `ModuleTypeRegistry`; override `ToDisplayJson()` so the web UI can show the value.

## Published executable (trimming)

The self-contained exe is trimmed and ReadyToRun-compiled (`FakeRedis.csproj`). Only framework code is trimmed:
`FakeRedis.dll` and MoonSharp are `TrimmerRootAssembly`, so reflection over our own types (command discovery,
`IServerFeature`) keeps working. Code that makes the *framework* reflect is what breaks:

* No reflection-based `System.Text.Json` (`JsonSerializer.Serialize<T>` / `Deserialize<T>` without a `JsonTypeInfo`):
  it is disabled at run time in the trimmed exe. Use `JsonNode` / `Utf8JsonWriter` / `JsonDocument`. Pass only `JsonNode`
  values to `JsonArray.Add` (cast: `arr.Add((JsonNode)x)`); `Add<T>` with a string or number goes through reflection.
* The build must stay at 0 warnings: trim analyzer warnings (IL2xxx) point at code that fails only in the published exe.
  `dotnet test` runs untrimmed code, so test changes in this area against `bins/FakeRedis.exe` too.

## Tests

`TestServer` starts a server on a random port (web UI disabled). `RespClient.Call(...)` returns a compact rendering
of the raw reply (`+OK`, `:1`, `(nil)`, `[a, b]`, `{k: v}`, `-ERR ...`) so tests can assert exact protocol output.
`TestServer.Multiplexer()` gives a StackExchange.Redis connection. Run with `dotnet test`.
