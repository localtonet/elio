using Avalonia;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>What fingers on the touchpad under a desktop mean: the pointer moves as they move, not to where they are.</summary>
/// <remarks>
/// A tap is a click, two fingers tapping or one held still is a right click, two fingers moving turn the wheel, and a
/// tap followed at once by a finger that moves drags.
/// </remarks>
public sealed class RdpPad
{
    private const double Slop = 6;
    private const double AgainDistance = 40;
    private const long AgainWithin = 300;

    private readonly Dictionary<int, Point> _fingers = [];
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
        Moving,
        Dragging,
        Two,
        Scrolling,
        Spent,
    }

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
            if (_gesture == Gesture.Dragging) Button(RdpPointerButton.Left, false);
            _gesture = Gesture.Two;
            _last = Center();
        }
    }

    public void Moved(int finger, Point at)
    {
        if (!_fingers.ContainsKey(finger)) return;
        _fingers[finger] = at;

        switch (_gesture)
        {
            case Gesture.Waiting when Distance(at, _start) > Slop:
                _gesture = _again ? Gesture.Dragging : Gesture.Moving;
                if (_again) Button(RdpPointerButton.Left, true);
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
        if (!_fingers.Remove(finger)) return;

        if (_gesture == Gesture.Waiting)
        {
            _tapped = _start;
            _tappedAt = milliseconds;
            Click(RdpPointerButton.Left);
        }
        else if (_gesture == Gesture.Two)
        {
            Click(RdpPointerButton.Right);
        }
        else if (_gesture == Gesture.Dragging)
        {
            Button(RdpPointerButton.Left, false);
        }

        _gesture = _fingers.Count == 0 ? Gesture.None : Gesture.Spent;
    }

    /// <summary>The finger has been held still long enough.</summary>
    public void Held()
    {
        if (_gesture != Gesture.Waiting) return;
        _gesture = Gesture.Spent;
        Click(RdpPointerButton.Right);
    }

    public void Cancel()
    {
        if (_gesture == Gesture.Dragging) Button(RdpPointerButton.Left, false);
        _fingers.Clear();
        _gesture = Gesture.None;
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
