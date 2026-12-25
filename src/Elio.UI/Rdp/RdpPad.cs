using Avalonia;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>What fingers on the touchpad under a desktop mean: the pointer moves as they move, not to where they are.</summary>
/// <remarks>
/// A tap is a click, two fingers tapping or one held still is a right click, two fingers moving turn the wheel, and a
/// tap followed at once by a finger that moves drags. While a finger holds one of the buttons under the pad, nothing on
/// the pad clicks: that would let go of the button, and of the window that is being moved with it.
/// </remarks>
public sealed class RdpPad
{
    private const double Slop = 6;
    private const double ButtonSlop = 10;
    private const double AgainDistance = 40;
    private const long AgainWithin = 300;

    private readonly Dictionary<int, Point> _fingers = [];
    private readonly Dictionary<int, Holding> _holding = [];

    // Once for each finger that keeps it down, so that a button goes up with the last of them.
    private readonly List<RdpPointerButton> _down = [];
    private Gesture _gesture;
    private Point _start;
    private Point _last;
    private bool _again;
    private Point _tapped;
    private long _tappedAt = long.MinValue / 2;

    private enum Gesture
    {
        None,
        Waiting,
        Rested,
        Moving,
        Dragging,
        Two,
        Scrolling,
        Spent,
    }

    // A finger on one of the buttons, where it was last, and whether it moves the pointer as well.
    private readonly record struct Holding(RdpPointerButton Button, Point Last, bool Slides);

    public required Action<Vector> MoveBy { get; init; }
    public required Action<RdpPointerButton, bool> Button { get; init; }

    /// <summary>How far down two fingers went since last told.</summary>
    public required Action<double> Wheel { get; init; }

    public bool MayHold => _gesture == Gesture.Waiting;

    public void Down(int finger, Point at, long milliseconds)
    {
        _fingers[finger] = at;
        if (_fingers.Count == 1)
        {
            _gesture = Gesture.Waiting;
            _start = _last = at;
            _again = milliseconds - _tappedAt <= AgainWithin && Distance(at, _tapped) <= AgainDistance;
        }
        else if (_fingers.Count == 2)
        {
            if (_gesture == Gesture.Dragging) Release(RdpPointerButton.Left);
            _gesture = Gesture.Two;
            _last = Center();
        }

        if (_holding.Count > 0) OnlyMove();
    }

    /// <summary>A finger came down on one of the buttons, which stays down until that finger goes.</summary>
    public void DownOn(RdpPointerButton button, int finger, Point at)
    {
        _holding[finger] = new Holding(button, at, Slides: false);
        Press(button);
        OnlyMove();
    }

    public void Moved(int finger, Point at)
    {
        if (_holding.TryGetValue(finger, out Holding held)) _holding[finger] = Slide(held, at);
        if (!_fingers.ContainsKey(finger)) return;
        _fingers[finger] = at;

        switch (_gesture)
        {
            case Gesture.Waiting or Gesture.Rested when Distance(at, _start) > Slop:
                bool drags = _gesture == Gesture.Waiting && _again;
                _gesture = drags ? Gesture.Dragging : Gesture.Moving;
                if (drags) Press(RdpPointerButton.Left);
                MoveBy(at - _last);
                _last = at;
                break;
            case Gesture.Moving or Gesture.Dragging:
                MoveBy(at - _last);
                _last = at;
                break;
            case Gesture.Two when Distance(Center(), _last) > Slop:
            case Gesture.Scrolling when _fingers.Count >= 2:
                _gesture = Gesture.Scrolling;
                Point center = Center();
                Wheel(center.Y - _last.Y);
                _last = center;
                break;
        }
    }

    public void Up(int finger, long milliseconds)
    {
        Gesture ended = _gesture;
        if (!Forget(finger)) return;

        if (ended == Gesture.Waiting)
        {
            _tapped = _start;
            _tappedAt = milliseconds;
            Click(RdpPointerButton.Left);
        }
        else if (ended == Gesture.Two)
        {
            Click(RdpPointerButton.Right);
        }
    }

    /// <summary>
    /// The finger is gone without having been lifted: the system has taken the touch for a gesture of its own. It means
    /// nothing, but a finger still counted here would make every later one the second of two.
    /// </summary>
    public void Lost(int finger) => Forget(finger);

    /// <summary>The finger has been held still long enough.</summary>
    public void Held()
    {
        if (_gesture != Gesture.Waiting) return;

        // Lifting it means nothing any more, but it can still go on and move the pointer.
        _gesture = Gesture.Rested;
        _start = _last = Center();
        Click(RdpPointerButton.Right);
    }

    public void Cancel()
    {
        foreach (RdpPointerButton button in _down.Distinct()) Button(button, false);
        _down.Clear();
        _holding.Clear();
        _fingers.Clear();
        _gesture = Gesture.None;
    }

    // Lets go of what the finger kept down, and says whether it was on the pad.
    private bool Forget(int finger)
    {
        if (_holding.Remove(finger, out Holding held)) Release(held.Button);
        if (!_fingers.Remove(finger)) return false;

        if (_gesture == Gesture.Dragging) Release(RdpPointerButton.Left);
        _gesture = _fingers.Count == 0 ? Gesture.None : Gesture.Spent;
        if (_holding.Count > 0) OnlyMove();
        return true;
    }

    // With a button held there is no click to wait for: one finger moves the pointer from the start, and two turn the wheel.
    private void OnlyMove()
    {
        if (_fingers.Count == 0 || _gesture == Gesture.Dragging) return;
        _gesture = _fingers.Count == 1 ? Gesture.Moving : Gesture.Scrolling;
        _last = Center();
    }

    // The finger that holds a button drags with it by sliding, unless another one on the pad moves the pointer. A little
    // shifting is no sliding: a finger does not lie quite still, and a click has to stay where it was aimed.
    private Holding Slide(Holding held, Point at)
    {
        if (_fingers.Count > 0) return held with { Last = at, Slides = false };
        if (!held.Slides) return Distance(at, held.Last) > ButtonSlop ? held with { Last = at, Slides = true } : held;
        MoveBy(at - held.Last);
        return held with { Last = at };
    }

    private void Press(RdpPointerButton button)
    {
        if (!_down.Contains(button)) Button(button, true);
        _down.Add(button);
    }

    private void Release(RdpPointerButton button)
    {
        _down.Remove(button);
        if (!_down.Contains(button)) Button(button, false);
    }

    private void Click(RdpPointerButton button)
    {
        Button(button, true);
        Button(button, false);
    }

    private Point Center()
    {
        double x = 0, y = 0;
        foreach (Point at in _fingers.Values)
        {
            x += at.X;
            y += at.Y;
        }

        return new Point(x / _fingers.Count, y / _fingers.Count);
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
