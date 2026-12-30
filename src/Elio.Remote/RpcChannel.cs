using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Elio.Remote;

/// <summary>What one message is, before its bytes: a call, its answer, or word that nobody waits for it any more.</summary>
internal sealed class RpcHeader
{
    public const string Call = "c";
    public const string Result = "r";
    public const string Cancel = "x";

    public string Kind { get; set; } = Call;

    /// <summary>The call's number on the side that made it. 0 for a call nobody waits for.</summary>
    public int Id { get; set; }

    public string? Method { get; set; }

    /// <summary>The object the call is for, by the number the other side gave it. 0 for none.</summary>
    public int Target { get; set; }

    public JsonElement? Value { get; set; }

    public RpcError? Error { get; set; }
}

/// <summary>An exception as it crosses: which one it was, what it said, and what the other side needs to make it again.</summary>
public sealed class RpcError
{
    public string Type { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public JsonElement? Data { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(RpcHeader))]
internal sealed partial class RpcJsonContext : JsonSerializerContext;

/// <summary>A call as it arrived.</summary>
public sealed record RpcCall(string Method, int Target, JsonElement? Value, ReadOnlyMemory<byte> Payload)
{
    public T Read<T>(JsonTypeInfo<T> type) =>
        Value is JsonElement value && value.Deserialize(type) is T read ? read : throw new InvalidDataException($"{Method} came without what it needs.");
}

/// <summary>An answer: a value, bytes, both or neither.</summary>
public readonly record struct RpcReply(JsonElement? Value = null, ReadOnlyMemory<byte> Payload = default)
{
    public static RpcReply Of<T>(T value, JsonTypeInfo<T> type) => new(JsonSerializer.SerializeToElement(value, type));

    public T Read<T>(JsonTypeInfo<T> type) =>
        Value is JsonElement value && value.Deserialize(type) is T read ? read : throw new InvalidDataException("The answer came without its value.");
}

/// <summary>
/// Calls in both directions over one WebSocket. Each message is the length of its header, the header as JSON, and
/// then bytes that are passed as they are, which is how what a terminal prints crosses without being encoded.
/// </summary>
/// <remarks>
/// Incoming calls are handed to the handler one after another in the order they came, and the handler is not waited
/// for. So a handler that must keep an order, as for what is typed into a terminal, has to take its place in a queue
/// before it first waits.
/// </remarks>
public sealed class RpcChannel : IAsyncDisposable
{
    /// <summary>The largest message taken. A file is sent in pieces much smaller than this.</summary>
    public const int LargestMessage = 16 * 1024 * 1024;

    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RpcReply>> _waiting = new();
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _running = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Func<RpcCall, CancellationToken, Task<RpcReply>> _handle;
    private int _last;
    private int _disposed;

    public RpcChannel(WebSocket socket, Func<RpcCall, CancellationToken, Task<RpcReply>> handle) => (_socket, _handle) = (socket, handle);

    /// <summary>Cancelled once the connection is over.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Calls the other side and waits for its answer. Giving up tells the other side to give up too.</summary>
    public async Task<RpcReply> CallAsync(string method, int target, JsonElement? value, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        int id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<RpcReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = answer;
        try
        {
            if (_closed.IsCancellationRequested) throw Lost();
            await SendAsync(new RpcHeader { Id = id, Method = method, Target = target, Value = value }, payload).ConfigureAwait(false);
            await using (cancellation.Register(() =>
            {
                if (answer.TrySetCanceled(cancellation)) _ = TrySendAsync(new RpcHeader { Kind = RpcHeader.Cancel, Id = id });
            }))
            {
                return await answer.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    /// <summary>Says something to the other side without waiting to hear back. Lost if the connection is.</summary>
    public Task NotifyAsync(string method, int target, JsonElement? value = null, ReadOnlyMemory<byte> payload = default) =>
        TrySendAsync(new RpcHeader { Method = method, Target = target, Value = value }, payload);

    /// <summary>Reads what comes until the connection is over. Every call still waiting then fails.</summary>
    public async Task RunAsync(CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closed.Token);
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                ValueWebSocketReceiveResult got = await _socket.ReceiveAsync(buffer.AsMemory(), stop.Token).ConfigureAwait(false);
                if (got.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + got.Count > LargestMessage) throw new InvalidDataException("A message was too large.");
                message.Write(buffer, 0, got.Count);
                if (!got.EndOfMessage) continue;

                Take(message.ToArray());
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidDataException)
        {
            // The other end went away or spoke nonsense. Either way the connection is over.
        }
        finally
        {
            Close();
        }
    }

    private void Take(byte[] message)
    {
        if (message.Length < 4) throw new InvalidDataException("A message was cut short.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(message);
        if (length <= 0 || length > message.Length - 4) throw new InvalidDataException("A message was cut short.");

        RpcHeader header = JsonSerializer.Deserialize(message.AsSpan(4, length), RpcJsonContext.Default.RpcHeader) ?? throw new InvalidDataException("A message had no header.");
        ReadOnlyMemory<byte> payload = message.AsMemory(4 + length);
        switch (header.Kind)
        {
            case RpcHeader.Result:
                if (!_waiting.TryGetValue(header.Id, out TaskCompletionSource<RpcReply>? answer)) return;
                if (header.Error is { } error) answer.TrySetException(RpcErrors.Read(error));
                else answer.TrySetResult(new RpcReply(header.Value, payload));
                return;

            case RpcHeader.Cancel:
                if (_running.TryGetValue(header.Id, out CancellationTokenSource? running)) Stop(running);
                return;

            case RpcHeader.Call when header.Method is { Length: > 0 } method:
                _ = AnswerAsync(header.Id, new RpcCall(method, header.Target, header.Value, payload));
                return;
        }
    }

    private async Task AnswerAsync(int id, RpcCall call)
    {
        CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        if (id != 0) _running[id] = stop;
        var header = new RpcHeader { Kind = RpcHeader.Result, Id = id };
        RpcReply reply = default;
        try
        {
            reply = await _handle(call, stop.Token).ConfigureAwait(false);
            header.Value = reply.Value;
        }
        catch (Exception ex)
        {
            // Whatever went wrong is the caller's to hear: it is waiting, and would otherwise wait for good.
            header.Error = RpcErrors.Write(ex);
        }
        finally
        {
            if (id != 0) _running.TryRemove(id, out _);
            stop.Dispose();
        }

        if (id != 0) await TrySendAsync(header, reply.Payload).ConfigureAwait(false);
    }

    private static void Stop(CancellationTokenSource running)
    {
        try
        {
            running.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It has just finished.
        }
    }

    private async Task TrySendAsync(RpcHeader header, ReadOnlyMemory<byte> payload = default)
    {
        try
        {
            await SendAsync(header, payload).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Nobody is there to hear it.
        }
    }

    private async Task SendAsync(RpcHeader header, ReadOnlyMemory<byte> payload)
    {
        byte[] head = JsonSerializer.SerializeToUtf8Bytes(header, RpcJsonContext.Default.RpcHeader);
        var message = new byte[4 + head.Length + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, head.Length);
        head.CopyTo(message, 4);
        payload.Span.CopyTo(message.AsSpan(4 + head.Length));

        await _sending.WaitAsync(_closed.Token).ConfigureAwait(false);
        try
        {
            // Never cancelled part way: half a message would leave the other side reading the next one as its end.
            await _socket.SendAsync(message.AsMemory(), WebSocketMessageType.Binary, true, _closed.Token).ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    private static IOException Lost() => new("The connection to Elio was lost.");

    private void Close()
    {
        if (_closed.IsCancellationRequested) return;

        _closed.Cancel();
        foreach (TaskCompletionSource<RpcReply> answer in _waiting.Values) answer.TrySetException(Lost());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, patience.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }

        Close();
        _socket.Dispose();
    }
}
