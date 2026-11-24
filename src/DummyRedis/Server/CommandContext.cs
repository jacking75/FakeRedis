using DummyRedis.Protocol;
using DummyRedis.Storage;

namespace DummyRedis.Server;

/// <summary>Everything a command handler needs. Handlers run while holding <see cref="RedisServer.Lock"/>.</summary>
public sealed class CommandContext
{
    public required RedisServer Server { get; init; }
    public required Client Client { get; init; }
    /// <summary>args[0] is the command name as sent by the client.</summary>
    public required IReadOnlyList<string> Args { get; init; }
    public required CommandInfo Command { get; init; }

    public Database Db => Server.Databases[Client.DbIndex];
    public int Argc => Args.Count;
    public long NowMs => Server.NowMs;

    /// <summary>True when executed from EXEC.</summary>
    public bool InMulti { get; init; }
    /// <summary>True when executed from a Lua script / function.</summary>
    public bool InScript { get; init; }
    /// <summary>Blocking commands may only block when this is true.</summary>
    public bool CanBlock => !InMulti && !InScript && !Client.IsFake;

    /// <summary>State object passed back when a blocked command is retried.</summary>
    public object? BlockState { get; set; }
    public bool IsRetry { get; set; }

    /// <summary>Commands to write to AOF instead of the original args (null = original). Empty list = do not propagate.</summary>
    public List<List<string>>? PropagateOverride { get; private set; }

    public string Arg(int i) => Args[i];
    public string ArgLower(int i) => Args[i].ToLowerInvariant();
    public string ArgUpper(int i) => Args[i].ToUpperInvariant();
    public bool ArgIs(int i, string keyword) => string.Equals(Args[i], keyword, StringComparison.OrdinalIgnoreCase);

    public long ArgLong(int i, string error = Errors.NotInteger)
        => RStr.TryParseLong(Args[i], out var v) ? v : throw new RedisException(error);

    public int ArgInt(int i, string error = Errors.NotInteger)
    {
        var v = ArgLong(i, error);
        if (v < int.MinValue || v > int.MaxValue) throw new RedisException(error);
        return (int)v;
    }

    public double ArgDouble(int i, string error = Errors.NotFloat)
        => RStr.TryParseDouble(Args[i], out var v) ? v : throw new RedisException(error);

    /// <summary>Parses a blocking timeout in seconds (float). Returns ms; 0 = forever.</summary>
    public long ArgTimeoutSeconds(int i)
    {
        if (!RStr.TryParseDouble(Args[i], out var sec) || double.IsInfinity(sec)) throw new RedisException(Errors.Timeout);
        if (sec < 0) throw new RedisException(Errors.TimeoutNegative);
        return (long)Math.Ceiling(sec * 1000);
    }

    public static RedisException Error(string message) => new(message);
    public static RedisException SyntaxError() => new(Errors.Syntax);

    /// <summary>
    /// Ask the connection to block on <paramref name="keys"/>. Returns <paramref name="timeoutReply"/> directly
    /// if blocking is impossible (MULTI, scripts). timeoutMs: 0 = forever.
    /// </summary>
    public Reply Block(IReadOnlyList<string> keys, long timeoutMs, Reply timeoutReply, object? state = null)
    {
        if (!CanBlock) return timeoutReply;
        return new BlockedReply(keys, timeoutMs, timeoutReply, state);
    }

    /// <summary>Emit a keyspace notification for the current database.</summary>
    public void Notify(NotifyFlags type, string evt, string key) => Server.Notify(Db, type, evt, key);

    /// <summary>Replace what gets written to the AOF for this command (e.g. EXPIRE -> PEXPIREAT).</summary>
    public void PropagateAs(params string[] args)
    {
        PropagateOverride ??= new List<List<string>>();
        PropagateOverride.Add(args.ToList());
    }

    public void PropagateAsList(List<string> args)
    {
        PropagateOverride ??= new List<List<string>>();
        PropagateOverride.Add(args);
    }

    /// <summary>Do not write this command to the AOF even though it modified data.</summary>
    public void PreventPropagation() => PropagateOverride = new List<List<string>>();
}
