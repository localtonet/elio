namespace Elio.Connections;

/// <summary>
/// Files of a server worked on through its shell's commands. <see cref="ShellConnection"/> where the connection is made
/// on this computer, and in a browser the same one, held by the program that serves it. Each method is described there.
/// </summary>
public interface IShellFiles : IDisposable
{
    bool IsConnected { get; }

    /// <summary>The user worked as through sudo, or null when working as the user who logged in.</summary>
    string? SudoUser { get; }

    Task<ShellFacts> OpenAsync(CancellationToken cancellation);

    Task<ShellListing> ListAsync(string path, CancellationToken cancellation);

    Task<ShellStat?> StatAsync(string path, CancellationToken cancellation);

    Task CreateDirectoryAsync(string path, CancellationToken cancellation);

    Task<string> CreatePrivateFolderAsync(string name, CancellationToken cancellation);

    Task<string?> FolderOfTerminalAsync(string? known, CancellationToken cancellation);

    Task<bool?> DoesShellWaitAsync(CancellationToken cancellation);

    Task CreateFileAsync(string path, CancellationToken cancellation);

    Task MoveAsync(string from, string to, CancellationToken cancellation);

    Task DeleteAsync(string path, bool folderWithContents, CancellationToken cancellation);

    Task ChangeModeAsync(string path, int mode, CancellationToken cancellation);

    Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation);

    Task<ShellStat> DownloadAsync(string path, Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, long atMost = long.MaxValue);

    Task WriteAsync(string path, byte[] data, CancellationToken cancellation);

    Task UploadAsync(Stream source, long length, string path, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, int? mode = null);

    Task<CommandResult> RunCommandAsync(string commandLine, CancellationToken cancellation);
}
