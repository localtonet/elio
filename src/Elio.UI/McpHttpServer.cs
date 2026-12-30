using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;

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
/// <c>elio --mcp</c>, with the same switches in Settings and the same log, but it reaches only the servers that are also
/// open to AI tools from elsewhere: whether a request came through a tunnel cannot be told from here.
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
        var server = new McpHttpServer(listener, secret, handle ?? McpServer.HandleFromElsewhereAsync);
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
                var connection = new SmallHttp.Reader(stream);
                while (!_stop.IsCancellationRequested)
                {
                    SmallHttp.Head? head;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        idle.CancelAfter(IdleTimeout);
                        try
                        {
                            head = await connection.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                        }
                        catch (SmallHttp.RefusedException refused)
                        {
                            await WriteAsync(stream, refused.Status, refused.Message, keepOpen: false, _stop.Token).ConfigureAwait(false);
                            await SmallHttp.CloseGentlyAsync(client.Client, stream).ConfigureAwait(false);
                            return;
                        }
                    }

                    if (head is null) break;
                    if (!await RespondAsync(connection, stream, head).ConfigureAwait(false)) break;
                }

                await SmallHttp.CloseGentlyAsync(client.Client, stream).ConfigureAwait(false);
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

    /// <returns>Whether the connection may carry another request.</returns>
    private async Task<bool> RespondAsync(SmallHttp.Reader connection, Stream stream, SmallHttp.Head head)
    {
        CancellationToken stop = _stop.Token;

        // An answer that is not 2xx closes the connection, since a body it did not read may still be on its way.
        string path = head.Path;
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
            body = await connection.ReadBodyAsync(head, MaxBodyBytes, slow.Token).ConfigureAwait(false);
        }
        catch (SmallHttp.RefusedException refused)
        {
            await WriteAsync(stream, refused.Status, refused.Message, keepOpen: false, stop).ConfigureAwait(false);
            return false;
        }

        bool keepOpen = head.KeepOpen;
        string text = Encoding.UTF8.GetString(body);
        (int status, byte[]? reply) = await McpMessages.AnswerAsync(text, _handle).ConfigureAwait(false);
        await WriteJsonAsync(stream, status, reply, keepOpen, stop).ConfigureAwait(false);
        return keepOpen;
    }

    // Compared by their hashes, so that neither the time it takes nor the lengths say how much of a guess was right.
    private bool Matches(string? given) =>
        given is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), _secretHash);

    private static Task WriteJsonAsync(Stream stream, int status, byte[]? body, bool keepOpen, CancellationToken cancellation) =>
        SmallHttp.WriteAsync(stream, status, body is null ? null : "application/json", body, keepOpen, [], cancellation);

    private static Task WriteAsync(Stream stream, int status, string message, bool keepOpen, CancellationToken cancellation, params (string Name, string Value)[] headers) =>
        SmallHttp.WriteAsync(stream, status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message + "\n"), keepOpen, headers, cancellation);
}
