using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Elio.Core;

namespace Elio.Connections;

/// <summary>What becomes of a key that pastes.</summary>
public enum VncPasteKey
{
    Goes,

    /// <summary>It is pressed later, by <see cref="VncSession.Paste"/>.</summary>
    Waits,

    /// <summary>It is not pressed at all, since another one waits already.</summary>
    IsDropped,
}

/// <summary>
/// A desktop over VNC as the desktop view knows one: pictures in, pointer and keys out. <see cref="VncConnector"/> makes
/// it, once the server has let it in.
/// </summary>
/// <remarks>
/// What the server sends is read by one thread, which puts the picture together on its own and shows it a whole update
/// at a time. The server sends a picture only when asked, and is asked only while the view takes them, so a fast server
/// never gets ahead of a slow screen.
/// </remarks>
public sealed class VncSession : IVncSession
{
    private const int NewSize = -223, PointerShape = -239, KeysByPlace = -258, NewScreens = -308;

    // The first that a server knows is the one it uses, so the one that takes the least room comes first. The last four
    // are no pictures but things the server may do: change size, show its pointer, take keys by their place, and be
    // asked for a size.
    private static readonly int[] Usual = [VncDecoder.CopyRect, VncDecoder.Zrle, VncDecoder.Hextile, VncDecoder.Rre, VncDecoder.Raw, NewSize, NewScreens, PointerShape, KeysByPlace];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly VncTarget _target;
    private readonly TcpClient _client;
    private readonly VncReader _reader;
    private readonly VncPicture _picture = new();
    private readonly VncDecoder _decoder;
    private readonly Channel<Message> _outgoing = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly VncKeys _keys;

    // Under the gate: the picture as it is shown, what of it is new, and what the server was asked for. A pointer and a
    // copied text wait here too, one of each: a server can send them faster than anyone takes them.
    private byte[] _front = [];
    private int _width;
    private int _height;
    private RdpRect? _changed;
    private (RdpCursorKind Kind, RdpCursor? Picture)? _pointer;
    private string? _copied;

    // The text this computer has for the desktop's clipboard, whether it waits to be sent, and whether the server can be
    // told of it in the newer way, which it cannot until it says so.
    private string? _offered;
    private bool _textWaits;
    private bool _takesNotice;
    private bool _asked;
    private bool _wholeWanted = true;
    private (int Width, int Height)? _sizeWanted;
    private uint? _screen;
    private uint _screenFlags;

    // The reading thread's own: what of the picture was drawn on since it was last shown, whether it ever was, and the
    // pointer that came along.
    private RdpRect? _drawn;
    private (RdpCursorKind, RdpCursor?)? _shape;
    private volatile bool _shown;

    private int _x, _y;
    private int _buttons;
    private int _wheelUp, _wheelRight;
    private volatile bool _byPlace;
    private volatile bool _closing;
    private Exception? _failure;
    private int _started;

    // How many messages wait that the user has not caused.
    private int _waiting;

    /// <summary>
    /// Something to be sent. What the user does stays in the order it was done in, and lets everything else pass, so that
    /// pictures keep coming while a long text is typed. A move of the pointer is not worth sending any more once the next
    /// one is there. The keys of a text that is typed take many times its room, and are made only when their turn comes.
    /// Without bytes or a text it is what was copied here, which is packed only when its turn comes as well.
    /// </summary>
    private readonly record struct Message(byte[]? Bytes, string? Typed = null, bool ByUser = false, bool Move = false);

    internal VncSession(VncTarget target, TcpClient client, VncReader reader, int width, int height, string name)
    {
        _target = target;
        _client = client;
        _reader = reader;
        _decoder = new VncDecoder(reader, _picture);
        _keys = new VncKeys(target.Keyboard);
        Name = name;
        _picture.Resize(width, height);
        (_width, _height) = (width, height);
    }

    public event Action? FrameChanged;

    public event Action<RdpCursorKind, RdpCursor?>? CursorChanged;

    /// <summary>
    /// Raised off the UI thread when text was copied on the desktop, for <see cref="TakeClipboard"/> to hand over, and
    /// not again before it has.
    /// </summary>
    public event Action? ClipboardReceived;

    /// <summary>What the server calls its desktop, cleaned of what does not belong in a line of text.</summary>
    public string Name { get; }

    /// <summary>Whether the server let this session in without asking for anything.</summary>
    public bool Unprotected { get; internal init; }

    /// <summary>Whether a picture has come. <see cref="FrameChanged"/> is also raised for a pointer, which can be first.</summary>
    public bool HasPicture => _shown;

    public Task Completion => _completion.Task;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        SendFormat();
        SendEncodings(_target.Encodings ?? (_target.Clipboard ? [.. Usual, VncClipboard.Newer] : Usual));
        lock (_gate) Ask();
        _ = Task.Run(WriteAsync);
        new Thread(Read) { IsBackground = true, Name = "VNC" }.Start();
    }

    private void Read()
    {
        try
        {
            while (!_closing)
            {
                // Once there is a picture, silence only means that nothing changes on it.
                _reader.Patience = _shown ? null : _target.Stall;
                byte message;
                try
                {
                    message = _reader.ReadByte();
                }
                catch (EndOfStreamException) when (_shown && Volatile.Read(ref _failure) is null)
                {
                    // Between two messages this is how a server ends a session, since the protocol has no word for it. A
                    // connection that was given up on this side can look the same.
                    _completion.TrySetResult();
                    return;
                }

                _reader.Patience = _target.Stall;
                switch (message)
                {
                    case 0:
                        ReadUpdate();
                        break;
                    case 1:
                        // Colours for screens that show few at a time. This one was asked for with all of them.
                        _reader.Skip(3);
                        _reader.Skip(_reader.ReadUInt16() * 6);
                        break;
                    case 2:
                        // The bell.
                        break;
                    case 3:
                        ReadClipboard();
                        break;
                    default:
                        throw VncException.Unreadable("RFB");
                }
            }
        }
        catch (Exception ex)
        {
            // Every end comes through here, running out of memory included: a server may end its session and not Elio.
            Exception reason = Volatile.Read(ref _failure) ?? ex switch
            {
                EndOfStreamException => new VncException(L.T("The other side closed the connection."), ex),
                OutOfMemoryException => VncException.Unreadable("RFB", ex),
                _ => ex,
            };
            if (_closing) _completion.TrySetResult();
            else _completion.TrySetException(reason);
        }
        finally
        {
            _outgoing.Writer.TryComplete();
            _client.Dispose();
            _decoder.Dispose();
        }
    }

    private void ReadUpdate()
    {
        _reader.Skip(1);
        int sizes = 0;
        for (int left = _reader.ReadUInt16(); left > 0 && !_closing; left--)
        {
            int x = _reader.ReadUInt16(), y = _reader.ReadUInt16(), width = _reader.ReadUInt16(), height = _reader.ReadUInt16();
            int encoding = _reader.ReadInt32();
            switch (encoding)
            {
                case NewSize:
                    TakeSize(width, height, ref sizes);
                    break;
                case NewScreens:
                    ReadScreens(refused: y != 0, width, height, ref sizes);
                    break;
                case PointerShape:
                    _shape = _decoder.Cursor(x, y, width, height);
                    break;
                case KeysByPlace:
                    // Only the console of a virtual machine gets its keys by their place, as from the keyboard it has.
                    // Other servers either make nothing of the place, or read it by the keyboard they believe to have,
                    // mostly an American one, and type something else than what is printed on the key here.
                    _byPlace = Name.StartsWith("QEMU", StringComparison.Ordinal) || Name == "bhyve";
                    break;
                default:
                    _decoder.Decode(encoding, x, y, width, height);
                    if (width > 0 && height > 0) Drawn(new RdpRect(x, y, width, height));
                    break;
            }
        }

        Show();
    }

    private void Drawn(RdpRect part) => _drawn = _drawn?.Union(part) ?? part;

    private void TakeSize(int width, int height, ref int sizes)
    {
        if (width == _picture.Width && height == _picture.Height) return;
        if (++sizes > VncLimits.LargestSizeChanges) throw VncException.Unreadable("DesktopSize");
        _picture.Resize(width, height);

        // Every rectangle after this one is held against the new size, and all of the picture is new. Before the first
        // one there is nothing to show yet.
        _drawn = _shown ? new RdpRect(0, 0, width, height) : null;
    }

    // The screens that make up the desktop. The server that names them is one that can be asked for another size.
    private void ReadScreens(bool refused, int width, int height, ref int sizes)
    {
        int count = _reader.ReadByte();
        _reader.Skip(3);
        uint first = 0, flags = 0;
        for (int i = 0; i < count; i++)
        {
            uint id = _reader.ReadUInt32();
            _reader.Skip(8);
            uint its = _reader.ReadUInt32();
            if (i == 0) (first, flags) = (id, its);
        }

        // Together with a refusal comes the size that was asked for, and not the one the desktop has.
        if (!refused) TakeSize(width, height, ref sizes);
        lock (_gate)
        {
            (_screen, _screenFlags) = (first, flags);
            AskForSize();
        }
    }

    // Shows what was drawn, and asks for more unless the view has not even taken the picture before this one.
    private void Show()
    {
        bool news;
        lock (_gate)
        {
            bool behind = _changed is not null;
            if (_width != _picture.Width || _height != _picture.Height)
            {
                (_width, _height) = (_picture.Width, _picture.Height);
                _changed = null;

                // What a server still knows of a picture whose size changes differs from one to the next.
                _wholeWanted = true;
            }

            if (_drawn is { } part)
            {
                if (_front.Length != _picture.Pixels.Length)
                {
                    _front = new byte[_picture.Pixels.Length];
                    part = new RdpRect(0, 0, _width, _height);
                }

                for (int row = part.Y; row < part.Y + part.Height; row++)
                    _picture.Row(part.X, row, part.Width).CopyTo(_front.AsSpan((row * _width + part.X) * 4));
                _changed = _changed?.Union(part) ?? part;
                _drawn = null;
                _shown = true;
            }

            _pointer = _shape ?? _pointer;
            _shape = null;
            _asked = false;
            if (!behind) Ask();
            news = _changed is not null || _pointer is not null;
        }

        if (news) FrameChanged?.Invoke();
    }

    public void ReadFrame(RdpFrameReader reader)
    {
        (RdpCursorKind Kind, RdpCursor? Picture)? pointer;
        lock (_gate)
        {
            (pointer, _pointer) = (_pointer, null);
            if (_changed is { } changed)
            {
                _changed = null;
                if (_width > 0 && _height > 0) reader(_front, _width, _height, changed);
                if (!_asked) Ask();
            }
        }

        if (pointer is { } shape) CursorChanged?.Invoke(shape.Kind, shape.Picture);
    }

    // Asks for what changes from now on, or for all of it. Under the gate.
    private void Ask()
    {
        var request = new byte[10];
        request[0] = 3;
        request[1] = _wholeWanted ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), (ushort)_width);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), (ushort)_height);
        (_asked, _wholeWanted) = (true, false);
        Send(request);
    }

    public void Resize(int width, int height, int scale = 100)
    {
        lock (_gate)
        {
            _sizeWanted = RdpSizes.Fit(width, height);
            AskForSize();
        }
    }

    // Under the gate. Until the server has named its screens it cannot be asked, and a server that never does keeps the
    // size it has: its desktop is then shown smaller or larger.
    private void AskForSize()
    {
        if (_screen is not { } screen || _sizeWanted is not { } size) return;
        _sizeWanted = null;
        if (size == (_width, _height)) return;

        var request = new byte[24];
        request[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), (ushort)size.Width);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), (ushort)size.Height);
        request[6] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(8), screen);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(16), (ushort)size.Width);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(18), (ushort)size.Height);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(20), _screenFlags);
        Send(request);
    }

    // Four bytes a pixel, of which the first three are red, green and blue: the picture's own order.
    private void SendFormat() => Send(
    [
        0, 0, 0, 0,
        32, 24, 0, 1, // bits a pixel, bits that count, little-endian, with its colours and not their numbers
        0, 255, 0, 255, 0, 255, // the most of each colour
        0, 8, 16, // where each colour is
        0, 0, 0,
    ]);

    private void SendEncodings(IReadOnlyList<int> encodings)
    {
        var message = new byte[4 + encodings.Count * 4];
        message[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)encodings.Count);
        for (int i = 0; i < encodings.Count; i++) BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4 + i * 4), encodings[i]);
        Send(message);
    }

    private void Send(byte[]? message)
    {
        if (Interlocked.Increment(ref _waiting) <= VncLimits.LargestQueue) _outgoing.Writer.TryWrite(new Message(message));
        else GiveUp();
    }

    private void SendInput(byte[]? message, string? typed = null, bool move = false) => _outgoing.Writer.TryWrite(new Message(message, typed, ByUser: true, move));

    // The server has stopped reading. Closing the connection wakes the thread that reads, which reports this.
    private void GiveUp()
    {
        Interlocked.CompareExchange(ref _failure, new TimeoutException(L.T("The server stopped answering.")), null);
        _client.Dispose();
    }

    private async Task WriteAsync()
    {
        var batch = new ArrayBufferWriter<byte>(1024);
        var byUser = new Queue<Message>();

        // How far into the text that is being typed the last piece got.
        int typed = 0;
        try
        {
            NetworkStream stream = _client.GetStream();
            while (byUser.Count > 0 || await _outgoing.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.ResetWrittenCount();
                while (_outgoing.Reader.TryRead(out Message message))
                {
                    if (message.ByUser)
                    {
                        byUser.Enqueue(message);
                        continue;
                    }

                    Interlocked.Decrement(ref _waiting);
                    batch.Write(message.Bytes ?? Offered());
                }

                for (int end = batch.WrittenCount + VncLimits.Piece; batch.WrittenCount < end && byUser.TryPeek(out Message message);)
                {
                    if (message.Typed is { } text && (typed = Type(text, typed, batch, end)) < text.Length) break;
                    typed = 0;
                    byUser.Dequeue();
                    if (message.Bytes is { } bytes && !(message.Move && byUser.TryPeek(out Message next) && next.Move)) batch.Write(bytes);
                }

                for (ReadOnlyMemory<byte> left = batch.WrittenMemory; left.Length > 0;)
                {
                    ReadOnlyMemory<byte> piece = left[..Math.Min(left.Length, VncLimits.Piece)];
                    using var limit = new CancellationTokenSource(_target.Stall);
                    await stream.WriteAsync(piece, limit.Token).ConfigureAwait(false);
                    left = left[piece.Length..];
                }
            }
        }
        catch (OperationCanceledException)
        {
            GiveUp();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The reading side sees the same end and reports it.
        }
    }

    // Presses the keys of a text from a place in it on, for as long as there is room. Returns the place it got to.
    private static int Type(string text, int at, ArrayBufferWriter<byte> batch, int end)
    {
        while (at < text.Length && batch.WrittenCount < end)
        {
            Rune.DecodeFromUtf16(text.AsSpan(at), out Rune rune, out int length);
            at += length;
            if (VncKeys.Keysym(rune) is var keysym and not 0)
            {
                batch.Write(KeysymMessage(keysym, pressed: true));
                batch.Write(KeysymMessage(keysym, pressed: false));
            }
        }

        return at;
    }

    public void MouseMove(int x, int y)
    {
        if (Waits(() => MouseMove(x, y))) return;
        (int width, int height) = Size();
        (x, y) = (Math.Clamp(x, 0, Math.Max(0, width - 1)), Math.Clamp(y, 0, Math.Max(0, height - 1)));
        if (x == _x && y == _y) return;
        (_x, _y) = (x, y);
        SendPointer(_buttons, move: true);
    }

    /// <summary>Where the pointer was last put.</summary>
    public (int X, int Y) Pointer => (_x, _y);

    /// <summary>How large the desktop is now.</summary>
    public (int Width, int Height) Size()
    {
        lock (_gate) return (_width, _height);
    }

    public void MouseButton(RdpPointerButton button, bool pressed)
    {
        if (Waits(() => MouseButton(button, pressed))) return;

        // VNC knows three. The two at the side of a mouse have no number in it.
        int bit = button switch { RdpPointerButton.Left => 1, RdpPointerButton.Middle => 2, RdpPointerButton.Right => 4, _ => 0 };
        int buttons = pressed ? _buttons | bit : _buttons & ~bit;
        if (buttons == _buttons) return;
        if (pressed) Presses++;
        if (pressed && button == RdpPointerButton.Middle) PastingSelected?.Invoke();
        SendPointer(_buttons = buttons);
    }

    public void Wheel(bool vertical, int units)
    {
        if (Waits(() => Wheel(vertical, units))) return;

        // The wheel is made of buttons here, pressed once for every notch. What does not make up a whole one waits for
        // the rest.
        int turned = (vertical ? _wheelUp : _wheelRight) + units;
        int notches = Math.Clamp(turned / 120, -20, 20);
        int rest = turned % 120;
        if (vertical) _wheelUp = rest;
        else _wheelRight = rest;

        int bit = (vertical, notches > 0) switch { (true, true) => 8, (true, false) => 16, (false, false) => 32, (false, true) => 64 };
        for (int i = Math.Abs(notches); i > 0; i--)
        {
            SendPointer(_buttons | bit);
            SendPointer(_buttons);
        }
    }

    private void SendPointer(int buttons, bool move = false)
    {
        var message = new byte[6];
        message[0] = 5;
        message[1] = (byte)buttons;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)_x);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)_y);
        SendInput(message, move: move);
    }

    public void Key(int scancode, bool pressed) => Key(scancode, null, pressed);

    /// <summary>
    /// Asked whenever Ctrl+V or another key that pastes is pressed, since what it pastes may have to be brought to the
    /// desktop first.
    /// </summary>
    public Func<VncPasteKey>? Pasting { get; set; }

    /// <summary>
    /// Called before the middle button of the mouse or Shift+Insert is pressed. In some programs these paste what was
    /// selected last, and not what was copied.
    /// </summary>
    public Action? PastingSelected { get; set; }

    /// <summary>How many keys and buttons of the mouse were pressed so far. Ctrl, Shift and the like do not count, nor does what waits.</summary>
    public int Presses { get; private set; }

    // The key that waits, with the others that were held. What is typed and clicked after it waits too for a while, so
    // that all of it arrives in its order.
    private (int Scancode, string? Symbol, IReadOnlyList<int> With)? _pasteKey;
    private List<Action>? _afterPaste;

    /// <summary>Presses the key that waits, whether or not Ctrl or Shift is still held, and lets what came after it follow.</summary>
    public void Paste()
    {
        if (_pasteKey is not (var scancode, var symbol, var with)) return;
        _pasteKey = null;
        if (scancode == VncKeys.Insert) PastingSelected?.Invoke();
        int[] gone = [.. with.Except(_keys.Modifiers())];
        foreach (int modifier in gone) SendAll(_keys.Press(modifier, null, Environment.TickCount64));
        SendAll(_keys.Press(scancode, symbol, Environment.TickCount64));
        foreach (int pressed in (int[])[scancode, .. gone])
            if (_keys.Release(pressed) is { } up) SendKey(up);
        LetOthersPass();
    }

    /// <summary>Lets what was typed and clicked after a key that waits go ahead of it.</summary>
    public void LetOthersPass()
    {
        if (_afterPaste is not { } waiting) return;
        _afterPaste = null;
        foreach (Action input in waiting) input();
    }

    private bool Waits(Action input)
    {
        _afterPaste?.Add(input);
        return _afterPaste is not null;
    }

    private void SendAll(IReadOnlyList<VncKey> keys)
    {
        foreach (VncKey key in keys) SendKey(key);
    }

    public void Key(int scancode, string? symbol, bool pressed)
    {
        if (Waits(() => Key(scancode, symbol, pressed))) return;
        if (pressed)
        {
            bool pastes = _keys.Pastes(scancode, symbol);
            VncPasteKey paste = pastes && Pasting is { } asked ? asked() : VncPasteKey.Goes;
            if (paste == VncPasteKey.Waits) (_pasteKey, _afterPaste) = ((scancode, symbol, _keys.Modifiers()), []);
            if (paste != VncPasteKey.Goes) return;

            if (pastes && scancode == VncKeys.Insert) PastingSelected?.Invoke();
            if (!VncKeys.IsModifier(scancode)) Presses++;
            SendAll(_keys.Press(scancode, symbol, Environment.TickCount64));
        }
        else if (_keys.Release(scancode) is { } key)
        {
            SendKey(key);
        }
    }

    public void Text(string text)
    {
        if (!Waits(() => Text(text))) SendInput(null, text);
    }

    public void ReleaseAll()
    {
        if (Waits(ReleaseAll)) return;
        foreach (VncKey key in _keys.ReleaseAll()) SendKey(key);
        if (_buttons != 0) SendPointer(_buttons = 0);
    }

    private void SendKey(VncKey key)
    {
        if (!_byPlace)
        {
            if (key.Keysym != 0) SendInput(KeysymMessage(key.Keysym, key.Pressed));
            return;
        }

        var message = new byte[12];
        message[0] = 255;
        message[3] = key.Pressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), key.Keysym);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(8), VncKeys.Place(key.Scancode));
        SendInput(message);
    }

    private static byte[] KeysymMessage(uint keysym, bool pressed)
    {
        var message = new byte[8];
        message[0] = 4;
        message[1] = pressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), keysym);
        return message;
    }

    /// <summary>
    /// Offers text to the desktop's clipboard. More than a megabyte of it is left where it is. A server that knows the
    /// newer way is told that there is some, and gets it when someone pastes it there.
    /// </summary>
    public void SetClipboard(string text)
    {
        if (!_target.Clipboard || text.Length is 0 or > VncLimits.LargestClipboard) return;
        lock (_gate)
        {
            _offered = text;
            Offer();
        }
    }

    // Under the gate. LibVNCServer takes a text in the newer way but no notice of one, and x11vnc, which is made with it,
    // then does nothing with the text. So a server that takes no notice gets every text in the old way.
    private void Offer()
    {
        if (_takesNotice) Send(VncClipboard.Message(VncClipboard.Notify | VncClipboard.Text));
        else SendText();
    }

    // Under the gate. A server can ask for the text as often as it likes, and one that has stopped reading takes none.
    // So there is never more than one on the way, which is the last.
    private void SendText()
    {
        if (_textWaits) return;
        _textWaits = true;
        Send(null);
    }

    private byte[] Offered()
    {
        string text;
        bool newer;
        lock (_gate)
        {
            _textWaits = false;
            text = _offered ?? string.Empty;
            newer = _takesNotice;
        }

        return newer ? VncClipboard.Provided(text) : VncClipboard.InLatin1(text);
    }

    // The newer way. What it is about besides text, pictures and files among it, is read past.
    private void ReadNewerClipboard(long length)
    {
        if (length is < 4 or > VncLimits.LargestClipboardSkipped) throw VncException.Unreadable("ServerCutText");
        uint flags = _reader.ReadUInt32();
        length -= 4;
        bool text = (flags & VncClipboard.Text) != 0;

        if ((flags & VncClipboard.Abilities) != 0)
        {
            Send(VncClipboard.OwnAbilities());
            lock (_gate)
            {
                _takesNotice = text && (flags & VncClipboard.Notify) != 0;

                // Offered before this was known, it went out in the old way, which not every language survives.
                if (_takesNotice && _offered is not null) Offer();
            }
        }
        else if ((flags & VncClipboard.Provide) != 0)
        {
            if (text && length <= VncLimits.LargestClipboard)
            {
                var packed = new byte[length];
                _reader.ReadExactly(packed);
                length = 0;
                if (VncClipboard.Read(packed) is { Length: > 0 } copied) Take(copied);
            }
        }
        else if ((flags & VncClipboard.Notify) != 0)
        {
            if (text) Send(VncClipboard.Message(VncClipboard.Request | VncClipboard.Text));
        }
        else if ((flags & (VncClipboard.Request | VncClipboard.Peek)) != 0)
        {
            lock (_gate)
            {
                if ((flags & VncClipboard.Peek) != 0) Send(VncClipboard.Message(VncClipboard.Notify | (_offered is null ? 0 : VncClipboard.Text)));
                else if (text && _offered is not null) SendText();
            }
        }

        _reader.Skip(length);
    }

    private void ReadClipboard()
    {
        _reader.Skip(3);
        uint length = _reader.ReadUInt32();
        if ((int)length < 0 && _target.Clipboard)
        {
            ReadNewerClipboard(-(long)(int)length);
            return;
        }

        if (length > VncLimits.LargestClipboardSkipped) throw VncException.Unreadable("ServerCutText");
        if (!_target.Clipboard || length > VncLimits.LargestClipboard)
        {
            _reader.Skip(length);
            return;
        }

        var text = new byte[length];
        _reader.ReadExactly(text);
        if (length > 0) Take(Decode(text));
    }

    private void Take(string copied)
    {
        bool waiting;
        lock (_gate)
        {
            waiting = _copied is not null;
            _copied = copied;
        }

        if (!waiting) ClipboardReceived?.Invoke();
    }

    // Latin-1 is what the protocol says. x11vnc sends UTF-8 all the same, and what is valid UTF-8 beyond the plain
    // letters is not something anyone wrote in Latin-1.
    private static string Decode(byte[] text)
    {
        try
        {
            return StrictUtf8.GetString(text);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(text);
        }
    }

    /// <summary>The text last copied on the desktop, or null if it was taken before.</summary>
    public string? TakeClipboard()
    {
        lock (_gate)
        {
            string? text = _copied;
            _copied = null;
            return text;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing) return;
        _closing = true;
        _outgoing.Writer.TryComplete();
        await Task.Run(_client.Dispose).ConfigureAwait(false);

        // Closed from here, which is its end in order whether or not the reading thread has noticed yet.
        _completion.TrySetResult();
    }
}
