using Avalonia;
using Elio.Core;
using Elio.UI.Rdp;

namespace Elio.Tests;

public class RdpTouchTests
{
    private readonly List<string> _sent = [];
    private readonly RdpTouch _touch;

    public RdpTouchTests() => _touch = new RdpTouch
    {
        Move = at => _sent.Add($"move {at.X:0},{at.Y:0}"),
        Button = (button, pressed) => _sent.Add($"{button} {(pressed ? "down" : "up")}"),
        Scroll = (_, down) => _sent.Add($"scroll {down:0}"),
        Pinch = (_, _, parted) => _sent.Add($"pinch {(parted > 1 ? "out" : "in")}"),
    };

    private RdpPad Pad() => new()
    {
        MoveBy = by => _sent.Add($"by {by.X:0},{by.Y:0}"),
        Button = (button, pressed) => _sent.Add($"{button} {(pressed ? "down" : "up")}"),
        Wheel = down => _sent.Add($"wheel {down:0}"),
    };

    [Fact]
    public void ATapClicksAndASecondOneNearbyLandsOnTheSameSpot()
    {
        _touch.Down(1, new Point(100, 100));
        _touch.Up(1, new Point(100, 100), 1000);
        _touch.Down(2, new Point(108, 104));
        _touch.Up(2, new Point(108, 104), 1200);

        Assert.Equal(["move 100,100", "Left down", "Left up", "move 100,100", "Left down", "Left up"], _sent);
    }

    [Fact]
    public void AFingerHeldStillClicksTheRightButtonAndNothingElse()
    {
        _touch.Down(1, new Point(50, 60));
        _touch.Held();
        _touch.Up(1, new Point(50, 60), 2000);

        Assert.Equal(["move 50,60", "Right down", "Right up"], _sent);
    }

    [Fact]
    public void AFingerThatMovesDragsFromWhereItCameDown()
    {
        _touch.Down(1, new Point(10, 10));
        _touch.Moved(1, new Point(40, 10));
        _touch.Up(1, new Point(60, 10), 1000);

        Assert.Equal(["move 10,10", "Left down", "move 40,10", "move 60,10", "Left up"], _sent);
    }

    [Fact]
    public void TwoFingersScrollOrPinchAndNeverClick()
    {
        _touch.Down(1, new Point(100, 100));
        _touch.Down(2, new Point(200, 100));
        _touch.Moved(1, new Point(100, 130));
        _touch.Moved(2, new Point(200, 130));
        _touch.Up(1, new Point(100, 130), 1000);
        _touch.Up(2, new Point(200, 130), 1000);
        Assert.NotEmpty(_sent);
        Assert.All(_sent, sent => Assert.StartsWith("scroll", sent));

        _sent.Clear();
        _touch.Down(1, new Point(100, 100));
        _touch.Down(2, new Point(200, 100));
        _touch.Moved(2, new Point(260, 100));
        _touch.Up(2, new Point(260, 100), 2000);
        _touch.Up(1, new Point(100, 100), 2000);
        Assert.Equal(["pinch out"], _sent);
    }

    [Fact]
    public void TheTouchpadMovesClicksScrollsAndDrags()
    {
        RdpPad pad = Pad();

        // Moving a finger moves the pointer by as much, and clicks nothing.
        pad.Down(1, new Point(10, 10), 0);
        pad.Moved(1, new Point(30, 10));
        pad.Up(1, 100);
        Assert.Equal(["by 20,0"], _sent);

        _sent.Clear();
        pad.Down(1, new Point(50, 50), 1000);
        pad.Up(1, 1050);
        pad.Down(1, new Point(50, 50), 1150);
        pad.Moved(1, new Point(70, 50));
        pad.Up(1, 1400);
        Assert.Equal(["Left down", "Left up", "Left down", "by 20,0", "Left up"], _sent);

        _sent.Clear();
        pad.Down(1, new Point(10, 10), 5000);
        pad.Down(2, new Point(60, 10), 5010);
        pad.Up(2, 5050);
        pad.Up(1, 5060);
        Assert.Equal(["Right down", "Right up"], _sent);

        _sent.Clear();
        pad.Down(1, new Point(10, 10), 9000);
        pad.Down(2, new Point(60, 10), 9010);
        pad.Moved(1, new Point(10, 40));
        pad.Moved(2, new Point(60, 40));
        pad.Up(1, 9100);
        pad.Up(2, 9100);
        Assert.NotEmpty(_sent);
        Assert.All(_sent, sent => Assert.StartsWith("wheel", sent));
    }

    [Fact]
    public void WhileAButtonOfTheTouchpadIsHeldNothingOnThePadClicks()
    {
        RdpPad pad = Pad();
        pad.DownOn(RdpPointerButton.Left, 1, new Point(10, 10));

        // Each of these would be a click otherwise: a finger that rests before it moves, one that only touches, and two at once.
        pad.Down(2, new Point(50, 50), 1000);
        Assert.False(pad.MayHold);
        pad.Held();
        pad.Moved(2, new Point(53, 50));
        pad.Up(2, 2000);
        pad.Down(3, new Point(50, 50), 2100);
        pad.Up(3, 2150);
        pad.Down(4, new Point(50, 50), 2200);
        pad.Down(5, new Point(90, 50), 2200);
        pad.Up(4, 2250);
        pad.Up(5, 2250);
        Assert.Equal(["Left down", "by 3,0"], _sent);

        pad.Up(1, 3000);
        Assert.Equal(["Left down", "by 3,0", "Left up"], _sent);
    }

    [Fact]
    public void AFingerThatIsOnTheTouchpadBeforeTheButtonIsPressedDoesNotLetGoOfItEither()
    {
        RdpPad pad = Pad();
        pad.Down(1, new Point(50, 50), 0);
        pad.DownOn(RdpPointerButton.Left, 2, new Point(10, 10));
        pad.Up(1, 100);
        pad.Up(2, 200);
        Assert.Equal(["Left down", "Left up"], _sent);

        // Dragging with a tap has the left button down already. The one under the pad takes it over.
        pad.Down(1, new Point(50, 50), 1000);
        pad.Up(1, 1050);
        pad.Down(1, new Point(50, 50), 1150);
        pad.Moved(1, new Point(70, 50));
        _sent.Clear();
        pad.DownOn(RdpPointerButton.Left, 2, new Point(10, 10));
        pad.Moved(1, new Point(75, 50));
        pad.Up(1, 1400);
        Assert.Equal(["by 5,0"], _sent);
        pad.Up(2, 1500);
        Assert.Equal(["by 5,0", "Left up"], _sent);
    }

    [Fact]
    public void AFingerThatSlidesOnTheButtonItHoldsMovesThePointerUnlessAnotherDoes()
    {
        RdpPad pad = Pad();
        pad.DownOn(RdpPointerButton.Left, 1, new Point(10, 10));

        // A finger that presses a button shifts a little. That is a click, which stays where it was aimed.
        pad.Moved(1, new Point(18, 10));
        Assert.Equal(["Left down"], _sent);

        _sent.Clear();
        pad.Moved(1, new Point(25, 10));
        pad.Moved(1, new Point(35, 10));
        Assert.Equal(["by 10,0"], _sent);

        _sent.Clear();
        pad.Down(2, new Point(50, 50), 1000);
        pad.Moved(1, new Point(80, 10));
        pad.Moved(2, new Point(55, 50));
        pad.Up(2, 1100);
        pad.Moved(1, new Point(85, 10));
        Assert.Equal(["by 5,0"], _sent);
    }

    [Fact]
    public void AFingerThatRestedOnTheTouchpadStillMovesThePointer()
    {
        RdpPad pad = Pad();
        pad.Down(1, new Point(10, 10), 0);
        pad.Held();
        pad.Moved(1, new Point(13, 10));
        pad.Moved(1, new Point(30, 10));
        pad.Up(1, 2000);
        Assert.Equal(["Right down", "Right up", "by 20,0"], _sent);
    }

    [Fact]
    public void AFingerThatIsTakenAwayMeansNothingAndIsForgotten()
    {
        _touch.Down(1, new Point(10, 10));
        _touch.Lost(1);
        Assert.Empty(_sent);
        _touch.Down(2, new Point(10, 10));
        _touch.Moved(2, new Point(40, 10));
        _touch.Lost(2);
        Assert.Equal(["move 10,10", "Left down", "move 40,10", "Left up"], _sent);

        _sent.Clear();
        RdpPad pad = Pad();
        pad.Down(1, new Point(10, 10), 0);
        pad.Lost(1);
        Assert.Empty(_sent);
        pad.Down(2, new Point(10, 10), 1000);
        pad.Moved(2, new Point(30, 10));
        pad.Up(2, 1100);
        Assert.Equal(["by 20,0"], _sent);

        // Whatever is held when the touchpad goes is let go of, once.
        _sent.Clear();
        pad.DownOn(RdpPointerButton.Left, 1, new Point(10, 10));
        pad.DownOn(RdpPointerButton.Left, 2, new Point(20, 10));
        pad.Lost(1);
        Assert.Equal(["Left down"], _sent);
        pad.Cancel();
        pad.Lost(2);
        Assert.Equal(["Left down", "Left up"], _sent);
    }

    [Fact]
    public void APhoneAsksForADesktopItsNarrowSideCanHold()
    {
        Assert.Equal((720, 1340, 100), RdpView.DesktopFor(new Size(376, 700), display: 2.6, phone: true, scales: true, settings: null));
        Assert.Equal((376, 700, 100), RdpView.DesktopFor(new Size(376, 700), display: 1, phone: false, scales: true, settings: null));
    }
}
