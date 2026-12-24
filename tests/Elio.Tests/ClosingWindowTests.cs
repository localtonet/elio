using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// A window takes its connections with it when it closes, so Elio asks first, whichever way the user closes it, and
/// shows the question where it can be seen and answered.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class ClosingWindowTests(WindowFixture app)
{
    /// <summary>The ways a window is closed: by the button that is drawn in its title bar, or by the system, as for Alt+F4.</summary>
    public enum Way
    {
        TitleBar,
        System,
    }

    private static void Connect(WindowDriver window, GreetingServer server)
    {
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the connection");
    }

    private static void Close(WindowDriver window, Way way)
    {
        if (way == Way.System) window.CloseFromOutside();
        else window.Window.Close();
    }

    private static bool Asks(WindowDriver window) => WindowDriver.Texts(window.Dialogs).Contains(L.T("Close this window?"));

    private static void UntilItAsks(WindowDriver window) => window.Until(() => Asks(window), "the question whether the window may close");

    private static void Answer(WindowDriver window, bool yes)
    {
        window.Click(window.Find<Button>(yes ? "primary" : "secondary", window.Dialogs.CurrentDialog));
        window.Settle();
    }

    [EngineTheory]
    [InlineData(Way.TitleBar)]
    [InlineData(Way.System)]
    public void AWindowWithAConnection_ClosesOnceTheUserAgrees(Way way) => app.Run(window =>
    {
        using var server = new GreetingServer();
        Connect(window, server);
        int closed = 0;
        window.Window.Closed += (_, _) => closed++;

        // Answered with no, the window stays and so does what is in it.
        Close(window, way);
        UntilItAsks(window);
        Answer(window, yes: false);
        Assert.False(window.Dialogs.IsVisible);
        Assert.Equal(0, closed);
        Assert.True(window.Window.IsVisible);
        Assert.Equal(1, window.View.Workspace.LiveConnections);

        // Asked again the next time, once however often the button is pressed, and answered with yes it closes.
        Close(window, way);
        UntilItAsks(window);
        Close(window, way);
        window.Settle();
        Answer(window, yes: true);
        window.Until(() => closed > 0, "the window to close");
        Assert.Equal(1, closed);
        Assert.False(window.Dialogs.IsVisible);
        Assert.False(window.Window.IsVisible);
    });

    [Theory]
    [InlineData(Way.TitleBar)]
    [InlineData(Way.System)]
    public void AWindowWithNothingToLose_ClosesAtOnce(Way way) => app.Run(window =>
    {
        bool closed = false;
        window.Window.Closed += (_, _) => closed = true;

        // The system closes the window itself once it has heard that nothing speaks against it.
        if (way == Way.System)
        {
            Assert.True(window.CloseFromOutside());
            return;
        }

        window.Window.Close();
        window.Settle();
        Assert.True(closed);
    });

    [EngineTheory]
    [InlineData(Way.TitleBar)]
    [InlineData(Way.System)]
    public void TheQuestion_ComesOverTheDialogThatIsUp_AndLeavesItAsItWas(Way way) => app.Run(window =>
    {
        using var server = new GreetingServer();
        Connect(window, server);

        Task<string?> other = window.Dialogs.AskTextAsync("Another dialog", "Text", initial: null, "Go on");
        window.Settle();
        Control? dialog = window.Dialogs.CurrentDialog;
        TextBox box = window.Find<TextBox>("text", window.Dialogs);
        window.Type(box, "half of what");

        Close(window, way);
        UntilItAsks(window);

        // It has the keyboard, and what lies under it takes nothing that is meant for it.
        Assert.False(box.IsEffectivelyEnabled);
        Assert.False(box.IsFocused);
        window.Window.KeyTextInput("not for the box");
        window.Press(PhysicalKey.Escape);
        window.Settle();
        Assert.False(Asks(window));
        Assert.True(window.Window.IsVisible);

        // The user stays, and the other dialog goes on where it was left.
        Assert.Same(dialog, window.Dialogs.CurrentDialog);
        Assert.False(other.IsCompleted);
        Assert.Equal("half of what", box.Text);
        Assert.True(box.IsFocused);
        window.Window.KeyTextInput(" was meant");
        window.Press(PhysicalKey.Enter);
        Assert.Equal("half of what was meant", WindowDriver.Answer(other));
        Assert.False(window.Dialogs.IsVisible);
    });

    [EngineFact]
    public void TheWindow_ClosesFromTheQuestionOverAnotherDialog() => app.Run(window =>
    {
        using var server = new GreetingServer();
        Connect(window, server);
        bool closed = false;
        window.Window.Closed += (_, _) => closed = true;
        window.Click(window.Find<Button>("footer-settings"));
        Assert.True(window.Dialogs.IsVisible);

        window.Window.Close();
        UntilItAsks(window);
        Answer(window, yes: true);
        window.Until(() => closed, "the window to close");
    });

    [EngineFact]
    public void ADialogThatEndsUnderTheQuestion_LeavesItUp() => app.Run(window =>
    {
        using var server = new GreetingServer();
        Connect(window, server);

        // As with work that ends by itself while its dialog says how far it is.
        Task other = window.Dialogs.ShowMessageAsync("Another dialog", "Text");
        window.Settle();
        Button ok = window.Find<Button>("primary", window.Dialogs);
        window.Window.Close();
        UntilItAsks(window);
        ok.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.Settle();
        Assert.True(other.IsCompleted);

        // Escape is still for the question, which is the only thing left.
        Assert.True(Asks(window));
        window.Press(PhysicalKey.Escape);
        window.Settle();
        Assert.False(window.Dialogs.IsVisible);
        Assert.True(window.Window.IsVisible);
        Assert.Null(window.Dialogs.CurrentDialog);
    });

    [EngineFact]
    public void QuittingElio_AsksAboutItsWindows_AlsoOneThatWasSentAway() => app.Run(window =>
    {
        int quits = 0;
        void Quit() => quits++;

        // With nothing to lose there is nothing to ask, and whoever asked for it may go on.
        Assert.False(App.AsksBeforeQuitting(Quit));

        using var server = new GreetingServer();
        Connect(window, server);
        window.Window.Hide();
        window.Settle();

        Assert.True(App.AsksBeforeQuitting(Quit));
        UntilItAsks(window);
        Assert.True(window.Window.IsVisible);
        Answer(window, yes: false);
        Assert.Equal(0, quits);
        Assert.Equal(1, window.View.Workspace.LiveConnections);

        Assert.True(App.AsksBeforeQuitting(Quit));
        UntilItAsks(window);
        Answer(window, yes: true);
        window.Until(() => quits > 0, "Elio to end");
        Assert.Equal(1, quits);

        // Agreed to once, it is not asked about again as the windows go.
        Assert.True(window.CloseFromOutside());
        Assert.False(Asks(window));
    });
}
