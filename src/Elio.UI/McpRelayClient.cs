using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// Keeps Elio connected to the server that passes AI tools along, and answers what they ask. Elio connects out, so
/// nothing has to be opened on this device. A connection that drops is made again, for as long as this is running.
/// </summary>
/// <remarks>
/// The server can read what passes: the AI tool speaks HTTPS to it and knows of no other encryption. What an AI tool can
/// do this way is therefore decided here and not there, by the switches in Settings and the boxes on each server, one of
/// which is for tools that come from elsewhere and is off unless ticked.
/// </remarks>
public sealed class McpRelayClient : IAsyncDisposable
{
    private const string SecretHeader = "Elio-Mcp-Secret";
    private const int HeaderSize = 5;
    private const byte KindRequest = 1;
    private const byte KindReply = 2;
    private const int MaxRequest = HeaderSize + 2 + 256 + (1024 * 1024);
    private const int MaxReply = 4 * 1024 * 1024;
    private const int MostAtOnce = 8;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    private readonly Uri _endpoint;
    private readonly string _key;
    private readonly string _secretHash;
    private readonly byte[] _secretHashBytes;
    private readonly Func<string, Task<byte[]?>> _handle;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private Task _running = Task.CompletedTask;

    private McpRelayClient(Uri server, string key, string secret, Func<string, Task<byte[]?>> handle)
    {
        _endpoint = new UriBuilder(new Uri(server, "v1/mcp/host")) { Scheme = server.Scheme == Uri.UriSchemeHttp ? Uri.UriSchemeWs : Uri.UriSchemeWss }.Uri;
        _key = key;
        _secretHashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        _secretHash = Convert.ToHexStringLower(_secretHashBytes);
        _handle = handle;
    }

    /// <summary>Whether AI tools can reach Elio this way right now.</summary>
    public bool Connected { get; private set; }

    /// <summary>Why not, after a try that failed. Null while the first one is under way and while connected.</summary>
    public string? Problem { get; private set; }

    /// <summary>Raised, on any thread, when <see cref="Connected"/> or <see cref="Problem"/> changes.</summary>
    public event Action? Changed;

    /// <summary>A new key for this device: "emk_" and 256 random bits. The address it is reached under follows from it.</summary>
    internal static string NewKey() => "emk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The address to give an AI tool. The part that names the device is worked out from its key the way the server does it.</summary>
    public static string Address(Uri server, string key, string secret) => Address(server, key) + "/" + secret;

    /// <summary>The same address without the secret, for a tool that can send that in a header instead.</summary>
    public static string Address(Uri server, string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("elio-mcp-relay\n" + key));
        return new Uri(server, "mcp/" + Convert.ToHexStringLower(hash.AsSpan(0, 16))).AbsoluteUri;
    }

    /// <summary>Starts connecting, and returns at once.</summary>
    /// <param name="server">The server that passes AI tools along, starting with https or http.</param>
    /// <param name="key">What proves that this device is the one an address belongs to.</param>
    /// <param name="secret">What a request has to carry to be answered.</param>
    /// <param name="handle">What answers a message. The MCP server itself unless a test says otherwise.</param>
    /// <param name="changed">Told of every change from the first on, which a handler added afterwards could miss.</param>
    public static McpRelayClient Start(Uri server, string key, string secret, Func<string, Task<byte[]?>>? handle = null, Action? changed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(secret);

        var client = new McpRelayClient(server, key, secret, handle ?? McpServer.HandleFromElsewhereAsync);
        if (changed is not null) client.Changed += changed;
        client._running = Task.Run(client.RunAsync);
        return client;
    }

    /// <summary>Tries again now instead of waiting out the pause, since something changed: the app came back, or the network did.</summary>
    public void Nudge()
    {
        if (Connected) return;
        try
        {
            _nudge.Release();
        }
        catch (SemaphoreFullException)
        {
            // One is on its way already.
        }
    }

    /// <summary>Disconnects. An AI tool that is waiting for an answer does not get it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;

        await _stop.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        TimeSpan wait = FirstWait;
        while (!_stop.IsCancellationRequested)
        {
            using (var socket = new ClientWebSocket())
            {
                try
                {
                    await ConnectAsync(socket).ConfigureAwait(false);
                    Report(connected: true, null);
                    wait = FirstWait;
                    await ServeAsync(socket).ConfigureAwait(false);
                    Report(connected: false, null);
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                {
                    if (_stop.IsCancellationRequested) break;

                    Report(connected: false, Why(socket.HttpStatusCode, ex));
                }
            }

            // A little uneven, so that everyone a server lost at the same moment does not come back at the same moment.
            TimeSpan pause = wait * (0.8 + (Random.Shared.NextDouble() * 0.4));
            wait = wait * 2 < LongestWait ? wait * 2 : LongestWait;
            try
            {
                if (await _nudge.WaitAsync(pause, _stop.Token).ConfigureAwait(false)) wait = FirstWait;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Connected = false;
    }

    private async Task ConnectAsync(ClientWebSocket socket)
    {
        // A phone changes networks without a word to the connections it had. A keep-alive nobody answers says so.
        socket.Options.KeepAliveInterval = KeepAliveInterval;
        socket.Options.KeepAliveTimeout = KeepAliveTimeout;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _key);
        socket.Options.SetRequestHeader(SecretHeader, _secretHash);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(ConnectTimeout);
        await socket.ConnectAsync(_endpoint, limit.Token).ConfigureAwait(false);
    }

    private string Why(HttpStatusCode status, Exception ex) => status switch
    {
        HttpStatusCode.NotFound => L.T("The server at {0} does not pass AI tools along.", _endpoint.Authority),
        HttpStatusCode.TooManyRequests => L.T("Too many devices are connected to {0} from this network.", _endpoint.Authority),
        0 when ex is OperationCanceledException => L.T("{0} did not answer in {1:0} seconds.", _endpoint.Authority, ConnectTimeout.TotalSeconds),
        0 or HttpStatusCode.SwitchingProtocols => L.T("Could not reach {0}: {1}", _endpoint.Authority, ErrorText.Of(ex.InnerException ?? ex)),
        _ => L.T("{0} gave an unexpected answer ({1}).", _endpoint.Authority, (int)status),
    };

    private void Report(bool connected, string? problem)
    {
        if (Connected == connected && Problem == problem) return;

        Connected = connected;
        Problem = problem;
        Changed?.Invoke();
    }

    /// <summary>Takes requests and answers each as it is done, until the connection ends.</summary>
    private async Task ServeAsync(ClientWebSocket socket)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        CancellationToken ended = ending.Token;

        // Left to the garbage collector: an answer that is still being worked out uses them after this has returned.
        var sending = new SemaphoreSlim(1, 1);
        var room = new SemaphoreSlim(MostAtOnce, MostAtOnce);
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int count = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (count == buffer.Length) Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxRequest + 1));
                    result = await socket.ReceiveAsync(buffer.AsMemory(count), _stop.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;

                    count += result.Count;
                    if (count > MaxRequest) return;
                }
                while (!result.EndOfMessage);

                // A kind of message a later server may send, and this Elio knows nothing of, is let by.
                if (count < HeaderSize + 2 || buffer[4] != KindRequest) continue;

                int secretLength = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(HeaderSize));
                if (count < HeaderSize + 2 + secretLength) return;

                byte[] number = buffer[..4];

                // The server has checked it too. Checked here as well, a mix-up there cannot hand this device someone else's request.
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.AsSpan(HeaderSize + 2, secretLength)), _secretHashBytes))
                {
                    await ReplyAsync(socket, sending, number, 401, null, ended).ConfigureAwait(false);
                    continue;
                }

                // The server keeps to this number too, but does not count a command whose AI tool has hung up.
                if (!room.Wait(0, CancellationToken.None))
                {
                    await ReplyAsync(socket, sending, number, 429, null, ended).ConfigureAwait(false);
                    continue;
                }

                // Not waited for, so that a long command does not hold up the next request, nor connecting again if the
                // connection drops meanwhile. It is never stopped half way, and its end is written to the log either way.
                string text = Encoding.UTF8.GetString(buffer, HeaderSize + 2 + secretLength, count - HeaderSize - 2 - secretLength);
                _ = Task.Run(
                    async () =>
                    {
                        try
                        {
                            (int status, byte[]? body) = await McpMessages.AnswerAsync(text, _handle).ConfigureAwait(false);
                            if (body?.Length > MaxReply) (status, body) = (500, McpMessages.Failure("The answer is too large to be passed on."));
                            await ReplyAsync(socket, sending, number, status, body, ended).ConfigureAwait(false);
                        }
                        finally
                        {
                            room.Release();
                        }
                    },
                    CancellationToken.None);

                // One large request must not keep that much memory for as long as the connection stays.
                if (buffer.Length > 64 * 1024) buffer = new byte[16 * 1024];
            }
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await CloseAsync(socket, sending).ConfigureAwait(false);
        }
    }

    private static async Task ReplyAsync(ClientWebSocket socket, SemaphoreSlim sending, byte[] number, int status, byte[]? body, CancellationToken cancellation)
    {
        byte[] message = new byte[HeaderSize + 2 + (body?.Length ?? 0)];
        number.CopyTo(message, 0);
        message[4] = KindReply;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(HeaderSize), (ushort)status);
        body?.CopyTo(message, HeaderSize + 2);

        try
        {
            await sending.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                limit.CancelAfter(SendTimeout);
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, limit.Token).ConfigureAwait(false);
            }
            finally
            {
                sending.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection is gone, which the other end of it notices too.
            socket.Abort();
        }
    }

    private static async Task CloseAsync(ClientWebSocket socket, SemaphoreSlim sending)
    {
        try
        {
            using var limit = new CancellationTokenSource(CloseTimeout);
            await sending.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
            }
            finally
            {
                sending.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Gone already, which is as good as closed.
        }
    }
}
