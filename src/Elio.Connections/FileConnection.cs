using Elio.Core;
using Renci.SshNet.Sftp;

namespace Elio.Connections;

/// <summary>A file or folder on the server.</summary>
/// <param name="ModifiedUtc">When it was last changed, or <see cref="DateTime.MinValue"/> where the server does not say.</param>
/// <param name="Permissions">Who may read, write and run it, as in rwxr-xr-x. Empty where the server does not say.</param>
public sealed record RemoteEntry(string Name, string FullPath, long Size, DateTime ModifiedUtc, bool IsDirectory, bool IsSymbolicLink, string Permissions)
{
    // The client resolves links in every path it is given, so deleting or renaming a link by name would act on
    // whatever it points at. The object from the listing still refers to the link itself.
    internal ISftpFile? Source { get; init; }

    /// <summary>
    /// How far off <see cref="ModifiedUtc"/> may be. Many FTP servers tell only the minute, and only the day of what is
    /// older than half a year.
    /// </summary>
    public TimeSpan TimeOff { get; init; }

    // What stands before the nine permissions, over FTP: 4 set-user, 2 set-group, 1 the sticky bit.
    internal int Special { get; init; }
}

/// <summary>Paths on the server, which always use forward slashes whatever this machine does.</summary>
public static class RemotePath
{
    public static string Combine(string folder, string name) => folder.EndsWith('/') ? folder + name : $"{folder}/{name}";

    public static string Parent(string path)
    {
        string trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        int slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    public static string NameOf(string path) => path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];
}

/// <summary>
/// A connection used only for files, over SFTP or FTP. It is never shared with a shell, so a large transfer cannot
/// make typing lag or take a terminal down with it.
/// </summary>
public abstract class FileConnection : IDisposable
{
    private readonly CancellationTokenSource _lost = new();

    private protected FileConnection()
    {
    }

    /// <summary>Signalled when the connection breaks.</summary>
    public CancellationToken Lost => _lost.Token;

    public abstract bool IsConnected { get; }

    /// <summary>The folder the server starts a session in.</summary>
    public abstract string HomeDirectory { get; }

    /// <summary>How many files may be on their way over it at once.</summary>
    internal abstract int ParallelFiles { get; }

    // Answers stop arriving when the link dies, so anything waiting for one has to be told. Cancelling
    // asynchronously keeps those continuations off the thread that delivers messages.
    private protected void Lose() => _ = _lost.CancelAsync();

    /// <summary>Gives up on a connection that stopped responding, releasing everything waiting on it.</summary>
    internal void Abandon()
    {
        Lose();
        _ = Task.Run(Dispose);
    }

    /// <summary>The contents of a folder, without "." and "..".</summary>
    public abstract Task<List<RemoteEntry>> ListAsync(string path, CancellationToken cancellation);

    /// <summary>Size and time of a path, or null if nothing is there.</summary>
    public abstract Task<(long Size, DateTime ModifiedUtc, bool IsDirectory)?> StatAsync(string path, CancellationToken cancellation);

    public abstract Task CreateDirectoryAsync(string path, CancellationToken cancellation);

    /// <summary>Creates an empty file. Fails if something with that name is already there.</summary>
    public abstract Task CreateFileAsync(string path, CancellationToken cancellation);

    /// <summary>Renames or moves, refusing to replace something already there.</summary>
    public abstract Task RenameAsync(RemoteEntry entry, string to, CancellationToken cancellation);

    /// <summary>Moves something into another folder of the same server, refusing to replace what is there.</summary>
    public Task MoveAsync(RemoteEntry entry, string to, CancellationToken cancellation) => RenameAsync(entry, to, cancellation);

    /// <summary>
    /// Sets permissions to nine bits, such as 0b110_100_100 for 644. Something from a listing is changed in one request, by
    /// the name it was listed under, and a folder keeps its set-user and set-group bits as <c>chmod</c> leaves them. A link,
    /// or an entry that was not listed, is changed by its path, which the server follows: what a link points at changes.
    /// </summary>
    public abstract Task ChangeModeAsync(RemoteEntry entry, int mode, CancellationToken cancellation);

    /// <summary>Deletes a file or link, or a folder with everything inside it.</summary>
    public async Task DeleteAsync(RemoteEntry entry, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);

        // A link is removed as a link. What it points at is left alone, and a folder's contents are not walked.
        if (entry.IsDirectory && !entry.IsSymbolicLink)
        {
            foreach (RemoteEntry child in await ListAsync(entry.FullPath, linked.Token).ConfigureAwait(false))
                await DeleteAsync(child, linked.Token).ConfigureAwait(false);
        }

        await RemoveAsync(entry, linked.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a file, or a folder with everything in it, to another place on this server. A link is left out: one that
    /// points at a folder could lead back into the folder being copied.
    /// </summary>
    /// <returns>How many links were left out.</returns>
    public async Task<int> CopyAsync(RemoteEntry entry, string to, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lost);
        if (entry.IsSymbolicLink) return 1;

        if (!entry.IsDirectory)
        {
            await CopyFileAsync(entry.FullPath, to, linked.Token).ConfigureAwait(false);
            return 0;
        }

        // Copying a folder into itself would never end: what is made inside it is found by the next listing.
        if (to == entry.FullPath || to.StartsWith(entry.FullPath.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new IOException(L.T("A folder cannot be copied into itself."));

        await CreateDirectoryAsync(to, linked.Token).ConfigureAwait(false);
        int skipped = 0;
        foreach (RemoteEntry child in await ListAsync(entry.FullPath, linked.Token).ConfigureAwait(false))
            skipped += await CopyAsync(child, RemotePath.Combine(to, child.Name), linked.Token).ConfigureAwait(false);

        return skipped;
    }

    /// <summary>The first bytes of a file, or all of it if it is shorter.</summary>
    public abstract Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation);

    /// <summary>Replaces a file with these bytes, only once all of them have arrived, keeping its permissions.</summary>
    public abstract Task WriteAsync(string path, byte[] data, CancellationToken cancellation);

    /// <summary>Copies one file here, for short jobs that don't belong in the transfer queue.</summary>
    public Task DownloadFileAsync(string remotePath, string localPath, DateTime modifiedUtc, CancellationToken cancellation) =>
        DownloadAsync(remotePath, localPath, modifiedUtc, static _ => { }, static _ => { }, cancellation);

    /// <summary>Copies one file to the server, replacing what is there only once the whole file has arrived.</summary>
    public async Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellation)
    {
        await using var source = new LocalFile(localPath);
        await ReceiveAsync(source, remotePath, static _ => { }, static _ => { }, cancellation).ConfigureAwait(false);
    }

    /// <summary>Opens a file to be copied to another server.</summary>
    internal abstract Task<CopySource> OpenAsync(string path, CancellationToken cancellation);

    /// <summary>
    /// Writes a file to the server, from wherever it comes, picking up from what an earlier attempt left behind. It gets
    /// its own name only at the end, so that a failure never damages what was there.
    /// </summary>
    /// <param name="limits">The speed limits to go by, or null for none.</param>
    /// <param name="part">The temporary name, where the usual one is not free.</param>
    internal abstract Task ReceiveAsync(CopySource source, string remotePath, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null);

    /// <summary>Saves a file here, in the same way.</summary>
    internal abstract Task DownloadAsync(string remotePath, string localPath, DateTime modifiedUtc, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null);

    /// <summary>Removes the file at a path. A link there is followed or not, as the server has it.</summary>
    internal abstract Task DeleteFileAsync(string path, CancellationToken cancellation);

    /// <summary>Removes the temporary file of a transfer the user cancelled. One that stays behind does no harm: the next attempt looks at it before using it.</summary>
    internal abstract Task DeletePartAsync(string part, CancellationToken cancellation);

    /// <summary>Copies a file to another place on this server.</summary>
    private protected abstract Task CopyFileAsync(string from, string to, CancellationToken cancellation);

    /// <summary>Removes a file, a link, or a folder with nothing in it.</summary>
    private protected abstract Task RemoveAsync(RemoteEntry entry, CancellationToken cancellation);

    public abstract void Dispose();
}
