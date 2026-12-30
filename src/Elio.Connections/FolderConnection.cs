using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// A folder of this computer, seen as the files of a server whose root it is, so that the transfer queue can put files
/// in it. It is what a Remote Desktop session shares with the desktop for what is dropped on it.
/// </summary>
/// <remarks>Only what putting files there takes is done. Nothing outside the folder can be named.</remarks>
public sealed class FolderConnection : FileConnection
{
    private const int Piece = 256 * 1024;

    private readonly string _root;
    private int _disposed;

    public FolderConnection(string folder) => _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    public override bool IsConnected => _disposed == 0 && Directory.Exists(_root);

    public override string HomeDirectory => "/";

    internal override int ParallelFiles => 1;

    private string Here(string path)
    {
        string full = Path.GetFullPath(Path.Combine(_root, path.TrimStart('/')));
        full = Path.TrimEndingDirectorySeparator(full);

        // On Windows a colon names a stream beside a file, or a drive.
        if (full != _root && (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || (OperatingSystem.IsWindows() && full[_root.Length..].Contains(':'))))
            throw new UnauthorizedAccessException($"{path} is not in the folder that is shared.");

        // Gone with the session it was made for.
        if (!Directory.Exists(_root)) throw new IOException(L.T("Connection closed."));
        return full;
    }

    public override Task<List<RemoteEntry>> ListAsync(string path, CancellationToken cancellation)
    {
        var entries = new List<RemoteEntry>();
        foreach (FileSystemInfo entry in new DirectoryInfo(Here(path)).EnumerateFileSystemInfos())
        {
            var file = entry as FileInfo;
            entries.Add(new RemoteEntry(entry.Name, RemotePath.Combine(path, entry.Name), file?.Length ?? 0, entry.LastWriteTimeUtc, file is null, false, string.Empty));
        }

        return Task.FromResult(entries);
    }

    public override Task<(long Size, DateTime ModifiedUtc, bool IsDirectory)?> StatAsync(string path, CancellationToken cancellation)
    {
        string here = Here(path);
        (long, DateTime, bool)? found =
            File.Exists(here) ? (new FileInfo(here).Length, File.GetLastWriteTimeUtc(here), false)
            : Directory.Exists(here) ? (0, Directory.GetLastWriteTimeUtc(here), true)
            : null;
        return Task.FromResult(found);
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Here(path));
        return Task.CompletedTask;
    }

    public override Task CreateFileAsync(string path, CancellationToken cancellation)
    {
        new FileStream(Here(path), FileMode.CreateNew).Dispose();
        return Task.CompletedTask;
    }

    public override Task RenameAsync(RemoteEntry entry, string to, CancellationToken cancellation)
    {
        string from = Here(entry.FullPath);
        if (Directory.Exists(from)) Directory.Move(from, Here(to));
        else File.Move(from, Here(to));
        return Task.CompletedTask;
    }

    public override async Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation)
    {
        await using var file = new FileStream(Here(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(limit, file.Length)];
        await file.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return bytes;
    }

    internal override async Task ReceiveAsync(CopySource source, string remotePath, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null)
    {
        string target = Here(remotePath);
        string temporary = Here(part ?? remotePath + SftpCopy.PartSuffix);
        try
        {
            setPosition(0);
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[Piece];
                for (long at = 0; at < source.Size;)
                {
                    int count = (int)Math.Min(buffer.Length, source.Size - at);
                    foreach (TransferThrottle limit in limits ?? []) await limit.WaitAsync(count, cancellation).ConfigureAwait(false);
                    await source.ReadAsync(buffer.AsMemory(0, count), at, cancellation).ConfigureAwait(false);
                    await file.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                    at += count;
                    add(count);
                }
            }

            File.Move(temporary, target, overwrite: true);
            if (source.ModifiedUtc > DateTime.MinValue) File.SetLastWriteTimeUtc(target, source.ModifiedUtc);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    internal override Task DeleteFileAsync(string path, CancellationToken cancellation)
    {
        File.Delete(Here(path));
        return Task.CompletedTask;
    }

    internal override Task DeletePartAsync(string part, CancellationToken cancellation) => DeleteFileAsync(part, cancellation);

    public override Task ChangeModeAsync(RemoteEntry entry, int mode, CancellationToken cancellation) => throw NotForThis();

    internal override Task<CopySource> OpenAsync(string path, CancellationToken cancellation) => throw NotForThis();

    internal override Task DownloadAsync(string remotePath, string localPath, DateTime modifiedUtc, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null) => throw NotForThis();

    public override Task WriteAsync(string path, byte[] data, CancellationToken cancellation) => throw NotForThis();

    private protected override Task CopyFileAsync(string from, string to, CancellationToken cancellation) => throw NotForThis();

    private protected override Task RemoveAsync(RemoteEntry entry, CancellationToken cancellation) => throw NotForThis();

    private static NotSupportedException NotForThis() => new("Files are only put into this folder.");

    public override void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}
