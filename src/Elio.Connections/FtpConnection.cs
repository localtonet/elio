using Elio.Core;

namespace Elio.Connections;

/// <summary>The files of an FTP server.</summary>
public sealed partial class FtpConnection : FileConnection
{
    private readonly FtpLogins _logins;
    private readonly CancellationTokenRegistration _told;
    private int _disposed;

    private FtpConnection(FtpLogins logins)
    {
        _logins = logins;
        _told = logins.Lost.Register(Lose);
    }

    /// <summary>The certificate the server showed, or null if what goes to it and comes from it is not encrypted.</summary>
    public HostKeyInfo? Certificate => _logins.Certificate;

    public override string HomeDirectory => _logins.Facts.Home;

    internal override int ParallelFiles => FtpLogins.ForFiles;

    // The logins know first that the server is gone. This is told a moment later, and whoever has just got the error asks before that.
    public override bool IsConnected => Volatile.Read(ref _disposed) == 0 && !Lost.IsCancellationRequested && !_logins.Lost.IsCancellationRequested;

    /// <summary>Logs in and finds out what the server can do.</summary>
    /// <exception cref="HostKeyRejectedException">Nobody vouches for the server's certificate. Nothing secret was sent.</exception>
    /// <exception cref="FtpUnencryptedException">The server offers no encryption. Nothing secret was sent.</exception>
    /// <exception cref="LoginRefusedException">The server does not take the user or the password.</exception>
    public static async Task<FtpConnection> ConnectAsync(FtpTarget target, CancellationToken cancellation) =>
        new(await FtpLogins.OpenAsync(target, cancellation).ConfigureAwait(false));

    /// <summary>Another connection over the same logins, for something else to be done at the same time. Both have to be disposed of.</summary>
    /// <returns>Null if the logins are gone.</returns>
    public FtpConnection? Again() => _logins.Join() ? new FtpConnection(_logins) : null;

    /// <summary>Does something over a login that has nothing else to do.</summary>
    private async Task<T> RunAsync<T>(Func<FtpLine, CancellationToken, Task<T>> work, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        try
        {
            while (true)
            {
                FtpLine line = await _logins.TakeAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    return await work(line, linked.Token).ConfigureAwait(false);
                }
                catch (FtpUnresumedException)
                {
                    // The server has turned the file away before anything of it went through, so all of it can be done again.
                    _logins.TryAnotherWay(line.Way);
                }
                finally
                {
                    _logins.GiveBack(line);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            // Something else noticed that the server is gone.
            throw new FtpLostException(L.T("The other side closed the connection."));
        }
    }

    private Task RunAsync(Func<FtpLine, CancellationToken, Task> work, CancellationToken cancellation) =>
        RunAsync(async (line, token) =>
        {
            await work(line, token).ConfigureAwait(false);
            return true;
        }, cancellation);

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // What is under way ends with this.
        _told.Dispose();
        Lose();
        _logins.Leave();
    }

    public override Task<List<RemoteEntry>> ListAsync(string path, CancellationToken cancellation) =>
        RunAsync((line, token) => ListAsync(line, path, token), cancellation);

    public override async Task<(long Size, DateTime ModifiedUtc, bool IsDirectory)?> StatAsync(string path, CancellationToken cancellation) =>
        await RunAsync((line, token) => LookAsync(line, path, token), cancellation).ConfigureAwait(false) is { } entry ? (entry.Size, entry.ModifiedUtc, entry.IsDirectory) : null;

    public override Task CreateDirectoryAsync(string path, CancellationToken cancellation) =>
        RunAsync((line, token) => line.DoAsync("MKD " + path, token), cancellation);

    public override Task CreateFileAsync(string path, CancellationToken cancellation) => RunAsync(async (line, token) =>
    {
        // A server that is told to keep something under this name does so, whatever has it now.
        if (await LookAsync(line, path, token).ConfigureAwait(false) is not null) throw new IOException(L.T("A file or folder with that name already exists."));
        await line.TransferAsync("STOR " + path, from: 0, sends: true, static _ => Task.CompletedTask, token).ConfigureAwait(false);
    }, cancellation);

    public override Task RenameAsync(RemoteEntry entry, string to, CancellationToken cancellation) => RunAsync(async (line, token) =>
    {
        if (await IsTakenAsync(line, entry.FullPath, to, token).ConfigureAwait(false)) throw new IOException(L.T("A file or folder with that name already exists."));
        await RenameAsync(line, entry.FullPath, to, token).ConfigureAwait(false);
    }, cancellation);

    // Many servers put what is renamed in the place of what is there without a word.
    private async Task<bool> IsTakenAsync(FtpLine line, string from, string to, CancellationToken cancellation)
    {
        if (await LookAsync(line, to, cancellation).ConfigureAwait(false) is null) return false;

        // Where capitals make no difference, the new name finds the old one. Only the list tells the two apart.
        return !from.Equals(to, StringComparison.OrdinalIgnoreCase)
            || (await ListAsync(line, RemotePath.Parent(to), cancellation).ConfigureAwait(false)).Any(e => e.Name == RemotePath.NameOf(to));
    }

    private static async Task RenameAsync(FtpLine line, string from, string to, CancellationToken cancellation)
    {
        FtpReply reply = await line.AskAsync("RNFR " + from, cancellation).ConfigureAwait(false);
        if (!reply.WantsMore) throw reply.Refusal();
        await line.DoAsync("RNTO " + to, cancellation).ConfigureAwait(false);
    }

    public override Task ChangeModeAsync(RemoteEntry entry, int mode, CancellationToken cancellation) => RunAsync((line, token) =>
    {
        // What a folder has besides is not asked about, and would be gone if it were not said again.
        int special = entry.IsDirectory && !entry.IsSymbolicLink ? entry.Special & 0b110 : 0;
        return line.DoAsync($"SITE CHMOD {ModeOf(mode | (special << 9))} {entry.FullPath}", token);
    }, cancellation);

    private protected override Task RemoveAsync(RemoteEntry entry, CancellationToken cancellation) =>
        RunAsync((line, token) => line.DoAsync((entry.IsDirectory && !entry.IsSymbolicLink ? "RMD " : "DELE ") + entry.FullPath, token), cancellation);

    internal override Task DeleteFileAsync(string path, CancellationToken cancellation) => RunAsync((line, token) => line.DoAsync("DELE " + path, token), cancellation);

    internal override async Task DeletePartAsync(string part, CancellationToken cancellation)
    {
        try
        {
            await DeleteFileAsync(part, cancellation).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // It stays, and is looked at before anything is made of it.
        }
    }
}
