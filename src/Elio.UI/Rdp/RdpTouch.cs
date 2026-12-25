using Avalonia;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>What fingers on the picture of a desktop mean to it.</summary>
/// <remarks>
/// A tap is a click, a finger held still is a right click, a finger that moves drags, and two fingers either scroll or
/// pinch. Nothing is pressed until it is clear which it is, so that a right click or a pinch never clicks first.
/// </remarks>
public sealed class RdpTouch
{
    private const double Slop = 10;
    private const double AgainDistance = 28;
    private const long AgainWithin = 400;

    private readonly Dictionary<int, Point> _fingers = [];
    private Gesture _gesture;
    private Point _start;
    private Point _center;
    private double _spread;
    private Point _tapped;
    private long _tappedAt = long.MinValue / 2;

    private enum Gesture
    {
        None,
        Waiting,
        Dragging,
        Two,
        Scrolling,
        Pinching,
        Spent,
    }

    public required Action<Point> Move { get; init; }
    public required Action<RdpPointerButton, bool> Button { get; init; }

    /// <summary>Two fingers moving together: where they are between, and how far down they went since last told.</summary>
    public required Action<Point, double> Scroll { get; init; }

    /// <summary>Two fingers parting or closing: where they were between, where they are, and by how much they parted.</summary>
    public required Action<Point, Point, double> Pinch { get; init; }

    /// <summary>One finger down and not yet moved, which is when holding it still means something.</summary>
    public bool MayHold => _gesture == Gesture.Waiting;

    public void Down(int finger, Point at)
    {
        _fingers[finger] = at;
        if (_fingers.Count == 1)
        {
            _gesture = Gesture.Waiting;
            _start = at;
        }
        else if (_fingers.Count == 2)
        {
            if (_gesture == Gesture.Dragging) Button(RdpPointerButton.Left, false);
            _gesture = Gesture.Two;
            (_center, _spread) = Between();
        }
    }

    public void Moved(int finger, Point at)
    {
        if (!_fingers.ContainsKey(finger)) return;
        _fingers[finger] = at;

        switch (_gesture)
        {
            case Gesture.Waiting when Distance(at, _start) > Slop:
                _gesture = Gesture.Dragging;
                Move(_start);
                Button(RdpPointerButton.Left, true);
                Move(at);
                break;
            case Gesture.Dragging:
                Move(at);
                break;
            case Gesture.Two or Gesture.Scrolling or Gesture.Pinching when _fingers.Count >= 2:
                TwoMoved();
                break;
        }
    }

    public void Up(int finger, Point at, long milliseconds)
    {
        if (!_fingers.Remove(finger)) return;

        if (_gesture == Gesture.Waiting)
        {
            // A second tap rarely lands on the very same spot, and the server wants that for a double click.
            bool again = milliseconds - _tappedAt <= AgainWithin && Distance(_start, _tapped) <= AgainDistance;
            _tapped = again ? _tapped : _start;
            _tappedAt = milliseconds;
            Click(_tapped, RdpPointerButton.Left);
        }
        else if (_gesture == Gesture.Dragging)
        {
            Move(at);
            Button(RdpPointerButton.Left, false);
        }

        // The finger left over from a pair does nothing until it is lifted too.
        _gesture = _fingers.Count == 0 ? Gesture.None : Gesture.Spent;
    }

    /// <summary>
    /// The finger is gone without having been lifted: the system has taken the touch for a gesture of its own. It means
    /// nothing, but a finger still counted here would make every later one the second of two.
    /// </summary>
    public void Lost(int finger)
    {
        if (!_fingers.Remove(finger)) return;
        if (_gesture == Gesture.Dragging) Button(RdpPointerButton.Left, false);
        _gesture = _fingers.Count == 0 ? Gesture.None : Gesture.Spent;
    }

    /// <summary>The finger has been held still long enough.</summary>
    public void Held()
    {
        if (_gesture != Gesture.Waiting) return;
        _gesture = Gesture.Spent;
        Click(_start, RdpPointerButton.Right);
    }

    public void Cancel()
    {
        if (_gesture == Gesture.Dragging) Button(RdpPointerButton.Left, false);
        _fingers.Clear();
        _gesture = Gesture.None;
    }

    private void Click(Point at, RdpPointerButton button)
    {
        Move(at);
        Button(button, true);
        Button(button, false);
    }

    private void TwoMoved()
    {
        (Point center, double spread) = Between();
        if (_gesture == Gesture.Two)
        {
            if (Math.Abs(spread - _spread) > Slop * 2) _gesture = Gesture.Pinching;
            else if (Distance(center, _center) > Slop) _gesture = Gesture.Scrolling;
            else return;
        }

        if (_gesture == Gesture.Scrolling) Scroll(center, center.Y - _center.Y);
        else Pinch(_center, center, _spread > 1 ? spread / _spread : 1);
        (_center, _spread) = (center, spread);
    }

    private (Point Center, double Spread) Between()
    {
        using var each = _fingers.Values.GetEnumerator();
        each.MoveNext();
        Point first = each.Current;
        each.MoveNext();
        Point second = each.Current;
        return (new Point((first.X + second.X) / 2, (first.Y + second.Y) / 2), Distance(first, second));
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
