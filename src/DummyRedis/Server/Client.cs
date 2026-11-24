using System.Threading.Channels;
using DummyRedis.Protocol;

namespace DummyRedis.Server;

public enum ClientReplyMode { On, Off, Skip }

/// <summary>
/// State of one connection. Fake clients (Lua scripts, AOF loading, web UI) have no socket: <see cref="IsFake"/> = true,
/// and anything sent to them is discarded.
/// </summary>
public sealed class Client
{
    public long Id { get; init; }
    public string? Name;
    public int DbIndex;
    /// <summary>2 or 3 (HELLO).</summary>
    public int Protocol = 2;
    public string User = "default";
    public bool Authenticated;
    public string Addr { get; init; } = "";
    public string LAddr { get; init; } = "";
    public bool IsFake { get; init; }
    public long CreatedMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long LastInteractionMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string? LibName, LibVer;
    public string? LastCommand;
    public ClientReplyMode ReplyMode = ClientReplyMode.On;
    public bool NoEvict, NoTouch;

    // ---- MULTI/EXEC ----
    public bool InMulti;
    public bool MultiError;
    public List<List<string>> MultiQueue = new();
    /// <summary>Set when a WATCHed key was modified.</summary>
    public bool DirtyCas;
    public HashSet<(int Db, string Key)> Watched = new();

    // ---- Pub/Sub ----
    public HashSet<string> Channels = new(StringComparer.Ordinal);
    public HashSet<string> Patterns = new(StringComparer.Ordinal);
    public HashSet<string> ShardChannels = new(StringComparer.Ordinal);
    public int SubscriptionCount => Channels.Count + Patterns.Count + ShardChannels.Count;
    /// <summary>RESP2 clients with subscriptions can only run a few commands.</summary>
    public bool InPubSubContext => SubscriptionCount > 0 && Protocol < 3;

    public bool IsMonitor;
    /// <summary>Blocked on a command (BLPOP...).</summary>
    public bool Blocked;
    public string? BlockedCommand;
    /// <summary>Set by CLIENT UNBLOCK. "timeout" or "error".</summary>
    public string? UnblockRequest;
    public TaskCompletionSource<bool>? BlockSignal;

    public bool Paused;

    /// <summary>Free-form state for features (client tracking, etc).</summary>
    public Dictionary<string, object> Extensions = new();

    /// <summary>Outbound byte chunks, drained by the connection writer loop.</summary>
    public Channel<byte[]> Outbound { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    public CancellationTokenSource Closing { get; } = new();
    /// <summary>Close after flushing pending output (QUIT, CLIENT KILL).</summary>
    public bool CloseAfterReply;

    public long CommandsProcessed;
    public long NetInputBytes, NetOutputBytes;

    /// <summary>Serializes and queues a reply (honours CLIENT REPLY OFF/SKIP for normal replies).</summary>
    public void SendReply(Reply reply)
    {
        SendReplyCore(reply);
        if (AfterReply is { Count: > 0 } after)
        {
            AfterReply = null;
            foreach (var a in after) a();
        }
    }

    private void SendReplyCore(Reply reply)
    {
        if (reply is NoReply) return;
        if (ReplyMode == ClientReplyMode.Off) return;
        if (ReplyMode == ClientReplyMode.Skip) { ReplyMode = ClientReplyMode.On; return; }
        Send(reply);
    }

    /// <summary>Actions executed (under lock) right after the current command reply is queued (e.g. tracking invalidations of own writes).</summary>
    public List<Action>? AfterReply;

    /// <summary>Unconditionally queues output (push messages etc).</summary>
    public void Send(Reply reply)
    {
        if (IsFake) return;
        var bytes = RespWriter.Serialize(reply, Protocol);
        NetOutputBytes += bytes.Length;
        Outbound.Writer.TryWrite(bytes);
    }

    public void SendRaw(byte[] bytes)
    {
        if (IsFake) return;
        Outbound.Writer.TryWrite(bytes);
    }

    /// <summary>Pub/Sub message shape: RESP3 push or RESP2 array.</summary>
    public void SendPush(params Reply[] items)
    {
        if (Protocol >= 3) Send(new PushReply(items));
        else Send(new ArrayReply(items));
    }

    public void Kill()
    {
        CloseAfterReply = true;
        Outbound.Writer.TryComplete();
        try { Closing.Cancel(); } catch { }
        BlockSignal?.TrySetResult(false);
    }

    public string FlagsString()
    {
        var f = "";
        if (InMulti) f += "x";
        if (Blocked) f += "b";
        if (SubscriptionCount > 0) f += "P";
        if (IsMonitor) f += "O";
        if (DirtyCas) f += "d";
        if (Extensions.ContainsKey("tracking")) f += "t";
        if (NoEvict) f += "e";
        if (NoTouch) f += "T";
        return f.Length == 0 ? "N" : f;
    }
}
