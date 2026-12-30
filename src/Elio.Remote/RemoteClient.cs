using System.Net.WebSockets;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

/// <summary>
/// The browser's end: the one connection to the program, made again when it is lost, with the connections and the
/// data that are asked for over it.
/// </summary>
public sealed class RemoteClient : IWebData, IAsyncDisposable
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(15);

    private readonly Func<CancellationToken, Task<WebSocket>> _dial;
    private readonly CancellationTokenSource _stop = new();
    private readonly RemoteConnector _connector;
    private RpcChannel? _channel;
    private Task _keeping = Task.CompletedTask;

    /// <param name="dial">Opens a WebSocket to the program.</param>
    public RemoteClient(Func<CancellationToken, Task<WebSocket>> dial)
    {
        _dial = dial;
        _connector = new RemoteConnector(Channel);
    }

    public IConnector Connector => _connector;

    public IRdpConnector RemoteDesktop => _connector;

    /// <summary>Raised when the program says that the data changed, and after a connection that was lost is back.</summary>
    public event Action? Changed;

    /// <summary>Raised when the program will not let this browser in any more: it was logged out.</summary>
    public event Action? Refused;

    /// <summary>Connects. The connection is then kept up until this is disposed.</summary>
    public async Task StartAsync(CancellationToken cancellation)
    {
        Task running = await OpenAsync(cancellation).ConfigureAwait(false);
        _keeping = KeepAsync(running);
    }

    private RpcChannel Channel() => _channel ?? throw new IOException("There is no connection to Elio.");

    private async Task<Task> OpenAsync(CancellationToken cancellation)
    {
        WebSocket socket = await _dial(cancellation).ConfigureAwait(false);
        var channel = new RpcChannel(socket, (call, stop) =>
        {
            if (call.Method != Ask.DataChanged) return _connector.HandleAsync(call, stop);

            Changed?.Invoke();
            return Task.FromResult(default(RpcReply));
        });
        _channel = channel;
        return channel.RunAsync(_stop.Token);
    }

    private async Task KeepAsync(Task running)
    {
        while (!_stop.IsCancellationRequested)
        {
            await running.ConfigureAwait(false);
            var pause = TimeSpan.FromMilliseconds(250);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(pause, _stop.Token).ConfigureAwait(false);
                    running = await OpenAsync(_stop.Token).ConfigureAwait(false);

                    // What changed while there was no connection was not said.
                    Changed?.Invoke();
                    break;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    Refused?.Invoke();
                    return;
                }
                catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException or OperationCanceledException)
                {
                    pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LongestPause.Ticks));
                }
            }
        }
    }

    public async Task<DataDto> LoadAsync(CancellationToken cancellation)
    {
        RpcReply reply = await Channel().CallAsync(Ask.DataLoad, 0, null, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.DataDto);
    }

    public async Task<byte[]> MergeAsync(byte[] fromBrowser, CancellationToken cancellation)
    {
        RpcReply reply = await Channel().CallAsync(Ask.DataMerge, 0, null, fromBrowser, cancellation).ConfigureAwait(false);
        return reply.Payload.ToArray();
    }

    public Task SaveFileAsync(string name, byte[] content, CancellationToken cancellation) =>
        SendAsync(Ask.DataSave, new TextDto { Text = name }, content, cancellation);

    public Task SetSecretAsync(Guid id, string value, CancellationToken cancellation) =>
        SendAsync(Ask.SecretSet, new TextDto { Text = id.ToString(), Lines = [value] }, default, cancellation);

    public Task RemoveSecretAsync(Guid id, CancellationToken cancellation) =>
        SendAsync(Ask.SecretRemove, new TextDto { Text = id.ToString() }, default, cancellation);

    private async Task SendAsync(string method, TextDto about, ReadOnlyMemory<byte> payload, CancellationToken cancellation) =>
        await Channel().CallAsync(method, 0, RpcReply.Of(about, RemoteJsonContext.Default.TextDto).Value, payload, cancellation).ConfigureAwait(false);

    IDisposable IWebData.Watch(Action changed)
    {
        Changed += changed;
        return new Watching(this, changed);
    }

    private sealed class Watching(RemoteClient client, Action changed) : IDisposable
    {
        public void Dispose() => client.Changed -= changed;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_channel is { } channel) await channel.DisposeAsync().ConfigureAwait(false);
        await _keeping.ConfigureAwait(false);
    }
}
