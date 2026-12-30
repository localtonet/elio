using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Sockets;
using System.Net.WebSockets;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

// Remote screens across the connection. The program runs the session, whatever its protocol, and the browser is sent
// what changed of its picture and sends back what is done with the mouse and the keyboard. So there is one of these
// for Remote Desktop, VNC and a Mac's screen alike, and no protocol is spoken twice.

internal sealed class DesktopDto
{
    public int Handle { get; set; }
    public int Attempt { get; set; }

    // What to connect to.
    public int Way { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string User { get; set; } = string.Empty;
    public string? Password { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int ScaledWidth { get; set; }
    public int ScaledHeight { get; set; }
    public int Scale { get; set; }
    public DesktopQuality Quality { get; set; }
    public uint? KeyboardLayout { get; set; }
    public string? SharedFolder { get; set; }
    public bool AllowUnprotected { get; set; }
    public bool Drops { get; set; }

    // What the session is.
    public bool Unprotected { get; set; }
    public bool Scales { get; set; }
    public string? DropDrive { get; set; }
    public bool AtLoginWindow { get; set; }
    public string? Home { get; set; }

    // A piece of the picture, with where it goes and how large the whole now is.
    public int X { get; set; }
    public int Y { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public bool Ended { get; set; }
    public string? Error { get; set; }

    public RdpCursorKind Cursor { get; set; }

    // What a Mac has allowed.
    public bool Screen { get; set; }
    public bool Input { get; set; }

    public int? MaxWidth { get; set; }
    public int? FramesPerSecond { get; set; }
}

internal sealed class DesktopInputDto
{
    public const string Move = "move";
    public const string Button = "button";
    public const string Wheel = "wheel";
    public const string Key = "key";
    public const string Text = "text";
    public const string Release = "release";
    public const string Resize = "resize";
    public const string Pause = "pause";
    public const string Clipboard = "clipboard";
    public const string Paste = "paste";

    public string Kind { get; set; } = string.Empty;
    public int A { get; set; }
    public int B { get; set; }
    public int C { get; set; }
    public bool Yes { get; set; }

    /// <summary>For a key, what it types: null where that is not known, which is not the same as typing nothing.</summary>
    public string? Value { get; set; }
}

internal sealed class RemoteDesktopWay(RpcChannel channel, int handle, int port) : IDesktopWay
{
    public int Handle => handle;

    public int LocalPort => port;

    public Task ConnectAsync(TcpClient client, CancellationToken cancellation) =>
        throw new NotSupportedException("The way is on the computer that runs Elio.");

    public async Task<bool> IsMacAsync(CancellationToken cancellation)
    {
        RpcReply reply = await channel.CallAsync(Ask.DesktopWayMac, handle, null, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.AnswerDto).Yes;
    }

    // The program keeps it up as long as a desktop goes through it.
    public void Dispose() => _ = channel.NotifyAsync(Ask.DesktopWayClose, handle);
}

/// <summary>A remote screen as the browser holds it.</summary>
internal class RemoteDesktop : IRdpSession
{
    private readonly ConcurrentDictionary<int, RemoteDesktop> _open;
    private readonly RpcChannel _channel;
    private readonly int _handle;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[] _picture = [];
    private int _width;
    private int _height;
    private RdpRect? _changed;
    private bool _paused;

    public RemoteDesktop(ConcurrentDictionary<int, RemoteDesktop> open, RpcChannel channel, DesktopDto opened)
    {
        (_open, _channel, _handle, Scales, DropDrive) = (open, channel, opened.Handle, opened.Scales, opened.DropDrive);
        open[opened.Handle] = this;
    }

    public event Action? FrameChanged;

    public event Action<RdpCursorKind, RdpCursor?>? CursorChanged;

    public Task Completion => _done.Task;

    public bool HasPicture
    {
        get
        {
            lock (_gate) return _width > 0;
        }
    }

    public bool Scales { get; }

    public string? DropDrive { get; }

    public void Start() => _ = ShowAsync();

    public void ReadFrame(RdpFrameReader reader)
    {
        lock (_gate)
        {
            if (_changed is not { } changed) return;
            _changed = null;
            reader(_picture, _width, _height, changed);
        }
    }

    public void MouseMove(int x, int y) => Send(new() { Kind = DesktopInputDto.Move, A = x, B = y });

    public void MouseButton(RdpPointerButton button, bool pressed) => Send(new() { Kind = DesktopInputDto.Button, A = (int)button, Yes = pressed });

    public void Wheel(bool vertical, int units) => Send(new() { Kind = DesktopInputDto.Wheel, A = units, Yes = vertical });

    public virtual void Key(int scancode, bool pressed) => Send(new() { Kind = DesktopInputDto.Key, A = scancode, Yes = pressed });

    public virtual void Key(int scancode, string? symbol, bool pressed) => Send(new() { Kind = DesktopInputDto.Key, A = scancode, Yes = pressed, Value = symbol });

    public void Text(string text) => Send(new() { Kind = DesktopInputDto.Text, Value = text });

    public virtual void ReleaseAll() => Send(new() { Kind = DesktopInputDto.Release });

    public void Resize(int width, int height, int scale = 100) => Send(new() { Kind = DesktopInputDto.Resize, A = width, B = height, C = scale });

    public bool Paused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            Send(new() { Kind = DesktopInputDto.Pause, Yes = value });
        }
    }

    public void ShowCursor(RdpCursorKind kind, RdpCursor? cursor) => CursorChanged?.Invoke(kind, cursor);

    public virtual void SetAccess(MacScreenAccess access)
    {
    }

    protected void Send(DesktopInputDto input) =>
        _ = _channel.NotifyAsync(Ask.DesktopInput, _handle, RpcReply.Of(input, RemoteJsonContext.Default.DesktopInputDto).Value);

    // One piece is asked for when the one before it has been taken in, so a slow connection shows fewer pictures and
    // never falls behind.
    private async Task ShowAsync()
    {
        try
        {
            await _channel.CallAsync(Ask.DesktopStart, _handle, null, default, _stop.Token).ConfigureAwait(false);
            while (!_stop.IsCancellationRequested)
            {
                RpcReply reply = await _channel.CallAsync(Ask.DesktopFrame, _handle, null, default, _stop.Token).ConfigureAwait(false);
                DesktopDto piece = reply.Read(RemoteJsonContext.Default.DesktopDto);
                if (piece.Ended)
                {
                    if (piece.Error is null) _done.TrySetResult();
                    else _done.TrySetException(new IOException(piece.Error));
                    return;
                }

                Take(piece, reply.Payload);
                FrameChanged?.Invoke();
            }

            _done.TrySetResult();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _done.TrySetResult();
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            _done.TrySetException(ex);
        }
    }

    private void Take(DesktopDto piece, ReadOnlyMemory<byte> packed)
    {
        lock (_gate)
        {
            if (piece.ScreenWidth != _width || piece.ScreenHeight != _height)
            {
                if (piece.ScreenWidth is <= 0 or > 16384 || piece.ScreenHeight is <= 0 or > 16384) throw new InvalidDataException("A picture of no desktop's size.");
                (_width, _height) = (piece.ScreenWidth, piece.ScreenHeight);
                _picture = new byte[_width * _height * 4];
                _changed = null;
            }

            if (piece.X < 0 || piece.Y < 0 || piece.Width <= 0 || piece.Height <= 0 || piece.X + piece.Width > _width || piece.Y + piece.Height > _height)
                throw new InvalidDataException("A piece that is not on the picture.");

            using var unpacked = new DeflateStream(new MemoryStream(packed.ToArray()), CompressionMode.Decompress);
            for (int row = 0; row < piece.Height; row++)
                unpacked.ReadExactly(_picture, ((piece.Y + row) * _width + piece.X) * 4, piece.Width * 4);

            var rect = new RdpRect(piece.X, piece.Y, piece.Width, piece.Height);
            _changed = _changed is { } before ? before.Union(rect) : rect;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_open.TryRemove(new(_handle, this))) return;

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _channel.CallAsync(Ask.DesktopClose, _handle, null, default, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Without a connection the program has closed it already.
        }

        _done.TrySetResult();
    }
}

/// <summary>A Remote Desktop whose drive for dropped files is on the computer that runs Elio.</summary>
internal sealed class RemoteRdpDesktop(ConcurrentDictionary<int, RemoteDesktop> open, RpcChannel channel, RemoteFiles files, DesktopDto opened)
    : RemoteDesktop(open, channel, opened), IDropSession
{
    private readonly RpcChannel _way = channel;
    private readonly int _desktop = opened.Handle;

    public async Task<FileConnection> OpenDropAsync(CancellationToken cancellation)
    {
        RpcReply reply = await _way.CallAsync(Ask.DesktopDrop, _desktop, null, default, cancellation).ConfigureAwait(false);
        return files.Opened(_way, reply.Read(RemoteJsonContext.Default.FilesOpenedDto));
    }
}

internal sealed class RemoteVncDesktop(ConcurrentDictionary<int, RemoteDesktop> open, RpcChannel channel, DesktopDto opened)
    : RemoteDesktop(open, channel, opened), IVncSession
{
    public bool Unprotected { get; } = opened.Unprotected;
}

internal sealed class RemoteMacDesktop(ConcurrentDictionary<int, RemoteDesktop> open, RpcChannel channel, DesktopDto opened)
    : RemoteDesktop(open, channel, opened), IMacScreenSession
{
    public event Action<MacScreenAccess>? AccessChanged;

    public bool AtLoginWindow { get; } = opened.AtLoginWindow;

    public string Home { get; } = opened.Home ?? string.Empty;

    public override void SetAccess(MacScreenAccess access) => AccessChanged?.Invoke(access);

    public Func<bool>? Pasting { get; set; }

    public event Action<string>? ClipboardReceived;

    public void TakeClipboard(string text) => ClipboardReceived?.Invoke(text);

    public void Paste() => Send(new() { Kind = DesktopInputDto.Paste });

    public void SetClipboard(string text)
    {
        // As much as the program passes on to a Mac.
        if (System.Text.Encoding.UTF8.GetByteCount(text) is > 0 and <= 1_000_000) Send(new() { Kind = DesktopInputDto.Clipboard, Value = text });
    }

    // Command+V is looked at here, where the key is pressed and where the clipboard is.
    private bool _command;

    public override void Key(int scancode, bool pressed)
    {
        if (!KeptForPaste(scancode, pressed)) base.Key(scancode, pressed);
    }

    public override void Key(int scancode, string? symbol, bool pressed)
    {
        if (!KeptForPaste(scancode, pressed)) base.Key(scancode, symbol, pressed);
    }

    public override void ReleaseAll()
    {
        _command = false;
        base.ReleaseAll();
    }

    private bool KeptForPaste(int scancode, bool pressed)
    {
        if (scancode == IMacScreenSession.CommandKey) _command = pressed;
        return pressed && scancode == IMacScreenSession.VKey && _command && Pasting?.Invoke() == true;
    }
}

/// <summary>The program's side of the remote screens of one browser. They end with the connection to it.</summary>
internal sealed class SessionDesktops(RpcChannel channel) : IAsyncDisposable
{
    // More screens than anyone watches at once.
    private const int Most = 32;

    // The most of the picture that goes in one message.
    private const int MostPixels = 1024 * 1024;

    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(30);

    private readonly ConcurrentDictionary<int, IDesktopWay> _ways = new();
    private readonly ConcurrentDictionary<int, Shown> _shown = new();
    private int _last;
    private volatile bool _over;

    public async Task<int> KeepAsync(IDesktopWay way)
    {
        int handle = Interlocked.Increment(ref _last);
        if (_over || _ways.Count >= Most)
        {
            way.Dispose();
            throw new InvalidOperationException("This connection cannot take another desktop.");
        }

        _ways[handle] = way;
        if (_over) await DisposeAsync().ConfigureAwait(false);
        return handle;
    }

    public IDesktopWay? Way(int handle) => handle == 0 ? null : _ways.TryGetValue(handle, out IDesktopWay? way) ? way : throw new IOException("That way is closed.");

    public async Task<RpcReply> KeepAsync(IRdpSession session)
    {
        int handle = Interlocked.Increment(ref _last);
        var shown = new Shown(session);
        if (_over || _shown.Count >= Most)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("This connection cannot take another desktop.");
        }

        _shown[handle] = shown;
        session.FrameChanged += shown.Signal;
        session.CursorChanged += (kind, cursor) => _ = TellAsync(Ask.DesktopCursor, handle,
            new DesktopDto { Cursor = kind, Width = cursor?.Width ?? 0, Height = cursor?.Height ?? 0, X = cursor?.HotspotX ?? 0, Y = cursor?.HotspotY ?? 0 }, cursor?.Rgba);
        if (session is IMacScreenSession mac)
        {
            mac.AccessChanged += access => _ = TellAsync(Ask.DesktopAccess, handle, new DesktopDto { Screen = access.Screen, Input = access.Input }, null);
            mac.ClipboardReceived += text => _ = TellAsync(Ask.DesktopClipboard, handle, new DesktopDto(), System.Text.Encoding.UTF8.GetBytes(text));
        }
        if (_over) await DisposeAsync().ConfigureAwait(false);

        var about = new DesktopDto
        {
            Handle = handle,
            Scales = session.Scales,
            DropDrive = session.DropDrive,
            Unprotected = session is IVncSession { Unprotected: true },
            AtLoginWindow = session is IMacScreenSession { AtLoginWindow: true },
            Home = (session as IMacScreenSession)?.Home,
        };
        return RpcReply.Of(about, RemoteJsonContext.Default.DesktopDto);
    }

    /// <summary>Answers a call about a screen or a way that is open, or returns null for any other.</summary>
    public async Task<RpcReply?> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        switch (call.Method)
        {
            // Nothing is waited for before what was done is passed on, so it arrives in the order it was done in.
            case Ask.DesktopInput:
                if (_shown.TryGetValue(call.Target, out Shown? used)) Apply(used.Session, call.Read(RemoteJsonContext.Default.DesktopInputDto));
                return default(RpcReply);

            case Ask.DesktopStart:
                Find(call.Target).Session.Start();
                return default(RpcReply);

            case Ask.DesktopFrame:
                return await Find(call.Target).NextAsync(cancellation).ConfigureAwait(false);

            case Ask.DesktopClose:
                if (_shown.TryRemove(call.Target, out Shown? closing)) await closing.Session.DisposeAsync().ConfigureAwait(false);
                return default(RpcReply);

            case Ask.DesktopWayMac:
                return RpcReply.Of(new AnswerDto { Yes = await Way(call.Target)!.IsMacAsync(cancellation).ConfigureAwait(false) }, RemoteJsonContext.Default.AnswerDto);

            case Ask.DesktopWayClose:
                if (_ways.TryRemove(call.Target, out IDesktopWay? way)) await Task.Run(way.Dispose, CancellationToken.None).ConfigureAwait(false);
                return default(RpcReply);

            default:
                return null;
        }
    }

    /// <summary>The folder behind the drive that a desktop has for dropped files.</summary>
    public string DropFolder(int handle) => Find(handle).Session.DropFolder ?? throw new IOException("That desktop has no drive for dropped files.");

    private Shown Find(int handle) => _shown.TryGetValue(handle, out Shown? shown) ? shown : throw new IOException("That desktop is closed.");

    private static void Apply(IRdpSession session, DesktopInputDto input)
    {
        switch (input.Kind)
        {
            case DesktopInputDto.Move: session.MouseMove(input.A, input.B); break;
            case DesktopInputDto.Button: session.MouseButton((RdpPointerButton)input.A, input.Yes); break;
            case DesktopInputDto.Wheel: session.Wheel(input.Yes, input.A); break;
            case DesktopInputDto.Key when input.Value is { } symbol: session.Key(input.A, symbol, input.Yes); break;
            case DesktopInputDto.Key: session.Key(input.A, input.Yes); break;
            case DesktopInputDto.Text: session.Text(input.Value ?? string.Empty); break;
            case DesktopInputDto.Release: session.ReleaseAll(); break;
            case DesktopInputDto.Resize: session.Resize(input.A, input.B, input.C); break;
            case DesktopInputDto.Pause when session is MacScreenSession mac: mac.Paused = input.Yes; break;
            case DesktopInputDto.Clipboard when session is IMacScreenSession mac && input.Value is { } copied: mac.SetClipboard(copied); break;
            case DesktopInputDto.Paste when session is IMacScreenSession mac: mac.Paste(); break;
        }
    }

    private async Task TellAsync(string method, int handle, DesktopDto about, byte[]? payload)
    {
        try
        {
            await channel.NotifyAsync(method, handle, RpcReply.Of(about, RemoteJsonContext.Default.DesktopDto).Value, payload).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The tab went away. Nobody is left to tell.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _over = true;
        foreach (int handle in _shown.Keys)
            if (_shown.TryRemove(handle, out Shown? shown)) await shown.Session.DisposeAsync().ConfigureAwait(false);
        foreach (int handle in _ways.Keys)
            if (_ways.TryRemove(handle, out IDesktopWay? way)) await Task.Run(way.Dispose).ConfigureAwait(false);
    }

    /// <summary>One screen, with a copy of its picture for what has not been sent yet.</summary>
    private sealed class Shown(IRdpSession session)
    {
        private readonly SemaphoreSlim _something = new(0, 1);
        private readonly Lock _gate = new();
        private byte[] _picture = [];
        private int _width;
        private int _height;
        private RdpRect? _unsent;

        public IRdpSession Session => session;

        public void Signal()
        {
            lock (_gate)
                if (_something.CurrentCount == 0) _something.Release();
        }

        /// <summary>The next piece of the picture, or word that the session is over. One at a time.</summary>
        public async Task<RpcReply> NextAsync(CancellationToken cancellation)
        {
            while (true)
            {
                session.ReadFrame(Keep);
                if (_unsent is { } unsent) return Cut(unsent);
                if (session.Completion.IsCompleted)
                {
                    var over = new DesktopDto { Ended = true, Error = session.Completion.Exception?.GetBaseException().Message };
                    return RpcReply.Of(over, RemoteJsonContext.Default.DesktopDto);
                }

                using var given = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                Task signalled = _something.WaitAsync(given.Token);
                await Task.WhenAny(signalled, session.Completion).ConfigureAwait(false);
                await given.CancelAsync().ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();

                // Changes that come close together go out together.
                await Task.Delay(Pace, cancellation).ConfigureAwait(false);
            }
        }

        private void Keep(ReadOnlySpan<byte> pixels, int width, int height, RdpRect changed)
        {
            if (width != _width || height != _height)
            {
                (_width, _height) = (width, height);
                _picture = new byte[width * height * 4];
                changed = new RdpRect(0, 0, width, height);
                _unsent = null;
            }

            int left = Math.Clamp(changed.X, 0, width), top = Math.Clamp(changed.Y, 0, height);
            int right = Math.Clamp(changed.X + changed.Width, left, width), bottom = Math.Clamp(changed.Y + changed.Height, top, height);
            if (right == left || bottom == top) return;

            for (int row = top; row < bottom; row++)
            {
                int from = (row * width + left) * 4;
                pixels.Slice(from, (right - left) * 4).CopyTo(_picture.AsSpan(from));
            }

            var rect = new RdpRect(left, top, right - left, bottom - top);
            _unsent = _unsent is { } before ? before.Union(rect) : rect;
        }

        private RpcReply Cut(RdpRect rect)
        {
            int rows = Math.Max(1, MostPixels / rect.Width);
            if (rect.Height > rows)
            {
                _unsent = rect with { Y = rect.Y + rows, Height = rect.Height - rows };
                rect = rect with { Height = rows };
            }
            else
            {
                _unsent = null;
            }

            using var packed = new MemoryStream();
            using (var packing = new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (int row = 0; row < rect.Height; row++)
                    packing.Write(_picture, ((rect.Y + row) * _width + rect.X) * 4, rect.Width * 4);
            }

            var piece = new DesktopDto { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, ScreenWidth = _width, ScreenHeight = _height };
            return new RpcReply(RpcReply.Of(piece, RemoteJsonContext.Default.DesktopDto).Value, packed.ToArray());
        }
    }
}
