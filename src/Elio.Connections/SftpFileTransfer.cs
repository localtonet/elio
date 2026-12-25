using System.Diagnostics;
using System.Net.Sockets;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>What sending or fetching one file did.</summary>
/// <param name="Bytes">How big the file is. Nothing when it failed.</param>
/// <param name="Path">Where the file is now: on the server after a send, on this computer after a fetch.</param>
/// <param name="Failure">Why it did not happen, or null.</param>
public sealed record FileTransferResult(long Bytes, string Path, TimeSpan Duration, string? Failure)
{
    public bool Succeeded => Failure is null;

    /// <summary>The login that was turned down on the way to the server, where that is the failure.</summary>
    public LoginRefusedException? Refused { get; init; }
}

/// <summary>
/// Moves one file between this computer and a server in a single call, for a caller that has nobody to ask: it never
/// replaces anything unless it was told to, it takes only a complete path on this computer, and it says in words why
/// it did not go through. What the file browser does with the same connection is the transfer queue's business.
/// </summary>
public static class SftpFileTransfer
{
    /// <summary>
    /// Sends a file. A server path that is a folder, or ends with a slash, gets the file inside it under its own name; "~" at the
    /// start stands for the server's home folder. The file is written beside its destination and swapped in at the end, so a
    /// failed send leaves what was there alone, and one that was cut short is picked up again by the next.
    /// </summary>
    /// <param name="overwrite">Whether a file already at the destination may be replaced.</param>
    /// <exception cref="OperationCanceledException">The caller's own cancellation: it knows why, and says so itself.</exception>
    public static Task<FileTransferResult> UploadAsync(IReadOnlyList<SshEndpoint> path, string localPath, string remotePath, bool overwrite, HostKeyPolicy policy, CancellationToken cancellation) =>
        UploadAsync(() => SftpConnection.ConnectAsync(path, policy, cancellation), localPath, remotePath, overwrite, cancellation);

    /// <inheritdoc cref="UploadAsync(IReadOnlyList{SshEndpoint}, string, string, bool, HostKeyPolicy, CancellationToken)"/>
    /// <param name="connect">Reaches the server. Called once everything on this computer has been found in order.</param>
    public static async Task<FileTransferResult> UploadAsync(Func<Task<SftpConnection>> connect, string localPath, string remotePath, bool overwrite, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        FileTransferResult Failed(string reason) => new(0, string.Empty, clock.Elapsed, reason);

        if (CheckLocalPath(localPath) is { } problem) return Failed(problem);
        if (Directory.Exists(localPath)) return Failed(L.T("{0} is a folder. Only single files can be moved.", localPath));
        if (!File.Exists(localPath)) return Failed(L.T("{0} not found.", localPath));

        try
        {
            using SftpConnection connection = await connect().ConfigureAwait(false);

            string target = Expand(remotePath, connection.HomeDirectory);
            var found = await connection.StatAsync(target, cancellation).ConfigureAwait(false);
            if (target.EndsWith('/') || found?.IsDirectory == true)
            {
                target = RemotePath.Combine(target, Path.GetFileName(localPath));
                found = await connection.StatAsync(target, cancellation).ConfigureAwait(false);
            }

            if (found?.IsDirectory == true) return Failed(L.T("{0} is a folder. Only single files can be moved.", target));
            if (found is not null && !overwrite) return Failed(L.T("{0} already exists. To replace it, ask again with overwrite.", target));

            long size = new FileInfo(localPath).Length;
            await connection.UploadFileAsync(localPath, target, cancellation).ConfigureAwait(false);
            return new FileTransferResult(size, target, clock.Elapsed, null);
        }
        catch (HostKeyRejectedException rejected)
        {
            return Failed(rejected.NotKnownMessage);
        }
        catch (Exception ex) when (IsFailureToReport(ex))
        {
            return Failed(ErrorText.Of(ex)) with { Refused = ex as LoginRefusedException };
        }
    }

    /// <summary>
    /// Fetches a file. A path on this computer that is a folder, or ends with a separator, gets the file inside it under its own
    /// name, and folders that are missing on the way are made. It is saved under a temporary name and moved into place at the
    /// end, so a failed fetch leaves what was there alone, and one that was cut short is picked up again by the next.
    /// </summary>
    /// <param name="overwrite">Whether a file already at the destination may be replaced.</param>
    /// <exception cref="OperationCanceledException">The caller's own cancellation: it knows why, and says so itself.</exception>
    public static Task<FileTransferResult> DownloadAsync(IReadOnlyList<SshEndpoint> path, string remotePath, string localPath, bool overwrite, HostKeyPolicy policy, CancellationToken cancellation) =>
        DownloadAsync(() => SftpConnection.ConnectAsync(path, policy, cancellation), remotePath, localPath, overwrite, cancellation);

    /// <inheritdoc cref="DownloadAsync(IReadOnlyList{SshEndpoint}, string, string, bool, HostKeyPolicy, CancellationToken)"/>
    /// <param name="connect">Reaches the server. Called once the path on this computer has been found in order.</param>
    public static async Task<FileTransferResult> DownloadAsync(Func<Task<SftpConnection>> connect, string remotePath, string localPath, bool overwrite, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        FileTransferResult Failed(string reason) => new(0, string.Empty, clock.Elapsed, reason);

        if (CheckLocalPath(localPath) is { } problem) return Failed(problem);

        try
        {
            using SftpConnection connection = await connect().ConfigureAwait(false);

            string source = Expand(remotePath, connection.HomeDirectory);
            if (await connection.StatAsync(source, cancellation).ConfigureAwait(false) is not { } found) return Failed(L.T("{0} not found.", remotePath));
            if (found.IsDirectory) return Failed(L.T("{0} is a folder. Only single files can be moved.", remotePath));

            string target = localPath;
            if (Directory.Exists(target) || target.EndsWith(Path.DirectorySeparatorChar) || target.EndsWith(Path.AltDirectorySeparatorChar))
            {
                // The server's own name for the file, in which a backslash is an ordinary character. Here it could lead out
                // of the folder that was named.
                target = Path.Combine(target, LocalNames.Safe(RemotePath.NameOf(source)));
            }

            if (Directory.Exists(target)) return Failed(L.T("{0} is a folder. Only single files can be moved.", target));
            if (File.Exists(target) && !overwrite) return Failed(L.T("{0} already exists. To replace it, ask again with overwrite.", target));

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await connection.DownloadFileAsync(source, target, found.ModifiedUtc, cancellation).ConfigureAwait(false);
            return new FileTransferResult(new FileInfo(target).Length, target, clock.Elapsed, null);
        }
        catch (HostKeyRejectedException rejected)
        {
            return Failed(rejected.NotKnownMessage);
        }
        catch (Exception ex) when (IsFailureToReport(ex))
        {
            return Failed(ErrorText.Of(ex)) with { Refused = ex as LoginRefusedException };
        }
    }

    /// <summary>
    /// Why a path on this computer cannot be used, or null. It has to be complete, because a relative one would mean whatever
    /// folder the program that asks happens to be in. A network path is refused too: Windows would sign in to that computer
    /// with the user's own credentials before anything was read or written. So is Elio's own data folder: what the caller may
    /// do is written there, next to the servers, the vault and the plugins, and it is not to be changed or sent away by a
    /// tool that was only allowed to move files.
    /// </summary>
    public static string? CheckLocalPath(string path)
    {
        if (OperatingSystem.IsWindows() && path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/')
            return L.T("A network path cannot be used: {0}", path);

        // On Windows a path that starts anywhere but on a drive can lead to another computer as well, "\??\UNC\…" for one.
        if (path.Length == 0 || !Path.IsPathFullyQualified(path) || (OperatingSystem.IsWindows() && path[1] != ':'))
            return L.T("The path on this computer has to be complete, such as {0}: {1}", OperatingSystem.IsWindows() ? @"C:\Users\name\file.txt" : "/home/name/file.txt", path);

        return OwnFiles.Contains(path) ? L.T("Elio's own data folder cannot be used: {0}", path) : null;
    }

    /// <summary>"~" and "~/…" are the server's home folder, which SFTP itself does not know.</summary>
    internal static string Expand(string remotePath, string home) => remotePath == "~" ? home : remotePath.StartsWith("~/", StringComparison.Ordinal) ? RemotePath.Combine(home, remotePath[2..]) : remotePath;

    // What goes wrong on the way, in the SSH library, the network and the files at this end. Anything else is a mistake in
    // the program and is left to be seen as one.
    private static bool IsFailureToReport(Exception ex) =>
        ex is LoginRefusedException or KeyPassphraseNeededException or SshException or SocketException or TimeoutException or IOException
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException;
}
