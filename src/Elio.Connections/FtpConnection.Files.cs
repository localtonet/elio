using System.Buffers;
using System.Globalization;
using Elio.Core;

namespace Elio.Connections;

public sealed partial class FtpConnection
{
    private const int BufferSize = 256 * 1024;
    private const int WriteBufferSize = 1024 * 1024;

    // How much of what an earlier attempt has left is held against the file it is to become.
    private const int CompareBytes = 64 * 1024;

    // A smaller file is sent whole in less time than it takes to look for what is left of it.
    private const long LeastToGoOnWith = 256 * 1024;

    // Before a file of this size goes out under another name, the server is asked whether it will give it its own one later.
    private const long LeastToAskFor = 1024 * 1024;

    private const int OwnerOnly = 0b110_000_000;

    /// <summary>What a copy reports, and what it goes by.</summary>
    /// <param name="Whole">Whether it begins at the beginning, whatever an earlier attempt has left.</param>
    private sealed record Copying(Action<long> SetPosition, Action<long> Add, IReadOnlyList<TransferThrottle>? Limits, bool Whole = false);

    /// <summary>Everything that is wanted of a file has come, and the rest of it is not waited for.</summary>
    private sealed class EnoughException : Exception;

    public override Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation) => RunAsync(async (line, token) =>
    {
        var start = new MemoryStream();
        try
        {
            await line.TransferAsync("RETR " + path, from: 0, sends: false, async data =>
            {
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = await data.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    start.Write(buffer, 0, (int)Math.Min(read, limit - start.Length));
                    if (start.Length == limit) throw new EnoughException();
                }
            }, token).ConfigureAwait(false);
        }
        catch (EnoughException)
        {
            // The server is told by the end of the connection.
        }

        return start.ToArray();
    }, cancellation);

    public override Task WriteAsync(string path, byte[] data, CancellationToken cancellation) =>
        ReceiveAsync(new BytesInMemory(data), path, path + SftpCopy.PartSuffix, new Copying(static _ => { }, static _ => { }, null, Whole: true), cancellation);

    internal override Task ReceiveAsync(CopySource source, string remotePath, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null) =>
        ReceiveAsync(source, remotePath, part ?? remotePath + SftpCopy.PartSuffix, new Copying(setPosition, add, limits), cancellation);

    private Task ReceiveAsync(CopySource source, string remotePath, string part, Copying copying, CancellationToken cancellation) =>
        RunAsync((line, token) => ReceiveAsync(line, source, remotePath, part, copying, token), cancellation);

    private async Task ReceiveAsync(FtpLine line, CopySource source, string remotePath, string part, Copying copying, CancellationToken cancellation)
    {
        RemoteEntry? replaced = await LookAsync(line, remotePath, cancellation).ConfigureAwait(false);
        if (replaced is { IsDirectory: true }) throw new IOException(L.T("A file or folder with that name already exists."));
        string permissions = replaced is null ? string.Empty : await FindPermissionsAsync(line, replaced, cancellation).ConfigureAwait(false);

        bool sent = await SendBesideAsync(line, source, part, permissions, copying, cancellation).ConfigureAwait(false);
        bool removed = false;
        if (sent)
        {
            await FinishAsync(line, source, part, permissions, cancellation).ConfigureAwait(false);
            if (await PutInPlaceAsync(line, part, remotePath, cancellation).ConfigureAwait(false)) return;

            // Some servers put no file in the place of another. The new one is there whole, so the old one can go.
            removed = replaced is not null && (await line.AskAsync("DELE " + remotePath, cancellation).ConfigureAwait(false)).IsDone;
            if (removed && await PutInPlaceAsync(line, part, remotePath, cancellation).ConfigureAwait(false)) return;
        }

        // A server where files can be left and nothing else done with them takes this one only under its own name.
        copying.SetPosition(0);
        FtpException? refused = await SendAsync(line, "STOR " + remotePath, source, start: 0, copying, cancellation).ConfigureAwait(false);

        // If the old file is gone and the new one was refused, this is all there is of it.
        if (sent && (refused is null || !removed)) await line.AskAsync("DELE " + part, cancellation).ConfigureAwait(false);
        if (refused is not null) throw refused;
        if (replaced is null) _logins.Facts.Renames = false;
        await FinishAsync(line, source, remotePath, permissions, cancellation).ConfigureAwait(false);
    }

    /// <summary>Sends a file under a temporary name, going on with what an earlier attempt has left if there is something.</summary>
    /// <returns>False if the server does not take it under that name, or would not give it another one.</returns>
    private async Task<bool> SendBesideAsync(FtpLine line, CopySource source, string part, string permissions, Copying copying, CancellationToken cancellation)
    {
        if (_logins.Facts.Renames == false) return false;

        long start = copying.Whole || source.Size < LeastToGoOnWith ? 0 : await FindStartAsync(line, source, part, cancellation).ConfigureAwait(false);
        copying.SetPosition(start);
        if (start > 0)
        {
            if (await SendAsync(line, "APPE " + part, source, start, copying, cancellation).ConfigureAwait(false) is null) return true;
            copying.SetPosition(0);
        }

        // With the server's usual permissions a private file would lie open to everyone there for as long as it takes to arrive.
        bool isPrivate = permissions.Length > 0 && (BitsOf(permissions) & 0b111_111) == 0;
        bool asks = _logins.Facts.Renames is null && source.Size >= LeastToAskFor;
        if ((isPrivate || asks) && await StoreAsync(line, part, new BytesInMemory([]), copying, cancellation).ConfigureAwait(false))
        {
            if (isPrivate) await SetModeAsync(line, part, OwnerOnly, cancellation).ConfigureAwait(false);
            if (asks)
            {
                bool renames = await line.RenamesAsync(part, cancellation).ConfigureAwait(false);
                _logins.Facts.Renames = renames;
                if (!renames)
                {
                    await line.AskAsync("DELE " + part, cancellation).ConfigureAwait(false);
                    return false;
                }
            }
        }

        return await StoreAsync(line, part, source, copying, cancellation).ConfigureAwait(false);
    }

    private static async Task<bool> StoreAsync(FtpLine line, string part, CopySource source, Copying copying, CancellationToken cancellation)
    {
        if (await SendAsync(line, "STOR " + part, source, start: 0, copying, cancellation).ConfigureAwait(false) is null) return true;

        // What is left of an earlier attempt can be in the way: some servers replace nothing.
        return (await line.AskAsync("DELE " + part, cancellation).ConfigureAwait(false)).IsDone
            && await SendAsync(line, "STOR " + part, source, start: 0, copying, cancellation).ConfigureAwait(false) is null;
    }

    /// <summary>Sends a file from a place in it to its end.</summary>
    /// <returns>What the server said if it would not have the file, so that nothing of it was sent. Null if it has it.</returns>
    private static async Task<FtpException?> SendAsync(FtpLine line, string command, CopySource source, long start, Copying copying, CancellationToken cancellation)
    {
        bool began = false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await line.TransferAsync(command, from: 0, sends: true, async data =>
            {
                began = true;
                for (long offset = start; offset < source.Size;)
                {
                    // Asked again for every piece, so that a limit changed during the transfer takes hold at once.
                    int length = (int)Math.Min(TransferThrottle.PieceFor(copying.Limits, BufferSize), source.Size - offset);
                    await source.ReadAsync(buffer.AsMemory(0, length), offset, cancellation).ConfigureAwait(false);
                    await TransferThrottle.WaitAsync(copying.Limits, length, cancellation).ConfigureAwait(false);
                    await data.WriteAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                    copying.Add(length);
                    offset += length;
                }
            }, cancellation).ConfigureAwait(false);
            return null;
        }
        catch (FtpException refused) when (!began)
        {
            return refused;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>How much of a file is on the server from an earlier attempt, as far as its end shows.</summary>
    private static async Task<long> FindStartAsync(FtpLine line, CopySource source, string part, CancellationToken cancellation)
    {
        long left = await FindSizeAsync(line, part, cancellation).ConfigureAwait(false) ?? 0;
        if (left == 0 || left > source.Size) return 0;

        byte[] here = new byte[Math.Min(CompareBytes, left)];
        await source.ReadAsync(here, left - here.Length, cancellation).ConfigureAwait(false);
        try
        {
            // One byte more than there should be, to see that there is none.
            byte[] there = new byte[here.Length + 1];
            int filled = 0;
            await line.TransferAsync("RETR " + part, left - here.Length, sends: false, async data => filled = await FillAsync(data, there).ConfigureAwait(false), cancellation).ConfigureAwait(false);
            return there.AsSpan(0, filled).SequenceEqual(here) ? left : 0;
        }
        catch (FtpException)
        {
            // Files can be left here and not be read again.
            return 0;
        }
    }

    private static async Task<int> FillAsync(FtpData data, byte[] buffer)
    {
        int filled = 0, read;
        while (filled < buffer.Length && (read = await data.ReadAsync(buffer.AsMemory(filled)).ConfigureAwait(false)) > 0) filled += read;
        return filled;
    }

    /// <summary>What is left to do once a file is there: seeing that it is whole, and giving it its time and permissions.</summary>
    private async Task FinishAsync(FtpLine line, CopySource source, string path, string permissions, CancellationToken cancellation)
    {
        if (await FindSizeAsync(line, path, cancellation).ConfigureAwait(false) is { } written && written != source.Size)
            throw new IOException(L.T("The file on the server is {0} bytes, it should be {1}.", written, source.Size));

        if (source.ModifiedUtc > DateTime.MinValue && _logins.Facts.SetsTimes)
        {
            // The second is not what the command was made for, but some servers know nothing else and take it like that.
            string time = source.ModifiedUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            _logins.Facts.SetsTimes = (await line.AskAsync($"{(_logins.Facts.Has("MFMT") ? "MFMT" : "MDTM")} {time} {path}", cancellation).ConfigureAwait(false)).IsDone;
        }

        // A new file is as open as the server makes it. One that takes the place of another is as open as that was.
        if (permissions.Length > 0) await SetModeAsync(line, path, BitsOf(permissions), cancellation).ConfigureAwait(false);
    }

    private async Task SetModeAsync(FtpLine line, string path, int mode, CancellationToken cancellation)
    {
        if (!_logins.Facts.SetsModes) return;

        FtpReply reply = await line.AskAsync($"SITE CHMOD {ModeOf(mode)} {path}", cancellation).ConfigureAwait(false);
        if (reply.IsUnknownCommand) _logins.Facts.SetsModes = false;
    }

    private static async Task<bool> PutInPlaceAsync(FtpLine line, string part, string path, CancellationToken cancellation)
    {
        try
        {
            await line.RenameAsync(part, path, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (FtpException)
        {
            return false;
        }
    }

    /// <summary>The permissions of a file that is there, as in rwxr-xr-x. Empty where they are not to be had.</summary>
    private async Task<string> FindPermissionsAsync(FtpLine line, RemoteEntry entry, CancellationToken cancellation)
    {
        if (entry.Permissions.Length > 0 || !_logins.Facts.SetsModes || _logins.Facts.Has("MLST")) return entry.Permissions;

        try
        {
            // Two files would be listed for a name that is taken for a pattern.
            List<string> lines = await ReadListAsync(line, "LIST " + entry.FullPath, cancellation).ConfigureAwait(false);
            return lines.Count == 1 ? FtpListing.PermissionsIn(lines[0]) : string.Empty;
        }
        catch (FtpException)
        {
            return string.Empty;
        }
    }

    private static int BitsOf(string permissions)
    {
        int bits = 0;
        foreach (char c in permissions) bits = (bits << 1) | (c == '-' ? 0 : 1);
        return bits;
    }

    private static string ModeOf(int bits) => Convert.ToString(bits, 8).PadLeft(3, '0');

    internal override Task DownloadAsync(string remotePath, string localPath, DateTime modifiedUtc, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null) =>
        RunAsync((line, token) => DownloadAsync(line, remotePath, localPath, part ?? localPath + SftpCopy.PartSuffix, modifiedUtc, new Copying(setPosition, add, limits), token), cancellation);

    private static async Task DownloadAsync(FtpLine line, string remotePath, string localPath, string part, DateTime modifiedUtc, Copying copying, CancellationToken cancellation)
    {
        // The list may have had only the minute, or the day.
        long? size = await FindSizeAsync(line, remotePath, cancellation).ConfigureAwait(false);
        DateTime modified = await FindTimeAsync(line, remotePath, cancellation).ConfigureAwait(false) ?? modifiedUtc;

        await using (var target = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, WriteBufferSize, FileOptions.Asynchronous))
        {
            if (target.Length == 0 || !(target.Length <= size) || !await GoOnAsync(line, remotePath, target, copying, cancellation).ConfigureAwait(false))
            {
                target.SetLength(0);
                copying.SetPosition(0);
                await line.TransferAsync("RETR " + remotePath, from: 0, sends: false, data => SaveAsync(data, target, copying, cancellation), cancellation).ConfigureAwait(false);
            }

            if (target.Position < size) throw new EndOfStreamException(L.T("The file got shorter during the transfer."));
        }

        File.Move(part, localPath, overwrite: true);
        if (modified > DateTime.MinValue) File.SetLastWriteTimeUtc(localPath, modified);
    }

    /// <summary>Has the rest of a file sent that is here in part, together with the end of that part, to see that they belong together.</summary>
    /// <returns>False if they do not, or if the server only sends whole files.</returns>
    private static async Task<bool> GoOnAsync(FtpLine line, string remotePath, FileStream target, Copying copying, CancellationToken cancellation)
    {
        long start = target.Length;
        byte[] here = new byte[Math.Min(CompareBytes, start)];
        target.Position = start - here.Length;
        await target.ReadExactlyAsync(here, cancellation).ConfigureAwait(false);

        bool began = false;
        try
        {
            await line.TransferAsync("RETR " + remotePath, start - here.Length, sends: false, async data =>
            {
                began = true;
                byte[] there = new byte[here.Length];
                if (await FillAsync(data, there).ConfigureAwait(false) < there.Length || !there.AsSpan().SequenceEqual(here)) throw new EnoughException();

                copying.SetPosition(start);
                await SaveAsync(data, target, copying, cancellation).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (FtpException) when (!began)
        {
            return false;
        }
        catch (EnoughException)
        {
            // Of another file, or of what this one was before. If the server needs long to stop sending it, the next attempt
            // must not come to the same end.
            target.SetLength(0);
            return await line.SettleAsync().ConfigureAwait(false) ? false : throw new FtpLostException(L.T("The server stopped answering."));
        }
    }

    private static async Task SaveAsync(FtpData data, FileStream target, Copying copying, CancellationToken cancellation)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await data.ReadAsync(buffer.AsMemory(0, TransferThrottle.PieceFor(copying.Limits, buffer.Length))).ConfigureAwait(false)) > 0)
            {
                await TransferThrottle.WaitAsync(copying.Limits, read, cancellation).ConfigureAwait(false);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                copying.Add(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // By way of this computer: the server has no command for it, and one that lets nobody in twice could not send a file
    // and take it at the same time.
    private protected override async Task CopyFileAsync(string from, string to, CancellationToken cancellation)
    {
        // Nobody else on this computer can look into such a folder.
        DirectoryInfo folder = Directory.CreateTempSubdirectory("elio-");
        try
        {
            string file = Path.Combine(folder.FullName, "copy");
            await DownloadFileAsync(from, file, DateTime.MinValue, cancellation).ConfigureAwait(false);
            await UploadFileAsync(file, to, cancellation).ConfigureAwait(false);
            await RunAsync(async (line, token) =>
            {
                if (await LookAsync(line, from, token).ConfigureAwait(false) is { } original && await FindPermissionsAsync(line, original, token).ConfigureAwait(false) is { Length: > 0 } permissions)
                    await SetModeAsync(line, to, BitsOf(permissions), token).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    internal override async Task<CopySource> OpenAsync(string path, CancellationToken cancellation) =>
        await RunAsync((line, token) => LookAsync(line, path, token), cancellation).ConfigureAwait(false) is { } file
            ? new RemoteFile(this, file, cancellation)
            : throw new FtpException(L.T("No such file or folder."));

    /// <summary>A file on the server that is copied to another one. It has a login for itself until it is through.</summary>
    private sealed class RemoteFile(FtpConnection connection, RemoteEntry file, CancellationToken cancellation) : CopySource
    {
        private readonly CancellationTokenSource _ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation, connection.Lost);
        private FtpLine? _line;
        private FtpData? _data;
        private long _at;
        private int _forgotten;

        public override long Size => file.Size;

        public override DateTime ModifiedUtc => file.ModifiedUtc;

        // In decimal digits that read like the octal ones, as the other side has them.
        public override short? Mode => file.Permissions.Length > 0 ? short.Parse(ModeOf(BitsOf(file.Permissions)), CultureInfo.InvariantCulture) : null;

        public override async ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            while (buffer.Length > 0)
            {
                try
                {
                    if (_data is null || _at != offset) await BeginAsync(offset).ConfigureAwait(false);
                    await FillAsync(buffer).ConfigureAwait(false);
                    _forgotten = 0;
                    return;
                }
                catch (FtpUnresumedException)
                {
                    // Turned away before anything of the file came.
                    if (!_line!.IsForgotten || ++_forgotten > FtpLogins.Most) connection._logins.TryAnotherWay(_line.Way);
                    Close();
                }
            }
        }

        private async Task BeginAsync(long offset)
        {
            Close();
            _line = await connection._logins.TakeAsync(_ended.Token).ConfigureAwait(false);
            _at = offset;
            try
            {
                _data = await _line.BeginAsync("RETR " + file.FullPath, offset, sends: false, _ended.Token).ConfigureAwait(false);
            }
            catch (FtpException) when (offset > 0)
            {
                // Perhaps it only sends whole files. Then what comes before that place is passed over.
                _data = await _line.BeginAsync("RETR " + file.FullPath, from: 0, sends: false, _ended.Token).ConfigureAwait(false);
                _at = 0;
                byte[] passed = new byte[64 * 1024];
                while (_at < offset) await FillAsync(passed.AsMemory(0, (int)Math.Min(passed.Length, offset - _at))).ConfigureAwait(false);
            }
        }

        private async Task FillAsync(Memory<byte> buffer)
        {
            try
            {
                while (buffer.Length > 0)
                {
                    int read = await _data!.ReadAsync(buffer).ConfigureAwait(false);
                    if (read == 0)
                    {
                        // The server may have had a reason.
                        await _data.EndReceivingAsync().ConfigureAwait(false);
                        await _line!.EndAsync(_data, _ended.Token).ConfigureAwait(false);
                        throw GotShorter();
                    }

                    buffer = buffer[read..];
                    _at += read;
                }
            }
            catch (FtpDataBrokenException broken)
            {
                throw await _line!.ReasonAsync(broken, _ended.Token).ConfigureAwait(false);
            }
        }

        private void Close()
        {
            _data?.Dispose();
            _data = null;
            if (_line is not null) connection._logins.GiveBack(_line);
            _line = null;
        }

        public override ValueTask DisposeAsync()
        {
            Close();
            _ended.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
