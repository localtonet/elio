using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Elio.Core;

/// <summary>
/// The little of HTTP/1.1 that Elio serves itself, over any stream: a request's head, its body, and an answer. Shared by
/// the MCP server and the web version, so that what is refused and why is decided in one place.
/// </summary>
/// <remarks>
/// It is not the system's server because that has to work the same on a phone, where there is none to use, and has to
/// take a request whatever host name a tunnel puts on it. It reads only what it needs and only so much of it.
/// </remarks>
internal static class SmallHttp
{
    public const int MaxHeadBytes = 16 * 1024;

    public sealed record Head(string Method, string Target, bool Http10, Dictionary<string, string> Headers)
    {
        /// <summary>The target without its query or fragment.</summary>
        public string Path => Target.IndexOfAny(['?', '#']) is int end and >= 0 ? Target[..end] : Target;

        public string? Header(string name) => Headers.TryGetValue(name, out string? value) ? value : null;

        public bool KeepOpen => !Http10 && Header("Connection")?.Contains("close", StringComparison.OrdinalIgnoreCase) != true;
    }

    /// <summary>A request that is answered with an error status and the connection closed.</summary>
    public sealed class RefusedException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>Reads lines and exact amounts from a connection, with what was read ahead kept for the next read.</summary>
    public sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _start;
        private int _end;

        // How many more bytes the lines being read may take, before the request is refused as too large.
        private int _budget;

        /// <summary>The next request's head, or null if the connection closed before one started.</summary>
        public async Task<Head?> ReadHeadAsync(CancellationToken cancellation)
        {
            _budget = MaxHeadBytes;

            // Empty lines before a request are allowed, and skipped.
            string? first;
            do
            {
                first = await ReadLineAsync(cancellation).ConfigureAwait(false);
                if (first is null) return null;
            }
            while (first.Length == 0);

            string[] parts = first.Split(' ');
            if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                throw new RefusedException(400, "That is not an HTTP/1.1 request.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                string line = await ReadLineAsync(cancellation).ConfigureAwait(false) ?? throw new IOException("The connection closed in the middle of a request.");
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

        /// <summary>The body that belongs to <paramref name="head"/>, of at most <paramref name="limit"/> bytes.</summary>
        public async Task<byte[]> ReadBodyAsync(Head head, int limit, CancellationToken cancellation)
        {
            if (head.Headers.TryGetValue("Transfer-Encoding", out string? coding))
            {
                // Both at once is how one request is smuggled inside another, so it is refused rather than guessed at.
                if (head.Headers.ContainsKey("Content-Length")) throw new RefusedException(400, "A request cannot have both Transfer-Encoding and Content-Length.");
                if (!coding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) throw new RefusedException(501, "Only the chunked transfer coding is understood.");

                using var body = new MemoryStream();
                while (true)
                {
                    _budget = MaxHeadBytes;
                    string line = await ReadLineAsync(cancellation).ConfigureAwait(false) ?? throw new IOException("The connection closed in the middle of a body.");
                    int semicolon = line.IndexOf(';');
                    string size = (semicolon >= 0 ? line[..semicolon] : line).Trim(' ', '\t');
                    if (size.Length == 0 || !int.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int length) || length < 0)
                        throw new RefusedException(400, "A chunk's size is malformed.");
                    if (length == 0) break;
                    if (body.Length + length > limit) throw TooLarge(limit);

                    body.Write(await ReadExactlyAsync(length, cancellation).ConfigureAwait(false));
                    if (await ReadLineAsync(cancellation).ConfigureAwait(false) is not { Length: 0 }) throw new RefusedException(400, "A chunk does not end where its size says.");
                }

                // Trailing headers, if any, end with an empty line. Nothing in them is used.
                while (await ReadLineAsync(cancellation).ConfigureAwait(false) is { Length: > 0 })
                {
                }

                return body.ToArray();
            }

            if (!head.Headers.TryGetValue("Content-Length", out string? declared)) return [];

            // Only one plain number counts. Two different lengths joined by a comma would make the end of the body a guess.
            if (!int.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out int count)) throw new RefusedException(400, "Content-Length is malformed.");
            if (count > limit) throw TooLarge(limit);
            return count == 0 ? [] : await ReadExactlyAsync(count, cancellation).ConfigureAwait(false);
        }

        private static RefusedException TooLarge(int limit) => new(413, $"A body may be at most {limit / 1024} KB.");

        /// <summary>One line, without its line break. Null if the connection closed before it started.</summary>
        private async Task<string?> ReadLineAsync(CancellationToken cancellation)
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
                if (--_budget < 0) throw new RefusedException(431, $"A request's head may be at most {MaxHeadBytes / 1024} KB.");
                if (next == (byte)'\n')
                {
                    if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                    return Encoding.Latin1.GetString(line.ToArray());
                }

                line.Add(next);
            }
        }

        private async Task<byte[]> ReadExactlyAsync(int count, CancellationToken cancellation)
        {
            var bytes = new byte[count];
            int buffered = Math.Min(count, _end - _start);
            _buffer.AsSpan(_start, buffered).CopyTo(bytes);
            _start += buffered;
            await stream.ReadExactlyAsync(bytes.AsMemory(buffered), cancellation).ConfigureAwait(false);
            return bytes;
        }

        private async Task<bool> FillAsync(CancellationToken cancellation)
        {
            _start = 0;
            _end = await stream.ReadAsync(_buffer, cancellation).ConfigureAwait(false);
            return _end > 0;
        }
    }

    /// <summary>Writes one answer. Nothing may be kept by anything it passes through unless a header here says otherwise.</summary>
    public static async Task WriteAsync(Stream stream, int status, string? type, ReadOnlyMemory<byte> body, bool keepOpen, IEnumerable<(string Name, string Value)> headers, CancellationToken cancellation)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(status)).Append("\r\n");
        if (type is not null) head.Append("Content-Type: ").Append(type).Append("\r\n");
        head.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");

        bool saysCaching = false;
        foreach ((string name, string value) in headers)
        {
            saysCaching |= name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase);
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        // What a command printed must not be kept by anything the answer passes through on its way.
        if (!saysCaching) head.Append("Cache-Control: no-store\r\n");
        if (!keepOpen) head.Append("Connection: close\r\n");
        head.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellation).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Says it is done sending, then reads a little of what may still be coming, such as the body of a request that
    /// was turned away. Closed with unread data, the connection would be reset, and the answer could be lost with it.
    /// </summary>
    public static async Task CloseGentlyAsync(Socket socket, Stream stream)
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

    private static string Reason(int status) => status switch
    {
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Content Too Large",
        415 => "Unsupported Media Type",
        421 => "Misdirected Request",
        426 => "Upgrade Required",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Status",
    };
}
