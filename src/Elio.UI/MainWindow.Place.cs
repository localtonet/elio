using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

// Where the window stands: remembered while it is open, and gone back to when Elio is started again.
public partial class MainWindow
{
    // The strip along the window's top is what it is moved by. This much of it has to be on a screen to get hold of it.
    private const double StripHeight = 38;
    private const double LeastStripHeight = 20;
    private const double LeastStripWidth = 120;

    private WindowPlace? _place;
    private bool _opened;
    private bool _notingPlace;

    /// <summary>
    /// Where the window stands now, or goes back to from filling the screen or lying in the taskbar. Null for a window that
    /// has never been on show.
    /// </summary>
    internal WindowPlace? Place
    {
        get
        {
            NotePlace();
            return _place;
        }
    }

    /// <summary>Has the window open where one stood before, if there is still a screen there. To be called before it is shown.</summary>
    internal void StandAsBefore(WindowPlace? before)
    {
        // Nothing Elio wrote itself has no size.
        if (before is not { Width: > 0, Height: > 0 }) return;

        // The first screen counts for a window that has no other.
        IEnumerable<Screen> screens = Screens.All.OrderByDescending(screen => screen.IsPrimary);
        (PixelPoint? corner, Size size) = Fit(before, [.. screens.Select(screen => (screen.WorkingArea, screen.Scaling))]);

        // The place comes first: how many pixels the size comes to depends on the screen the window is on.
        if (corner is PixelPoint there) Position = there;
        (Width, Height) = (size.Width, size.Height);
        if (before.Maximized) WindowState = WindowState.Maximized;
        _place = before;
    }

    /// <summary>Works out where a window can open and how large, from where it stood and the screens there are now.</summary>
    /// <param name="screens">The part of each screen that windows are put in, and its scale. The first is the one to go by where none is left.</param>
    /// <returns>The corner is null where the window could not be got hold of any more, and the system has to find a place for it.</returns>
    internal static (PixelPoint? Corner, Size Size) Fit(WindowPlace before, IReadOnlyList<(PixelRect Area, double Scale)> screens)
    {
        (PixelRect Area, double Scale)? best = null;
        double most = 0;
        foreach ((PixelRect area, double scale) in screens)
        {
            var strip = new Rect(before.X, before.Y, before.Width * scale, StripHeight * scale);
            Rect seen = strip.Intersect(new Rect(area.X, area.Y, area.Width, area.Height));
            if (seen.Width < Math.Min(LeastStripWidth * scale, strip.Width) || seen.Height < LeastStripHeight * scale) continue;

            if (seen.Width * seen.Height <= most) continue;
            (best, most) = ((area, scale), seen.Width * seen.Height);
        }

        var size = new Size(before.Width, before.Height);
        if ((best ?? (screens.Count > 0 ? screens[0] : null)) is var (room, factor))
        {
            // A screen can have become smaller since, or been changed for another one.
            size = new Size(Math.Min(size.Width, room.Width / factor), Math.Min(size.Height, room.Height / factor));
        }

        return (best is null ? null : new PixelPoint(before.X, before.Y), size);
    }

    private void WatchPlace()
    {
        PositionChanged += (_, _) => NotePlaceSoon();
        Resized += (_, _) => NotePlaceSoon();
        Opened += (_, _) =>
        {
            _opened = true;
            NotePlaceSoon();
        };
    }

    // The system tells how large the window has become before it tells that it fills the screen now. So this is looked at
    // once it has said all it has to say, and not while it speaks.
    private void NotePlaceSoon()
    {
        if (_notingPlace) return;

        _notingPlace = true;
        Dispatcher.UIThread.Post(() =>
        {
            _notingPlace = false;
            NotePlace();
        }, DispatcherPriority.Background);
    }

    private void NotePlace()
    {
        // Before it is on show the window has a size and a place that nobody chose.
        if (!_opened || WindowState is not (WindowState.Normal or WindowState.Maximized)) return;

        if (WindowState == WindowState.Normal || _place is null) _place = new WindowPlace { X = Position.X, Y = Position.Y, Width = Width, Height = Height };
        _place.Maximized = WindowState == WindowState.Maximized;
    }
}
