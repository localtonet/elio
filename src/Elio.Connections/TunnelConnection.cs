using System.Net.Sockets;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>Where a forward listens once it runs.</summary>
/// <param name="Address">The address listened on, on this computer. Null for a remote forward, which listens on the server.</param>
/// <param name="Port">The port listened on: the one the system or the server chose when the forward asked for port 0.</param>
public sealed record TunnelListener(string? Address, int Port);

/// <summary>
/// A connection to a server that carries port forwards and nothing else. This is all the tunnels' manager needs of
/// one, so that a test can put a stand-in in its place.
/// </summary>
public interface ITunnelConnection : IAsyncDisposable
{
    /// <summary>Signalled when the connection breaks.</summary>
    CancellationToken Lost { get; }

    /// <summary>What broke the connection, when something said. Null when it simply ended.</summary>
    string? LostReason { get; }

    /// <summary>
    /// Starts one forward and says where it listens. Throws that forward's own failure, such as a port that is
    /// taken. When it fails because the connection broke, <see cref="Lost"/> is signalled by the time it throws.
    /// </summary>
    Task<TunnelListener> StartAsync(PortForward forward);

    /// <summary>Stops one forward and closes what it listened on. Does not throw.</summary>
    Task StopAsync(PortForward forward);
}

/// <summary>
/// A connection of its own for the port forwards of a server, logged in the way a terminal to that server is. It is
/// never shared with a shell, so the tunnels stay up whatever happens to the terminals.
/// </summary>
public sealed class SshTunnelConnection : ITunnelConnection
{
    // Nothing is read from this connection, so no read ends when the server closes it. Asking is the only way to
    // notice that it did.
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(1);

    private readonly SshChain _chain;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _closed = new();

    // SSH.NET keeps the forwards of a connection in a plain list, so starting, stopping and closing take turns.
    private readonly Lock _gate = new();
    private readonly Dictionary<ForwardKey, StartedForward> _started = [];
    private string? _lostReason;
    private bool _disposed;

    private SshTunnelConnection(SshChain chain)
    {
        _chain = chain;
        chain.Last.ErrorOccurred += OnError;
    }

    /// <inheritdoc />
    public CancellationToken Lost => _lost.Token;

    /// <inheritdoc />
    public string? LostReason => Volatile.Read(ref _lostReason);

    /// <summary>Connects to the end of a path whose earlier servers are jump hosts, without opening a shell there.</summary>
    public static async Task<SshTunnelConnection> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation)
    {
        var connection = new SshTunnelConnection(await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false));
        _ = connection.WatchAsync();
        return connection;
    }

    /// <inheritdoc />
    public Task<TunnelListener> StartAsync(PortForward forward) => Task.Run(() =>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                StartedForward started = SshPortForwards.Start(_chain.Last, forward);
                _started[ForwardKey.Of(forward)] = started;
                return new TunnelListener(started.Address?.ToString(), started.BoundPort);
            }
            catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException)
            {
                // A forward cannot start on a connection that is gone, and that is the connection's failure, not
                // the forward's. Saying so before the failure is passed on lets the caller tell the two apart.
                if (!Connected()) MarkLost(null);
                throw;
            }
        }
    });

    /// <inheritdoc />
    public Task StopAsync(PortForward forward) => Task.Run(() =>
    {
        lock (_gate)
        {
            if (!_disposed && _started.Remove(ForwardKey.Of(forward), out StartedForward? started)) SshPortForwards.Stop(_chain.Last, started.Port);
        }
    });

    /// <summary>Stops every forward and closes the connection. Waits until the ports are free again.</summary>
    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        _chain.Last.ErrorOccurred -= OnError;

        // Closing waits for the server's answer, or for the time limit when none comes any more, and that is not
        // for the caller's thread to sit through.
        await Task.Run(() =>
        {
            lock (_gate)
            {
                if (_disposed) return;

                _disposed = true;
                foreach (StartedForward started in _started.Values) SshPortForwards.Stop(_chain.Last, started.Port);
                _started.Clear();
                _chain.Dispose();
            }
        }).ConfigureAwait(false);
    }

    // Cancelling asynchronously keeps whoever waits for the loss off the thread that delivers the server's messages.
    private void OnError(object? sender, ExceptionEventArgs e) => MarkLost(ErrorText.Of(e.Exception));

    private void MarkLost(string? reason)
    {
        if (reason is not null) Interlocked.CompareExchange(ref _lostReason, reason, null);
        _ = _lost.CancelAsync();
    }

    private bool Connected()
    {
        try
        {
            return _chain.Last.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // A server that closes the connection in good order raises no error, and a tunnel has no shell whose end would
    // show it. So the connection is asked from time to time whether it is still there.
    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(WatchInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false))
            {
                if (_lost.IsCancellationRequested) return;
                if (Connected()) continue;

                MarkLost(null);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The connection was closed from this side.
        }
    }
}
