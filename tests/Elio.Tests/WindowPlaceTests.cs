using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Where the window stands when Elio is started again: where it stood before, as long as there is a screen there.</summary>
[Collection(WindowCollection.Name)]
public sealed class WindowPlaceTests(WindowFixture app)
{
    private static WindowPlace Place(int x, int y, double width = 1000, double height = 700) => new() { X = x, Y = y, Width = width, Height = height };

    private static readonly (PixelRect, double) Main = (new PixelRect(0, 0, 1920, 1040), 1);

    // One to its left, taller, on which everything is twice as large.
    private static readonly (PixelRect, double) Left = (new PixelRect(-3840, -600, 3840, 2120), 2);

    // ---- Which place is taken --------------------------------------------------------------------

    [Theory]
    [InlineData(300, 200)]
    [InlineData(0, 0)]
    [InlineData(-8, 0)]
    [InlineData(1700, 900)]
    [InlineData(-3000, -500)]
    [InlineData(-3840, 1400)]
    [InlineData(-100, 300)]
    public void WhereItsTopCanBeGotHoldOf_TheWindowStandsAsBefore(int x, int y)
    {
        (PixelPoint? corner, Size size) = MainWindow.Fit(Place(x, y), [Main, Left]);

        Assert.Equal(new PixelPoint(x, y), corner);
        Assert.Equal(new Size(1000, 700), size);
    }

    [Theory]
    [InlineData(-3000, 200, "the screen it was on is gone")]
    [InlineData(1850, 200, "only a strip at the right edge")]
    [InlineData(-950, 200, "only a strip at the left edge")]
    [InlineData(300, 1030, "its top is below the screen")]
    [InlineData(300, -30, "its top is above the screen")]
    [InlineData(300, -400, "its lower half alone")]
    [InlineData(int.MinValue, int.MaxValue, "nowhere")]
    public void WhereItCannot_TheSystemFindsAPlaceForIt(int x, int y, string because)
    {
        (PixelPoint? corner, Size size) = MainWindow.Fit(Place(x, y), [Main]);

        Assert.True(corner is null, because);
        Assert.Equal(new Size(1000, 700), size);
    }

    [Fact]
    public void AWindowLargerThanItsScreen_IsCutToIt()
    {
        // The second one has 1920 by 1060 of its own units.
        Assert.Equal(new Size(1920, 1040), MainWindow.Fit(Place(0, 0, 3000, 2000), [Main, Left]).Size);
        Assert.Equal(new Size(1920, 1060), MainWindow.Fit(Place(-3840, -600, 3000, 2000), [Main, Left]).Size);

        // Where it is not on any, the first one counts. Without a screen there is nothing to go by.
        Assert.Equal(new Size(1920, 700), MainWindow.Fit(Place(9000, 0, 3000, 700), [Main, Left]).Size);
        Assert.Equal((null, new Size(3000, 700)), MainWindow.Fit(Place(9000, 0, 3000, 700), []));
    }

    [Fact]
    public void AWindowThatIsNarrowItself_OnlyHasToBeSeenWhole()
    {
        Assert.NotNull(MainWindow.Fit(Place(0, 0, 100, 100), [Main]).Corner);
        Assert.Null(MainWindow.Fit(Place(-20, 0, 100, 100), [Main]).Corner);
    }

    // ---- What is remembered ----------------------------------------------------------------------

    // What the next start will find.
    private static WindowPlace? Saved()
    {
        AppServices.SaveLayout();
        return WindowDriver.Saved<SessionLayout>("LayoutStore").Window;
    }

    private static void Is((int X, int Y, double Width, double Height, bool Maximized) expected, WindowPlace? place)
    {
        Assert.NotNull(place);
        Assert.Equal(expected, (place.X, place.Y, place.Width, place.Height, place.Maximized));
    }

    [Fact]
    public void WhereTheWindowIsMoved_AndHowLargeItIsMade_IsRemembered() => app.Run(window =>
    {
        window.Window.Position = new PixelPoint(120, 80);
        (window.Window.Width, window.Window.Height) = (900, 640);
        window.Settle();
        Is((120, 80, 900, 640, false), Saved());

        window.Window.Position = new PixelPoint(-40, 20);
        window.Settle();
        Is((-40, 20, 900, 640, false), Saved());
    });

    /// <summary>The system tells the size of the whole screen, and only then that the window fills it.</summary>
    [Fact]
    public void AWindowThatFillsTheScreen_StillKnowsWhereItGoesBackTo() => app.Run(window =>
    {
        window.Window.Position = new PixelPoint(120, 80);
        (window.Window.Width, window.Window.Height) = (900, 640);
        window.Settle();

        window.Window.Position = new PixelPoint(-8, -8);
        (window.Window.Width, window.Window.Height) = (1936, 1056);
        window.Window.WindowState = WindowState.Maximized;
        window.Settle();
        Is((120, 80, 900, 640, true), Saved());

        // In the taskbar, or on the full screen, it is what it was before.
        window.Window.WindowState = WindowState.Minimized;
        window.Settle();
        Is((120, 80, 900, 640, true), Saved());
        window.Window.WindowState = WindowState.FullScreen;
        window.Settle();
        Is((120, 80, 900, 640, true), Saved());

        window.Window.WindowState = WindowState.Normal;
        window.Window.Position = new PixelPoint(130, 90);
        (window.Window.Width, window.Window.Height) = (910, 650);
        window.Settle();
        Is((130, 90, 910, 650, false), Saved());
    });

    [Fact]
    public void ClosingTheWindow_LeavesItsPlaceForTheNextStart() => app.Run(window =>
    {
        window.Window.Position = new PixelPoint(222, 111);
        (window.Window.Width, window.Window.Height) = (950, 600);
        window.Settle();
        Assert.True(window.CloseFromOutside());

        Is((222, 111, 950, 600, false), WindowDriver.Saved<SessionLayout>("LayoutStore").Window);

        // As the app does when it starts.
        var next = new MainWindow();
        next.StandAsBefore(AppServices.LoadLayout().Window);
        next.Show();
        window.Settle();
        Assert.Equal((new PixelPoint(222, 111), 950, 600), (next.Position, next.Width, next.Height));
        Assert.Equal(WindowState.Normal, next.WindowState);
    });

    [Fact]
    public void OfSeveralWindows_TheOneWorkedInLastCounts() => app.Run(first =>
    {
        first.Window.Position = new PixelPoint(10, 20);
        (first.Window.Width, first.Window.Height) = (1000, 660);
        first.Settle();
        WindowDriver second = first.OpenAnother();

        // It is as large as the one it was opened from.
        Assert.Equal((1000, 660), (second.Window.Width, second.Window.Height));
        second.Window.Position = new PixelPoint(300, 200);
        second.Settle();

        Is((300, 200, 1000, 660, false), Saved());
        first.Window.Activate();
        first.Settle();
        Is((10, 20, 1000, 660, false), Saved());
    });

    // ---- What is done with it --------------------------------------------------------------------

    private static MainWindow Start(WindowDriver window, WindowPlace? before)
    {
        var next = new MainWindow();
        next.StandAsBefore(before);
        next.Show();
        window.Settle();
        return next;
    }

    [Fact]
    public void AWindowThatFilledTheScreen_FillsItAgain_AndGoesBackToWhereItWas() => app.Run(window =>
    {
        WindowPlace before = Place(120, 80, 900, 640);
        before.Maximized = true;

        MainWindow next = Start(window, before);

        Assert.Equal(WindowState.Maximized, next.WindowState);
        Assert.Equal((new PixelPoint(120, 80), 900, 640), (next.Position, next.Width, next.Height));
        Is((120, 80, 900, 640, true), next.Place);
    });

    [Fact]
    public void WithNothingRemembered_TheWindowIsAsLargeAsElioMakesIt() => app.Run(window =>
    {
        (double, double) usual = (window.Window.Width, window.Window.Height);
        foreach (WindowPlace? before in new[] { null, new WindowPlace(), Place(100, 100, double.NaN, 500), Place(100, 100, 0, 0) })
        {
            MainWindow next = Start(window, before);
            Assert.Equal(usual, (next.Width, next.Height));
            Assert.Equal(WindowState.Normal, next.WindowState);
        }
    });
}
