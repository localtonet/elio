using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>The touchpad a phone shows under a desktop, with fingers put on it as a screen reports them.</summary>
[Collection(WindowCollection.Name)]
public sealed class RdpTouchpadTests(WindowFixture app)
{
    private const string Pad = "rdp-touchpad", Left = "rdp-left-button", Right = "rdp-right-button", Picture = "desktop";

    /// <summary>A desktop with the touchpad under it, in a window of its own.</summary>
    private sealed class Phone : IDisposable
    {
        private readonly RdpView _view = new() { Tag = Picture };
        private readonly RdpTouchpad _pad;
        private readonly Window _screen;
        private readonly WindowDriver _driver;

        public Phone(WindowDriver driver, FlowDirection reads = FlowDirection.LeftToRight)
        {
            _driver = driver;
            _pad = new RdpTouchpad(_view) { Height = 200 };
            Grid.SetRow(_pad, 1);
            _screen = new Window
            {
                Width = 400,
                Height = 600,
                Content = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { _view, _pad }, FlowDirection = reads },
            };
            _screen.Show(driver.Window);
            _view.Attach(Desktop);
            Desktop.Show(1000, 1000);
            driver.Settle();
            Desktop.Pointer = (500, 500);
        }

        public RdpStandIn.Desktop Desktop { get; } = new();

        /// <summary>Puts a finger on the middle of a part of the screen.</summary>
        public Finger Touch(string part) => new(_screen, Middle(part));

        /// <summary>Where the middle of a part of the screen is.</summary>
        public Point Middle(string part)
        {
            var control = _driver.Find<Control>(part, _screen);
            return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), _screen)!.Value;
        }

        /// <summary>Opens the touchpad or puts it away.</summary>
        public void ShowPad(bool shown)
        {
            _pad.IsVisible = shown;
            _driver.Settle();
        }

        public void Dispose()
        {
            _view.Detach();
            _screen.Close();
        }
    }

    private sealed class Finger(Window screen, Point at)
    {
        private readonly IHeadlessTouchPointer _touch = screen.TouchBegin(at);
        private Point _at = at;

        public Finger Slide(double right, double down = 0)
        {
            // In steps, as a screen reports it.
            for (int step = 0; step < 10; step++) screen.TouchMove(_touch, _at += new Point(right / 10, down / 10));
            return this;
        }

        public void Lift() => screen.TouchEnd(_touch, _at);

        /// <summary>The system takes the touch for a gesture of its own. The app hears no more of it, not even that it was lifted.</summary>
        public void TakeAway() => _touch.Dispose();
    }

    [Fact]
    public void AButtonUnderOneFinger_StaysDown_WhileOthersMoveThePointer() => app.Run(window =>
    {
        using var phone = new Phone(window);

        Finger thumb = phone.Touch(Left);
        phone.Touch(Pad).Slide(60).Lift();
        int after = phone.Desktop.Pointer.X;
        Assert.True(after > 500, "The pointer did not move.");

        // Dragging a window far takes several goes, and one of them may be as short as a tap.
        phone.Touch(Pad).Lift();
        phone.Touch(Pad).Slide(60).Lift();
        Assert.True(phone.Desktop.Pointer.X > after, "The pointer did not go on.");
        Assert.Equal(["Left down"], phone.Desktop.Clicked);

        thumb.Lift();
        Assert.Equal(["Left down", "Left up"], phone.Desktop.Clicked);
    });

    [Theory]
    [InlineData(Left, Pad)]
    [InlineData(Pad, Left)]
    public void TouchesTheSystemTakesAway_HoldNothing_AndDoNotStopThePointer(string first, string second) => app.Run(window =>
    {
        using var phone = new Phone(window);
        Finger one = phone.Touch(first), two = phone.Touch(second);

        one.TakeAway();
        two.TakeAway();
        Assert.Equal(["Left down", "Left up"], phone.Desktop.Clicked);

        phone.Desktop.Clicked.Clear();
        phone.Desktop.Pointer = (500, 500);
        phone.Touch(Pad).Slide(60).Lift();
        Assert.NotEqual((500, 500), phone.Desktop.Pointer);
        Assert.Empty(phone.Desktop.Clicked);
    });

    [Fact]
    public void AFingerTheSystemTakesOffTheDesktop_DoesNotStopTheNextOne() => app.Run(window =>
    {
        using var phone = new Phone(window);
        phone.Touch(Picture).Slide(60).TakeAway();
        Assert.Equal(["Left down", "Left up"], phone.Desktop.Clicked);

        phone.Desktop.Clicked.Clear();
        phone.Touch(Picture).Lift();
        Assert.Equal(["Left down", "Left up"], phone.Desktop.Clicked);
    });

    [Fact]
    public void AFingerThatSlidesOnTheButtonItHolds_Drags() => app.Run(window =>
    {
        using var phone = new Phone(window);

        Finger thumb = phone.Touch(Left).Slide(60);
        Assert.True(phone.Desktop.Pointer.X > 500, "The pointer did not move.");
        Assert.Equal(["Left down"], phone.Desktop.Clicked);

        thumb.Lift();
        Assert.Equal(["Left down", "Left up"], phone.Desktop.Clicked);
    });

    [Fact]
    public void InALanguageReadFromTheRight_ThePointerStillGoesWhereTheFingerGoes() => app.Run(window =>
    {
        using var phone = new Phone(window, FlowDirection.RightToLeft);
        phone.Touch(Pad).Slide(60).Lift();
        Assert.True(phone.Desktop.Pointer.X > 500, $"The finger went right from 500, and the pointer to {phone.Desktop.Pointer.X}.");
        Assert.True(phone.Middle(Left).X < phone.Middle(Right).X, "The left button is on the right.");
    });

    [Theory]
    [InlineData(FlowDirection.LeftToRight)]
    [InlineData(FlowDirection.RightToLeft)]
    public void ATouchpadOnShow_KeepsTheSystemsOwnGesturesOut(FlowDirection reads) => app.Run(window =>
    {
        List<PixelRect> kept = [];
        AppServices.KeepGesturesOut = parts => kept = [.. parts];
        try
        {
            using (var phone = new Phone(window, reads))
            {
                Assert.Equal([new PixelRect(0, 400, 400, 200)], kept);
                phone.ShowPad(false);
                Assert.Empty(kept);
                phone.ShowPad(true);
                Assert.Single(kept);
            }

            Assert.Empty(kept);
        }
        finally
        {
            AppServices.KeepGesturesOut = null;
        }
    });
}
