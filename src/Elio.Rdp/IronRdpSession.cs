using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading.Channels;
using Devolutions.IronRdp;
using Elio.Core;
using DecodedPixels = Devolutions.IronRdp.PixelFormat;

namespace Elio.Rdp;

/// <summary>One logged-in Remote Desktop session.</summary>
/// <remarks>
/// The library's state is not safe to use from two threads, so everything that touches it holds one lock. Writes go
/// through a queue: the TLS stream takes one at a time, and typing must not wait for the screen.
/// </remarks>
internal sealed class IronRdpSession : IRdpSession
{
    private readonly object _gate = new();
    private readonly TcpClient _client;
    private readonly SslStream _stream;
    private readonly Framed<SslStream> _framed;
    private readonly ActiveStage _stage;
    private readonly InputDatabase _input = InputDatabase.New();
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<RdpPointerButton> _buttons = [];
    private readonly SharedClipboard? _clipboard;
    private readonly NativeAudio? _audio;
    private readonly DisplayChannel _display;
    private readonly bool _drive;

    private DecodedImage _image;
    private byte[] _pixels;
    private int _width;
    private int _height;
    private RdpRect? _changed;
    private (int Width, int Height, int Scale)? _wanted;
    private int _tellings;
    private readonly int _firstScale;
    private (int X, int Y) _pointer;
    private Task _reading = Task.CompletedTask;
    private Task _writing = Task.CompletedTask;
    private Task _tending = Task.CompletedTask;
    private bool _started;
    private bool _disposed;
    private readonly int _sizeStep;

    /// <param name="scale">How large the server was told to draw everything, in percent. Null for one that does not listen to that.</param>
    public IronRdpSession(TcpClient client, SslStream stream, Framed<SslStream> framed, ConnectionResult result, SharedClipboard? clipboard, NativeAudio? audio, DisplayChannel display, bool drive, int? scale, int sizeStep)
    {
        _clipboard = clipboard;
        _audio = audio;
        _display = display;
        _drive = drive;
        Scales = scale is not null;
        _firstScale = scale ?? 100;
        _client = client;
        _stream = stream;
        _framed = framed;
        _sizeStep = sizeStep;
        _width = result.DesktopSize.Width;
        _height = result.DesktopSize.Height;
        _image = DecodedImage.New(DecodedPixels.RgbA32, (ushort)_width, (ushort)_height);
        _pixels = new byte[_width * _height * 4];
        _stage = ActiveStage.New(result);
    }

    public event System.Action? FrameChanged;
    public event System.Action<RdpCursorKind, RdpCursor?>? CursorChanged;

    public Task Completion => _completion.Task;

    public bool Scales { get; }

    public string? DropDrive { get; init; }

    public string? DropFolder { get; init; }

    public void Start()
    {
        _writing = Task.Run(WriteAsync);
        _reading = Task.Run(ReadAsync);
        if (_audio is not null || _drive) _tending = Task.Run(TendAsync);
        _clipboard?.Start(Share, ExpireShared, _closed.Token);
        _started = true;
    }

    // Sound and the shared folder have things to send while the screen is quiet.
    private async Task TendAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(50, _closed.Token);
                lock (_gate)
                {
                    if (_disposed) return;
                    if (_audio is not null) SendAll(_stage.PollAudio(_audio));
                    if (_drive) SendAll(_stage.PollRdpdrDeferred());
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IronRdpException)
        {
            // Without sound or files the desktop still works.
        }
    }

    private void Share(ClipboardMessage message)
    {
        lock (_gate)
        {
            if (_disposed || _completion.Task.IsCompleted) return;

            try
            {
                Send(_stage.SubmitClipboardMessage(message));
            }
            catch (IronRdpException)
            {
                // A clipboard the server would not take is not worth the session.
            }
        }
    }

    private void ExpireShared()
    {
        lock (_gate)
        {
            if (_disposed || _completion.Task.IsCompleted) return;

            try
            {
                Send(_stage.DriveClipboardTimeouts());
            }
            catch (IronRdpException)
            {
            }
        }
    }

    private void SendAll(ActiveStageOutputIterator outputs)
    {
        using (outputs)
        {
            while (!outputs.IsEmpty())
            {
                using ActiveStageOutput output = outputs.Next()!;
                if (output.EnumType == ActiveStageOutputType.ResponseFrame) Send(output.ResponseFrame);
            }
        }
    }

    public void ReadFrame(RdpFrameReader reader)
    {
        lock (_gate)
        {
            if (_changed is not { } changed) return;
            _changed = null;
            reader(_pixels, _width, _height, changed);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (true)
            {
                // Not cancelled when the session closes: the library would stop waiting for the read but leave it behind,
                // and nobody would look at the error it then ends with. Closing the stream ends the read itself.
                var (action, frame) = await _framed.ReadPdu();
                if (!await ProcessAsync(action, frame)) break;

                // A size asked for before the server was ready to hear it.
                lock (_gate) SendResize();
            }

            _completion.TrySetResult();
        }
        catch (Exception) when (_closed.IsCancellationRequested)
        {
            _completion.TrySetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _completion.TrySetException(LibraryErrors.InWords(ex));
        }
    }

    private async Task<bool> ProcessAsync(Devolutions.IronRdp.Action action, byte[] frame)
    {
        ActiveStageOutputIterator outputs;
        lock (_gate)
        {
            outputs = _stage.Process(_image, action, frame);
            _display.Update();
        }

        using (outputs) return await HandleAsync(outputs);
    }

    // False when the server has ended the session.
    private async Task<bool> HandleAsync(ActiveStageOutputIterator outputs)
    {
        while (!outputs.IsEmpty())
        {
            using ActiveStageOutput output = outputs.Next()!;
            switch (output.EnumType)
            {
                case ActiveStageOutputType.ResponseFrame:
                    Send(output.ResponseFrame);
                    break;
                case ActiveStageOutputType.GraphicsUpdate:
                    Take(output.GraphicsUpdate);
                    FrameChanged?.Invoke();
                    break;
                case ActiveStageOutputType.PointerDefault:
                    CursorChanged?.Invoke(RdpCursorKind.Default, null);
                    break;
                case ActiveStageOutputType.PointerHidden:
                    CursorChanged?.Invoke(RdpCursorKind.Hidden, null);
                    break;
                case ActiveStageOutputType.PointerBitmap:
                    DecodedPointer pointer = output.PointerBitmap!;
                    CursorChanged?.Invoke(RdpCursorKind.Custom, new RdpCursor(Bytes(pointer.Data), pointer.Width, pointer.Height, pointer.HotspotX, pointer.HotspotY));
                    break;
                case ActiveStageOutputType.DeactivateAll:
                    if (!await ReactivateAsync()) return false;
                    break;
                case ActiveStageOutputType.Terminate:
                    return false;
            }
        }

        return true;
    }

    private void Take(InclusiveRectangle area)
    {
        lock (_gate)
        {
            _image.CopyRectInto(area, _pixels, (nuint)(_width * 4));
            var rect = new RdpRect(area.Left, area.Top, area.Right - area.Left + 1, area.Bottom - area.Top + 1);
            _changed = _changed?.Union(rect) ?? rect;
        }
    }

    // What a server does when the desktop's size changes: it takes the session down to this point and builds it up again.
    private async Task<bool> ReactivateAsync()
    {
        ConnectionActivationSequence sequence;
        lock (_gate) sequence = _stage.CreateConnectionActivation();
        var buffer = WriteBuf.New();

        while (true)
        {
            buffer.Clear();
            Written written;
            if (sequence.NextPduHint() is null)
            {
                written = sequence.StepNoInput(buffer);
            }
            else
            {
                var (action, frame) = await _framed.ReadPdu();

                // The clipboard, sound and the rest have channels of their own, which do not wait for this. The library
                // would throw away what comes over them here.
                if (!IsData(frame, sequence.IoChannelId))
                {
                    if (!await ProcessAsync(action, frame)) return false;
                    continue;
                }

                written = sequence.Step(frame, buffer);
            }

            if (written.WrittenType != WrittenType.Nothing)
            {
                var reply = new byte[(int)written.Size.Get()];
                buffer.ReadIntoBuf(reply);
                _outgoing.Writer.TryWrite(reply);
            }

            ConnectionActivationState state = sequence.State;
            if (state.Type == ConnectionActivationStateType.Redirected) throw new IOException(L.T("The server sent the connection elsewhere, which Elio cannot follow yet."));
            if (state.Type != ConnectionActivationStateType.Finalized) continue;

            ConnectionActivationStateFinalized done = state.Finalized;
            DesktopSize size = done.DesktopSize;
            lock (_gate)
            {
                _image.Dispose();
                _width = size.Width;
                _height = size.Height;
                _image = DecodedImage.New(DecodedPixels.RgbA32, size.Width, size.Height);
                _pixels = new byte[_width * _height * 4];
                _changed = null;
                _stage.Reactivate(sequence.IoChannelId, sequence.UserChannelId, done.ShareId, done.EnableServerPointer, done.PointerSoftwareRendering, done.StaticChannelChunkSize, done.WindowSupportLevel);
                _stage.EnableServerPointer = done.EnableServerPointer;
            }

            return true;
        }
    }

    // Whether this is something the server sends over a channel: what kind of message it is stands behind seven bytes of
    // the layers around it, and the channel behind who sent it.
    private static bool IsData(byte[] frame, int channel) =>
        frame.Length > 12 && frame[0] == 3 && frame[7] >> 2 == 26 && BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10)) == channel;

    public void Resize(int width, int height, int scale = 100)
    {
        lock (_gate)
        {
            if (_disposed) return;

            (int fitWidth, int fitHeight) = RdpSizes.Fit(width, height, _sizeStep);
            _wanted = (fitWidth, fitHeight, Scales ? scale : 100);
            _tellings = 0;
            SendResize();
        }
    }

    // What was asked for stays wanted: a server that begins anew, as Windows does when somebody logs in, is told again.
    // Not for ever, though, should one begin anew because of what it is told.
    private void SendResize()
    {
        if (_disposed || _wanted is not { } wanted || !_display.IsReady || wanted == _display.Told || _tellings == 3) return;

        // What the connection began with needs no telling.
        if (_display.Told is null && wanted == (_width, _height, _firstScale)) return;
        _tellings++;
        Send(_display.Tell(_stage, wanted.Width, wanted.Height, wanted.Scale));
    }

    public void MouseMove(int x, int y)
    {
        lock (_gate)
        {
            var at = (Math.Clamp(x, 0, _width - 1), Math.Clamp(y, 0, _height - 1));
            if (at == _pointer) return;
            _pointer = at;
            Apply(MousePosition.New((ushort)at.Item1, (ushort)at.Item2).AsMoveOperation());
        }
    }

    public void MouseButton(RdpPointerButton button, bool pressed)
    {
        lock (_gate)
        {
            if (pressed ? !_buttons.Add(button) : !_buttons.Remove(button)) return;
            var which = Devolutions.IronRdp.MouseButton.New(button switch
            {
                RdpPointerButton.Left => MouseButtonType.Left,
                RdpPointerButton.Middle => MouseButtonType.Middle,
                RdpPointerButton.Right => MouseButtonType.Right,
                RdpPointerButton.X1 => MouseButtonType.X1,
                _ => MouseButtonType.X2,
            });
            Apply(pressed ? which.AsOperationMouseButtonPressed() : which.AsOperationMouseButtonReleased());
        }
    }

    public void Wheel(bool vertical, int units)
    {
        if (units == 0) return;
        lock (_gate) Apply(WheelRotations.New(vertical, (short)Math.Clamp(units, short.MinValue, short.MaxValue)).AsOperation());
    }

    public void Key(int scancode, bool pressed)
    {
        lock (_gate)
        {
            // A key held down repeats its press. A release is only sent for a press the server was told of.
            if (pressed) _keys.Add(scancode);
            else if (!_keys.Remove(scancode)) return;

            Scancode code = Scancode.FromU16((ushort)scancode);
            Apply(pressed ? code.AsOperationKeyPressed() : code.AsOperationKeyReleased());
        }
    }

    public void Text(string text)
    {
        lock (_gate)
        {
            foreach (System.Text.Rune rune in text.EnumerateRunes())
            {
                var character = Devolutions.IronRdp.Char.New((uint)rune.Value);
                Apply(character.AsOperationUnicodeKeyPressed());
                Apply(character.AsOperationUnicodeKeyReleased());
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (int key in _keys.ToArray()) Key(key, pressed: false);
            foreach (RdpPointerButton button in _buttons.ToArray()) MouseButton(button, pressed: false);
        }
    }

    private void Apply(Operation operation)
    {
        if (_disposed || _completion.Task.IsCompleted) return;
        FastPathInputEventIterator events = _input.Apply(operation);
        Send(events.Encode());
    }

    private static byte[] Bytes(VecU8 data)
    {
        var bytes = new byte[(int)data.Size];
        data.Fill(bytes);
        return bytes;
    }

    private void Send(VecU8 frame)
    {
        using (frame)
        {
            if (frame.Size > 0) _outgoing.Writer.TryWrite(Bytes(frame));
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (byte[] frame in _outgoing.Reader.ReadAllAsync(_closed.Token))
                await _framed.Write(frame);
        }
        catch (Exception) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _completion.TrySetException(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        await _closed.CancelAsync();
        _outgoing.Writer.TryComplete();

        // This is also what ends the read that is waiting for the server.
        await _stream.DisposeAsync();
        _client.Dispose();
        await Task.WhenAll(_reading, _writing, _tending);
        _completion.TrySetResult();
        Rdp.DropDrive.Remove(DropFolder);

        // Once started, the clipboard lets itself go, on the thread it has to be let go on.
        if (!_started) _clipboard?.Dispose();

        lock (_gate)
        {
            _image.Dispose();
            _stage.Dispose();
            _audio?.Dispose();
            _display.Dispose();
        }
    }
}
