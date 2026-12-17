using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace Elio.SyncServer;

/// <summary>
/// Passes the messages of an AI tool that runs elsewhere, such as Claude on the web, on to the Elio they are meant
/// for, and the answers back. Elio connects out to this server and stays connected, so nothing has to be opened on
/// the device and a phone can do it as well as a computer.
/// </summary>
/// <remarks>
/// <para>
/// Unlike everything else on this server, what passes here can be read here: the AI tool speaks plain HTTPS to it and
/// knows of no other encryption. None of it is kept, and none of it is logged. Elio says so where this is turned on,
/// and the user decides there, server by server, what can be reached this way.
/// </para>
/// <para>
/// Nothing about a device is stored. It makes up a long random key for itself, and the address it is reached under is
/// worked out from a hash of that key, so only the device that holds the key can answer there. A request also needs a
/// secret that only the device and the AI tool know. The device says what the secret's hash is when it connects, so a
/// request without it is turned away here and never reaches the device, which checks it once more.
/// </para>
/// <para>
/// Each message between the two is four bytes of request number, big-endian, one byte of kind and then the payload.
/// A request's payload is two bytes with the length of the secret, the secret and the body. A reply's is two bytes of
/// HTTP status and the body.
/// </para>
/// </remarks>
internal sealed class McpRelay : IDisposable
{
    public const string SecretHeader = "Elio-Mcp-Secret";

    public const int HeaderSize = 5;
    public const byte KindRequest = 1;
    public const byte KindReply = 2;

    /// <summary>The largest message an AI tool may send, the same as Elio takes when it is reached directly.</summary>
    public const int MaxRequest = 1024 * 1024;

    /// <summary>The largest answer. What a command printed is cut long before this; only a very long list of servers comes near.</summary>
    public const int MaxReply = 4 * 1024 * 1024;

    private const int MaxSecret = 256;
    private const string KeyPrefix = "emk_";

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);

    // How long a device may leave a keep-alive unanswered. Long, because a phone that sleeps takes its time to wake.
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan BodyTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SendTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTime = TimeSpan.FromSeconds(5);

    private readonly SyncServerOptions _options;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, Device> _devices = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _perAddress = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private int _connected;
    private int _calls;

    public McpRelay(SyncServerOptions options, ILogger log)
    {
        _options = options;
        _log = log;
    }

    /// <summary>The address part a device is reached under: half of a hash of its key, which says nothing about the key.</summary>
    public static string IdOf(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("elio-mcp-relay\n" + key)).AsSpan(0, 16));

    // "emk_" and 64 hex digits: 256 random bits.
    private static bool IsKey(string key) =>
        key.Length == 68 && key.StartsWith(KeyPrefix, StringComparison.Ordinal) && key.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static bool IsId(string id) => id.Length == 32 && id.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>Serves one device for as long as it stays connected.</summary>
    public async Task HostAsync(HttpContext context, string addressKey)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string? header = context.Request.Headers.Authorization;
        string key = header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : string.Empty;
        string secretHash = context.Request.Headers[SecretHeader].ToString();
        if (!IsKey(key) || secretHash.Length != 64 || secretHash.AsSpan().IndexOfAnyExcept("0123456789abcdef") >= 0)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!Reserve(addressKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        string id = IdOf(key);
        Device? device = null;
        try
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = KeepAliveInterval,
                KeepAliveTimeout = KeepAliveTimeout,
            });
            device = new Device(socket, Convert.FromHexString(secretHash), _options);

            // A device that comes back, on another network or with a new secret, takes the place of its old connection,
            // which this server may not have noticed is dead.
            Device mine = device;
            _devices.AddOrUpdate(id, mine, (_, old) =>
            {
                old.End();
                return mine;
            });

            // The server may have begun to stop just before the device was listed, and so have missed it.
            if (_stopping.IsCancellationRequested) device.End();
            _log.LogDebug("A device connected for AI tools. {Devices} are connected.", _devices.Count);

            await device.ReceiveAsync();
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The device went away, or was let go from here.
        }
        finally
        {
            if (device is not null)
            {
                _devices.TryRemove(new KeyValuePair<string, Device>(id, device));
                device.End();
            }

            Release(addressKey);
        }
    }

    /// <summary>Passes one message from an AI tool on and waits for the answer.</summary>
    public async Task CallAsync(HttpContext context, string id, string? secretInPath)
    {
        HttpResponse response = context.Response;

        // What a command printed must not be kept by anything the answer passes through on its way.
        response.Headers.CacheControl = "no-store";

        if (!IsId(id))
        {
            await SayAsync(response, StatusCodes.Status404NotFound, "There is nothing here.");
            return;
        }

        // Nothing is stored about devices, so one that is away cannot be told from one that never was.
        if (!_devices.TryGetValue(id, out Device? device))
        {
            response.Headers.RetryAfter = "30";
            await SayAsync(response, StatusCodes.Status503ServiceUnavailable, "No Elio is connected under this address. Open Elio on the device the address came from, and check in Settings that AI tools may reach it.");
            return;
        }

        string? header = context.Request.Headers.Authorization;
        string? bearer = header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        string? secret = device.Accepts(secretInPath) ? secretInPath : device.Accepts(bearer) ? bearer : null;
        if (secret is null)
        {
            response.Headers.WWWAuthenticate = "Bearer";
            await SayAsync(response, StatusCodes.Status401Unauthorized, "The secret is missing or wrong.");
            return;
        }

        // No event stream is offered on its own, so there is nothing to GET, and no session to DELETE.
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            response.Headers.Allow = "POST";
            await SayAsync(response, StatusCodes.Status405MethodNotAllowed, "Only POST is served here.");
            return;
        }

        if (!context.Request.HasJsonContentType())
        {
            await SayAsync(response, StatusCodes.Status415UnsupportedMediaType, "The body has to be JSON (Content-Type: application/json).");
            return;
        }

        if (!device.TryBegin())
        {
            response.Headers.RetryAfter = "60";
            await SayAsync(response, StatusCodes.Status429TooManyRequests, "Too many requests for this Elio at once. Wait a minute and try again.");
            return;
        }

        try
        {
            if (Interlocked.Increment(ref _calls) > _options.McpMaxCalls)
            {
                response.Headers.RetryAfter = "30";
                await SayAsync(response, StatusCodes.Status503ServiceUnavailable, "This server is busy. Try again in a moment.");
                return;
            }

            await PassOnAsync(context, device, secret);
        }
        finally
        {
            Interlocked.Decrement(ref _calls);
            device.Finish();
        }
    }

    private async Task PassOnAsync(HttpContext context, Device device, string secret)
    {
        byte[]? message = await ReadRequestAsync(context, secret);
        if (message is null) return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, device.Ending);
        limit.CancelAfter(_options.McpCallTimeout);
        (uint number, Task<byte[]> reply) = device.Expect(message);
        try
        {
            await device.SendAsync(message, limit.Token);

            // A command may run for minutes, and a proxy on the way gives up on an answer that says nothing for that
            // long. So a slow one turns into an event stream, if the AI tool takes those, with a sign of life now and then.
            bool streaming = false;
            while (true)
            {
                Task first = await Task.WhenAny(reply, Task.Delay(streaming ? _options.McpSignOfLife : _options.McpPlainWait, limit.Token));
                if (first == reply) break;

                limit.Token.ThrowIfCancellationRequested();
                if (!streaming)
                {
                    if (!TakesEvents(context.Request))
                    {
                        await reply.WaitAsync(limit.Token);
                        break;
                    }

                    streaming = true;
                    context.Response.ContentType = "text/event-stream";

                    // nginx would otherwise hold the signs of life back.
                    context.Response.Headers["X-Accel-Buffering"] = "no";
                }

                await context.Response.WriteAsync(": still working\n\n", limit.Token);
                await context.Response.Body.FlushAsync(limit.Token);
            }

            await AnswerAsync(context.Response, await reply, streaming, context.RequestAborted);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Either the AI tool hung up, which leaves nobody to answer, or the device did. With the answer already
            // begun, all that can be said is that it ends here.
            if (context.RequestAborted.IsCancellationRequested) return;
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            bool gone = device.Ending.IsCancellationRequested;
            await SayAsync(
                context.Response,
                gone ? StatusCodes.Status502BadGateway : StatusCodes.Status504GatewayTimeout,
                gone ? "Elio was disconnected before it answered. What was asked of it may have been done all the same." : "Elio did not answer in time. What was asked of it may have been done all the same.");
        }
        finally
        {
            device.Forget(number);
        }
    }

    /// <summary>Reads the body in behind room for the header and the secret. Answers by itself and returns null if it cannot be taken.</summary>
    private static async Task<byte[]?> ReadRequestAsync(HttpContext context, string secret)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxRequest;

        byte[] secretBytes = Encoding.UTF8.GetBytes(secret);
        using var message = new MemoryStream();
        message.Write(new byte[HeaderSize]);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)secretBytes.Length);
        message.Write(length);
        message.Write(secretBytes);

        using var slow = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        slow.CancelAfter(BodyTime);
        try
        {
            await context.Request.Body.CopyToAsync(message, slow.Token);
        }
        catch (BadHttpRequestException ex)
        {
            // Too large, mostly.
            await SayAsync(context.Response, ex.StatusCode, $"The body could not be taken. It may be at most {MaxRequest / 1024} KB.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            if (!context.RequestAborted.IsCancellationRequested) await SayAsync(context.Response, StatusCodes.Status408RequestTimeout, "The body took too long to arrive.");
            return null;
        }

        return message.ToArray();
    }

    private static bool TakesEvents(HttpRequest request) =>
        request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    private static async Task AnswerAsync(HttpResponse response, byte[] reply, bool streaming, CancellationToken cancellation)
    {
        int status = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(HeaderSize));
        ReadOnlyMemory<byte> body = reply.AsMemory(HeaderSize + 2);
        if (streaming)
        {
            // Each line of an event says again what it is. Elio sends its JSON on one line, so there is mostly one.
            if (body.Length > 0)
            {
                string text = Encoding.UTF8.GetString(body.Span).ReplaceLineEndings("\ndata: ");
                await response.WriteAsync("event: message\ndata: " + text + "\n\n", cancellation);
            }

            return;
        }

        // Only an answer that can be one is passed on: the number comes from whoever wrote the other end.
        if (status is < 200 or > 599)
        {
            await SayAsync(response, StatusCodes.Status502BadGateway, "Elio gave an answer that is not one.");
            return;
        }

        response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized) response.Headers.WWWAuthenticate = "Bearer";
        if (body.Length == 0) return;

        response.ContentType = "application/json";
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, cancellation);
    }

    private static async Task SayAsync(HttpResponse response, int status, string message)
    {
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        await response.WriteAsync(message + "\n", response.HttpContext.RequestAborted);
    }

    private bool Reserve(string addressKey)
    {
        lock (_gate)
        {
            _perAddress.TryGetValue(addressKey, out int mine);
            if (mine >= _options.McpDevicesPerAddress || _connected >= _options.McpMaxDevices) return false;

            _perAddress[addressKey] = mine + 1;
            _connected++;
            return true;
        }
    }

    private void Release(string addressKey)
    {
        lock (_gate)
        {
            _connected--;
            if (_perAddress[addressKey] <= 1) _perAddress.Remove(addressKey);
            else _perAddress[addressKey]--;
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        foreach (Device device in _devices.Values) device.End();
    }

    /// <summary>One connected Elio, and the requests it has not answered yet.</summary>
    private sealed class Device(WebSocket socket, byte[] secretHash, SyncServerOptions options)
    {
        private readonly SemaphoreSlim _sending = new(1, 1);
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<byte[]>> _waiting = new();
        private readonly CancellationTokenSource _ending = new();
        private readonly Lock _gate = new();
        private uint _last;
        private int _running;
        private long _minute;
        private int _requests;
        private long _bytes;

        /// <summary>Cancelled once the connection is over.</summary>
        public CancellationToken Ending => _ending.Token;

        // Compared by their hashes, so that neither the time it takes nor the lengths say how much of a guess was right.
        public bool Accepts(string? secret) =>
            secret is { Length: > 0 and <= MaxSecret } && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), secretHash);

        /// <summary>
        /// Counts a request, unless there are too many. Counted per device and not per caller: the requests of everyone
        /// who uses the same AI tool come from the same few addresses.
        /// </summary>
        public bool TryBegin()
        {
            lock (_gate)
            {
                Refresh();
                if (_running >= options.McpCallsAtOnce || _requests >= options.McpRequestsPerMinute || _bytes >= options.McpBytesPerMinute) return false;

                _running++;
                _requests++;
                return true;
            }
        }

        public void Finish()
        {
            lock (_gate) _running--;
        }

        private void Count(int bytes)
        {
            lock (_gate)
            {
                Refresh();
                _bytes += bytes;
            }
        }

        private void Refresh()
        {
            long now = Environment.TickCount64 / 60_000;
            if (now == _minute) return;

            _minute = now;
            _requests = 0;
            _bytes = 0;
        }

        /// <summary>Numbers a request and makes a place for its answer.</summary>
        public (uint Number, Task<byte[]> Reply) Expect(byte[] message)
        {
            var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            uint number;
            do
            {
                number = Interlocked.Increment(ref _last);
            }
            while (!_waiting.TryAdd(number, reply));

            BinaryPrimitives.WriteUInt32BigEndian(message, number);
            message[4] = KindRequest;
            return (number, reply.Task);
        }

        public void Forget(uint number) => _waiting.TryRemove(number, out _);

        public async Task SendAsync(byte[] message, CancellationToken cancellation)
        {
            Count(message.Length);
            await _sending.WaitAsync(cancellation);
            try
            {
                // Not with the caller's own token: a message cut off half way would leave the connection unusable for
                // everyone else. A device that does not take it in this long is not there any more.
                using var slow = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token);
                slow.CancelAfter(SendTime);
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, slow.Token);
            }
            catch
            {
                End();
                throw;
            }
            finally
            {
                _sending.Release();
            }
        }

        public async Task ReceiveAsync()
        {
            byte[] buffer = new byte[16 * 1024];
            while (true)
            {
                int count = 0;
                while (true)
                {
                    if (count == buffer.Length) Array.Resize(ref buffer, Math.Min(buffer.Length * 2, HeaderSize + 2 + MaxReply + 1));

                    ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(count), _ending.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await CloseAsync(WebSocketCloseStatus.NormalClosure);
                        return;
                    }

                    count += result.Count;
                    if (count > HeaderSize + 2 + MaxReply)
                    {
                        await CloseAsync(WebSocketCloseStatus.MessageTooBig);
                        return;
                    }

                    if (result.EndOfMessage)
                    {
                        if (result.MessageType == WebSocketMessageType.Binary && count >= HeaderSize + 2 && buffer[4] == KindReply) break;

                        await CloseAsync(WebSocketCloseStatus.ProtocolError);
                        return;
                    }
                }

                Count(count);

                // The AI tool may have hung up meanwhile. That is nobody's fault, and the answer goes nowhere.
                if (_waiting.TryRemove(BinaryPrimitives.ReadUInt32BigEndian(buffer), out TaskCompletionSource<byte[]>? waiting)) waiting.TrySetResult(buffer[..count]);

                // One large answer must not keep that much memory for as long as the device stays.
                if (buffer.Length > 256 * 1024) buffer = new byte[16 * 1024];
            }
        }

        private async Task CloseAsync(WebSocketCloseStatus status)
        {
            using var limit = new CancellationTokenSource(CloseTime);
            await _sending.WaitAsync(limit.Token);
            try
            {
                await socket.CloseOutputAsync(status, null, limit.Token);
            }
            finally
            {
                _sending.Release();
            }
        }

        public void End() => _ending.Cancel();
    }
}
