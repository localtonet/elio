using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

/// <summary>
/// Files of a server, over a connection the program makes. The window uses it as any other; a file that goes up or
/// comes down passes through the browser in pieces, and one that goes from server to server stays with the program.
/// </summary>
internal sealed class RemoteFileConnection : FileConnection
{
    private const int Piece = 256 * 1024;

    private readonly RemoteFiles _files;
    private readonly RpcChannel _channel;
    private readonly FilesOpenedDto _opened;
    private int _disposed;

    public RemoteFileConnection(RemoteFiles files, RpcChannel channel, FilesOpenedDto opened)
    {
        (_files, _channel, _opened) = (files, channel, opened);
        _channel.Closed.Register(Lose);
    }

    public override bool IsConnected => _disposed == 0 && !Lost.IsCancellationRequested;

    public override string HomeDirectory => _opened.Home;

    internal override int ParallelFiles => Math.Max(1, _opened.Parallel);

    internal int Handle => _opened.Handle;

    internal void BreakOff() => Lose();

    private Task<RpcReply> CallAsync(string method, FileDto about, ReadOnlyMemory<byte> payload, CancellationToken cancellation) =>
        _channel.CallAsync(method, _opened.Handle, RpcReply.Of(about, RemoteJsonContext.Default.FileDto).Value, payload, cancellation);

    private async Task<T> AskAsync<T>(string method, FileDto about, JsonTypeInfo<T> type, CancellationToken cancellation) =>
        (await CallAsync(method, about, default, cancellation).ConfigureAwait(false)).Read(type);

    private Task DoAsync(string operation, FileDto about, CancellationToken cancellation) => CallAsync(operation, about, default, cancellation);

    public override async Task<List<RemoteEntry>> ListAsync(string path, CancellationToken cancellation)
    {
        ListingDto listing = await AskAsync(Ask.FilesList, new FileDto { Path = path }, RemoteJsonContext.Default.ListingDto, cancellation).ConfigureAwait(false);
        return [.. listing.Entries.Select(e => e.ToEntry())];
    }

    public override async Task<(long Size, DateTime ModifiedUtc, bool IsDirectory)?> StatAsync(string path, CancellationToken cancellation)
    {
        StatDto stat = await AskAsync(Ask.FilesStat, new FileDto { Path = path }, RemoteJsonContext.Default.StatDto, cancellation).ConfigureAwait(false);
        return stat.Found ? (stat.Size, stat.ModifiedUtc, stat.IsDirectory) : null;
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken cancellation) => DoAsync(Ask.FilesMakeFolder, new FileDto { Path = path }, cancellation);

    public override Task CreateFileAsync(string path, CancellationToken cancellation) => DoAsync(Ask.FilesMakeFile, new FileDto { Path = path }, cancellation);

    public override Task RenameAsync(RemoteEntry entry, string to, CancellationToken cancellation) =>
        DoAsync(Ask.FilesRename, new FileDto { Entry = EntryDto.Of(entry), To = to }, cancellation);

    public override Task ChangeModeAsync(RemoteEntry entry, int mode, CancellationToken cancellation) =>
        DoAsync(Ask.FilesChangeMode, new FileDto { Entry = EntryDto.Of(entry), Mode = mode }, cancellation);

    private protected override Task RemoveAsync(RemoteEntry entry, CancellationToken cancellation) =>
        DoAsync(Ask.FilesRemove, new FileDto { Entry = EntryDto.Of(entry) }, cancellation);

    private protected override Task CopyFileAsync(string from, string to, CancellationToken cancellation) =>
        DoAsync(Ask.FilesCopy, new FileDto { Path = from, To = to }, cancellation);

    internal override Task DeleteFileAsync(string path, CancellationToken cancellation) => DoAsync(Ask.FilesDeleteFile, new FileDto { Path = path }, cancellation);

    internal override Task DeletePartAsync(string part, CancellationToken cancellation) => DoAsync(Ask.FilesDeletePart, new FileDto { Path = part }, cancellation);

    public override async Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation)
    {
        // One answer holds only so much, and nothing reads more of a file at once than that.
        RpcReply reply = await CallAsync(Ask.FilesRead, new FileDto { Path = path, Count = Math.Min(limit, RpcChannel.LargestMessage / 2) }, default, cancellation).ConfigureAwait(false);
        return reply.Payload.ToArray();
    }

    public override Task WriteAsync(string path, byte[] data, CancellationToken cancellation)
    {
        if (data.Length > RpcChannel.LargestMessage / 2) throw new IOException(L.T("This file is too large to be saved from the browser."));

        return CallAsync(Ask.FilesWrite, new FileDto { Path = path }, data, cancellation);
    }

    internal override async Task<CopySource> OpenAsync(string path, CancellationToken cancellation)
    {
        FileDto opened = await AskAsync(Ask.FilesOpenRead, new FileDto { Path = path }, RemoteJsonContext.Default.FileDto, cancellation).ConfigureAwait(false);
        return new Reading(this, path, opened);
    }

    internal override async Task ReceiveAsync(CopySource source, string remotePath, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null)
    {
        var about = new FileDto { Path = remotePath, To = part, Size = source.Size, ModifiedUtc = source.ModifiedUtc, Permissions = source.Mode };

        // Between two servers of the same program nothing has to come here: it reads the one and writes the other.
        if (source is Reading from && from.Server._channel == _channel) (about.From, about.Path) = (from.Server.Handle, remotePath);
        using RemoteFiles.Sending sending = _files.Send(source, setPosition, add, limits);
        about.Source = sending.Number;
        if (about.From != 0) about.Offset = ((Reading)source).Number;
        await CallAsync(Ask.FilesReceive, about, default, cancellation).ConfigureAwait(false);
    }

    internal override async Task DownloadAsync(string remotePath, string localPath, DateTime modifiedUtc, Action<long> setPosition, Action<long> add, CancellationToken cancellation, IReadOnlyList<TransferThrottle>? limits = null, string? part = null)
    {
        await using var source = (Reading)await OpenAsync(remotePath, cancellation).ConfigureAwait(false);
        string temporary = part ?? localPath + ".eliopart";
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

            File.Move(temporary, localPath, overwrite: true);
            if (modifiedUtc > DateTime.MinValue) File.SetLastWriteTimeUtc(localPath, modifiedUtc);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _files.Forget(this);
        _ = TellAsync(Ask.FilesClose, _opened.Handle);
    }

    private async Task TellAsync(string method, int target)
    {
        try
        {
            await _channel.NotifyAsync(method, target, default).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Without a connection the program has closed it already.
        }
    }

    /// <summary>A file of the server that is being read.</summary>
    private sealed class Reading(RemoteFileConnection server, string path, FileDto opened) : CopySource
    {
        public RemoteFileConnection Server => server;

        public int Number => opened.Source;

        public override long Size => opened.Size;

        public override DateTime ModifiedUtc => opened.ModifiedUtc;

        public override short? Mode => opened.Permissions;

        public override async ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation)
        {
            while (buffer.Length > 0)
            {
                var about = new FileDto { Path = path, Source = opened.Source, Offset = offset, Count = Math.Min(buffer.Length, Piece) };
                RpcReply reply = await server.CallAsync(Ask.FilesReadAt, about, default, cancellation).ConfigureAwait(false);
                if (reply.Payload.Length == 0) throw GotShorter();
                reply.Payload.CopyTo(buffer);
                buffer = buffer[reply.Payload.Length..];
                offset += reply.Payload.Length;
            }
        }

        public override ValueTask DisposeAsync() => new(server.TellAsync(Ask.FilesCloseRead, opened.Source));
    }
}

/// <summary>The browser's files: what it has open, and what it is sending.</summary>
internal sealed class RemoteFiles
{
    private readonly ConcurrentDictionary<int, Sending> _sending = new();
    private readonly ConcurrentDictionary<int, RemoteFileConnection> _open = new();
    private int _last;
    private readonly ConcurrentDictionary<int, Receiving> _receiving = new();
    private readonly ConcurrentDictionary<int, RemoteShellFiles> _shells = new();

    public void Watch(int handle, RemoteShellFiles files) => _shells[handle] = files;

    public void Forget(int handle) => _shells.TryRemove(handle, out _);

    public Receiving Receive(Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits)
    {
        var receiving = new Receiving(this, Interlocked.Increment(ref _last), target, add, limits);
        _receiving[receiving.Number] = receiving;
        return receiving;
    }

    public RemoteFileConnection Opened(RpcChannel channel, FilesOpenedDto opened) => _open[opened.Handle] = new RemoteFileConnection(this, channel, opened);

    public void Forget(RemoteFileConnection connection) => _open.TryRemove(new(connection.Handle, connection));

    public Sending Send(CopySource source, Action<long> setPosition, Action<long> add, IReadOnlyList<TransferThrottle>? limits)
    {
        var sending = new Sending(this, Interlocked.Increment(ref _last), source, setPosition, add, limits);
        _sending[sending.Number] = sending;
        return sending;
    }

    /// <summary>Answers what the program asks while files are on their way. Null for what is not about files.</summary>
    public async Task<RpcReply?> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        switch (call.Method)
        {
            case Ask.FilesSourceRead:
            {
                if (!_sending.TryGetValue(call.Target, out Sending? sending)) throw new IOException("That file is not being sent any more.");
                FileDto wanted = call.Read(RemoteJsonContext.Default.FileDto);
                var buffer = new byte[Math.Clamp(wanted.Count, 0, RpcChannel.LargestMessage / 2)];
                foreach (TransferThrottle limit in sending.Limits ?? []) await limit.WaitAsync(buffer.Length, cancellation).ConfigureAwait(false);
                await sending.Source.ReadAsync(buffer, wanted.Offset, cancellation).ConfigureAwait(false);
                return new RpcReply(null, buffer);
            }

            case Ask.FilesProgress:
            {
                if (_sending.TryGetValue(call.Target, out Sending? sending))
                {
                    ProgressDto progress = call.Read(RemoteJsonContext.Default.ProgressDto);
                    if (progress.Position is long position) sending.SetPosition(position);
                    if (progress.Added != 0) sending.Add(progress.Added);
                }

                return default(RpcReply);
            }

            case Ask.FilesSinkWrite:
            {
                if (!_receiving.TryGetValue(call.Target, out Receiving? receiving)) throw new IOException("That file is not being received any more.");
                int count = call.Payload.Length;
                foreach (TransferThrottle limit in receiving.Limits ?? []) await limit.WaitAsync(count, cancellation).ConfigureAwait(false);
                await receiving.Target.WriteAsync(call.Payload, cancellation).ConfigureAwait(false);
                receiving.Add(count);
                return default(RpcReply);
            }

            case Ask.ShellLost:
                if (_shells.TryGetValue(call.Target, out RemoteShellFiles? shell)) shell.Lose();
                return default(RpcReply);

            case Ask.FilesLost:
                if (_open.TryGetValue(call.Target, out RemoteFileConnection? lost)) lost.BreakOff();
                return default(RpcReply);

            default:
                return null;
        }
    }

    internal sealed class Receiving(RemoteFiles files, int number, Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits) : IDisposable
    {
        public int Number => number;
        public Stream Target => target;
        public Action<long> Add => add;
        public IReadOnlyList<TransferThrottle>? Limits => limits;

        public void Dispose() => files._receiving.TryRemove(number, out _);
    }

    internal sealed class Sending(RemoteFiles files, int number, CopySource source, Action<long> setPosition, Action<long> add, IReadOnlyList<TransferThrottle>? limits) : IDisposable
    {
        public int Number => number;
        public CopySource Source => source;
        public Action<long> SetPosition => setPosition;
        public Action<long> Add => add;
        public IReadOnlyList<TransferThrottle>? Limits => limits;

        public void Dispose() => files._sending.TryRemove(number, out _);
    }
}
