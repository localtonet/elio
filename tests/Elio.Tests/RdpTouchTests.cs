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
        var pad = new RdpPad
        {
            MoveBy = by => _sent.Add($"by {by.X:0},{by.Y:0}"),
            Button = (button, pressed) => _sent.Add($"{button} {(pressed ? "down" : "up")}"),
            Wheel = down => _sent.Add($"wheel {down:0}"),
        };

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
    public void APhoneAsksForADesktopItsNarrowSideCanHold()
    {
        Assert.Equal((720, 1340), RdpView.DesktopSize(new Size(376, 700), phone: true));
        Assert.Equal((376, 700), RdpView.DesktopSize(new Size(376, 700), phone: false));
    }
}
