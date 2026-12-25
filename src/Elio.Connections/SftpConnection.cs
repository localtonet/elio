using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Elio.Connections;

/// <summary>The login went through, but the server offers no SFTP: its files can only be reached another way.</summary>
public sealed class SftpMissingException(Exception inner) : IOException(L.T("This server does not offer SFTP."), inner);

/// <summary>The files of an SSH server, over SFTP.</summary>
public sealed class SftpConnection : FileConnection
{
    private const int ParallelLinkLookups = 16;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(60);

    private readonly SshChain _chain;
    private int _disposed;

    private SftpConnection(SshChain chain)
    {
        _chain = chain;
        chain.Files.OperationTimeout = OperationTimeout;
        chain.Files.ErrorOccurred += (_, _) => Lose();
    }

    internal SftpClient Client => _chain.Files;

    internal override int ParallelFiles => 4;

    public override bool IsConnected
    {
        get
        {
            try
            {
                return !Lost.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 && Client.IsConnected;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public override string HomeDirectory => Client.WorkingDirectory;

    /// <summary>Opens a file connection at the end of a path whose earlier servers are jump hosts.</summary>
    /// <exception cref="SftpMissingException">The server took the login and has no SFTP to offer.</exception>
    public static async Task<SftpConnection> ConnectAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation)
    {
        try
        {
            return new(await SshChain.OpenForFilesAsync(path, policy, cancellation).ConfigureAwait(false));
        }
        catch (SshException ex) when (IsSftpMissing(ex))
        {
            throw new SftpMissingException(ex);
        }
    }

    // Once the login is through, starting SFTP is all that is left, and it fails in one of two ways on a server without it:
    // the request is refused, or it is taken and the program meant to serve it is not there, so the channel closes before
    // it said a word. The SSH library has no type for either. What else can go wrong by then comes as a type of its own,
    // or, for a connection that broke at that very moment, with other words.
    private static bool IsSftpMissing(SshException ex) =>
        ex.GetType() == typeof(SshException) && ex.Message is "Subsystem 'sftp' could not be executed." or "Channel was closed.";

    public override async Task<List<RemoteEntry>> ListAsync(string path, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        var entries = new List<ISftpFile>();
        await foreach (ISftpFile file in Client.ListDirectoryAsync(path, linked.Token).ConfigureAwait(false))
            if (file.Name is not ("." or "..")) entries.Add(file);

        // A listing describes a link, not what it points at, and a link to a folder has to behave like a folder.
        var linkTargets = new Dictionary<string, SftpFileAttributes>();
        await Parallel.ForEachAsync(
            entries.Where(e => e.IsSymbolicLink),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelLinkLookups, CancellationToken = linked.Token },
            async (link, token) =>
            {
                try
                {
                    SftpFileAttributes target = await Client.GetAttributesAsync(link.FullName, token).ConfigureAwait(false);
                    lock (linkTargets) linkTargets[link.FullName] = target;
                }
                catch (SshException)
                {
                    // A link to nothing stays listed as a plain entry.
                }
            }).ConfigureAwait(false);

        return entries.Select(e => Describe(e, path, linkTargets.GetValueOrDefault(e.FullName))).ToList();
    }

    private static RemoteEntry Describe(ISftpFile file, string folder, SftpFileAttributes? linkTarget) => new(
        file.Name,
        RemotePath.Combine(folder, file.Name),
        linkTarget?.Size ?? file.Length,
        linkTarget?.LastWriteTimeUtc ?? file.LastWriteTimeUtc,
        file.IsDirectory || linkTarget?.IsDirectory == true,
        file.IsSymbolicLink,
        PermissionText(file))
    {
        Source = file,
    };

    private static string PermissionText(ISftpFile f) => string.Concat(
        f.OwnerCanRead ? 'r' : '-', f.OwnerCanWrite ? 'w' : '-', f.OwnerCanExecute ? 'x' : '-',
        f.GroupCanRead ? 'r' : '-', f.GroupCanWrite ? 'w' : '-', f.GroupCanExecute ? 'x' : '-',
        f.OthersCanRead ? 'r' : '-', f.OthersCanWrite ? 'w' : '-', f.OthersCanExecute ? 'x' : '-');

    public override async Task<(long Size, DateTime ModifiedUtc, bool IsDirectory)?> StatAsync(string path, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        try
        {
            SftpFileAttributes a = await Client.GetAttributesAsync(path, linked.Token).ConfigureAwait(false);
            return (a.Size, a.LastWriteTimeUtc, a.IsDirectory);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public override async Task CreateDirectoryAsync(string path, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        await Client.CreateDirectoryAsync(path, linked.Token).ConfigureAwait(false);
    }

    public override Task RenameAsync(RemoteEntry entry, string to, CancellationToken cancellation) =>
        Task.Run(() => entry.Source!.MoveTo(to), cancellation);

    public override async Task ChangeModeAsync(RemoteEntry entry, int mode, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        if (entry.Source is not ISftpFile file || entry.IsSymbolicLink)
        {
            await Task.Run(() => Client.ChangePermissions(entry.FullPath, DigitsOf(mode, 0)), linked.Token).ConfigureAwait(false);
            return;
        }

        // The bits above the nine, as the number's first digit: 4 set-user and 2 set-group are kept, 1 the sticky bit goes.
        int special = entry.IsDirectory ? (file.Attributes.IsUIDBitSet ? 4 : 0) + (file.Attributes.IsGroupIDBitSet ? 2 : 0) : 0;
        await Task.Run(() => file.SetPermissions(DigitsOf(mode, special)), linked.Token).ConfigureAwait(false);
    }

    // The client takes permissions as a number whose decimal digits are the octal ones: 0b110_100_100 is 644.
    private static short DigitsOf(int mode, int special) =>
        (short)((special * 1000) + (((mode >> 6) & 7) * 100) + (((mode >> 3) & 7) * 10) + (mode & 7));

    private protected override Task RemoveAsync(RemoteEntry entry, CancellationToken cancellation) => entry.Source!.DeleteAsync(cancellation);

    internal override Task DeleteFileAsync(string path, CancellationToken cancellation) => Client.DeleteFileAsync(path, cancellation);

    internal override Task DeletePartAsync(string part, CancellationToken cancellation) => SftpCopy.DeleteRemotePartAsync(Client, part, cancellation);

    public override async Task CreateFileAsync(string path, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        await using SftpFileStream created = await Client.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, linked.Token).ConfigureAwait(false);
    }

    public override async Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        return await SftpCopy.ReadBytesAsync(Client, path, limit, linked.Token).ConfigureAwait(false);
    }

    public override async Task WriteAsync(string path, byte[] data, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        await SftpCopy.WriteBytesAsync(Client, path, data, linked.Token).ConfigureAwait(false);
    }

    // Through this connection, since SFTP has no way to have the server do it.
    private protected override Task CopyFileAsync(string from, string to, CancellationToken cancellation) =>
        SftpCopy.CopyAsync(Client, Client, from, to, static _ => { }, static _ => { }, cancellation);

    internal override Task<CopySource> OpenAsync(string path, CancellationToken cancellation) => SftpCopy.OpenAsync(Client, path, cancellation);

    internal override Task ReceiveAsync(CopySource source, string remotePath, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null) =>
        SftpCopy.ReceiveAsync(Client, source, remotePath, setPosition, add, cancellation, limits, part);

    internal override Task DownloadAsync(string remotePath, string localPath, DateTime modifiedUtc, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null) =>
        SftpCopy.DownloadAsync(Client, remotePath, localPath, modifiedUtc, setPosition, add, cancellation, limits, part);

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _chain.Dispose();
    }
}
