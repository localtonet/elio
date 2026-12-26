using System.Net.Security;
using System.Net.Sockets;
using Elio.Core;

namespace Elio.Connections;

/// <summary>The connection that one file or one list goes over. Its end is the end of the file.</summary>
internal sealed class FtpData : IDisposable
{
    private readonly Socket _socket;
    private readonly TimeSpan _patience;
    private readonly CancellationToken _cancellation;

    // Runs only while something is being waited for. What holds a transfer back on this side, such as a speed limit, is
    // not the server's fault.
    private readonly CancellationTokenSource _limit;

    /// <param name="cancellation">Ends whatever is under way over it.</param>
    public FtpData(Socket socket, TimeSpan patience, CancellationToken cancellation)
    {
        _socket = socket;
        _patience = patience;
        _cancellation = cancellation;
        _limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Stream = new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>What to read from and write to. It is replaced once by the one that encrypts, before anything has gone through.</summary>
    public Stream Stream { get; set; }

    /// <returns>How much came. 0 is the end.</returns>
    /// <exception cref="FtpDataBrokenException">The connection broke.</exception>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer)
    {
        try
        {
            _limit.CancelAfter(_patience);
            int read = await Stream.ReadAsync(buffer, _limit.Token).ConfigureAwait(false);
            _limit.CancelAfter(Timeout.InfiniteTimeSpan);
            return read;
        }
        catch (Exception ex) when (Judge(ex) is { } judged)
        {
            throw judged;
        }
    }

    /// <exception cref="FtpDataBrokenException">The connection broke.</exception>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
    {
        try
        {
            _limit.CancelAfter(_patience);
            await Stream.WriteAsync(data, _limit.Token).ConfigureAwait(false);
            _limit.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (Judge(ex) is { } judged)
        {
            throw judged;
        }
    }

    /// <summary>
    /// Hangs up after everything has come. Many servers wait for that before they say that a file is through, so whoever
    /// waited for their word first would wait for as long as both have patience.
    /// </summary>
    public async Task EndReceivingAsync()
    {
        try
        {
            _limit.CancelAfter(_patience);
            await SayGoodbyeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Others have hung up themselves by now. Whether everything went through, the server says in either case.
        }

        Stream.Dispose();
    }

    /// <summary>Says that nothing more will come. The connection stays until the server has said that it has everything.</summary>
    public async Task EndSendingAsync()
    {
        try
        {
            _limit.CancelAfter(_patience);
            await SayGoodbyeAsync().ConfigureAwait(false);
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (Judge(ex) is { } judged)
        {
            throw judged;
        }

        // With TLS the server has sent something as well, which is unread until now. A connection that is closed over
        // unread data is torn down instead, and with it goes the end of the file that is still on its way.
        _ = DrainAsync();
    }

    private Task SayGoodbyeAsync() => Stream switch
    {
        SslStream secure => secure.ShutdownAsync().WaitAsync(_limit.Token),
        ResumingTlsStream secure => secure.ShutdownAsync(_limit.Token),
        _ => Task.CompletedTask,
    };

    private async Task DrainAsync()
    {
        try
        {
            byte[] nothing = new byte[1024];
            while (await Stream.ReadAsync(nothing, _limit.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException or InvalidOperationException)
        {
            // The server is done with it, or this side has closed it.
        }
    }

    private Exception? Judge(Exception ex) => ex switch
    {
        OperationCanceledException when _cancellation.IsCancellationRequested => new OperationCanceledException(_cancellation),
        OperationCanceledException => new FtpLostException(L.T("The server stopped answering."), ex),
        IOException or SocketException or ObjectDisposedException => new FtpDataBrokenException(ex),
        _ => null,
    };

    public void Dispose()
    {
        Stream.Dispose();
        _socket.Dispose();
        _limit.Dispose();
    }
}
