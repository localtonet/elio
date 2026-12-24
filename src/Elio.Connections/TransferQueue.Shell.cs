using System.Security.Cryptography;
using Elio.Core;

namespace Elio.Connections;

// The jobs of a server whose files are reached through its shell commands. They are in the same list, ask the same
// questions and tell their progress the same way, but a loop of their own runs them, with nothing in common with the one
// that moves files over SFTP.
public sealed partial class TransferQueue
{
    // Every file costs a few round trips, so some go side by side. Each takes channels of the one connection meanwhile,
    // and a server allows only so many.
    private const int ShellFilesAtOnce = 3;

    private readonly Func<CancellationToken, Task<ShellConnection>>? _connectShell;

    private TransferQueue(Func<CancellationToken, Task<ShellConnection>> connect, TransferThrottle downloads, TransferThrottle uploads)
    {
        _connectShell = connect;
        DownloadLimit = downloads;
        UploadLimit = uploads;

        // Jobs say which server they are about. Here there is the one, and SFTP is never asked of it.
        _links = [new Link(static _ => throw new NotSupportedException())];
        _loop = Task.Run(RunShellAsync);
    }

    /// <summary>
    /// A queue for one server that is worked on through its shell commands. A file that was cut short has to start from its
    /// beginning again, so its jobs cannot be paused, and one whose connection breaks ends there and can be tried again.
    /// </summary>
    /// <param name="downloads">The limit downloads go by, or null for the one all queues share.</param>
    /// <param name="uploads">The limit uploads go by, or null for the one all queues share.</param>
    public static TransferQueue ThroughShell(Func<CancellationToken, Task<ShellConnection>> connect, TransferThrottle? downloads = null, TransferThrottle? uploads = null) =>
        new(connect, downloads ?? TransferThrottle.Downloads, uploads ?? TransferThrottle.Uploads);

    /// <summary>Whether a job can be stopped and carried on with later from where it was.</summary>
    public bool CanPause => _connectShell is null;

    private async Task RunShellAsync()
    {
        ShellConnection? connection = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                Task wake = Volatile.Read(ref _pulse).Task;
                if (NextShellJob() is TransferJob job)
                {
                    connection = await RunShellJobAsync(job, connection).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await wake.WaitAsync(connection is null ? Timeout.InfiniteTimeSpan : IdleConnectionLifetime, _stop.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    connection?.Dispose();
                    connection = null;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The pane was closed.
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private TransferJob? NextShellJob()
    {
        lock (_gate)
        {
            TransferJob? next = _jobs.Find(j => j.State == TransferState.Queued);
            if (next is not null) next.State = TransferState.Preparing;
            return next;
        }
    }

    /// <summary>Does one job from beginning to end.</summary>
    /// <returns>The connection it was done on, for the next one, or null if there is none.</returns>
    private async Task<ShellConnection?> RunShellJobAsync(TransferJob job, ShellConnection? connection)
    {
        // A job that is cancelled and at once tried again gets a new one of these, and this run of it is still the old one's.
        CancellationTokenSource control = job.Control;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(control.Token, _stop.Token);
        job.ResetProgress();
        Changed?.Invoke();

        try
        {
            if (connection is not { IsConnected: true })
            {
                connection?.Dispose();
                connection = null;
                connection = await _connectShell!(linked.Token).ConfigureAwait(false);
            }

            ShellConnection server = connection;
            List<TransferFile> files = job.Kind == TransferKind.Upload
                ? await PlanShellUploadAsync(job, server, linked.Token).ConfigureAwait(false)
                : await PlanShellDownloadAsync(job, server, linked.Token).ConfigureAwait(false);

            SetShellState(job, control, TransferState.Running);
            Pulse();

            var together = new ParallelOptions { MaxDegreeOfParallelism = ShellFilesAtOnce, CancellationToken = linked.Token };
            await Parallel.ForEachAsync(files, together, async (file, cancellation) => await CopyThroughShellAsync(file, server, cancellation).ConfigureAwait(false)).ConfigureAwait(false);

            SetShellState(job, control, job.Errors.Count > 0 ? TransferState.CompletedWithErrors : TransferState.Completed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetShellState(job, control, TransferState.Failed, ErrorText.Of(ex));

            // The password sudo wants is asked for when connecting, so a job it stopped does that again when it is retried.
            if (ex is ShellFilesException)
            {
                connection?.Dispose();
                connection = null;
            }
        }

        Pulse();
        return connection;
    }

    private void SetShellState(TransferJob job, CancellationTokenSource control, TransferState state, string? error = null)
    {
        lock (_gate)
        {
            // Whoever cancelled the job has said what became of it, and it may even wait to be tried again by now.
            if (job.CancelRequested || control.IsCancellationRequested) return;
            if (error is not null) job.AddError(error);
            job.State = state;
        }
    }

    // One file or folder that cannot be moved does not keep the others from it. What would go wrong with every one of them,
    // such as sudo no longer taking the password, ends the job instead of being tried again for each.
    private static bool IsAboutOneOnly(Exception ex, ShellConnection server, CancellationToken cancellation) =>
        ex is not (OutOfMemoryException or ShellFilesException) && server.IsConnected && !cancellation.IsCancellationRequested;

    private async Task CopyThroughShellAsync(TransferFile file, ShellConnection server, CancellationToken cancellation)
    {
        try
        {
            await (file.Job.Kind == TransferKind.Upload
                ? UploadThroughShellAsync(file, server, cancellation)
                : DownloadThroughShellAsync(file, server, cancellation)).ConfigureAwait(false);
            file.Job.FileDone();
        }
        catch (Exception ex) when (IsAboutOneOnly(ex, server, cancellation))
        {
            file.Forget();
            file.Job.AddError($"{file.Source}: {ErrorText.Of(ex)}");
        }
    }

    private async Task UploadThroughShellAsync(TransferFile file, ShellConnection server, CancellationToken cancellation)
    {
        await using var source = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // As over SFTP, a new file takes its permissions from the local one where that means anything. They go with the
        // content, so that a file only its owner can read here is never one that others can read there.
        int? mode = OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(source.SafeFileHandle);
        await server.UploadAsync(source, source.Length, file.Destination, file.Add, LimitsFor(TransferKind.Upload), cancellation, mode).ConfigureAwait(false);
    }

    private async Task DownloadThroughShellAsync(TransferFile file, ShellConnection server, CancellationToken cancellation)
    {
        // Saved under a name nothing else uses and moved into place at the end. It is not the one a transfer over SFTP uses:
        // that one is kept when the transfer breaks, to be carried on with, and this has nothing it could carry on with.
        string part = $"{file.Destination}.{RandomNumberGenerator.GetHexString(8, lowercase: true)}{SftpCopy.PartSuffix}";
        ShellStat copied;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };

            // What was read by way of sudo may be closed to everybody else on the server. It does not become a file that
            // everybody on this computer can read.
            if (server.SudoUser is not null && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var target = new FileStream(part, options))
                copied = await server.DownloadAsync(file.Source, target, file.Add, LimitsFor(TransferKind.Download), cancellation).ConfigureAwait(false);

            File.Move(part, file.Destination, overwrite: true);
        }
        catch
        {
            TryDelete(part);
            throw;
        }

        // A listing can hold any year at all, and not every one of them is a time a file here can have.
        if (copied.ModifiedUtc > DateTime.UnixEpoch) File.SetLastWriteTimeUtc(file.Destination, copied.ModifiedUtc);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What went wrong before this is what the user is told.
        }
    }

    private async Task<List<TransferFile>> PlanShellUploadAsync(TransferJob job, ShellConnection server, CancellationToken cancellation)
    {
        var files = new List<TransferFile>();
        var names = new Naming(this, job, On(server, cancellation), cancellation);

        async Task PlanFolderAsync(string local, string remote)
        {
            cancellation.ThrowIfCancellationRequested();
            Dictionary<string, string> existing = [];
            try
            {
                if (await server.StatAsync(remote, cancellation).ConfigureAwait(false) is null) await server.CreateDirectoryAsync(remote, cancellation).ConfigureAwait(false);
                else existing = Listed((await server.ListAsync(remote, cancellation).ConfigureAwait(false)).Entries);
            }
            catch (IOException ex) when (IsAboutOneOnly(ex, server, cancellation))
            {
                job.AddError($"{local}: {ErrorText.Of(ex)}");
                return;
            }

            foreach (string entry in Directory.EnumerateFileSystemEntries(local))
            {
                string name = Path.GetFileName(entry);
                if (!Directory.Exists(entry)) await PlanFileAsync(entry, remote, name, existing).ConfigureAwait(false);

                // A link could lead back up the tree and never end.
                else if (new DirectoryInfo(entry).LinkTarget is null) await PlanFolderAsync(entry, await names.FolderAsync(remote, name).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }

        async Task PlanFileAsync(string local, string folder, string name, Dictionary<string, string>? existing)
        {
            if (await names.FileAsync(folder, name, local, existing).ConfigureAwait(false) is not string target) return;

            var info = new FileInfo(local);
            files.Add(new TransferFile(job, local, target, info.Length, info.LastWriteTimeUtc));
            job.AddPlanned(info.Length, 1);
        }

        foreach (string source in job.LocalSources)
        {
            string trimmed = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);

            if (Directory.Exists(trimmed)) await PlanFolderAsync(trimmed, await names.FolderAsync(job.Target, name).ConfigureAwait(false)).ConfigureAwait(false);
            else await PlanFileAsync(trimmed, job.Target, name, null).ConfigureAwait(false);
        }

        return files;
    }

    private async Task<List<TransferFile>> PlanShellDownloadAsync(TransferJob job, ShellConnection server, CancellationToken cancellation)
    {
        var files = new List<TransferFile>();
        var names = new Naming(this, job, Here, cancellation);

        async Task PlanEntryAsync(RemoteEntry entry, string folder)
        {
            cancellation.ThrowIfCancellationRequested();

            // A server chooses the names it reports, and none of them may lead out of the folder being filled.
            string name = LocalNames.Safe(entry.Name);
            if (entry.IsDirectory)
            {
                // Same reason as for uploads: a link can point back at a parent.
                if (!entry.IsSymbolicLink) await PlanFolderAsync(entry.FullPath, await names.FolderAsync(folder, name).ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }

            if (await names.FileAsync(folder, name, entry.FullPath).ConfigureAwait(false) is not string target) return;

            files.Add(new TransferFile(job, entry.FullPath, target, entry.Size, entry.ModifiedUtc));
            job.AddPlanned(entry.Size, 1);
        }

        async Task PlanFolderAsync(string path, string target)
        {
            ShellListing listing;
            try
            {
                listing = await server.ListAsync(path, cancellation).ConfigureAwait(false);
            }
            catch (IOException ex) when (IsAboutOneOnly(ex, server, cancellation))
            {
                job.AddError($"{path}: {ErrorText.Of(ex)}");
                return;
            }

            // A copy that is not all of the folder says so, whatever the reason.
            if (listing.NotShown > 0) job.AddError($"{path}: {ShellListing.LeftOutText(listing.NotShown)}");
            Directory.CreateDirectory(target);
            foreach (RemoteEntry child in listing.Entries)
            {
                if (listing.Special.Contains(child.Name)) job.AddError($"{child.FullPath}: {L.T("This is not a file, so it cannot be read.")}");
                else await PlanEntryAsync(child, target).ConfigureAwait(false);
            }
        }

        Directory.CreateDirectory(job.Target);
        foreach (RemoteEntry entry in job.RemoteSources) await PlanEntryAsync(entry, job.Target).ConfigureAwait(false);
        return files;
    }
}
