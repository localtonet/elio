namespace Elio.Connections;

/// <summary>
/// Lets different things be done with one FTP server over the same logins, such as looking around in its folders and moving
/// files. Many servers let one user in only a few times, and some only once.
/// </summary>
/// <param name="connect">Logs in, which is only done again when what there was is gone.</param>
public sealed class FtpSharing(Func<CancellationToken, Task<FtpConnection>> connect)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private FtpConnection? _last;

    /// <summary>A connection of one's own to be disposed of, over the logins there are.</summary>
    public async Task<FtpConnection> ConnectAsync(CancellationToken cancellation)
    {
        // Whoever comes second finds what the first one has opened, and nobody is asked the same question twice.
        await _one.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return _last = _last?.Again() ?? await connect(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }
}
