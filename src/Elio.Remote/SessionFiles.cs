using System.Collections.Concurrent;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

/// <summary>The program's side of one browser's files: the connections it has open and what it is reading.</summary>
internal sealed class SessionFiles(RpcChannel channel) : IAsyncDisposable
{
    private const int MostOpen = 64;
    private const int MostRead = RpcChannel.LargestMessage / 2;

    private readonly ConcurrentDictionary<int, Open> _open = new();
    private readonly ConcurrentDictionary<int, CopySource> _reading = new();
    private int _last;
    private volatile bool _over;

    private sealed class Open(FileConnection connection)
    {
        public FileConnection Connection => connection;

        // A listing knows more about an entry than the browser is told, such as which link it is; what is done to
        // an entry is done to the one that was listed.
        public ConcurrentDictionary<string, RemoteEntry> Listed { get; } = new(StringComparer.Ordinal);
    }

    public RpcReply Keep(FileConnection connection, HostKeyInfo? certificate = null)
    {
        int handle = Interlocked.Increment(ref _last);
        if (_over || _open.Count >= MostOpen || !_open.TryAdd(handle, new Open(connection)))
        {
            connection.Dispose();
            throw new InvalidOperationException("This connection cannot take more file connections.");
        }

        connection.Lost.Register(() => _ = TellAsync(Ask.FilesLost, handle, default));
        var opened = new FilesOpenedDto
        {
            Handle = handle,
            Home = connection.HomeDirectory,
            Parallel = connection.ParallelFiles,
            CertificateAlgorithm = certificate?.Algorithm,
            CertificateFingerprint = certificate?.Fingerprint,
        };
        return RpcReply.Of(opened, RemoteJsonContext.Default.FilesOpenedDto);
    }

    /// <summary>Does what is asked of files that are open. Null for what is not about them.</summary>
    public async Task<RpcReply?> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        if (!call.Method.StartsWith("files.", StringComparison.Ordinal)) return null;

        if (call.Method == Ask.FilesClose)
        {
            if (_open.TryRemove(call.Target, out Open? closing)) closing.Connection.Dispose();
            return default(RpcReply);
        }

        if (call.Method == Ask.FilesCloseRead)
        {
            if (_reading.TryRemove(call.Target, out CopySource? done)) await done.DisposeAsync().ConfigureAwait(false);
            return default(RpcReply);
        }

        if (!_open.TryGetValue(call.Target, out Open? open)) throw new IOException("That file connection is closed.");

        FileConnection server = open.Connection;
        FileDto about = call.Read(RemoteJsonContext.Default.FileDto);
        switch (call.Method)
        {
            case Ask.FilesList:
            {
                List<RemoteEntry> entries = await server.ListAsync(about.Path, cancellation).ConfigureAwait(false);
                foreach (RemoteEntry entry in entries) open.Listed[entry.FullPath] = entry;
                return RpcReply.Of(new ListingDto { Entries = [.. entries.Select(EntryDto.Of)] }, RemoteJsonContext.Default.ListingDto);
            }

            case Ask.FilesStat:
            {
                var stat = await server.StatAsync(about.Path, cancellation).ConfigureAwait(false);
                return RpcReply.Of(stat is var (size, modified, folder) ? new StatDto { Found = true, Size = size, ModifiedUtc = modified, IsDirectory = folder } : new StatDto(), RemoteJsonContext.Default.StatDto);
            }

            case Ask.FilesMakeFolder:
                await server.CreateDirectoryAsync(about.Path, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesMakeFile:
                await server.CreateFileAsync(about.Path, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesRename:
                await server.RenameAsync(Entry(open, about), about.To ?? string.Empty, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesChangeMode:
                await server.ChangeModeAsync(Entry(open, about), about.Mode, cancellation).ConfigureAwait(false);
                break;

            // The browser walks a folder itself and removes what is in it first, so this removes one thing.
            case Ask.FilesRemove:
                await server.DeleteAsync(Entry(open, about), cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesCopy:
                await server.CopyAsync(new RemoteEntry(RemotePath.NameOf(about.Path), about.Path, 0, DateTime.MinValue, false, false, string.Empty), about.To ?? string.Empty, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesDeleteFile:
                await server.DeleteFileAsync(about.Path, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesDeletePart:
                await server.DeletePartAsync(about.Path, cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesRead:
                return new RpcReply(null, await server.ReadAsync(about.Path, Math.Clamp(about.Count, 0, MostRead), cancellation).ConfigureAwait(false));

            case Ask.FilesWrite:
                await server.WriteAsync(about.Path, call.Payload.ToArray(), cancellation).ConfigureAwait(false);
                break;

            case Ask.FilesOpenRead:
            {
                CopySource source = await server.OpenAsync(about.Path, cancellation).ConfigureAwait(false);
                int number = Interlocked.Increment(ref _last);
                if (_over || _reading.Count >= MostOpen || !_reading.TryAdd(number, source))
                {
                    await source.DisposeAsync().ConfigureAwait(false);
                    throw new IOException("Too many files are being read.");
                }

                return RpcReply.Of(new FileDto { Source = number, Size = source.Size, ModifiedUtc = source.ModifiedUtc, Permissions = source.Mode }, RemoteJsonContext.Default.FileDto);
            }

            case Ask.FilesReadAt:
            {
                if (!_reading.TryGetValue(about.Source, out CopySource? source)) throw new IOException("That file is not open.");
                var buffer = new byte[(int)Math.Clamp(Math.Min(about.Count, source.Size - about.Offset), 0, MostRead)];
                await source.ReadAsync(buffer, about.Offset, cancellation).ConfigureAwait(false);
                return new RpcReply(null, buffer);
            }

            case Ask.FilesReceive:
            {
                CopySource from;
                if (about.From != 0)
                    from = _reading.TryGetValue((int)about.Offset, out CopySource? other) ? other : throw new IOException("That file is not open.");
                else
                    from = new FromBrowser(channel, about);

                await server.ReceiveAsync(from, about.Path, position => _ = TellAsync(Ask.FilesProgress, about.Source, new ProgressDto { Position = position }),
                    added => _ = TellAsync(Ask.FilesProgress, about.Source, new ProgressDto { Added = added }), cancellation, part: about.To).ConfigureAwait(false);
                break;
            }

            default:
                throw new NotSupportedException($"This version of Elio does not know {call.Method}. Load the page again.");
        }

        return default(RpcReply);
    }

    private static RemoteEntry Entry(Open open, FileDto about)
    {
        EntryDto told = about.Entry ?? throw new InvalidDataException("No entry was named.");
        return open.Listed.TryGetValue(told.FullPath, out RemoteEntry? listed) && listed.IsSymbolicLink == told.IsSymbolicLink && listed.IsDirectory == told.IsDirectory
            ? listed
            : told.ToEntry();
    }

    private async Task TellAsync(string method, int target, ProgressDto? progress)
    {
        try
        {
            await channel.NotifyAsync(method, target, progress is null ? default : RpcReply.Of(progress, RemoteJsonContext.Default.ProgressDto).Value).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The browser has gone.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _over = true;
        foreach (int number in _reading.Keys)
            if (_reading.TryRemove(number, out CopySource? source)) await source.DisposeAsync().ConfigureAwait(false);
        foreach (int handle in _open.Keys)
            if (_open.TryRemove(handle, out Open? open)) open.Connection.Dispose();
    }

    /// <summary>A file the browser holds, read from it in pieces as the server takes it.</summary>
    internal sealed class FromBrowser(RpcChannel channel, FileDto about) : CopySource
    {
        private const int Piece = 256 * 1024;

        private readonly SemaphoreSlim _one = new(1, 1);
        private ReadOnlyMemory<byte> _held;
        private long _heldAt;

        public override long Size => about.Size;

        public override DateTime ModifiedUtc => about.ModifiedUtc;

        public override short? Mode => about.Permissions;

        public override async ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation)
        {
            await _one.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                while (buffer.Length > 0)
                {
                    if (offset < _heldAt || offset >= _heldAt + _held.Length)
                    {
                        // Much is asked for at a time, so that a round trip is not made for each small piece the server takes.
                        int count = (int)Math.Min(Piece, about.Size - offset);
                        if (count <= 0) throw GotShorter();
                        RpcReply reply = await channel.CallAsync(Ask.FilesSourceRead, about.Source,
                            RpcReply.Of(new FileDto { Offset = offset, Count = count }, RemoteJsonContext.Default.FileDto).Value, default, cancellation).ConfigureAwait(false);
                        if (reply.Payload.Length == 0) throw GotShorter();
                        (_held, _heldAt) = (reply.Payload, offset);
                    }

                    int start = (int)(offset - _heldAt);
                    int take = Math.Min(buffer.Length, _held.Length - start);
                    _held.Span.Slice(start, take).CopyTo(buffer.Span);
                    buffer = buffer[take..];
                    offset += take;
                }
            }
            finally
            {
                _one.Release();
            }
        }
    }
}
