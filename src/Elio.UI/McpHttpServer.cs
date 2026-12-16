using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elio.UI;

/// <summary>
/// The MCP server over HTTP, for an AI tool that cannot start <c>elio --mcp</c> itself because it runs somewhere else:
/// Claude on the web, say, reaching Elio on a phone through a tunnel. It speaks the protocol's "streamable HTTP"
/// transport in its plainest form: each message is POSTed to <see cref="Path"/> and answered in the same response as
/// JSON. There are no sessions and no event stream; a GET is turned away, which the protocol allows.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is served without the secret the app made for it, given either as <c>Authorization: Bearer</c> or as the
/// last part of the address, <c>/mcp/&lt;secret&gt;</c>, for tools that can be given an address but no header. A
/// request without it is answered before its body is read. Behind the secret it is the same server as
/// <c>elio --mcp</c>, with the same switches in Settings, the same box on each server and the same log.
/// </para>
/// <para>
/// It is a small HTTP/1.1 server of its own on a socket, not the system's: it has to work the same on a phone, where
/// there is none to use, and it has to take a request whatever host name a tunnel puts on it. It reads only what it
/// needs and only so much of it: a head of at most 16 KB, a body of at most 1 MB, and a limited number of connections
/// at once. It speaks plain HTTP; the tunnel in front of it is what gives the outside world HTTPS.
/// </para>
/// </remarks>
public sealed class McpHttpServer : IAsyncDisposable
{
    /// <summary>Where the messages are POSTed. The secret may follow it as one more part.</summary>
    public const string Path = "/mcp";

    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxConnections = 32;

    // How long a connection may sit without starting its next request, and how long a body may take to arrive.
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(30);

    private readonly TcpListener _listener;
    private readonly byte[] _secretHash;
    private readonly Func<string, Task<byte[]?>> _handle;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connections = new(MaxConnections, MaxConnections);
    private Task _accepting = Task.CompletedTask;

    private McpHttpServer(TcpListener listener, string secret, Func<string, Task<byte[]?>> handle)
    {
        _listener = listener;
        _secretHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        _handle = handle;
    }

    /// <summary>The port it listens on, which is the one asked for unless that was 0.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Starts listening. Throws a <see cref="SocketException"/> if the port cannot be had.</summary>
    /// <param name="address">Where to listen: the loopback address for this device only, or any address for the network too.</param>
    /// <param name="port">The port, or 0 for any free one.</param>
    /// <param name="secret">What a request has to carry to be served.</param>
    /// <param name="handle">What answers a message. The MCP server itself unless a test says otherwise.</param>
    public static McpHttpServer Start(IPAddress address, int port, string secret, Func<string, Task<byte[]?>>? handle = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);

        var listener = new TcpListener(address, port);
        listener.Start();
        var server = new McpHttpServer(listener, secret, handle ?? (Func<string, Task<byte[]?>>)McpServer.HandleAsync);
        server._accepting = server.AcceptAsync();
        return server;
    }

    /// <summary>Stops taking connections at once. A call already running is let finish, and its connection then closes.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;

        _stop.Cancel();
        _listener.Stop();
        await _accepting.ConfigureAwait(false);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (_stop.IsCancellationRequested) return;

                // One connection that failed while it was being taken costs nothing else. A short pause keeps a
                // failure that repeats from taking all of a core.
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            // Past the limit a connection is closed unanswered, so that nobody can tie up the device with idle ones.
            if (!_connections.Wait(0))
            {
                client.Dispose();
                continue;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                var connection = new Connection(stream);
                while (!_stop.IsCancellationRequested)
                {
                    Head? head;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        idle.CancelAfter(IdleTimeout);
                        try
                        {
                            head = await ReadHeadAsync(connection, idle.Token).ConfigureAwait(false);
                        }
                        catch (RefusedException refused)
                        {
                            await WriteAsync(stream, refused.Status, refused.Message, keepOpen: false, _stop.Token).ConfigureAwait(false);
                            await CloseGentlyAsync(client.Client, stream).ConfigureAwait(false);
                            return;
                        }
                    }

                    if (head is null) break;
                    if (!await RespondAsync(connection, stream, head).ConfigureAwait(false)) break;
                }

                await CloseGentlyAsync(client.Client, stream).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The other end went away, or was too slow, or Elio is stopping. Nothing is owed to anyone.
        }
        finally
        {
            _connections.Release();
        }
    }

    /// <summary>
    /// Says it is done sending, then reads a little of what may still be coming, such as the body of a request that
    /// was turned away. Closed with unread data, the connection would be reset, and the answer could be lost with it.
    /// </summary>
    private static async Task CloseGentlyAsync(Socket socket, Stream stream)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
            using var linger = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var sink = new byte[4096];
            int total = 0;
            while (total < 64 * 1024)
            {
                int read = await stream.ReadAsync(sink, linger.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    /// <returns>Whether the connection may carry another request.</returns>
    private async Task<bool> RespondAsync(Connection connection, Stream stream, Head head)
    {
        CancellationToken stop = _stop.Token;

        // An answer that is not 2xx closes the connection, since a body it did not read may still be on its way.
        string target = head.Target;
        int end = target.IndexOfAny(['?', '#']);
        string path = end >= 0 ? target[..end] : target;
        string? secretInPath;
        if (path == Path || path == Path + "/")
        {
            secretInPath = null;
        }
        else if (path.StartsWith(Path + "/", StringComparison.Ordinal) && path[(Path.Length + 1)..].TrimEnd('/') is { Length: > 0 } rest && !rest.Contains('/'))
        {
            secretInPath = Uri.UnescapeDataString(rest);
        }
        else
        {
            await WriteAsync(stream, 404, "There is nothing here.", keepOpen: false, stop).ConfigureAwait(false);
            return false;
        }

        string? bearer = head.Headers.TryGetValue("Authorization", out string? authorization) && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : null;
        if (!Matches(secretInPath) && !Matches(bearer))
        {
            await WriteAsync(stream, 401, "The secret is missing or wrong.", keepOpen: false, stop, ("WWW-Authenticate", "Bearer")).ConfigureAwait(false);
            return false;
        }

        // No event stream is offered, so there is nothing to GET, and no session to DELETE.
        if (head.Method != "POST")
        {
            await WriteAsync(stream, 405, "Only POST is served here.", keepOpen: false, stop, ("Allow", "POST")).ConfigureAwait(false);
            return false;
        }

        if (!head.Headers.TryGetValue("Content-Type", out string? type) || !type.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            await WriteAsync(stream, 415, "The body has to be JSON (Content-Type: application/json).", keepOpen: false, stop).ConfigureAwait(false);
            return false;
        }

        if (head.Headers.TryGetValue("Expect", out string? expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), stop).ConfigureAwait(false);
        }

        byte[] body;
        try
        {
            using var slow = CancellationTokenSource.CreateLinkedTokenSource(stop);
            slow.CancelAfter(BodyTimeout);
            body = await ReadBodyAsync(connection, head, slow.Token).ConfigureAwait(false);
        }
        catch (RefusedException refused)
        {
            await WriteAsync(stream, refused.Status, refused.Message, keepOpen: false, stop).ConfigureAwait(false);
            return false;
        }

        bool keepOpen = KeepOpen(head);
        string text = Encoding.UTF8.GetString(body);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            // The server's own answer to a message that is not JSON, sent with the status that says the request was bad.
            await WriteJsonAsync(stream, 400, await AnswerAsync(text).ConfigureAwait(false), keepOpen, stop).ConfigureAwait(false);
            return keepOpen;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    byte[]? reply = await AnswerAsync(root.GetRawText()).ConfigureAwait(false);
                    await WriteJsonAsync(stream, reply is null ? 202 : 200, reply, keepOpen, stop).ConfigureAwait(false);
                    return keepOpen;
                }

                // A batch, which earlier versions of the protocol allowed: each message is answered, in one array.
                case JsonValueKind.Array when root.GetArrayLength() > 0:
                {
                    var replies = new List<byte[]>();
                    foreach (JsonElement message in root.EnumerateArray())
                    {
                        if (await AnswerAsync(message.GetRawText()).ConfigureAwait(false) is byte[] reply) replies.Add(reply);
                    }

                    if (replies.Count == 0)
                    {
                        await WriteJsonAsync(stream, 202, null, keepOpen, stop).ConfigureAwait(false);
                        return keepOpen;
                    }

                    using var all = new MemoryStream();
                    all.WriteByte((byte)'[');
                    for (int i = 0; i < replies.Count; i++)
                    {
                        if (i > 0) all.WriteByte((byte)',');
                        all.Write(replies[i]);
                    }

                    all.WriteByte((byte)']');
                    await WriteJsonAsync(stream, 200, all.ToArray(), keepOpen, stop).ConfigureAwait(false);
                    return keepOpen;
                }

                default:
                    await WriteJsonAsync(stream, 400, await AnswerAsync(text).ConfigureAwait(false), keepOpen, stop).ConfigureAwait(false);
                    return keepOpen;
            }
        }
    }

    // A failure inside the server must cost one answer, never the connection's task, which nobody would see fail.
    private async Task<byte[]?> AnswerAsync(string message)
    {
        try
        {
            return await _handle(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNull("id");
                writer.WriteStartObject("error");
                writer.WriteNumber("code", -32603);
                writer.WriteString("message", "Elio could not answer: " + ex.Message);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            return buffer.ToArray();
        }
    }

    // Compared by their hashes, so that neither the time it takes nor the lengths say how much of a guess was right.
    private bool Matches(string? given) =>
        given is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), _secretHash);

    private static bool KeepOpen(Head head) =>
        !head.Http10 && !(head.Headers.TryGetValue("Connection", out string? connection) && connection.Contains("close", StringComparison.OrdinalIgnoreCase));

    private static async Task<Head?> ReadHeadAsync(Connection connection, CancellationToken cancellation)
    {
        connection.Budget = MaxHeadBytes;

        // Empty lines before a request are allowed, and skipped.
        string? first;
        do
        {
            first = await connection.ReadLineAsync(cancellation).ConfigureAwait(false);
            if (first is null) return null;
        }
        while (first.Length == 0);

        string[] parts = first.Split(' ');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new RefusedException(400, "That is not an HTTP/1.1 request.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            string line = await connection.ReadLineAsync(cancellation).ConfigureAwait(false) ?? throw new IOException("The connection closed in the middle of a request.");
            if (line.Length == 0) break;

            // A header carried on to a second line is old and not allowed, and neither is space before the colon.
            int colon = line.IndexOf(':');
            if (colon <= 0 || (line[0] is ' ' or '\t') || line.AsSpan(0, colon).ContainsAny(' ', '\t'))
                throw new RefusedException(400, "A header line is malformed.");

            string name = line[..colon];
            string value = line[(colon + 1)..].Trim(' ', '\t');
            headers[name] = headers.TryGetValue(name, out string? earlier) ? earlier + ", " + value : value;
        }

        return new Head(parts[0], parts[1], parts[2] == "HTTP/1.0", headers);
    }

    private static async Task<byte[]> ReadBodyAsync(Connection connection, Head head, CancellationToken cancellation)
    {
        if (head.Headers.TryGetValue("Transfer-Encoding", out string? coding))
        {
            // Both at once is how one request is smuggled inside another, so it is refused rather than guessed at.
            if (head.Headers.ContainsKey("Content-Length")) throw new RefusedException(400, "A request cannot have both Transfer-Encoding and Content-Length.");
            if (!coding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) throw new RefusedException(501, "Only the chunked transfer coding is understood.");

            using var body = new MemoryStream();
            while (true)
            {
                connection.Budget = MaxHeadBytes;
                string line = await connection.ReadLineAsync(cancellation).ConfigureAwait(false) ?? throw new IOException("The connection closed in the middle of a body.");
                int semicolon = line.IndexOf(';');
                string size = (semicolon >= 0 ? line[..semicolon] : line).Trim(' ', '\t');
                if (size.Length == 0 || !int.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int length) || length < 0)
                    throw new RefusedException(400, "A chunk's size is malformed.");
                if (length == 0) break;
                if (body.Length + length > MaxBodyBytes) throw new RefusedException(413, $"A body may be at most {MaxBodyBytes / 1024} KB.");

                body.Write(await connection.ReadExactlyAsync(length, cancellation).ConfigureAwait(false));
                if (await connection.ReadLineAsync(cancellation).ConfigureAwait(false) is not { Length: 0 }) throw new RefusedException(400, "A chunk does not end where its size says.");
            }

            // Trailing headers, if any, end with an empty line. Nothing in them is used.
            while (await connection.ReadLineAsync(cancellation).ConfigureAwait(false) is { Length: > 0 })
            {
            }

            return body.ToArray();
        }

        if (!head.Headers.TryGetValue("Content-Length", out string? declared)) return [];

        // Only one plain number counts. Two different lengths joined by a comma would make the end of the body a guess.
        if (!int.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out int count)) throw new RefusedException(400, "Content-Length is malformed.");
        if (count > MaxBodyBytes) throw new RefusedException(413, $"A body may be at most {MaxBodyBytes / 1024} KB.");
        return count == 0 ? [] : await connection.ReadExactlyAsync(count, cancellation).ConfigureAwait(false);
    }

    private static Task WriteJsonAsync(Stream stream, int status, byte[]? body, bool keepOpen, CancellationToken cancellation) =>
        WriteRawAsync(stream, status, body is null ? null : "application/json", body, keepOpen, [], cancellation);

    private static Task WriteAsync(Stream stream, int status, string message, bool keepOpen, CancellationToken cancellation, params (string Name, string Value)[] headers) =>
        WriteRawAsync(stream, status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message + "\n"), keepOpen, headers, cancellation);

    private static async Task WriteRawAsync(Stream stream, int status, string? type, byte[]? body, bool keepOpen, (string Name, string Value)[] headers, CancellationToken cancellation)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(status)).Append("\r\n");
        if (type is not null) head.Append("Content-Type: ").Append(type).Append("\r\n");
        head.Append("Content-Length: ").Append((body?.Length ?? 0).ToString(CultureInfo.InvariantCulture)).Append("\r\n");

        // What a command printed must not be kept by anything the answer passes through on its way.
        head.Append("Cache-Control: no-store\r\n");
        if (!keepOpen) head.Append("Connection: close\r\n");
        foreach ((string name, string value) in headers) head.Append(name).Append(": ").Append(value).Append("\r\n");
        head.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellation).ConfigureAwait(false);
        if (body is { Length: > 0 }) await stream.WriteAsync(body, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        405 => "Method Not Allowed",
        413 => "Content Too Large",
        415 => "Unsupported Media Type",
        431 => "Request Header Fields Too Large",
        501 => "Not Implemented",
        _ => "Status",
    };

    private sealed record Head(string Method, string Target, bool Http10, Dictionary<string, string> Headers);

    /// <summary>A request that is answered with an error status and the connection closed.</summary>
    private sealed class RefusedException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>Reads lines and exact amounts from a connection, with what was read ahead kept for the next read.</summary>
    private sealed class Connection(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _start;
        private int _end;

        /// <summary>How many more bytes the lines being read may take, before the request is refused as too large.</summary>
        public int Budget { get; set; }

        /// <summary>One line, without its line break. Null if the connection closed before it started.</summary>
        public async Task<string?> ReadLineAsync(CancellationToken cancellation)
        {
            var line = new List<byte>();
            while (true)
            {
                if (_start == _end && !await FillAsync(cancellation).ConfigureAwait(false))
                {
                    if (line.Count == 0) return null;
                    throw new IOException("The connection closed in the middle of a line.");
                }

                byte next = _buffer[_start++];
                if (--Budget < 0) throw new RefusedException(431, $"A request's head may be at most {MaxHeadBytes / 1024} KB.");
                if (next == (byte)'\n')
                {
                    if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                    return Encoding.Latin1.GetString(line.ToArray());
                }

                line.Add(next);
            }
        }

        public async Task<byte[]> ReadExactlyAsync(int count, CancellationToken cancellation)
        {
            var data = new byte[count];
            int got = 0;
            while (got < count)
            {
                if (_start == _end && !await FillAsync(cancellation).ConfigureAwait(false)) throw new IOException("The connection closed before the whole body arrived.");

                int take = Math.Min(count - got, _end - _start);
                Buffer.BlockCopy(_buffer, _start, data, got, take);
                _start += take;
                got += take;
            }

            return data;
        }

        private async Task<bool> FillAsync(CancellationToken cancellation)
        {
            _start = 0;
            _end = await stream.ReadAsync(_buffer, cancellation).ConfigureAwait(false);
            return _end > 0;
        }
    }
}
