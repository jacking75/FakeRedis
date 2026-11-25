using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FakeRedis.Web;

public sealed record HttpRequest(Dictionary<string, string> Query, byte[] Body);

public sealed class HttpResponse
{
    public int Status = 200;
    public string? ContentType;
    public string? CacheControl;
    public byte[] Body = [];
    /// <summary>Streams the body with chunked encoding (writes one chunk per call) until the token is cancelled; the connection is closed afterwards.</summary>
    public Func<Func<string, Task>, CancellationToken, Task>? Stream;
}

/// <summary>Thrown by a handler: the response is the status code with an empty body, and the connection is closed.</summary>
public sealed class HttpError(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Minimal HTTP/1.1 server for the web UI: request line + headers, Content-Length or chunked request bodies,
/// keep-alive, Expect: 100-continue. Routes are matched case-insensitively, a trailing slash is ignored.
/// Limits follow Kestrel's defaults (request line 8 KB, headers 32 KB, body 30 MB). No timers: an idle
/// server is just a pending accept.
/// </summary>
public sealed class HttpServer : IAsyncDisposable
{
    private const int MaxRequestLine = 8192, MaxHeaders = 32768, MaxBody = 30_000_000;

    private readonly TcpListener _listener;
    private readonly Dictionary<string, Dictionary<string, Func<HttpRequest, HttpResponse>>> _routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<Socket> _connections = [];
    private readonly Task _acceptLoop;

    public int Port { get; }

    /// <summary>Starts listening; throws SocketException if the address can't be bound.</summary>
    public HttpServer(IPEndPoint endpoint, IEnumerable<(string Method, string Path, Func<HttpRequest, HttpResponse> Handler)> routes)
    {
        foreach (var (method, path, handler) in routes)
        {
            if (!_routes.TryGetValue(path, out var byMethod)) _routes[path] = byMethod = new(StringComparer.OrdinalIgnoreCase);
            byMethod[method] = handler;
        }
        _listener = new TcpListener(endpoint);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        Socket[] open;
        lock (_connections) open = [.. _connections];
        foreach (var s in open) s.Dispose();
        await _acceptLoop;
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await _listener.AcceptSocketAsync(_cts.Token); }
            catch (Exception) when (_cts.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            socket.NoDelay = true;
            lock (_connections) _connections.Add(socket);
            _ = ServeAsync(socket);
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        var conn = new Connection(new NetworkStream(socket, ownsSocket: true));
        try
        {
            while (true)
            {
                Request? req;
                try { req = await conn.ReadRequestAsync(_cts.Token); }
                catch (HttpError e) { await conn.WriteAsync(e.Status, new HttpResponse(), head: false, keepAlive: false, http10: false, allow: null); return; }
                if (req == null) return;
                var (status, resp, allow) = Dispatch(req);
                await conn.WriteAsync(status, resp, req.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase), req.KeepAlive, req.Http10, allow);
                if (resp.Stream != null) { await conn.StreamAsync(resp.Stream, _cts.Token); return; }
                if (!req.KeepAlive) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            conn.Dispose();
            lock (_connections) _connections.Remove(socket);
        }
    }

    private (int Status, HttpResponse Response, string? Allow) Dispatch(Request req)
    {
        // Like ASP.NET Core routing: an encoded slash stays encoded, one trailing slash is ignored.
        var path = Uri.UnescapeDataString(req.Target.Replace("%2F", "%252F", StringComparison.OrdinalIgnoreCase));
        if (path.Length > 1 && path.EndsWith('/')) path = path[..^1];
        if (!_routes.TryGetValue(path, out var byMethod)) return (404, new HttpResponse(), null);
        if (!byMethod.TryGetValue(req.Method, out var handler))
            return (405, new HttpResponse(), string.Join(", ", byMethod.Keys.Order(StringComparer.Ordinal)));
        try
        {
            var resp = handler(new HttpRequest(req.Query, req.Body));
            return (resp.Status, resp, null);
        }
        catch (HttpError e) { req.KeepAlive = false; return (e.Status, new HttpResponse(), null); }
        catch (Exception) { return (500, new HttpResponse(), null); }
    }

    private sealed class Request
    {
        public required string Method, Target;
        public required Dictionary<string, string> Query;
        public required byte[] Body;
        public bool KeepAlive, Http10;
    }

    private sealed class Connection(NetworkStream stream) : IDisposable
    {
        private byte[] _buf = new byte[4096];
        private int _start, _end;

        public void Dispose() => stream.Dispose();

        /// <summary>Reads the next request; null when the client closed the connection.</summary>
        public async Task<Request?> ReadRequestAsync(CancellationToken ct)
        {
            int headEnd, bodyStart;
            while (!FindHeadEnd(out headEnd, out bodyStart))
            {
                if (_end - _start >= MaxRequestLine + MaxHeaders)
                    throw new HttpError("headers too large", Array.IndexOf(_buf, (byte)'\n', _start, Math.Min(_end - _start, MaxRequestLine)) < 0 ? 414 : 431);
                if (!await FillAsync(ct)) return null;
            }
            int headLength = headEnd - _start;
            var lines = Encoding.Latin1.GetString(_buf, _start, headLength).Split('\n');
            _start = bodyStart;

            var requestLine = lines[0].TrimEnd('\r');
            if (requestLine.Length > MaxRequestLine) throw new HttpError("request line too long", 414);
            if (headLength - requestLine.Length > MaxHeaders) throw new HttpError("headers too large", 431);
            var parts = requestLine.Split(' ');
            if (parts.Length != 3 || parts[0].Length == 0 || parts[0].Any(c => c <= ' ' || c >= 127)) throw new HttpError("bad request line");
            var (method, target, version) = (parts[0], parts[1], parts[2]);
            if (version is not ("HTTP/1.1" or "HTTP/1.0")) throw new HttpError("bad version", version.StartsWith("HTTP/", StringComparison.Ordinal) ? 505 : 400);
            if (!target.StartsWith('/') || target.Contains('#') || target.Any(c => c <= ' ' || c >= 127)) throw new HttpError("bad target");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in lines.AsSpan(1))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0 || line.AsSpan(0, colon).ContainsAny(" \t")) throw new HttpError("bad header");
                var name = line[..colon];
                var value = line[(colon + 1)..].Trim(' ', '\t');
                headers[name] = headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
            }
            bool http10 = version == "HTTP/1.0";
            if (!http10 && !headers.ContainsKey("Host")) throw new HttpError("missing Host");
            var connection = headers.GetValueOrDefault("Connection") ?? "";
            bool keepAlive = http10 ? HasToken(connection, "keep-alive") : !HasToken(connection, "close");

            byte[] body;
            if (headers.TryGetValue("Transfer-Encoding", out var te))
            {
                if (!te.TrimEnd().EndsWith("chunked", StringComparison.OrdinalIgnoreCase)) throw new HttpError("bad transfer-encoding");
                await ContinueAsync(headers, ct);
                body = await ReadChunkedAsync(ct);
            }
            else if (headers.TryGetValue("Content-Length", out var cl))
            {
                if (!long.TryParse(cl, System.Globalization.NumberStyles.None, null, out var length)) throw new HttpError("bad content-length");
                if (length > MaxBody) throw new HttpError("body too large", 413);
                if (length > 0) await ContinueAsync(headers, ct);
                body = new byte[length];
                await ReadExactAsync(body, ct);
            }
            else body = [];

            int q = target.IndexOf('?');
            return new Request
            {
                Method = method, Target = q < 0 ? target : target[..q], Query = ParseQuery(q < 0 ? "" : target[(q + 1)..]),
                Body = body, KeepAlive = keepAlive, Http10 = http10,
            };
        }

        private static bool HasToken(string header, string token) =>
            header.Split(',').Any(t => t.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));

        /// <summary>Query string as ASP.NET Core reads it: '+' is a space, names are case-insensitive, repeated names are joined with ','.</summary>
        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                var name = Decode(eq < 0 ? pair : pair[..eq]);
                var value = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
                result[name] = result.TryGetValue(name, out var prev) ? prev + "," + value : value;
            }
            return result;

            static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
        }

        private async Task ContinueAsync(Dictionary<string, string> headers, CancellationToken ct)
        {
            if (headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
        }

        private async Task<byte[]> ReadChunkedAsync(CancellationToken ct)
        {
            var body = new MemoryStream();
            while (true)
            {
                var line = await ReadLineAsync(ct);
                int semi = line.IndexOf(';');
                if (!int.TryParse(semi < 0 ? line.Trim() : line[..semi].Trim(), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var size) || size < 0)
                    throw new HttpError("bad chunk size");
                if (size == 0) break;
                if (body.Length + size > MaxBody) throw new HttpError("body too large", 413);
                var chunk = new byte[size];
                await ReadExactAsync(chunk, ct);
                body.Write(chunk);
                if (await ReadLineAsync(ct) != "") throw new HttpError("bad chunk");
            }
            while (await ReadLineAsync(ct) != "") { } // trailers
            return body.ToArray();
        }

        private async Task<string> ReadLineAsync(CancellationToken ct)
        {
            int nl;
            while ((nl = Array.IndexOf(_buf, (byte)'\n', _start, _end - _start)) < 0)
            {
                if (_end - _start >= MaxRequestLine) throw new HttpError("line too long");
                if (!await FillAsync(ct)) throw new IOException("connection closed");
            }
            var line = Encoding.Latin1.GetString(_buf, _start, nl - _start).TrimEnd('\r');
            _start = nl + 1;
            return line;
        }

        private async Task ReadExactAsync(byte[] dest, CancellationToken ct)
        {
            int n = Math.Min(dest.Length, _end - _start);
            Buffer.BlockCopy(_buf, _start, dest, 0, n);
            _start += n;
            if (n < dest.Length) await stream.ReadExactlyAsync(dest.AsMemory(n), ct);
        }

        /// <summary>Finds the empty line that ends the head (CRLF or bare LF line endings).</summary>
        private bool FindHeadEnd(out int headEnd, out int bodyStart)
        {
            for (int i = _start; i < _end; i++)
            {
                if (_buf[i] != '\n') continue;
                if (i + 1 < _end && _buf[i + 1] == '\n') { headEnd = i + 1; bodyStart = i + 2; return true; }
                if (i + 2 < _end && _buf[i + 1] == '\r' && _buf[i + 2] == '\n') { headEnd = i + 1; bodyStart = i + 3; return true; }
            }
            headEnd = bodyStart = 0;
            return false;
        }

        private async Task<bool> FillAsync(CancellationToken ct)
        {
            if (_start > 0)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
            int n = await stream.ReadAsync(_buf.AsMemory(_end), ct);
            _end += n;
            return n > 0;
        }

        public async Task WriteAsync(int status, HttpResponse resp, bool head, bool keepAlive, bool http10, string? allow)
        {
            var sb = new StringBuilder($"HTTP/1.1 {status} {Reason(status)}\r\n");
            if (resp.Stream == null && !head) sb.Append("Content-Length: ").Append(resp.Body.Length).Append("\r\n");
            if (!keepAlive) sb.Append("Connection: close\r\n");
            else if (http10) sb.Append("Connection: keep-alive\r\n");
            if (resp.ContentType != null) sb.Append("Content-Type: ").Append(resp.ContentType).Append("\r\n");
            if (resp.CacheControl != null) sb.Append("Cache-Control: ").Append(resp.CacheControl).Append("\r\n");
            if (allow != null) sb.Append("Allow: ").Append(allow).Append("\r\n");
            if (resp.Stream != null) sb.Append("Transfer-Encoding: chunked\r\n");
            sb.Append("\r\n");
            var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(head || resp.Body.Length == 0 ? headBytes : [.. headBytes, .. resp.Body]);
        }

        /// <summary>Runs a streaming body until the client disconnects or the server stops.</summary>
        public async Task StreamAsync(Func<Func<string, Task>, CancellationToken, Task> body, CancellationToken serverToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            // Any read completing (data or EOF) means the client is gone or misbehaving: stop streaming.
            var watch = stream.ReadAsync(new byte[1], cts.Token).AsTask().ContinueWith(_ => cts.Cancel(), TaskScheduler.Default);
            try
            {
                await body(async text =>
                {
                    var data = Encoding.UTF8.GetBytes(text);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"{data.Length:x}\r\n"), cts.Token);
                    await stream.WriteAsync(data, cts.Token);
                    await stream.WriteAsync("\r\n"u8.ToArray(), cts.Token);
                }, cts.Token);
                if (!cts.IsCancellationRequested) await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), CancellationToken.None);
            }
            finally
            {
                cts.Cancel();
                await watch;
            }
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            414 => "URI Too Long",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            505 => "HTTP Version Not Supported",
            _ => "",
        };
    }
}
