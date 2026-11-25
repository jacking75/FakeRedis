namespace FakeRedis.Protocol;

/// <summary>
/// Structured reply produced by command handlers. It is serialized according to the client's protocol
/// (RESP2 or RESP3) by <see cref="RespWriter"/>, and converted to Lua values by the scripting engine.
/// All strings are binary strings (see <see cref="RStr"/>).
/// </summary>
public abstract class Reply;

public sealed class SimpleReply(string value) : Reply { public string Value { get; } = value; }

/// <summary>Error reply. Message must include the error code prefix, e.g. "ERR syntax error" or "WRONGTYPE ...".</summary>
public sealed class ErrorReply(string message) : Reply { public string Message { get; } = message; }

public sealed class IntReply(long value) : Reply { public long Value { get; } = value; }

/// <summary>Bulk string; Value == null means nil ($-1 in RESP2, _ in RESP3).</summary>
public sealed class BulkReply(string? value) : Reply { public string? Value { get; } = value; }

/// <summary>Array; Items == null means nil array (*-1 in RESP2, _ in RESP3).</summary>
public sealed class ArrayReply(IReadOnlyList<Reply>? items) : Reply { public IReadOnlyList<Reply>? Items { get; } = items; }

/// <summary>RESP3 map; flattened to an array in RESP2.</summary>
public sealed class MapReply(IReadOnlyList<KeyValuePair<Reply, Reply>> items) : Reply { public IReadOnlyList<KeyValuePair<Reply, Reply>> Items { get; } = items; }

/// <summary>RESP3 set; array in RESP2.</summary>
public sealed class SetReply(IReadOnlyList<Reply> items) : Reply { public IReadOnlyList<Reply> Items { get; } = items; }

/// <summary>RESP3 double; bulk string in RESP2.</summary>
/// <summary>Optional <see cref="Text"/> overrides the textual form (e.g. GEOPOS human long doubles).</summary>
public sealed class DoubleReply(double value, string? text = null) : Reply { public double Value { get; } = value; public string? Text { get; } = text; }

/// <summary>RESP3 boolean; integer 1/0 in RESP2.</summary>
public sealed class BoolReply(bool value) : Reply { public bool Value { get; } = value; }

/// <summary>RESP3 null; $-1 in RESP2 (or *-1 when NullArray is set).</summary>
public sealed class NullReply(bool asNullArrayInResp2 = false) : Reply { public bool NullArrayInResp2 { get; } = asNullArrayInResp2; }

/// <summary>RESP3 verbatim string; bulk string in RESP2.</summary>
public sealed class VerbatimReply(string text, string format = "txt") : Reply { public string Text { get; } = text; public string Format { get; } = format; }

/// <summary>RESP3 big number; bulk string in RESP2.</summary>
public sealed class BigNumberReply(string value) : Reply { public string Value { get; } = value; }

/// <summary>RESP3 push (out-of-band); array in RESP2.</summary>
public sealed class PushReply(IReadOnlyList<Reply> items) : Reply { public IReadOnlyList<Reply> Items { get; } = items; }

/// <summary>
/// Several replies written back to back (e.g. SUBSCRIBE a b). Inside an EXEC array it still counts as one element,
/// exactly like Redis, whose EXEC header is the number of queued commands.
/// </summary>
public sealed class SequenceReply(IReadOnlyList<Reply> items) : Reply { public IReadOnlyList<Reply> Items { get; } = items; }

/// <summary>Handler already sent its output directly (e.g. SUBSCRIBE pushes). Nothing more is written.</summary>
public sealed class NoReply : Reply { public static readonly NoReply Instance = new(); private NoReply() { } }

/// <summary>
/// Returned by blocking commands (via <see cref="Server.CommandContext.Block"/>) when they have to wait.
/// The connection waits until one of <see cref="Keys"/> is modified (or timeout) and re-runs the command
/// with <see cref="Server.CommandContext.BlockState"/> = <see cref="State"/> and IsRetry = true.
/// </summary>
public sealed class BlockedReply(IReadOnlyList<string> keys, long timeoutMs, Reply timeoutReply, object? state) : Reply
{
    public IReadOnlyList<string> Keys { get; } = keys;
    /// <summary>0 = wait forever.</summary>
    public long TimeoutMs { get; } = timeoutMs;
    public Reply TimeoutReply { get; } = timeoutReply;
    public object? State { get; } = state;
}

/// <summary>Reply factory helpers.</summary>
public static class R
{
    public static readonly Reply Ok = new SimpleReply("OK");
    public static readonly Reply Queued = new SimpleReply("QUEUED");
    public static readonly Reply Pong = new SimpleReply("PONG");
    /// <summary>Nil bulk string.</summary>
    public static readonly Reply Nil = new BulkReply(null);
    /// <summary>Nil array (*-1 in RESP2).</summary>
    public static readonly Reply NilArray = new ArrayReply(null);
    /// <summary>RESP3 null / $-1.</summary>
    public static readonly Reply Null = new NullReply();
    public static readonly Reply Zero = new IntReply(0);
    public static readonly Reply One = new IntReply(1);
    public static readonly Reply MinusOne = new IntReply(-1);
    public static readonly Reply MinusTwo = new IntReply(-2);
    public static readonly Reply EmptyArray = new ArrayReply(Array.Empty<Reply>());
    public static readonly Reply EmptyBulk = new BulkReply("");

    public static Reply Simple(string s) => new SimpleReply(s);
    public static Reply Err(string message) => new ErrorReply(message);
    public static Reply Int(long v) => v switch { 0 => Zero, 1 => One, -1 => MinusOne, -2 => MinusTwo, _ => new IntReply(v) };
    public static Reply Int(bool v) => v ? One : Zero;
    public static Reply Bulk(string? s) => s == null ? Nil : new BulkReply(s);
    /// <summary>Bulk from normal .NET text (UTF-8 encoded).</summary>
    public static Reply Text(string? s) => s == null ? Nil : new BulkReply(RStr.FromUtf8(s));
    public static Reply Dbl(double d) => new DoubleReply(d);
    public static Reply Bool(bool b) => new BoolReply(b);
    public static Reply Verbatim(string text, string fmt = "txt") => new VerbatimReply(text, fmt);
    public static Reply Arr(params Reply[] items) => new ArrayReply(items);
    public static Reply Arr(IEnumerable<Reply> items) => new ArrayReply(items.ToList());
    public static Reply BulkArr(IEnumerable<string?> items) => new ArrayReply(items.Select(Bulk).ToList());
    public static Reply Set(IEnumerable<Reply> items) => new SetReply(items.ToList());
    public static Reply BulkSet(IEnumerable<string> items) => new SetReply(items.Select(Bulk).ToList());
    public static Reply Map(IEnumerable<KeyValuePair<Reply, Reply>> items) => new MapReply(items.ToList());
    public static Reply Map(params (Reply key, Reply value)[] items) => new MapReply(items.Select(x => new KeyValuePair<Reply, Reply>(x.key, x.value)).ToList());
    /// <summary>Map whose keys are simple text (common for *INFO style replies).</summary>
    public static Reply Map(params (string key, Reply value)[] items) => new MapReply(items.Select(x => new KeyValuePair<Reply, Reply>(Bulk(x.key), x.value)).ToList());
    public static Reply Push(params Reply[] items) => new PushReply(items);

    public static Reply WrongType => Err(Errors.WrongType);
    public static Reply Syntax => Err(Errors.Syntax);
}

public static class Errors
{
    public const string WrongType = "WRONGTYPE Operation against a key holding the wrong kind of value";
    public const string Syntax = "ERR syntax error";
    public const string NotInteger = "ERR value is not an integer or out of range";
    public const string NotFloat = "ERR value is not a valid float";
    public const string NoSuchKey = "ERR no such key";
    public const string Overflow = "ERR increment or decrement would overflow";
    public const string IndexOutOfRange = "ERR index out of range";
    public const string Timeout = "ERR timeout is not a float or out of range";
    public const string TimeoutNegative = "ERR timeout is negative";
    public static string WrongArgs(string cmd) => $"ERR wrong number of arguments for '{cmd}' command";
}
