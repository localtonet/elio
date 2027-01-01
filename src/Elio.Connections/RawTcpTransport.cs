using System.Net.Sockets;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Connections;

/// <summary>
/// One TCP port mapped by a serial server. Line settings belong to the server. Every byte, including
/// 0xff and carriage return, is data in both directions, even during a file transfer.
/// </summary>
public sealed class RawTcpTransport : ITerminalTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private volatile bool _disposed;
    private volatile bool _lost;

    private RawTcpTransport(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    /// <inheritdoc />
    public bool ConnectionLost => _lost;

    /// <inheritdoc />
    public string Description => "Raw TCP · " + L.T("unencrypted");

    public static async Task<RawTcpTransport> ConnectAsync(string host, int port, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        cancellation.ThrowIfCancellationRequested();

        var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException(L.T("{0}:{1} did not answer in {2:0} seconds.", host, port, ConnectTimeout.TotalSeconds));
            }

            client.NoDelay = true;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            return new RawTcpTransport(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            int count = await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

            // A serial server can drop an idle connection with a normal TCP close. The serial console
            // still exists, so offer the same reconnect behavior as for a broken link.
            if (count == 0 && !buffer.IsEmpty) OnDisconnect(cancellationToken);
            return count;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // A reset ends the stream just like a normal close. The browser also reads
            // ConnectionLost at the end of the stream to decide whether to reconnect.
            cancellationToken.ThrowIfCancellationRequested();
            OnDisconnect(cancellationToken);
            return 0;
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        try
        {
            await _stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            OnDisconnect(cancellationToken);
            throw new IOException(ErrorText.Of(ex), ex);
        }
    }

    private void OnDisconnect(CancellationToken cancellation)
    {
        if (_disposed || cancellation.IsCancellationRequested) return;
        _lost = true;

        // A failed write must also wake the pending read, which is how the terminal learns the session ended.
        _client.Dispose();
    }

    // No Telnet window size negotiation on this wire.
    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
