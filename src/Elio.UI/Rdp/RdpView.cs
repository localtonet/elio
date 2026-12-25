using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>Draws a Remote Desktop session and sends it what is typed and pointed at.</summary>
public sealed class RdpView : Control
{
    private readonly DispatcherTimer _resize = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private IRdpSession? _session;
    private WriteableBitmap? _picture;
    private Cursor? _cursor;
    private Bitmap? _cursorPicture;
    private int _pullPosted;

    // A phone: the desktop is larger than the screen can show at its own size, fingers stand in for the mouse and the
    // keyboard is on the screen.
    private readonly bool _phone = AppServices.MobileLayout;
    private const double SmallestDesktopSide = 720;
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly RdpTouch _touch;
    private KeyboardClient? _keyboard;
    private bool _typing;
    private bool _holdControl;
    private bool _holdAlt;

    // Whether the last key that types something was left to come as text.
    private bool _leftToText;
    private double _zoom = 1;
    private Vector _pan;
    private double _askedWidth;
    private double _askedHeight;
    private PixelPoint _hotspot;
    private Point _looked;
    private double _scrolled;

    public RdpView()
    {
        _touch = new RdpTouch
        {
            Move = PointAt,
            Button = (button, pressed) => _session?.MouseButton(button, pressed),
            Scroll = ScrollWithFingers,
            Pinch = PinchWithFingers,
        };
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            _touch.Held();
        };

        if (_phone)
        {
            _keyboard = new KeyboardClient(this);
            AddHandler(TextInputMethodClientRequestedEvent, (_, e) =>
            {
                // Only once asked for: a tap on the desktop is a click, not a wish to type.
                if (_typing) e.Client = _keyboard;
            });
        }

        // The picture comes laid out from the other computer. In a window that reads from right to left it would be drawn
        // as its mirror image, letters and all.
        FlowDirection = FlowDirection.LeftToRight;

        Focusable = true;
        ClipToBounds = true;
        Tag = "rdp-view";
        _resize.Tick += (_, _) =>
        {
            _resize.Stop();
            if (_session is not { } session || Bounds.Width < 1 || Bounds.Height < 1) return;

            (_askedWidth, _askedHeight) = (Bounds.Width, Bounds.Height);
            (int width, int height) = DesktopSize(Bounds.Size, _phone);
            session.Resize(width, height);
        };
    }

    /// <summary>The size of desktop to ask for, to be shown in a view of this size.</summary>
    public static (int Width, int Height) DesktopSize(Size view, bool phone)
    {
        double factor = phone ? Math.Clamp(SmallestDesktopSide / Math.Max(1, Math.Min(view.Width, view.Height)), 1, 3) : 1;
        return ((int)Math.Round(view.Width * factor), (int)Math.Round(view.Height * factor));
    }

    /// <summary>Raised when Ctrl or Alt is taken up or let go of.</summary>
    public event Action? StickyChanged;

    /// <summary>Ctrl waits for the next key, since a touch screen cannot hold one key while tapping another.</summary>
    public bool HoldControl
    {
        get => _holdControl;
        set
        {
            _holdControl = value;
            StickyChanged?.Invoke();
        }
    }

    public bool HoldAlt
    {
        get => _holdAlt;
        set
        {
            _holdAlt = value;
            StickyChanged?.Invoke();
        }
    }

    /// <summary>Presses and lets go of a key, with Ctrl and Alt if they are held for it.</summary>
    public void PressKey(int scancode)
    {
        if (_session is not { } session) return;

        if (_holdControl) session.Key(0x1D, pressed: true);
        if (_holdAlt) session.Key(0x38, pressed: true);
        session.Key(scancode, pressed: true);
        session.Key(scancode, pressed: false);
        if (_holdAlt) session.Key(0x38, pressed: false);
        if (_holdControl) session.Key(0x1D, pressed: false);
        HoldControl = HoldAlt = false;
    }

    public void PressSecureAttention()
    {
        _holdControl = _holdAlt = true;
        PressKey(0xE053);
    }

    /// <summary>Brings the phone's keyboard up for the desktop, or puts it away if it is up.</summary>
    public void ToggleKeyboard()
    {
        if (_keyboard is null || TopLevel.GetTopLevel(this) is not { } top) return;

        bool up = IsFocused && top.InputPane?.State == Avalonia.Controls.Platform.InputPaneState.Open;
        _typing = !up;

        // The keyboard is asked for as the focus arrives, so it has to leave first.
        top.FocusManager?.Focus(null);
        Focus();
        if (_typing) _keyboard.Show();
    }

    public bool HasPicture => _picture is not null;

    /// <summary>Whether a session is being shown, as opposed to the last picture of one that is over.</summary>
    public bool IsAttached => _session is not null;

    /// <summary>Shows a session from here on. Call before the session is started.</summary>
    public void Attach(IRdpSession session)
    {
        _session = session;
        _zoom = 1;
        _pan = default;
        _askedWidth = 0;
        _looked = default;
        session.FrameChanged += OnFrameChanged;
        session.CursorChanged += OnCursorChanged;
        _resize.Start();
        AppServices.RaiseConnectionsChanged();
    }

    /// <summary>Stops using the session. The last picture stays on screen.</summary>
    public void Detach()
    {
        _resize.Stop();
        _hold.Stop();
        _touch.Cancel();
        if (_session is not { } session) return;
        _session = null;
        session.FrameChanged -= OnFrameChanged;
        session.CursorChanged -= OnCursorChanged;
        ShowCursor(RdpCursorKind.Default, null);
        AppServices.RaiseConnectionsChanged();
    }

    // Many updates can come between two passes of the UI thread. One pull takes them all.
    private void OnFrameChanged()
    {
        if (Interlocked.Exchange(ref _pullPosted, 1) == 0) Dispatcher.UIThread.Post(Pull, DispatcherPriority.Render);
    }

    private void Pull()
    {
        Interlocked.Exchange(ref _pullPosted, 0);
        _session?.ReadFrame(Copy);
        if (_looked == default && _picture is not null) _looked = new Point(_picture.PixelSize.Width / 2, _picture.PixelSize.Height / 2);
        InvalidateVisual();
    }

    private unsafe void Copy(ReadOnlySpan<byte> pixels, int width, int height, RdpRect changed)
    {
        if (_picture is null || _picture.PixelSize.Width != width || _picture.PixelSize.Height != height)
        {
            _picture?.Dispose();
            _picture = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
            changed = new RdpRect(0, 0, width, height);
        }

        using ILockedFramebuffer target = _picture.Lock();
        for (int y = changed.Y; y < changed.Y + changed.Height; y++)
        {
            var row = new Span<byte>((byte*)target.Address + (y * target.RowBytes) + (changed.X * 4), changed.Width * 4);
            pixels.Slice((y * width + changed.X) * 4, changed.Width * 4).CopyTo(row);
        }
    }

    // The desktop is shown as large as fits without changing its shape, which is its own size once the server has
    // taken the size of the pane.
    private Rect Placement()
    {
        if (_picture is null) return default;
        double width = _picture.PixelSize.Width, height = _picture.PixelSize.Height;

        // On a phone the picture keeps to the width, and the keyboard coming up leaves part of it to be moved to
        // rather than all of it shrunk.
        double scale = (_phone ? Bounds.Width / width : Math.Min(Bounds.Width / width, Bounds.Height / height)) * _zoom;
        if (Math.Abs(scale - 1) < 0.01) scale = 1;
        return new Rect(
            Math.Floor(Along(Bounds.Width, width * scale, _pan.X)),
            Math.Floor(Along(Bounds.Height, height * scale, _pan.Y)),
            width * scale,
            height * scale);

        // Centered when it fits, and never pulled away from an edge when it does not.
        static double Along(double room, double size, double pan) => size <= room + 0.5 ? (room - size) / 2 : Math.Clamp(pan, room - size, 0);
    }

    public override void Render(DrawingContext context)
    {
        // Painted all over, so that the pointer is heard beside the picture too.
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_picture is null) return;
        Rect shown = Placement();
        context.DrawImage(_picture, new Rect(_picture.Size), shown);
        if (_phone && _session is not null) DrawPointer(context, shown);
    }

    // A phone has no pointer of its own, so the desktop's is drawn: without it there is no aiming from the touchpad.
    private void DrawPointer(DrawingContext context, Rect shown)
    {
        const double Larger = 1.25;
        var tip = new Point(shown.X + _looked.X * shown.Width / _picture!.PixelSize.Width, shown.Y + _looked.Y * shown.Height / _picture.PixelSize.Height);
        if (_cursorPicture is { } picture)
        {
            var size = new Size(picture.PixelSize.Width * Larger, picture.PixelSize.Height * Larger);
            context.DrawImage(picture, new Rect(picture.Size), new Rect(tip - new Vector(_hotspot.X * Larger, _hotspot.Y * Larger), size));
            return;
        }

        using (context.PushTransform(Matrix.CreateTranslation(tip.X, tip.Y)))
            context.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.2), Geometry.Parse("M0,0 L0,19 L4.5,15 L7.5,22 L11,20.5 L8,14 L14,14 Z"));
    }

    /// <summary>Has the next change of size ask the server for a desktop that fits, the keyboard's aside.</summary>
    public void FitAgain() => _askedWidth = 0;

    /// <summary>Moves the pointer as far as a finger went on a touchpad: exactly when it goes slowly, far when fast.</summary>
    public void MovePointer(Vector finger)
    {
        if (_session is null || _picture is null) return;
        double speed = Math.Clamp(0.8 + finger.Length / 6, 0.8, 3.5);
        _looked = Within(_looked + finger * speed);
        _session.MouseMove((int)_looked.X, (int)_looked.Y);
        Show(_looked);
    }

    public void ButtonAtPointer(RdpPointerButton button, bool pressed)
    {
        _session?.MouseMove((int)_looked.X, (int)_looked.Y);
        _session?.MouseButton(button, pressed);
    }

    public void WheelAtPointer(double down)
    {
        _scrolled += down * 4;
        int units = (int)_scrolled;
        _scrolled -= units;
        _session?.Wheel(vertical: true, units);
    }

    private Point Within(Point spot) => _picture is null
        ? spot
        : new Point(Math.Clamp(spot.X, 0, _picture.PixelSize.Width - 1), Math.Clamp(spot.Y, 0, _picture.PixelSize.Height - 1));

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_session is null) return;

        // The keyboard coming and going changes only the height of a phone's view. The desktop stays as it is, and is
        // moved so that the spot last touched is still there to be seen.
        if (_phone && Math.Abs(Bounds.Width - _askedWidth) < 1 && Bounds.Height <= _askedHeight + 1)
        {
            Show(_looked);
            return;
        }

        _resize.Stop();
        _resize.Start();
    }

    private void MoveTo(PointerEventArgs e) => PointAt(e.GetPosition(this));

    private void PointAt(Point at)
    {
        if (_session is null || _picture is null) return;
        Rect shown = Placement();
        if (shown.Width <= 0) return;
        double x = (at.X - shown.X) * _picture.PixelSize.Width / shown.Width;
        double y = (at.Y - shown.Y) * _picture.PixelSize.Height / shown.Height;
        _looked = Within(new Point(x, y));
        _session.MouseMove((int)x, (int)y);
        if (_phone) InvalidateVisual();
    }

    // Moves the picture so that a spot of the desktop is inside the view.
    private void Show(Point spot)
    {
        if (_picture is null) return;
        Rect shown = Placement();
        double x = shown.X + spot.X * shown.Width / _picture.PixelSize.Width;
        double y = shown.Y + spot.Y * shown.Height / _picture.PixelSize.Height;

        // Moved only as far as it takes, so that the picture follows a pointer pushed against an edge.
        double across = Math.Clamp(x, 0, Bounds.Width) - x, down = Math.Clamp(y, 0, Bounds.Height) - y;
        if (across != 0 || down != 0) _pan = new Vector(shown.X + across, shown.Y + down);
        InvalidateVisual();
    }

    // Two fingers move the picture when some of it is out of sight, and turn the wheel when all of it is in view.
    private void ScrollWithFingers(Point center, double down)
    {
        Rect shown = Placement();
        if (shown.Height > Bounds.Height + 0.5 || shown.Width > Bounds.Width + 0.5)
        {
            Pan(center - new Vector(0, down), center, 1);
            return;
        }

        PointAt(center);
        _scrolled += down * 4;
        int units = (int)_scrolled;
        _scrolled -= units;
        _session?.Wheel(vertical: true, units);
    }

    private void PinchWithFingers(Point from, Point to, double parted) => Pan(from, to, parted);

    // Keeps what was between the fingers between them.
    private void Pan(Point from, Point to, double parted)
    {
        Rect shown = Placement();
        double zoom = Math.Clamp(_zoom * parted, 1, 5);
        double factor = zoom / _zoom;
        _zoom = zoom;
        _pan = new Vector(to.X - (from.X - shown.X) * factor, to.Y - (from.Y - shown.Y) * factor);

        // Kept as shown, so that fingers pushed past an edge have nothing to undo on the way back.
        Rect now = Placement();
        _pan = new Vector(now.X, now.Y);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touch.Moved(e.Pointer.Id, e.GetPosition(this));
            if (!_touch.MayHold) _hold.Stop();
            e.Handled = true;
            return;
        }

        MoveTo(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touch.Down(e.Pointer.Id, e.GetPosition(this));
            _hold.Stop();
            if (_touch.MayHold) _hold.Start();
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        MoveTo(e);
        RdpPointerButton? button = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => RdpPointerButton.Left,
            PointerUpdateKind.MiddleButtonPressed => RdpPointerButton.Middle,
            PointerUpdateKind.RightButtonPressed => RdpPointerButton.Right,
            PointerUpdateKind.XButton1Pressed => RdpPointerButton.X1,
            PointerUpdateKind.XButton2Pressed => RdpPointerButton.X2,
            _ => null,
        };
        if (button is { } pressed) _session?.MouseButton(pressed, pressed: true);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            _hold.Stop();
            _touch.Up(e.Pointer.Id, e.GetPosition(this), Environment.TickCount64);
            e.Handled = true;
            return;
        }

        MoveTo(e);
        RdpPointerButton? button = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonReleased => RdpPointerButton.Left,
            PointerUpdateKind.MiddleButtonReleased => RdpPointerButton.Middle,
            PointerUpdateKind.RightButtonReleased => RdpPointerButton.Right,
            PointerUpdateKind.XButton1Released => RdpPointerButton.X1,
            PointerUpdateKind.XButton2Released => RdpPointerButton.X2,
            _ => null,
        };
        if (button is { } released) _session?.MouseButton(released, pressed: false);
        e.Handled = true;
    }

    // Comes after a finger was lifted too, when there is nothing left of it. Otherwise the system has taken the touch away.
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer.Type != PointerType.Touch) return;
        _hold.Stop();
        _touch.Lost(e.Pointer.Id);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_session is null) return;

        // 120 is one notch. Sideways the two count in opposite directions.
        _session.Wheel(vertical: true, (int)(e.Delta.Y * 120));
        _session.Wheel(vertical: false, (int)(-e.Delta.X * 120));
        e.Handled = true;
    }

    // Elio's own shortcuts are taken on the way down to here; every other key belongs to the remote desktop,
    // Tab and the arrows too, which would otherwise move the focus.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_session is null) return;

        // What a phone's keyboard types comes as text, which keeps the letters it really has.
        if (_phone && e.KeySymbol is { Length: > 0 } symbol && !char.IsControl(symbol[0]) && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == 0) return;

        if (Code(e) is not { } code) return;

        // A VNC server knows a key by what it types, the others by its place alone.
        string? types = _session is VncSession ? KeySymbols.Of(e, code) : null;
        if (KeySymbols.ComesAsText(types, e.KeyModifiers, ref _leftToText)) return;
        _session.Key(code, types, pressed: true);
        e.Handled = true;
    }

    // A phone's keyboard names the key and not its place.
    private static int? Code(KeyEventArgs e) => RdpKeys.Scancode(e.PhysicalKey) ?? e.Key switch
    {
        Key.Back => 0x0E,
        Key.Enter => 0x1C,
        Key.Tab => 0x0F,
        Key.Escape => 0x01,
        Key.Delete => 0xE053,
        Key.Left => 0xE04B,
        Key.Right => 0xE04D,
        Key.Up => 0xE048,
        Key.Down => 0xE050,
        _ => null,
    };

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_session is not { } session || string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;

        // Ctrl or Alt held for a letter or a digit is a shortcut, which the server knows by the key.
        if ((_holdControl || _holdAlt) && e.Text.Length == 1 && char.IsAsciiLetterOrDigit(e.Text[0]))
        {
            string name = char.IsAsciiDigit(e.Text[0]) ? "Digit" + e.Text : e.Text.ToUpperInvariant();
            if (Enum.TryParse(name, out PhysicalKey key) && RdpKeys.Scancode(key) is { } code)
            {
                PressKey(code);
                return;
            }
        }

        TypeText(session, e.Text);
    }

    /// <summary>Types what is on this device's clipboard into the desktop, for where the two clipboards are not shared.</summary>
    public async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        string? text = await clipboard.TryGetTextAsync();
        if (_session is { } session && !string.IsNullOrEmpty(text)) TypeText(session, text.Replace("\r\n", "\n").Replace('\r', '\n'));
    }

    // Line breaks and tabs are keys to the server, everything else is text. What stands between them goes in one piece:
    // a character like an emoji is made of two halves here, and a half by itself is no character to anyone.
    private void TypeText(IRdpSession session, string text)
    {
        foreach (string part in Regex.Split(text, "([\n\b\t])"))
        {
            if (part == "\n") PressKey(0x1C);
            else if (part == "\b") PressKey(0x0E);
            else if (part == "\t") PressKey(0x0F);
            else if (part.Length > 0) session.Text(part);
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_session is null || Code(e) is not { } code) return;
        _session.Key(code, pressed: false);
        e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _session?.ReleaseAll();
    }

    /// <summary>Tells the on-screen keyboard that this is somewhere to type, with no text of its own to correct.</summary>
    private sealed class KeyboardClient(RdpView owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;

        public void Show() => RaiseInputPaneActivationRequested();

        public override bool SupportsPreedit => false;

        public override bool SupportsSurroundingText => false;

        public override string SurroundingText => string.Empty;

        public override Rect CursorRectangle => new(0, Math.Max(0, owner.Bounds.Height - 1), 1, 1);

        public override TextSelection Selection
        {
            get => default;
            set { }
        }
    }

    private void OnCursorChanged(RdpCursorKind kind, RdpCursor? picture) => Dispatcher.UIThread.Post(() =>
    {
        if (_session is not null) ShowCursor(kind, picture);
    });

    // A server can send a pointer with nothing in it, after changing size for one. A phone draws its arrow then:
    // there is no aiming with a pointer that cannot be seen.
    private static bool Visible(byte[] rgba)
    {
        for (int alpha = 3; alpha < rgba.Length; alpha += 4)
            if (rgba[alpha] != 0) return true;
        return false;
    }

    private unsafe void ShowCursor(RdpCursorKind kind, RdpCursor? picture)
    {
        Cursor? previous = _cursor;
        Bitmap? previousPicture = _cursorPicture;
        _cursorPicture = null;
        _hotspot = picture is null ? default : new PixelPoint(picture.HotspotX, picture.HotspotY);

        if (kind == RdpCursorKind.Custom && picture is { Width: > 0, Height: > 0 } && picture.Rgba.Length >= picture.Width * picture.Height * 4 && (!_phone || Visible(picture.Rgba)))
        {
            fixed (byte* pixels = picture.Rgba)
            {
                _cursorPicture = new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Premul, (nint)pixels, new PixelSize(picture.Width, picture.Height), new Vector(96, 96), picture.Width * 4);
            }

            // A phone draws it on the picture instead.
            _cursor = _phone ? null : new Cursor(_cursorPicture, _hotspot);
        }
        else
        {
            _cursor = kind == RdpCursorKind.Hidden ? new Cursor(StandardCursorType.None) : null;
        }

        Cursor = _cursor;
        previous?.Dispose();
        previousPicture?.Dispose();
        if (_phone) InvalidateVisual();
    }
}
