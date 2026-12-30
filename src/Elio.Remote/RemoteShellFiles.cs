using System.Collections.Concurrent;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

// What is asked about files worked on through a shell, and what comes back. One shape for all, as for the other files.
internal sealed class ShellDto
{
    public int Handle { get; set; }
    public string? Path { get; set; }
    public string? To { get; set; }
    public string? User { get; set; }
    public string? Text { get; set; }

    /// <summary>The password sudo is to be given from now on. Sent only when a new one was entered.</summary>
    public string? Password { get; set; }

    public int? Mode { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public bool Yes { get; set; }
    public bool IsDirectory { get; set; }
    public bool? Waits { get; set; }

    /// <summary>The number the browser gave the file it is sending, or the one it is filling.</summary>
    public int Source { get; set; }

    public List<EntryDto>? Entries { get; set; }
    public int NotShown { get; set; }
    public string[]? Special { get; set; }
    public CommandResultDto? Result { get; set; }
}

/// <summary>Files of a server worked on through its shell, by the program that serves the browser.</summary>
internal sealed class RemoteShellFiles : IShellFiles
{
    private const int MostAtOnce = RpcChannel.LargestMessage / 2;

    private readonly RemoteFiles _files;
    private readonly RpcChannel _channel;
    private readonly ShellSudo? _sudo;
    private readonly Func<CancellationToken, Task<int>>? _open;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _handle;
    private int _sent;
    private volatile bool _lost;
    private volatile bool _disposed;

    /// <param name="open">Gets the number of one that is not open yet, for the files of a terminal, which open when first used.</param>
    public RemoteShellFiles(RemoteFiles files, RpcChannel channel, ShellSudo? sudo, int handle, Func<CancellationToken, Task<int>>? open = null)
    {
        (_files, _channel, _sudo, _handle, _open) = (files, channel, sudo, handle, open);
        if (handle != 0) _files.Watch(handle, this);
    }

    public bool IsConnected => !_disposed && !_lost && !_channel.Closed.IsCancellationRequested;

    public string? SudoUser => _sudo?.User;

    internal void Lose() => _lost = true;

    private async Task<int> HandleAsync(CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle != 0) return _handle;

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_handle == 0)
            {
                _handle = await _open!(cancellation).ConfigureAwait(false);
                _files.Watch(_handle, this);
            }

            return _handle;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RpcReply> CallAsync(string method, ShellDto about, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
    {
        int handle = await HandleAsync(cancellation).ConfigureAwait(false);
        if (_sudo is { } sudo && sudo.Tries != _sent)
        {
            (_sent, about.Password) = (sudo.Tries, sudo.Password);
        }

        return await _channel.CallAsync(method, handle, RpcReply.Of(about, RemoteJsonContext.Default.ShellDto).Value, payload, cancellation).ConfigureAwait(false);
    }

    private async Task<ShellDto> AskAsync(string method, ShellDto about, CancellationToken cancellation) =>
        (await CallAsync(method, about, default, cancellation).ConfigureAwait(false)).Read(RemoteJsonContext.Default.ShellDto);

    private Task DoAsync(string method, ShellDto about, CancellationToken cancellation) => CallAsync(method, about, default, cancellation);

    public async Task<ShellFacts> OpenAsync(CancellationToken cancellation)
    {
        ShellDto facts = await AskAsync(Ask.ShellStart, new ShellDto(), cancellation).ConfigureAwait(false);
        return new ShellFacts(facts.User ?? string.Empty, facts.Path ?? "/");
    }

    public async Task<ShellListing> ListAsync(string path, CancellationToken cancellation)
    {
        ShellDto listing = await AskAsync(Ask.ShellList, new ShellDto { Path = path }, cancellation).ConfigureAwait(false);
        return new ShellListing([.. (listing.Entries ?? []).Select(e => e.ToEntry())], listing.NotShown, new HashSet<string>(listing.Special ?? [], StringComparer.Ordinal));
    }

    public async Task<ShellStat?> StatAsync(string path, CancellationToken cancellation)
    {
        ShellDto stat = await AskAsync(Ask.ShellStat, new ShellDto { Path = path }, cancellation).ConfigureAwait(false);
        return stat.Yes ? new ShellStat(stat.Size, stat.ModifiedUtc, stat.IsDirectory) : null;
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellation) => DoAsync(Ask.ShellMakeFolder, new ShellDto { Path = path }, cancellation);

    public async Task<string> CreatePrivateFolderAsync(string name, CancellationToken cancellation) =>
        (await AskAsync(Ask.ShellPrivateFolder, new ShellDto { Path = name }, cancellation).ConfigureAwait(false)).Path ?? throw new InvalidDataException("No folder came back.");

    public async Task<string?> FolderOfTerminalAsync(string? known, CancellationToken cancellation) =>
        (await AskAsync(Ask.ShellFolderOfTerminal, new ShellDto { Path = known }, cancellation).ConfigureAwait(false)).Path;

    public async Task<bool?> DoesShellWaitAsync(CancellationToken cancellation) =>
        (await AskAsync(Ask.ShellWaits, new ShellDto(), cancellation).ConfigureAwait(false)).Waits;

    public Task CreateFileAsync(string path, CancellationToken cancellation) => DoAsync(Ask.ShellMakeFile, new ShellDto { Path = path }, cancellation);

    public Task MoveAsync(string from, string to, CancellationToken cancellation) => DoAsync(Ask.ShellMove, new ShellDto { Path = from, To = to }, cancellation);

    public Task DeleteAsync(string path, bool folderWithContents, CancellationToken cancellation) =>
        DoAsync(Ask.ShellDelete, new ShellDto { Path = path, Yes = folderWithContents }, cancellation);

    public Task ChangeModeAsync(string path, int mode, CancellationToken cancellation) => DoAsync(Ask.ShellChangeMode, new ShellDto { Path = path, Mode = mode }, cancellation);

    public async Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation) =>
        (await CallAsync(Ask.ShellRead, new ShellDto { Path = path, Size = Math.Min(limit, MostAtOnce) }, default, cancellation).ConfigureAwait(false)).Payload.ToArray();

    public async Task<ShellStat> DownloadAsync(string path, Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, long atMost = long.MaxValue)
    {
        using RemoteFiles.Receiving receiving = _files.Receive(target, add, limits);
        ShellDto found = await AskAsync(Ask.ShellDownload, new ShellDto { Path = path, Size = atMost, Source = receiving.Number }, cancellation).ConfigureAwait(false);
        return new ShellStat(found.Size, found.ModifiedUtc, found.IsDirectory);
    }

    public Task WriteAsync(string path, byte[] data, CancellationToken cancellation)
    {
        if (data.Length > MostAtOnce) throw new IOException(L.T("This file is too large to be saved from the browser."));

        return CallAsync(Ask.ShellWrite, new ShellDto { Path = path }, data, cancellation);
    }

    public async Task UploadAsync(Stream source, long length, string path, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, int? mode = null)
    {
        using RemoteFiles.Sending sending = _files.Send(new Held(source, length), static _ => { }, add, limits);
        await DoAsync(Ask.ShellUpload, new ShellDto { Path = path, Size = length, Mode = mode, Source = sending.Number }, cancellation).ConfigureAwait(false);
    }

    public async Task<CommandResult> RunCommandAsync(string commandLine, CancellationToken cancellation)
    {
        ShellDto ran = await AskAsync(Ask.ShellRun, new ShellDto { Text = commandLine }, cancellation).ConfigureAwait(false);
        return RemoteConnector.Result(ran.Result ?? throw new InvalidDataException("The command came back without a result."));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle == 0) return;

        _files.Forget(_handle);
        _ = TellClosedAsync(_handle);
    }

    private async Task TellClosedAsync(int handle)
    {
        try
        {
            await _channel.NotifyAsync(Ask.ShellClose, handle, default).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Without a connection the program has closed it already.
        }
    }

    // What the browser sends, from where the stream stood when it was handed over.
    private sealed class Held(Stream source, long length) : CopySource
    {
        private readonly long _start = source.CanSeek ? source.Position : 0;

        public override long Size => length;

        public override DateTime ModifiedUtc => DateTime.MinValue;

        public override async ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation)
        {
            if (source.CanSeek && source.Position != _start + offset) source.Position = _start + offset;
            await source.ReadExactlyAsync(buffer, cancellation).ConfigureAwait(false);
        }
    }
}

/// <summary>The program's side of the files one browser works on through a shell.</summary>
internal sealed class SessionShellFiles(RpcChannel channel, Func<string?, CancellationToken, Task<string?>> reveal) : IAsyncDisposable
{
    private const int MostOpen = 64;
    private const int MostAtOnce = RpcChannel.LargestMessage / 2;

    private readonly ConcurrentDictionary<int, Open> _open = new();
    private int _last;
    private volatile bool _over;

    /// <param name="Owned">Whether closing it here ends it. The files of a terminal end with the terminal.</param>
    private sealed record Open(IShellFiles Files, ShellSudo? Sudo, bool Owned);

    public RpcReply Keep(IShellFiles files, ShellSudo? sudo, bool owned)
    {
        int handle = Interlocked.Increment(ref _last);
        if (_over || _open.Count >= MostOpen || !_open.TryAdd(handle, new Open(files, sudo, owned)))
        {
            if (owned) files.Dispose();
            throw new InvalidOperationException("This connection cannot take more file connections.");
        }

        return Reply(new ShellDto { Handle = handle });
    }

    /// <summary>Does what is asked of these files. Null for what is not about them.</summary>
    public async Task<RpcReply?> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        if (!call.Method.StartsWith("sh.", StringComparison.Ordinal) || call.Method is Ask.ShellOpen or Ask.ShellOver) return null;

        if (call.Method == Ask.ShellClose)
        {
            if (_open.TryRemove(call.Target, out Open? closing) && closing.Owned) closing.Files.Dispose();
            return default(RpcReply);
        }

        if (!_open.TryGetValue(call.Target, out Open? open)) throw new IOException("That file connection is closed.");

        ShellDto about = call.Read(RemoteJsonContext.Default.ShellDto);
        if (about.Password is not null && open.Sudo is { } sudo) sudo.UsePassword(await reveal(about.Password, cancellation).ConfigureAwait(false) ?? string.Empty);

        try
        {
            return await DoAsync(open.Files, call, about, cancellation).ConfigureAwait(false);
        }
        catch when (!open.Files.IsConnected)
        {
            await TellAsync(Ask.ShellLost, call.Target, default).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<RpcReply> DoAsync(IShellFiles files, RpcCall call, ShellDto about, CancellationToken cancellation)
    {
        string path = about.Path ?? string.Empty;
        switch (call.Method)
        {
            case Ask.ShellStart:
            {
                ShellFacts facts = await files.OpenAsync(cancellation).ConfigureAwait(false);
                return Reply(new ShellDto { User = facts.User, Path = facts.StartPath });
            }

            case Ask.ShellList:
            {
                ShellListing listing = await files.ListAsync(path, cancellation).ConfigureAwait(false);
                return Reply(new ShellDto { Entries = [.. listing.Entries.Select(EntryDto.Of)], NotShown = listing.NotShown, Special = [.. listing.Special] });
            }

            case Ask.ShellStat:
            {
                ShellStat? stat = await files.StatAsync(path, cancellation).ConfigureAwait(false);
                return Reply(stat is { } found ? new ShellDto { Yes = true, Size = found.Size, ModifiedUtc = found.ModifiedUtc, IsDirectory = found.IsDirectory } : new ShellDto());
            }

            case Ask.ShellMakeFolder:
                await files.CreateDirectoryAsync(path, cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellPrivateFolder:
                return Reply(new ShellDto { Path = await files.CreatePrivateFolderAsync(path, cancellation).ConfigureAwait(false) });

            case Ask.ShellFolderOfTerminal:
                return Reply(new ShellDto { Path = await files.FolderOfTerminalAsync(about.Path, cancellation).ConfigureAwait(false) });

            case Ask.ShellWaits:
                return Reply(new ShellDto { Waits = await files.DoesShellWaitAsync(cancellation).ConfigureAwait(false) });

            case Ask.ShellMakeFile:
                await files.CreateFileAsync(path, cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellMove:
                await files.MoveAsync(path, about.To ?? string.Empty, cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellDelete:
                await files.DeleteAsync(path, about.Yes, cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellChangeMode:
                await files.ChangeModeAsync(path, about.Mode ?? 0, cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellRead:
                return new RpcReply(null, await files.ReadAsync(path, (int)Math.Clamp(about.Size, 0, MostAtOnce), cancellation).ConfigureAwait(false));

            case Ask.ShellWrite:
                await files.WriteAsync(path, call.Payload.ToArray(), cancellation).ConfigureAwait(false);
                return default;

            case Ask.ShellDownload:
            {
                using var sink = new SinkStream(channel, about.Source, cancellation);
                ShellStat copied = await files.DownloadAsync(path, sink, static _ => { }, null, cancellation, about.Size).ConfigureAwait(false);
                await sink.DrainAsync().ConfigureAwait(false);
                return Reply(new ShellDto { Size = copied.Size, ModifiedUtc = copied.ModifiedUtc, IsDirectory = copied.IsDirectory });
            }

            case Ask.ShellUpload:
            {
                await using var held = new SessionFiles.FromBrowser(channel, new FileDto { Source = about.Source, Size = about.Size });
                using var source = new SourceStream(held, cancellation);
                await files.UploadAsync(source, about.Size, path,
                    added => _ = TellAsync(Ask.FilesProgress, about.Source, new ProgressDto { Added = added }), null, cancellation, about.Mode).ConfigureAwait(false);
                return default;
            }

            case Ask.ShellRun:
            {
                CommandResult result = await files.RunCommandAsync(about.Text ?? string.Empty, cancellation).ConfigureAwait(false);
                return Reply(new ShellDto { Result = RemoteSession.Dto(result) });
            }

            default:
                throw new NotSupportedException($"This version of Elio does not know {call.Method}. Load the page again.");
        }
    }

    private static RpcReply Reply(ShellDto answer) => RpcReply.Of(answer, RemoteJsonContext.Default.ShellDto);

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

    public ValueTask DisposeAsync()
    {
        _over = true;
        foreach (int handle in _open.Keys)
            if (_open.TryRemove(handle, out Open? open) && open.Owned) open.Files.Dispose();
        return ValueTask.CompletedTask;
    }

    // A file the browser holds, as the stream an upload reads from. The thread that sends to the server is its own and
    // waits there for the browser.
    private sealed class SourceStream(CopySource source, CancellationToken cancellation) : ReadOnlyStream
    {
        private long _at;

        public override long Length => source.Size;

        public override int Read(Span<byte> buffer)
        {
            var piece = new byte[(int)Math.Min(buffer.Length, source.Size - _at)];
            if (piece.Length == 0) return 0;

            source.ReadAsync(piece, _at, cancellation).AsTask().GetAwaiter().GetResult();
            piece.CopyTo(buffer);
            _at += piece.Length;
            return piece.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var piece = buffer[..(int)Math.Min(buffer.Length, source.Size - _at)];
            if (piece.Length == 0) return 0;

            await source.ReadAsync(piece, _at, cancellation).ConfigureAwait(false);
            _at += piece.Length;
            return piece.Length;
        }
    }

    private abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Where a download goes: to the browser, a quarter of a megabyte at a time. The next is read from the server only
    // once the browser has taken this one, so nothing piles up here.
    private sealed class SinkStream(RpcChannel channel, int number, CancellationToken cancellation) : Stream
    {
        private const int Piece = 256 * 1024;

        private readonly byte[] _held = new byte[Piece];
        private int _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int take = Math.Min(buffer.Length, Piece - _length);
                buffer[..take].CopyTo(_held.AsSpan(_length));
                _length += take;
                buffer = buffer[take..];
                if (_length == Piece) DrainAsync().GetAwaiter().GetResult();
            }
        }

        public async Task DrainAsync()
        {
            if (_length == 0) return;

            byte[] piece = _held.AsSpan(0, _length).ToArray();
            _length = 0;
            await channel.CallAsync(Ask.FilesSinkWrite, number, null, piece, cancellation).ConfigureAwait(false);
        }
    }
}
