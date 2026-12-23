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
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public RdpTouchpad(RdpView view)
    {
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
        DetachedFromVisualTree += (_, _) =>
        {
            _hold.Stop();
            gestures.Cancel();
        };

        // Held down for as long as the finger stays, so that another finger on the pad can drag with it.
        Border Mouse(RdpPointerButton button, string tag)
        {
            Border key = Surface(tag);
            key.PointerPressed += (_, e) =>
            {
                view.ButtonAtPointer(button, true);
                key.Background = ElioColors.Accent;
                e.Pointer.Capture(key);
                e.Handled = true;
            };
            key.PointerReleased += (_, e) => Let(e);
            key.PointerCaptureLost += (_, _) => Let(null);
            return key;

            void Let(PointerReleasedEventArgs? e)
            {
                view.ButtonAtPointer(button, false);
                key.Background = ElioColors.Control;
                if (e is not null) e.Handled = true;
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

    private static Border Surface(string tag) => new()
    {
        Background = ElioColors.Control,
        CornerRadius = new CornerRadius(ElioStyle.RowRadius),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        Tag = tag,
    };
}
