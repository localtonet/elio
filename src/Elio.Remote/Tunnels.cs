using System.Collections.Concurrent;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

// Where a forward of the program listens, or why its connection broke.
internal sealed class TunnelDto
{
    public int Handle { get; set; }
    public PortForward? Forward { get; set; }
    public string? Address { get; set; }
    public int Port { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// A connection for port forwards as the browser holds it. The forwards themselves run in the program, and listen on
/// the computer it runs on; they end with the page that asked for them.
/// </summary>
internal sealed class RemoteTunnelConnection : ITunnelConnection
{
    private readonly ConcurrentDictionary<int, RemoteTunnelConnection> _open;
    private readonly RpcChannel _channel;
    private readonly int _handle;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenRegistration _closed;

    public RemoteTunnelConnection(ConcurrentDictionary<int, RemoteTunnelConnection> open, RpcChannel channel, int handle)
    {
        (_open, _channel, _handle) = (open, channel, handle);
        open[handle] = this;

        // Without the program there are no tunnels, so a lost connection to it is a lost tunnel.
        _closed = channel.Closed.Register(() => Lose(null));
    }

    public CancellationToken Lost => _lost.Token;

    public string? LostReason { get; private set; }

    public void Lose(string? reason)
    {
        LostReason ??= reason;
        _ = _lost.CancelAsync();
    }

    public async Task<TunnelListener> StartAsync(PortForward forward)
    {
        TunnelDto started = (await CallAsync(Ask.TunnelStart, forward).ConfigureAwait(false)).Read(RemoteJsonContext.Default.TunnelDto);
        return new TunnelListener(started.Address, started.Port);
    }

    public async Task StopAsync(PortForward forward)
    {
        try
        {
            await CallAsync(Ask.TunnelStop, forward).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException or RemoteFailureException)
        {
            // Stopping does not throw. A forward of a connection that is gone has stopped with it.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closed.Dispose();
        if (!_open.TryRemove(new(_handle, this))) return;

        try
        {
            // Answered only once the ports are free again, which whoever closes a tunnel waits for.
            await _channel.CallAsync(Ask.TunnelClose, _handle, null, default, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException or RemoteFailureException)
        {
            // Without a connection the program has closed it already.
        }
    }

    private Task<RpcReply> CallAsync(string method, PortForward forward) =>
        _channel.CallAsync(method, _handle, RpcReply.Of(new TunnelDto { Forward = forward }, RemoteJsonContext.Default.TunnelDto).Value, default, CancellationToken.None);
}

/// <summary>The program's side of the tunnels of one browser. They end with the connection to it.</summary>
internal sealed class SessionTunnels(RpcChannel channel) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<int, ITunnelConnection> _open = new();
    private int _last;
    private volatile bool _over;

    public async Task<RpcReply> KeepAsync(ITunnelConnection connection)
    {
        int handle = Interlocked.Increment(ref _last);
        _open[handle] = connection;

        // The browser may have gone while the connection was being made, and then nothing would ever close it.
        if (_over)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw new IOException("The connection to the browser is gone.");
        }

        connection.Lost.Register(() => _ = TellLostAsync(handle, connection.LostReason));
        return RpcReply.Of(new TunnelDto { Handle = handle }, RemoteJsonContext.Default.TunnelDto);
    }

    /// <summary>Answers a call about a tunnel that is open, or returns null for any other.</summary>
    public async Task<RpcReply?> HandleAsync(RpcCall call)
    {
        switch (call.Method)
        {
            case Ask.TunnelStart:
            {
                TunnelListener listener = await Find(call.Target).StartAsync(Forward(call)).ConfigureAwait(false);
                return RpcReply.Of(new TunnelDto { Address = listener.Address, Port = listener.Port }, RemoteJsonContext.Default.TunnelDto);
            }

            case Ask.TunnelStop:
                await Find(call.Target).StopAsync(Forward(call)).ConfigureAwait(false);
                return default(RpcReply);

            case Ask.TunnelClose:
                if (_open.TryRemove(call.Target, out ITunnelConnection? closing)) await closing.DisposeAsync().ConfigureAwait(false);
                return default(RpcReply);

            default:
                return null;
        }
    }

    private ITunnelConnection Find(int handle) => _open.TryGetValue(handle, out ITunnelConnection? connection) ? connection : throw new IOException("That tunnel is closed.");

    private static PortForward Forward(RpcCall call) => call.Read(RemoteJsonContext.Default.TunnelDto).Forward ?? throw new InvalidDataException("No forward was named.");

    private async Task TellLostAsync(int handle, string? reason)
    {
        try
        {
            await channel.NotifyAsync(Ask.TunnelLost, handle, RpcReply.Of(new TunnelDto { Reason = reason }, RemoteJsonContext.Default.TunnelDto).Value).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The tab went away. Nobody is left to tell.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _over = true;
        foreach (int handle in _open.Keys)
            if (_open.TryRemove(handle, out ITunnelConnection? connection)) await connection.DisposeAsync().ConfigureAwait(false);
    }
}
