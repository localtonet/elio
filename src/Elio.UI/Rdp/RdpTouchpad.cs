using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>A touchpad under a phone's view of a desktop, with its two buttons, for aiming at what is too small to tap.</summary>
public sealed class RdpTouchpad : UserControl
{
    // Every touchpad on show, and where. There can be one in each pane.
    private static readonly Dictionary<RdpTouchpad, PixelRect> OnShow = [];

    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public RdpTouchpad(RdpView view)
    {
        // As on the desktop above it, whichever way the app is read: a finger that goes right moves the pointer right, and
        // the left button is on the left.
        FlowDirection = FlowDirection.LeftToRight;

        var gestures = new RdpPad
        {
            MoveBy = view.MovePointer,
            Button = view.ButtonAtPointer,
            Wheel = view.WheelAtPointer,
        };
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            gestures.Held();
        };

        var pad = Surface("rdp-touchpad");
        pad.PointerPressed += (_, e) =>
        {
            gestures.Down(e.Pointer.Id, e.GetPosition(pad), Environment.TickCount64);
            _hold.Stop();
            if (gestures.MayHold) _hold.Start();
            e.Pointer.Capture(pad);
            e.Handled = true;
        };
        pad.PointerMoved += (_, e) =>
        {
            gestures.Moved(e.Pointer.Id, e.GetPosition(pad));
            if (!gestures.MayHold) _hold.Stop();
            e.Handled = true;
        };
        pad.PointerReleased += (_, e) =>
        {
            _hold.Stop();
            gestures.Up(e.Pointer.Id, Environment.TickCount64);
            e.Handled = true;
        };

        // Comes after a finger was lifted too, when there is nothing left of it. Otherwise the system has taken the touch away.
        pad.PointerCaptureLost += (_, e) =>
        {
            _hold.Stop();
            gestures.Lost(e.Pointer.Id);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _hold.Stop();
            gestures.Cancel();
            KeepGesturesOut(shown: false);
        };
        LayoutUpdated += (_, _) => KeepGesturesOut(IsEffectivelyVisible);

        // Held down for as long as the finger stays, so that another finger on the pad can drag with it, or this one by
        // sliding.
        Border Mouse(RdpPointerButton button, string tag)
        {
            Border key = Surface(tag);
            key.PointerPressed += (_, e) =>
            {
                gestures.DownOn(button, e.Pointer.Id, e.GetPosition(key));
                key.Background = ElioColors.Accent;
                e.Pointer.Capture(key);
                e.Handled = true;
            };
            key.PointerMoved += (_, e) =>
            {
                gestures.Moved(e.Pointer.Id, e.GetPosition(key));
                e.Handled = true;
            };
            key.PointerReleased += (_, e) =>
            {
                Let(e.Pointer.Id);
                e.Handled = true;
            };
            key.PointerCaptureLost += (_, e) => Let(e.Pointer.Id);
            return key;

            void Let(int finger)
            {
                gestures.Lost(finger);
                key.Background = ElioColors.Control;
            }
        }

        Border left = Mouse(RdpPointerButton.Left, "rdp-left-button");
        Border right = Mouse(RdpPointerButton.Right, "rdp-right-button");
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*"), Height = 42, Children = { left, right } };
        Grid.SetColumn(right, 2);
        Grid.SetRow(buttons, 2);

        Content = new Border
        {
            Background = ElioColors.Chrome,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(4),
            Child = new Grid { RowDefinitions = new RowDefinitions("*,4,Auto"), Children = { pad, buttons } },
        };
    }

    // The buttons lie at the edges of the screen, and fingers on the pad often start there. That is where Android's swipe back
    // starts as well, and taking a touch for one would end it here and let go of the window that is being moved.
    private void KeepGesturesOut(bool shown)
    {
        if (AppServices.KeepGesturesOut is not { } keepOut) return;

        PixelRect where = shown && TopLevel.GetTopLevel(this) is { } screen && this.TranslatePoint(default, screen) is { } corner
            ? PixelRect.FromRect(new Rect(corner, Bounds.Size), screen.RenderScaling)
            : default;
        if (where == OnShow.GetValueOrDefault(this)) return;

        if (where == default) OnShow.Remove(this);
        else OnShow[this] = where;
        keepOut(OnShow.Values);
    }

    private static Border Surface(string tag) => new()
    {
        Background = ElioColors.Control,
        CornerRadius = new CornerRadius(ElioStyle.RowRadius),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        Tag = tag,
    };
}
