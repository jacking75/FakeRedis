using System.Buffers;
using System.Net;
using System.Net.Sockets;
using FakeRedis.Protocol;

namespace FakeRedis.Server;

/// <summary>Socket loop for one client: reads commands, executes them under the global lock, writes replies.</summary>
public sealed class ClientConnection
{
    private readonly RedisServer _server;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly Client _client;

    public ClientConnection(RedisServer server, TcpClient tcp)
    {
        _server = server;
        _tcp = tcp;
        _stream = tcp.GetStream();
        var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        var local = (IPEndPoint)tcp.Client.LocalEndPoint!;
        lock (server.Lock) _client = server.CreateClient(Format(remote), Format(local));
    }

    private static string Format(IPEndPoint ep)
    {
        var addr = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        return addr.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{addr}]:{ep.Port}" : $"{addr}:{ep.Port}";
    }

    public async Task RunAsync()
    {
        var writer = WriteLoop();
        var reader = new RespReader(_stream);
        var ct = _client.Closing.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                List<string>? args;
                try { args = await reader.ReadCommandAsync(ct); }
                catch (ProtocolException pe)
                {
                    _client.Send(R.Err(pe.Message));
                    break;
                }
                if (args == null) break;
                foreach (var a in args) _client.NetInputBytes += a.Length + 8;

                if (_server.BeforeCommandAsync is { } before) await before(_client, args);

                Reply reply;
                lock (_server.Lock)
                {
                    reply = _server.Execute(_client, args);
                    if (reply is not BlockedReply) _client.SendReply(reply);
                }

                if (reply is BlockedReply blocked)
                {
                    reply = await WaitBlockedAsync(args, blocked);
                    lock (_server.Lock) _client.SendReply(reply);
                }
                if (_client.CloseAfterReply) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception ex)
        {
            _server.Log("warning", $"Client {_client.Addr} error: {ex}");
        }
        finally
        {
            _server.RemoveClient(_client);
            _client.Outbound.Writer.TryComplete();
            try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            try { _tcp.Close(); } catch { }
        }
    }

    /// <summary>Waits for a key signal or timeout and re-runs the blocked command until it produces a final reply.</summary>
    private async Task<Reply> WaitBlockedAsync(List<string> args, BlockedReply blocked)
    {
        long deadline = blocked.TimeoutMs > 0 ? Environment.TickCount64 + blocked.TimeoutMs : long.MaxValue;
        var current = blocked;
        CommandInfo cmd;
        lock (_server.Lock) cmd = _server.Resolve(args, out _)!;
        while (true)
        {
            TaskCompletionSource<bool> tcs;
            lock (_server.Lock) tcs = _server.RegisterBlocked(_client, _client.DbIndex, current.Keys, cmd.Name);
            long remaining = deadline == long.MaxValue ? -1 : Math.Max(0, deadline - Environment.TickCount64);
            var delay = remaining < 0 ? Task.Delay(Timeout.Infinite, _client.Closing.Token) : Task.Delay(TimeSpan.FromMilliseconds(remaining), _client.Closing.Token);
            try { await Task.WhenAny(tcs.Task, delay); } catch { }

            lock (_server.Lock)
            {
                _server.UnregisterBlocked(_client);
                if (_client.Closing.IsCancellationRequested) return NoReply.Instance;
                var unblock = _client.UnblockRequest;
                _client.UnblockRequest = null;
                if (unblock == "error") return R.Err("UNBLOCKED client unblocked via CLIENT UNBLOCK");
                if (unblock == "timeout") { CountCall(cmd); return current.TimeoutReply; }

                if (tcs.Task.IsCompleted)
                {
                    var r = _server.Invoke(_client, cmd, args, false, false, current.State, true);
                    if (r is not BlockedReply again) return r;
                    current = again;
                }
                if (Environment.TickCount64 >= deadline) { CountCall(cmd); return current.TimeoutReply; }
            }
        }
    }

    private void CountCall(CommandInfo cmd)
    {
        cmd.Calls++;
        _server.Stats.TotalCommands++;
    }

    private async Task WriteLoop()
    {
        var reader = _client.Outbound.Reader;
        ArrayBufferWriter<byte>? buf = null; // created when replies are pipelined; most connections never need it
        try
        {
            while (await reader.WaitToReadAsync())
            {
                if (!reader.TryRead(out var chunk)) continue;
                if (!reader.TryPeek(out _))
                {
                    await _stream.WriteAsync(chunk);
                    continue;
                }
                // several replies pending: coalesce them into one socket write
                buf ??= new ArrayBufferWriter<byte>(4 * 1024);
                buf.ResetWrittenCount();
                buf.Write(chunk);
                while (buf.WrittenCount <= 1024 * 1024 && reader.TryRead(out chunk)) buf.Write(chunk);
                await _stream.WriteAsync(buf.WrittenMemory);
                if (buf.Capacity > 64 * 1024) buf = null; // do not keep a big buffer for an idle connection
            }
            await _stream.FlushAsync();
        }
        catch
        {
            // connection gone
        }
        finally
        {
            if (_client.CloseAfterReply) try { _tcp.Client.Shutdown(SocketShutdown.Both); } catch { }
            try { _client.Closing.Cancel(); } catch { }
        }
    }
}
