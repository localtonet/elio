using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Elio.Core;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>Which desktop is asked for, to be shown on which display, and how it is then shown there.</summary>
[Collection(WindowCollection.Name)]
public sealed class RdpViewTests(WindowFixture app)
{
    private static readonly Size Pane = new(1000, 700);

    [Theory]

    // A computer that draws everything larger itself gets all the pixels the display has there.
    [InlineData(1.0, true, 1000, 700, 100)]
    [InlineData(1.5, true, 1500, 1050, 150)]
    [InlineData(2.0, true, 2000, 1400, 200)]

    // One that does not is asked for a smaller desktop, which is enlarged here, so that nothing on it is tiny.
    [InlineData(1.5, false, 1000, 700, 100)]
    [InlineData(2.0, false, 1000, 700, 100)]
    public void WithoutAChoice_EverythingIsAsLargeAsOnThisComputer(double display, bool scales, int width, int height, int percent) =>
        Assert.Equal((width, height, percent), RdpView.DesktopFor(Pane, display, phone: false, scales, settings: null));

    [Theory]
    [InlineData(1.0, true, 150, 1000, 700, 150)]
    [InlineData(1.5, true, 100, 1500, 1050, 100)]
    [InlineData(1.0, false, 200, 500, 350, 100)]
    [InlineData(1.5, false, 100, 1500, 1050, 100)]
    [InlineData(2.0, false, 125, 1600, 1120, 100)]
    public void AChosenScale_HoldsOnEveryDisplay(double display, bool scales, int chosen, int width, int height, int percent) =>
        Assert.Equal((width, height, percent), RdpView.DesktopFor(Pane, display, phone: false, scales, new DesktopSettings { Scale = chosen }));

    [Fact]
    public void AChosenSize_IsAskedForAsItIs()
    {
        var chosen = new DesktopSettings { Width = 1920, Height = 1080 };
        Assert.Equal((1920, 1080, 100), RdpView.DesktopFor(Pane, 1.5, phone: false, scales: true, chosen));
        Assert.Equal((1920, 1080, 100), RdpView.DesktopFor(new Size(376, 700), 2.6, phone: true, scales: true, chosen));

        chosen.Scale = 125;
        Assert.Equal((1920, 1080, 125), RdpView.DesktopFor(Pane, 1.5, phone: false, scales: true, chosen));
        Assert.Equal((1920, 1080, 100), RdpView.DesktopFor(Pane, 1.5, phone: false, scales: false, chosen));
    }

    [Fact]
    public void WhereAsLittleAsPossibleIsWanted_FewerPixelsAreAskedFor() =>
        Assert.Equal((1000, 700, 100), RdpView.DesktopFor(Pane, 2, phone: false, scales: true, new DesktopSettings { Quality = DesktopQuality.Least }));

    /// <summary>A desktop in a window of its own.</summary>
    private sealed class Shown : IDisposable
    {
        private readonly Window _window;
        private readonly WindowDriver _driver;

        public Shown(WindowDriver driver, bool scales, DesktopSettings? settings = null)
        {
            _driver = driver;
            Desktop = new RdpStandIn.Desktop { Scales = scales };
            View.Settings = settings;
            _window = new Window { Content = View, Width = 1000, Height = 700 };
            _window.Show(driver.Window);
            View.Attach(Desktop);
            driver.Settle();
            View.AskForDesktop();
        }

        public RdpView View { get; } = new();

        public RdpStandIn.Desktop Desktop { get; }

        /// <summary>Moves the window to a display with other pixels.</summary>
        public void MoveTo(double display)
        {
            _window.SetRenderScaling(display);
            _driver.Settle();
            View.AskForDesktop();
        }

        public void Show(int width, int height)
        {
            Desktop.Show(width, height);
            _driver.Settle();
        }

        /// <summary>Where on the desktop a click lands that is made here.</summary>
        public (int X, int Y) Click(double x, double y)
        {
            _window.MouseDown(new Point(x, y), Avalonia.Input.MouseButton.Left);
            _window.MouseUp(new Point(x, y), Avalonia.Input.MouseButton.Left);
            return Desktop.Pointer;
        }

        public void Dispose()
        {
            View.Detach();
            _window.Close();
        }
    }

    [Fact]
    public void AWindowMovedToAnotherDisplay_AsksForAllItsPixels() => app.Run(window =>
    {
        using var shown = new Shown(window, scales: true);
        shown.MoveTo(1.5);
        shown.MoveTo(1);
        Assert.Equal([(1000, 700, 100), (1500, 1050, 150), (1000, 700, 100)], shown.Desktop.Sizes);
    });

    [Fact]
    public void ADesktopWithThePixelsOfItsDisplay_FillsThePane_AndIsPointedAtExactly() => app.Run(window =>
    {
        using var shown = new Shown(window, scales: true);
        shown.MoveTo(1.5);
        shown.Show(1500, 1050);
        Assert.Equal(new Rect(0, 0, 1000, 700), shown.View.Placement());
        Assert.Equal((900, 600), shown.Click(600, 400));
    });

    [Theory]

    // A little smaller than the pane: pixel for pixel, with a margin.
    [InlineData(1.0, 960, 640, 20, 30, 960, 640)]
    [InlineData(2.0, 1920, 1344, 20, 14, 960, 672)]

    // Much smaller or larger: as large as fits.
    [InlineData(1.0, 500, 350, 0, 0, 1000, 700)]
    [InlineData(1.0, 2000, 1000, 0, 100, 1000, 500)]
    [InlineData(2.0, 1000, 700, 0, 0, 1000, 700)]
    public void ADesktopOfAnotherSize_IsShownAsSharpAsItCanBe(double display, int width, int height, double x, double y, double shownWidth, double shownHeight) => app.Run(window =>
    {
        using var shown = new Shown(window, scales: false);
        shown.MoveTo(display);
        shown.Show(width, height);
        Assert.Equal(new Rect(x, y, shownWidth, shownHeight), shown.View.Placement());
    });

    [Fact]
    public void ThePointer_GrowsWithAnEnlargedPicture() => app.Run(window =>
    {
        using var shown = new Shown(window, scales: false);
        shown.Show(500, 350);
        shown.Desktop.Point(new RdpCursor([.. Enumerable.Repeat((byte)255, 16 * 16 * 4)], 16, 16, 4, 6));
        window.Settle();
        Assert.Equal((2, new PixelPoint(8, 12)), shown.View.PointerShown);

        // Pixel for pixel it is as it came, and never smaller than that.
        shown.Show(1000, 700);
        Assert.Equal((1, new PixelPoint(4, 6)), shown.View.PointerShown);
        shown.Show(2000, 1400);
        Assert.Equal((1, new PixelPoint(4, 6)), shown.View.PointerShown);
    });
}
