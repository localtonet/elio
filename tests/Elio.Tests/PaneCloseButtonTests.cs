using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>The button in a terminal's corner that closes it, and the search bar that comes up in the same corner.</summary>
[Collection(WindowCollection.Name)]
public sealed class PaneCloseButtonTests(WindowFixture app)
{
    /// <summary>Two buttons that look the same lay on top of each other, and the one that closes the terminal was on top.</summary>
    [Fact]
    public void ClosingTheSearch_DoesNotCloseTheTerminal() => app.Run(window =>
    {
        var pane = new TerminalPane(new HostEntry { Name = "shell" });
        WorkspaceView.AddCloseButton(pane);
        var other = new Window { Content = pane.Frame, Width = 800, Height = 400 };
        other.Show(window.Window);
        try
        {
            window.Settle();
            Button close = window.Tagged<Button>("pane-close", pane.Frame).Single();
            Button closeSearch = window.Tagged<Button>("find-close", pane.Frame).Single();
            Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), other)!.Value;
            void Point(Point at)
            {
                other.MouseMove(at);
                window.Settle();
            }

            Assert.False(close.IsVisible);
            Point(new Point(200, 200));
            Assert.True(close.IsVisible);

            pane.ShowFind();
            window.Settle();
            Assert.False(close.IsVisible);

            // On the way to the button that closes the search, and at it.
            Point(new Point(300, 100));
            Point at = Middle(closeSearch);
            Point(at);
            Assert.False(close.IsVisible);

            other.MouseDown(at, MouseButton.Left);
            other.MouseUp(at, MouseButton.Left);
            window.Settle();
            Assert.False(pane.FindIsOpen);

            // A second click, with a hand that is not quite still, finds nothing there.
            Point(at + new Point(2, 1));
            Assert.False(close.IsVisible);

            Point(new Point(300, 100));
            Assert.True(close.IsVisible);
            Point(Middle(close));
            Assert.True(close.IsVisible);
        }
        finally
        {
            other.Close();
        }
    });
}
