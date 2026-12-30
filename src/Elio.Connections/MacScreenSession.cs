using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// A Mac's screen as the desktop view knows one: pictures in, pointer and keys out. The messages are described in
/// src/Elio.MacHost/main.swift.
/// </summary>
public sealed class MacScreenSession : IMacScreenSession
{
    private const byte Size = 1, Frame = 2, Allowed = 3, Pong = 4, Failure = 5, Ping = 7, WholePicture = 8, Arrived = 9, Copied = 10;
    private const int LargestMessage = 32 << 20;
    private const ushort Command = 55, LetterV = 9;

    private readonly MacScreenLink _link;
    private readonly Func<int, int, IVideoDecoder> _decoders;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<byte> _buttons = [];
    private byte[] _front = [];
    private byte[] _back = [];
    private int _width;
    private int _height;
    private bool _fresh;
    private bool _paused;

    // Pictures that came while nobody was looking: how many of them the Mac has yet to be told of, and whether any were
    // passed over, which leaves the decoder nothing to go on from until a whole one comes.
    private int _untold;
    private bool _missed;
    private int _x, _y;
    private double _wheelX, _wheelY;
    private volatile bool _closing;
    private int _started;
    private StreamLog? _log;

    public MacScreenSession(MacScreenLink link, Func<int, int, IVideoDecoder> decoders)
    {
        _link = link;
        _decoders = decoders;
    }

    public event Action? FrameChanged;

    public event Action<RdpCursorKind, RdpCursor?>? CursorChanged;

    /// <summary>Raised off the UI thread, first as soon as the helper answers and then whenever the answer changes.</summary>
    public event Action<MacScreenAccess>? AccessChanged;

    /// <summary>Raised off the UI thread with text that was copied on the Mac.</summary>
    public event Action<string>? ClipboardReceived;

    /// <summary>Whether this is the login window, which goes when somebody logs in.</summary>
    public bool AtLoginWindow => _link.AtLoginWindow;

    /// <summary>The account's home folder on the Mac.</summary>
    public string Home => _link.Home;

    /// <summary>
    /// Asked when Command+V is pressed, before the Mac hears of it. True keeps it from the Mac, for something to be
    /// brought there first: <see cref="Paste"/> then presses it.
    /// </summary>
    public Func<bool>? Pasting { get; set; }

    public Task Completion => _completion.Task;

    /// <summary>
    /// Nobody can see the picture: the app is not on the phone's screen. The Mac is not told that its pictures have come
    /// then, and so stops sending after the first few. It goes on from a whole picture afterwards.
    /// </summary>
    public bool Paused
    {
        get
        {
            lock (_gate) return _paused;
        }

        set
        {
            lock (_gate)
            {
                if (_paused == value) return;
                _paused = value;
                if (value) return;

                // Asked for before there is room again, or the first to be sent would still build on those passed over.
                Send(WholePicture, []);
                for (; _untold > 0; _untold--) Send(Arrived, []);
            }
        }
    }

    // Whether a picture that came is to be drawn.
    private bool Wanted(bool whole, ref IVideoDecoder decoder)
    {
        lock (_gate)
        {
            if (_paused)
            {
                _untold++;
                _missed = true;
                return false;
            }
        }

        if (!_missed) return true;
        if (!whole)
        {
            Send(Arrived, []);
            return false;
        }

        // The system may have taken the decoder from an app that was not on the screen, so there is a new one to go on with.
        _missed = false;
        decoder.Dispose();
        decoder = _decoders(_width, _height);
        return true;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        // The picture carries the Mac's own pointer, so a second one here would only trail or lead it.
        CursorChanged?.Invoke(RdpCursorKind.Hidden, null);

        Send(1, Encoding.ASCII.GetBytes(_link.Token));
        _ = Task.Run(WriteAsync);

        if (Environment.GetEnvironmentVariable("ELIO_SCREEN_LOG") is { Length: > 0 } log)
        {
            _log = new StreamLog(log);
            _ = Task.Run(PingAsync);
        }

        // A thread of its own, which the decoder stays on for as long as it lives.
        new Thread(Read) { IsBackground = true, Name = "Mac screen" }.Start();
    }

    private void Read()
    {
        IVideoDecoder? decoder = null;
        try
        {
            var header = new byte[5];
            byte[] body = new byte[1 << 16];
            while (true)
            {
                _link.Stream.ReadExactly(header);
                int length = BinaryPrimitives.ReadInt32BigEndian(header) - 1;
                if (length < 0 || length > LargestMessage) throw new InvalidDataException(L.T("The Mac closed the connection."));
                if (body.Length < length) body = new byte[Math.Max(length, body.Length * 2)];
                _link.Stream.ReadExactly(body, 0, length);

                switch (header[4])
                {
                    case Size when length == 4:
                        int width = BinaryPrimitives.ReadUInt16BigEndian(body), height = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2));
                        if (width is < 2 or > 8192 || height is < 2 or > 8192) throw new InvalidDataException(L.T("The Mac closed the connection."));
                        decoder?.Dispose();
                        decoder = _decoders(width, height);
                        lock (_gate)
                        {
                            (_width, _height) = (width, height);
                            _front = new byte[width * height * 4];
                            _back = new byte[width * height * 4];
                            _fresh = false;
                        }

                        break;
                    case Frame when length > 9 && decoder is not null:
                        if (!Wanted(body[8] != 0, ref decoder)) break;
                        long began = System.Diagnostics.Stopwatch.GetTimestamp();
                        bool drawn = decoder.Decode(body.AsSpan(9, length - 9), _back);
                        _log?.Frame(length, System.Diagnostics.Stopwatch.GetElapsedTime(began));

                        // Said as soon as it is taken in: the Mac sends no more than a few ahead of this.
                        Send(Arrived, []);
                        if (!drawn) break;
                        lock (_gate)
                        {
                            (_front, _back) = (_back, _front);
                            _fresh = true;
                        }

                        FrameChanged?.Invoke();
                        break;
                    case Pong when length == 8:
                        _log?.RoundTrip(System.Diagnostics.Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(body)));
                        break;
                    case Allowed when length == 2:
                        AccessChanged?.Invoke(new MacScreenAccess(body[0] != 0, body[1] != 0));
                        break;
                    case Copied:
                        ClipboardReceived?.Invoke(Encoding.UTF8.GetString(body, 0, length));
                        break;
                    case Failure:
                        throw new IOException(Encoding.UTF8.GetString(body, 0, length));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closing) _completion.TrySetResult();
            else _completion.TrySetException(ex is EndOfStreamException ? new IOException(L.T("The Mac closed the connection.")) : ex);
        }
        finally
        {
            decoder?.Dispose();
            _outgoing.Writer.TryComplete();
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (byte[] message in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
                await _link.Stream.WriteAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The reading side sees the same end and reports it.
        }
    }

    private async Task PingAsync()
    {
        var body = new byte[8];
        while (!_closing && !_completion.Task.IsCompleted)
        {
            BinaryPrimitives.WriteInt64BigEndian(body, System.Diagnostics.Stopwatch.GetTimestamp());
            Send(Ping, body);
            await Task.Delay(500).ConfigureAwait(false);
        }
    }

    // How the stream is doing, a line every two seconds, into the file ELIO_SCREEN_LOG names.
    private sealed class StreamLog(string path)
    {
        private readonly Lock _gate = new();
        private long _since = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _last = System.Diagnostics.Stopwatch.GetTimestamp();
        private int _frames, _bytes;
        private double _gap, _decode, _trip;

        public void Frame(int bytes, TimeSpan decode)
        {
            lock (_gate)
            {
                _frames++;
                _bytes += bytes;
                _decode = Math.Max(_decode, decode.TotalMilliseconds);
                _gap = Math.Max(_gap, System.Diagnostics.Stopwatch.GetElapsedTime(_last).TotalMilliseconds);
                _last = System.Diagnostics.Stopwatch.GetTimestamp();
                Write();
            }
        }

        public void RoundTrip(TimeSpan trip)
        {
            lock (_gate)
            {
                _trip = Math.Max(_trip, trip.TotalMilliseconds);
                Write();
            }
        }

        private void Write()
        {
            TimeSpan span = System.Diagnostics.Stopwatch.GetElapsedTime(_since);
            if (span.TotalSeconds < 2) return;
            File.AppendAllText(path, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss} frames/s {_frames / span.TotalSeconds:F0} Mbit/s {_bytes * 8 / span.TotalSeconds / 1e6:F1} longest gap ms {_gap:F0} decode ms {_decode:F0} round trip ms {_trip:F0}\n"));
            (_since, _frames, _bytes, _gap, _decode, _trip) = (System.Diagnostics.Stopwatch.GetTimestamp(), 0, 0, 0, 0, 0);
        }
    }

    private void Send(byte type, ReadOnlySpan<byte> body)
    {
        var message = new byte[body.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(message, body.Length + 1);
        message[4] = type;
        body.CopyTo(message.AsSpan(5));
        _outgoing.Writer.TryWrite(message);
    }

    /// <summary>Puts text on the Mac's clipboard. More than a megabyte of it is left where it is.</summary>
    public void SetClipboard(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length is > 0 and <= 1_000_000) Send(Copied, bytes);
    }

    public void ReadFrame(RdpFrameReader reader)
    {
        lock (_gate)
        {
            if (!_fresh) return;
            _fresh = false;
            reader(_front, _width, _height, new RdpRect(0, 0, _width, _height));
        }
    }

    public void MouseMove(int x, int y)
    {
        (_x, _y) = (Math.Clamp(x, 0, ushort.MaxValue), Math.Clamp(y, 0, ushort.MaxValue));
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)_x);
        BinaryPrimitives.WriteUInt16BigEndian(body[2..], (ushort)_y);
        Send(2, body);
    }

    public void MouseButton(RdpPointerButton button, bool pressed)
    {
        byte which = button switch { RdpPointerButton.Left => 0, RdpPointerButton.Right => 1, RdpPointerButton.Middle => 2, _ => 255 };
        if (which == 255 || (pressed ? !_buttons.Add(which) : !_buttons.Remove(which))) return;
        SendButton(which, pressed);
    }

    private void SendButton(byte which, bool pressed)
    {
        Span<byte> body = stackalloc byte[6];
        body[0] = which;
        body[1] = pressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(body[2..], (ushort)_x);
        BinaryPrimitives.WriteUInt16BigEndian(body[4..], (ushort)_y);
        Send(3, body);
    }

    public void Wheel(bool vertical, int units)
    {
        // 120 is a notch, which is some 60 points here. What does not make up a whole point waits for the rest.
        // Sideways macOS counts the other way round.
        if (vertical) _wheelY += units / 2.0;
        else _wheelX -= units / 2.0;

        short dx = (short)Math.Clamp((int)_wheelX, short.MinValue, short.MaxValue), dy = (short)Math.Clamp((int)_wheelY, short.MinValue, short.MaxValue);
        if (dx == 0 && dy == 0) return;
        _wheelX -= dx;
        _wheelY -= dy;

        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteInt16BigEndian(body, dx);
        BinaryPrimitives.WriteInt16BigEndian(body[2..], dy);
        Send(4, body);
    }

    public void Key(int scancode, bool pressed)
    {
        if (MacKeys.Code(scancode) is not { } code) return;
        if (pressed && code == LetterV && _keys.Contains(Command) && Pasting?.Invoke() == true) return;
        if (pressed) _keys.Add(code);
        else if (!_keys.Remove(code)) return;
        SendKey(code, pressed);
    }

    /// <summary>Presses Command+V, whether or not Command is still held.</summary>
    public void Paste()
    {
        bool held = _keys.Contains(Command);
        if (!held) SendKey(Command, pressed: true);
        SendKey(LetterV, pressed: true);
        SendKey(LetterV, pressed: false);
        if (!held) SendKey(Command, pressed: false);
    }

    private void SendKey(ushort code, bool pressed)
    {
        Span<byte> body = stackalloc byte[3];
        BinaryPrimitives.WriteUInt16BigEndian(body, code);
        body[2] = pressed ? (byte)1 : (byte)0;
        Send(5, body);
    }

    public void Text(string text)
    {
        if (text.Length > 0) Send(6, Encoding.UTF8.GetBytes(text));
    }

    public void ReleaseAll()
    {
        foreach (ushort code in _keys) SendKey(code, pressed: false);
        foreach (byte which in _buttons) SendButton(which, pressed: false);
        _keys.Clear();
        _buttons.Clear();
    }

    // The Mac's screen is the size it is.
    public void Resize(int width, int height, int scale = 100)
    {
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing) return;
        _closing = true;
        _outgoing.Writer.TryComplete();

        // Taking a tunnel down waits for the network, which is not for the UI thread to do.
        await Task.Run(_link.Dispose).ConfigureAwait(false);

        // Closed from here, which is its end in order whether or not the reading thread has noticed yet.
        _completion.TrySetResult();
    }
}
