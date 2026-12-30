using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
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
    private (RdpCursorKind Kind, RdpCursor? Shape) _pointer;
    private double _pointerScale;
    private TopLevel? _window;
    private DesktopSettings? _settings;
    private int _pullPosted;

    private const int EndKey = 0xE04F, DeleteKey = 0xE053, BackspaceKey = 0x0E, LeftKey = 0xE04B, RightKey = 0xE04D, ControlKey = 0x1D;

    // The key with the logo or Alt, while it is held and no other has been sent after it.
    private int? _alone;

    // A phone: the desktop is larger than the screen can show at its own size, fingers stand in for the mouse and the
    // keyboard is on the screen.
    private readonly bool _phone;
    private const double SmallestDesktopSide = 720;
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly RdpTouch _touch;
    private readonly PhoneKeyboard? _keyboard;
    private bool _typing;
    private bool _holdControl;
    private bool _holdAlt;
    private bool _holdOption;

    // Whether the last key that types something was left to come as text.
    private bool _leftToText;
    private double _zoom = 1;
    private Vector _pan;
    private double _askedWidth;
    private double _askedHeight;
    private PixelPoint _hotspot;
    private Point _looked;
    private double _scrolled;

    public RdpView() : this(AppServices.MobileLayout)
    {
    }

    internal RdpView(bool phone)
    {
        _phone = phone;
        _touch = new RdpTouch
        {
            Move = PointAt,
            Button = (button, pressed) =>
            {
                // Typing goes on wherever this click has put the cursor.
                _keyboard?.Break();
                _session?.MouseButton(button, pressed);
            },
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
            _keyboard = new PhoneKeyboard(this, EnterText, Tap);
            AddHandler(TextInputMethodClientRequestedEvent, (_, e) =>
            {
                // Only once asked for: a tap on the desktop is a click, not a wish to type.
                if (_typing) e.Client = _keyboard;
            });
        }

        // A shortcut of Elio's own is taken before it gets here, but the key it begins with has been sent.
        AddHandler(KeyDownEvent, (_, e) => { if (e.Handled) NotAlone(); }, RoutingStrategies.Tunnel, handledEventsToo: true);

        // The picture comes laid out from the other computer. In a window that reads from right to left it would be drawn
        // as its mirror image, letters and all.
        FlowDirection = FlowDirection.LeftToRight;

        Focusable = true;
        ClipToBounds = true;
        Tag = "rdp-view";
        _resize.Tick += (_, _) => AskForDesktop();
    }

    /// <summary>Asks for the desktop that goes with the view as it is now.</summary>
    internal void AskForDesktop()
    {
        _resize.Stop();
        if (_session is not { } session || Bounds.Width < 1 || Bounds.Height < 1) return;

        (_askedWidth, _askedHeight) = (Bounds.Width, Bounds.Height);
        (int width, int height, int percent) = DesktopFor(Bounds.Size, Display, _phone, session.Scales, Settings);
        session.Resize(width, height, percent);
        FitPointer();
    }

    /// <summary>
    /// What the user has chosen for the desktop. Null leaves all of it to Elio. One that is open takes its new size at
    /// once.
    /// </summary>
    public DesktopSettings? Settings
    {
        get => _settings;
        set
        {
            _settings = value;
            AskAgain();
        }
    }

    // How many of the display's pixels make up one unit of the interface.
    private double Display => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    /// <summary>
    /// The same target, with the desktop to connect with. A view that is not laid out yet has no size, and asks for
    /// another desktop once it has.
    /// </summary>
    public RdpTarget Fit(RdpTarget target)
    {
        Size view = Bounds is { Width: >= 200, Height: >= 200 } ? Bounds.Size : new Size(1280, 800);
        (int width, int height, _) = DesktopFor(view, Display, _phone, scales: false, Settings);
        return target with { Width = width, Height = height, Scaled = DesktopFor(view, Display, _phone, scales: true, Settings) };
    }

    /// <summary>The desktop to ask for, to be shown in a view of this size: its own size, and how large letters and windows are on it, in percent.</summary>
    /// <param name="display">How many of the display's pixels make up one unit of the view's size.</param>
    /// <param name="scales">Whether the computer draws letters and windows larger itself when it is told to.</param>
    public static (int Width, int Height, int Percent) DesktopFor(Size view, double display, bool phone, bool scales, DesktopSettings? settings)
    {
        int? chosen = settings?.Scale;
        if (settings?.FixedSize is { } size) return (size.Width, size.Height, scales ? chosen ?? 100 : 100);

        if (phone)
        {
            double larger = Math.Clamp(SmallestDesktopSide / Math.Max(1, Math.Min(view.Width, view.Height)), 1, 3);
            return ((int)Math.Round(view.Width * larger), (int)Math.Round(view.Height * larger), 100);
        }

        // As many pixels as the display has there make the sharpest picture, and the most to send. The computer then has
        // to draw everything larger, or it would come out tiny. One that does not do that is asked for fewer pixels, and
        // its picture is enlarged here.
        double percent = Math.Clamp(chosen ?? display * 100, 100, 500);
        bool sharp = scales && settings?.Quality != DesktopQuality.Least;
        double pixels = sharp ? display : display * 100 / percent;
        return ((int)Math.Round(view.Width * pixels), (int)Math.Round(view.Height * pixels), sharp ? (int)Math.Round(percent) : 100);
    }

    /// <summary>Raised when Ctrl, Alt or Option is taken up or let go of.</summary>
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

    /// <summary>A Mac's Option key, held the same way. It is where the others have the key with their logo.</summary>
    public bool HoldOption
    {
        get => _holdOption;
        set
        {
            _holdOption = value;
            StickyChanged?.Invoke();
        }
    }

    /// <summary>Presses and lets go of a key that is on the screen, with those that are held for it.</summary>
    public void PressKey(int scancode)
    {
        _keyboard?.Break();
        Tap(scancode);
    }

    private void Tap(Key key, int times)
    {
        for (int i = 0; i < times; i++) Tap(key switch { Key.Back => BackspaceKey, Key.Left => LeftKey, _ => RightKey });
    }

    private void Tap(int scancode)
    {
        if (_session is not { } session) return;

        if (_holdControl) session.Key(0x1D, pressed: true);
        if (_holdOption) session.Key(0xE05B, pressed: true);
        if (_holdAlt) session.Key(0x38, pressed: true);
        session.Key(scancode, pressed: true);
        session.Key(scancode, pressed: false);
        if (_holdAlt) session.Key(0x38, pressed: false);
        if (_holdOption) session.Key(0xE05B, pressed: false);
        if (_holdControl) session.Key(0x1D, pressed: false);
        HoldControl = HoldAlt = HoldOption = false;
    }

    /// <summary>Presses Ctrl, Alt and Del, which this computer would take for itself if they were pressed on its keyboard.</summary>
    public void PressSecureAttention()
    {
        _holdControl = _holdAlt = true;
        PressKey(DeleteKey);
    }

    /// <summary>Brings the phone's keyboard up for the desktop, or puts it away if it is up.</summary>
    public void ToggleKeyboard()
    {
        if (_keyboard is null || TopLevel.GetTopLevel(this) is not { } top) return;

        bool up = IsFocused && top.InputPane?.State == InputPaneState.Open;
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
        _pointer = default;
        ShowPointer();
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
        PixelSize? before = _picture?.PixelSize;
        _session?.ReadFrame(Copy);
        if (_picture?.PixelSize != before) FitPointer();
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
    internal Rect Placement()
    {
        if (_picture is null) return default;
        double width = _picture.PixelSize.Width, height = _picture.PixelSize.Height;

        // On a phone the picture keeps to the width, and the keyboard coming up leaves part of it to be moved to
        // rather than all of it shrunk.
        double display = Display;
        double scale = (_phone ? Bounds.Width / width : Math.Min(Bounds.Width / width, Bounds.Height / height)) * _zoom;

        // Nothing is as sharp as one of the display's pixels for each of the desktop's. A desktop a little smaller than
        // the pane, as that of xrdp nearly always is, is shown like that with a margin around it.
        if (scale * display is > 0.99 and var enlarged && enlarged < (_phone ? 1.01 : 1.1)) scale = 1 / display;
        return new Rect(
            OnAPixel(Along(Bounds.Width, width * scale, _pan.X)),
            OnAPixel(Along(Bounds.Height, height * scale, _pan.Y)),
            width * scale,
            height * scale);

        double OnAPixel(double at) => Math.Floor(at * display + 0.01) / display;

        // Centered when it fits, and never pulled away from an edge when it does not.
        static double Along(double room, double size, double pan) => size <= room + 0.5 ? (room - size) / 2 : Math.Clamp(pan, room - size, 0);
    }

    public override void Render(DrawingContext context)
    {
        // Painted all over, so that the pointer is heard beside the picture too.
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_picture is null) return;
        Rect shown = Placement();
        bool exact = Math.Abs(shown.Width * Display - _picture.PixelSize.Width) < 0.5;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = exact ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality }))
            context.DrawImage(_picture, new Rect(_picture.Size), shown);

        // A Mac's pointer is in its picture.
        if (_phone && _session is not (null or MacScreenSession)) DrawPointer(context, shown);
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

        AskAgain();
    }

    // The window can be dragged to a display with finer pixels, and the tab to a window that is on one.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        if (_window is not null) _window.ScalingChanged += OnDisplayChanged;
        if (_phone && _window?.InputPane is { } keyboard) keyboard.StateChanged += OnKeyboardChanged;
        OnDisplayChanged(this, e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not null) _window.ScalingChanged -= OnDisplayChanged;
        if (_window?.InputPane is { } keyboard) keyboard.StateChanged -= OnKeyboardChanged;
        _window = null;
    }

    private void OnKeyboardChanged(object? sender, InputPaneStateEventArgs e) => KeyboardChanged(e.NewState);

    /// <summary>
    /// A keyboard that was put away with the phone's own key stays away until it is asked for again. The next tap on the
    /// desktop would otherwise bring it back.
    /// </summary>
    internal void KeyboardChanged(InputPaneState state)
    {
        if (IsFocused) _typing = state == InputPaneState.Open;
    }

    // A phone's desktop goes by the width of its screen, and its keyboard may be up just now.
    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (!_phone) AskAgain();
    }

    // Not at once: a window being dragged to another size goes through many of them.
    private void AskAgain()
    {
        if (_session is null) return;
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
        if (_keyboard?.Takes(e) == true)
        {
            e.Handled = true;
            return;
        }

        if (_session is null) return;

        // What a phone's keyboard types comes as text, which keeps the letters it really has.
        if (_phone && e.KeySymbol is { Length: > 0 } symbol && !char.IsControl(symbol[0]) && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == 0) return;

        if (Code(e) is not { } code) return;

        // In a browser the two clipboards are not shared, so this types what is on this device's one.
        if (OperatingSystem.IsBrowser() && e.PhysicalKey == PhysicalKey.V && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            _session.ReleaseAll();
            _ = PasteAsync();
            e.Handled = true;
            return;
        }

        // Ctrl+Alt+Del never gets here: this computer keeps it for itself. Windows' own client sends it for this.
        if (code == EndKey && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt) && _session is not (IVncSession or IMacScreenSession))
        {
            _session.Key(DeleteKey, pressed: true);
            _session.Key(DeleteKey, pressed: false);
            e.Handled = true;
            return;
        }

        // A VNC server knows a key by what it types, the others by its place alone.
        string? types = _session is IVncSession ? KeySymbols.Of(e, code) : null;
        if (KeySymbols.ComesAsText(types, e.KeyModifiers, ref _leftToText)) return;
        _session.Key(code, types, pressed: true);
        _alone = code is 0x38 or 0xE038 or 0xE05B or 0xE05C ? code : null;

        // A Mac says nothing of most keys that are let go while Command is held, so such a key is let go at once.
        if (MacKeyboard && (e.KeyModifiers & KeyModifiers.Meta) != 0 && !IsHeld(code)) _session.Key(code, pressed: false);
        e.Handled = true;
    }

    // Windows opens its Start menu when the key with the logo goes down and up again and no other in between, and a program
    // the menu it has with Alt. Somebody who changes to another window with Alt+Tab, or uses a shortcut of Elio's, does not
    // want that. Ctrl in between keeps both from happening, and does nothing by itself.
    private void NotAlone()
    {
        if (_alone is null) return;
        _alone = null;
        if (_session is null or IMacScreenSession) return;
        _session.Key(ControlKey, pressed: true);
        _session.Key(ControlKey, pressed: false);
    }

    /// <summary>See <see cref="DeviceKeyboard.Mac"/>.</summary>
    internal bool MacKeyboard { get; set; } = DeviceKeyboard.Mac;

    // Ctrl, Shift, Alt, the keys with a logo and Caps Lock.
    private static bool IsHeld(int code) => code is 0x1D or 0xE01D or 0x2A or 0x36 or 0x38 or 0xE038 or 0xE05B or 0xE05C or 0x3A;

    // A Mac's screen knows the keys by their place on a PC's keyboard, where Alt is beside the space bar. On a Mac's
    // own keyboard Command is there.
    private int? Code(KeyEventArgs e) => MacKeyboard && _session is IMacScreenSession
        ? PlaceOf(e) switch { 0xE05B or 0xE05C => IMacScreenSession.CommandKey, IMacScreenSession.CommandKey => 0xE05B, var other => other }
        : PlaceOf(e);

    // A phone's keyboard names the key and not its place.
    private static int? PlaceOf(KeyEventArgs e) => RdpKeys.Scancode(e.PhysicalKey) ?? e.Key switch
    {
        Key.Back => BackspaceKey,
        Key.Enter => 0x1C,
        Key.Tab => 0x0F,
        Key.Escape => 0x01,
        Key.Delete => DeleteKey,
        Key.Left => LeftKey,
        Key.Right => RightKey,
        Key.Up => 0xE048,
        Key.Down => 0xE050,
        _ => null,
    };

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_keyboard is not null) _keyboard.Enter(e.Text ?? string.Empty);
        else if (_session is null || string.IsNullOrEmpty(e.Text)) return;
        else EnterText(e.Text);
        e.Handled = true;
    }

    private void EnterText(string text)
    {
        if (_session is not { } session) return;

        // Ctrl or Alt held for a letter, a digit or the space bar is a shortcut, which the server knows by the key.
        if ((_holdControl || _holdAlt || _holdOption) && text.Length == 1 && (char.IsAsciiLetterOrDigit(text[0]) || text == " "))
        {
            string name = text == " " ? nameof(PhysicalKey.Space) : char.IsAsciiDigit(text[0]) ? "Digit" + text : text.ToUpperInvariant();
            if (Enum.TryParse(name, out PhysicalKey key) && RdpKeys.Scancode(key) is { } code)
            {
                Tap(code);
                return;
            }
        }

        TypeText(session, text);
    }

    /// <summary>Types what is on this device's clipboard into the desktop, for where the two clipboards are not shared.</summary>
    /// <param name="confirm">Asked about the text before any of it is typed.</param>
    public async Task PasteAsync(Func<string, Task<bool>>? confirm = null)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        string? text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text) || (confirm is not null && !await confirm(text))) return;
        _keyboard?.Break();
        if (_session is { } session) TypeText(session, text.Replace("\r\n", "\n").Replace('\r', '\n'));
    }

    // Line breaks and tabs are keys to the server, everything else is text. What stands between them goes in one piece:
    // a character like an emoji is made of two halves here, and a half by itself is no character to anyone.
    private void TypeText(IRdpSession session, string text)
    {
        foreach (string part in Regex.Split(text, "([\n\b\t])"))
        {
            if (part == "\n") Tap(0x1C);
            else if (part == "\b") Tap(BackspaceKey);
            else if (part == "\t") Tap(0x0F);
            else if (part.Length > 0) session.Text(part);
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_session is null || Code(e) is not { } code) return;
        _session.Key(code, pressed: false);
        if (code == _alone) _alone = null;
        e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        NotAlone();
        _session?.ReleaseAll();
    }

    private void OnCursorChanged(RdpCursorKind kind, RdpCursor? picture) => Dispatcher.UIThread.Post(() =>
    {
        if (_session is null) return;
        _pointer = (kind, picture);
        ShowPointer();
    });

    // How much larger than it came the pointer has to be made to go with the picture. It is never made smaller than it
    // is on the desktop, or it would be hard to find. A Mac counts the size of a pointer in units, the others in pixels.
    private double PointerScale()
    {
        if (_phone || _picture is null) return 1;
        double display = Display, scale = Math.Max(1, Placement().Width * display / _picture.PixelSize.Width);
        return OperatingSystem.IsMacOS() ? scale / display : scale;
    }

    /// <summary>How much larger than it came the pointer is shown, and where in it its tip is.</summary>
    internal (double Scale, PixelPoint Tip) PointerShown => (_pointerScale, _hotspot);

    // Makes the pointer anew when the picture is shown larger or smaller than before.
    private void FitPointer()
    {
        if (_pointer.Kind == RdpCursorKind.Custom && Math.Abs(PointerScale() - _pointerScale) > 0.05) ShowPointer();
    }

    // A server can send a pointer with nothing in it, after changing size for one. A phone draws its arrow then:
    // there is no aiming with a pointer that cannot be seen.
    private static bool Visible(byte[] rgba)
    {
        for (int alpha = 3; alpha < rgba.Length; alpha += 4)
            if (rgba[alpha] != 0) return true;
        return false;
    }

    private unsafe void ShowPointer()
    {
        (RdpCursorKind kind, RdpCursor? picture) = _pointer;
        Cursor? previous = _cursor;
        Bitmap? previousPicture = _cursorPicture;
        _cursorPicture = null;
        _hotspot = picture is null ? default : new PixelPoint(picture.HotspotX, picture.HotspotY);
        _pointerScale = PointerScale();

        if (kind == RdpCursorKind.Custom && picture is { Width: > 0, Height: > 0 } && picture.Rgba.Length >= picture.Width * picture.Height * 4 && (!_phone || Visible(picture.Rgba)))
        {
            fixed (byte* pixels = picture.Rgba)
            {
                _cursorPicture = new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Premul, (nint)pixels, new PixelSize(picture.Width, picture.Height), new Vector(96, 96), picture.Width * 4);
            }

            if (Math.Abs(_pointerScale - 1) > 0.05)
            {
                using Bitmap asItCame = _cursorPicture;
                _cursorPicture = asItCame.CreateScaledBitmap(new PixelSize(Math.Max(1, Scaled(picture.Width)), Math.Max(1, Scaled(picture.Height))));
                _hotspot = new PixelPoint(Scaled(_hotspot.X), Scaled(_hotspot.Y));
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

        int Scaled(int pixels) => (int)Math.Round(pixels * _pointerScale);
    }
}
