using Elio.Connections;
using Elio.Core;

namespace Elio.UI.Files;

/// <summary>How the files of a server are reached through its shell commands.</summary>
/// <param name="Connect">Connects, asks for the password sudo wants if there is one to ask for, and gives a connection that is ready.</param>
/// <param name="Note">Says whose files these are and how they are reached. It is shown for as long as the pane is.</param>
public sealed record ShellAccess(Func<CancellationToken, Task<ShellConnection>> Connect, string Note);

/// <summary>
/// Files on a server through its own shell commands, as the user who logs in or, through sudo, as another. The panel, the
/// preview and the editor use it as they use any other source. It keeps the connection it works on until it is disposed.
/// </summary>
public sealed class ShellFileSource : IFileSource, IDisposable
{
    // A server could have something to leave out in every folder it shows, and a search goes through many of them.
    private const int MostNotes = 1000;

    private readonly Func<CancellationToken, Task<ShellConnection>> _connect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, int> _leftOut = [];

    // Archives, searches and copies go by command lines that are the same however a server is reached. All that differs
    // is what runs them, so the source for SFTP is asked to do those, with this connection to run them on.
    private readonly RemoteFileSource _commands;
    private ShellConnection? _connection;
    private bool _disposed;

    public ShellFileSource(Func<CancellationToken, Task<ShellConnection>> connect)
    {
        _connect = connect;
        _commands = new RemoteFileSource(
            static _ => throw new NotSupportedException(L.T("This server cannot be given commands.")),
            (command, cancellation) => WithAsync(c => c.RunCommandAsync(command, cancellation), cancellation));
    }

    public bool IsRemote => true;

    public bool CanRunCommands => true;

    public bool CanChangeMode => true;

    private async Task<ShellConnection> GetAsync(CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is { IsConnected: true }) return _connection;

            _connection?.Dispose();
            _connection = null;
            ShellConnection made = await _connect(cancellation);

            // The pane may have been closed while a password was being asked for. Nothing would ever end this one then.
            if (_disposed)
            {
                made.Dispose();
                throw new ObjectDisposedException(nameof(ShellFileSource));
            }

            return _connection = made;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> WithAsync<T>(Func<ShellConnection, Task<T>> work, CancellationToken cancellation)
    {
        ShellConnection connection = await GetAsync(cancellation);
        try
        {
            return await work(connection);
        }
        catch (ShellFilesException ex) when (ex.Kind is ShellFailure.SudoPasswordNeeded or ShellFailure.SudoPasswordWrong)
        {
            // The password was changed on the server since it was accepted. It is asked for when connecting, so what is
            // done here next connects anew.
            connection.Dispose();
            throw;
        }
    }

    private Task WithAsync(Func<ShellConnection, Task> work, CancellationToken cancellation) =>
        WithAsync(async c =>
        {
            await work(c);
            return true;
        }, cancellation);

    public Task<string> GetStartPathAsync(CancellationToken cancellation) =>
        WithAsync(async c => (await c.OpenAsync(cancellation)).StartPath, cancellation);

    public async Task<List<FileRow>> ListAsync(string path, CancellationToken cancellation)
    {
        ShellListing listing = await WithAsync(c => c.ListAsync(path, cancellation), cancellation);
        lock (_leftOut)
        {
            _leftOut.Remove(path);
            if (listing.NotShown > 0 && _leftOut.Count < MostNotes) _leftOut[path] = listing.NotShown;
        }

        return listing.Entries.Select(RemoteFileSource.RowOf).ToList();
    }

    public string? NoteOn(string path)
    {
        lock (_leftOut) return _leftOut.TryGetValue(path, out int count) ? ShellListing.LeftOutText(count) : null;
    }

    public string? Parent(string path) => _commands.Parent(path);

    public string Combine(string folder, string name) => _commands.Combine(folder, name);

    public Task CreateFolderAsync(string path, CancellationToken cancellation) => WithAsync(c => c.CreateDirectoryAsync(path, cancellation), cancellation);

    public Task CreateFileAsync(string path, CancellationToken cancellation) => WithAsync(c => c.CreateFileAsync(path, cancellation), cancellation);

    public Task RenameAsync(FileRow row, string newName, CancellationToken cancellation) =>
        MoveAsync(row, RemotePath.Combine(RemotePath.Parent(row.Path), newName), cancellation);

    public Task MoveAsync(FileRow row, string targetPath, CancellationToken cancellation) => WithAsync(c => c.MoveAsync(row.Path, targetPath, cancellation), cancellation);

    // A link to a folder goes as a link, without touching what it points at.
    public Task DeleteAsync(FileRow row, CancellationToken cancellation) => WithAsync(c => c.DeleteAsync(row.Path, row.IsDirectory && !row.IsLink, cancellation), cancellation);

    public async Task<int> CopyAsync(FileRow row, string targetPath, CancellationToken cancellation)
    {
        if (row.IsLink) return 1;

        // The command would put the copy inside a folder of that name, or over a file of it, and the list the name was
        // chosen from may be an old one.
        if (await StatAsync(targetPath, cancellation) is not null) throw new IOException(L.T("A file or folder with that name already exists."));
        return await _commands.CopyAsync(row, targetPath, cancellation);
    }

    public Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation) => WithAsync(c => c.ReadAsync(path, limit, cancellation), cancellation);

    public Task WriteAsync(string path, byte[] data, CancellationToken cancellation) => WithAsync(c => c.WriteAsync(path, data, cancellation), cancellation);

    public async Task<(long Size, DateTime ModifiedUtc)?> StatAsync(string path, CancellationToken cancellation) =>
        await WithAsync(c => c.StatAsync(path, cancellation), cancellation) is { } stat ? (stat.Size, stat.ModifiedUtc) : null;

    public Task ChangeModeAsync(FileRow row, int mode, CancellationToken cancellation) => WithAsync(c => c.ChangeModeAsync(row.Path, mode, cancellation), cancellation);

    public Task<IReadOnlyList<string>?> ChangeModeTreeAsync(FileRow folder, int mode, CancellationToken cancellation) => _commands.ChangeModeTreeAsync(folder, mode, cancellation);

    public Task ExtractAsync(FileRow archive, string targetFolder, CancellationToken cancellation) => _commands.ExtractAsync(archive, targetFolder, cancellation);

    public Task CompressAsync(string folder, IReadOnlyList<string> names, string archiveName, ArchiveKind kind, CancellationToken cancellation) => _commands.CompressAsync(folder, names, archiveName, kind, cancellation);

    public Task<ContentSearchResult> SearchContentAsync(string folder, string query, bool ignoreCase, bool regex, int limit, CancellationToken cancellation) => _commands.SearchContentAsync(folder, query, ignoreCase, regex, limit, cancellation);

    /// <summary>Ends the connection. One that is being made is ended once it is there.</summary>
    public void Dispose()
    {
        _disposed = true;
        _connection?.Dispose();
        _connection = null;
    }
}
