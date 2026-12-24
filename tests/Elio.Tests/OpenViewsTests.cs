using Avalonia.Controls;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// What comes to Elio without belonging to a window: a link clicked in another program, a click on the tray icon, the
/// question of a connection that is being made. Each of these is for one window, the one that was worked in last, and
/// never for one that is closed.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class OpenViewsTests(WindowFixture app)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    // Whether one of the first lines of a terminal says this.
    private static bool HasText(TerminalPane pane, string text) =>
        pane.View.Session is { } session && Enumerable.Range(0, 5).Any(row => string.Concat(session.RowCells(row) ?? []).Contains(text, StringComparison.Ordinal));

    [EngineFact]
    public void ALaunch_IsCarriedOutOnce_InTheWindowWorkedInLast() => app.Run(first =>
    {
        using var server = new GreetingServer();
        AppServices.Library.Hosts.Add(server.Entry);
        try
        {
            LaunchRequest launch = LaunchRequest.Parse(["connect", server.Entry.Name]);
            WindowDriver second = first.OpenAnother();
            AppServices.Launch(launch);
            second.Until(() => second.View.Workspace.LiveConnections == 1, "the connection");
            Assert.Empty(first.View.Workspace.Tabs);

            // The user goes back to the first window.
            first.Window.Activate();
            first.Settle();
            AppServices.Launch(launch);
            first.Until(() => first.View.Workspace.LiveConnections == 1, "the connection");
            Assert.Single(second.View.Workspace.Tabs);

            // And closes it. What comes now is for the one that is left, and starts nothing where nobody sees it.
            first.Window.CloseWithoutAsking();
            first.Settle();
            AppServices.Launch(launch);
            second.Until(() => second.View.Workspace.LiveConnections == 2, "the connection");
            Assert.Single(first.View.Workspace.Tabs);
        }
        finally
        {
            AppServices.Library.Hosts.Remove(server.Entry);
        }
    });

    [Fact]
    public void ALaunchForAWindowThatCloses_GoesToAnother() => app.Run(first =>
    {
        WindowDriver second = first.OpenAnother();

        // Closed before it had a chance to do what it was asked for.
        AppServices.Launch(LaunchRequest.Parse(["connect", "nobody-" + Unique()]));
        second.Window.CloseWithoutAsking();
        first.Until(() => first.Dialogs.IsVisible, "the message that there is no such server");
        Assert.False(second.Dialogs.IsVisible);
    });

    [Fact]
    public void WithTheFirstWindowClosed_ElioStillComesForward() => app.Run(first =>
    {
        WindowDriver second = first.OpenAnother();
        first.Window.Close();
        first.Settle();

        // As when Elio is started again.
        second.Window.WindowState = WindowState.Minimized;
        OpenViews.ComeForward();
        Assert.Equal(WindowState.Normal, second.Window.WindowState);

        // As from the tray icon and its menu.
        OpenViews.ShowOrHide();
        Assert.False(second.Window.IsVisible);
        OpenViews.ShowOrHide();
        Assert.True(second.Window.IsVisible);
        second.Window.Hide();
        OpenViews.BringBack();
        Assert.True(second.Window.IsVisible);

        // With no window left there is nothing to bring back, and nothing that goes wrong over it.
        second.Window.Close();
        second.Settle();
        OpenViews.ComeForward();
        OpenViews.BringBack();
        OpenViews.ShowOrHide();
        Assert.False(first.Window.IsVisible || second.Window.IsVisible);
    });

    [Fact]
    public void EveryWindowThatWasSentAway_ComesBack() => app.Run(first =>
    {
        WindowDriver second = first.OpenAnother();
        second.Window.Hide();
        first.Window.Hide();
        first.Settle();

        OpenViews.BringBack();
        first.Settle();
        Assert.True(first.Window.IsVisible);
        Assert.True(second.Window.IsVisible);
        Assert.Same(second.View, OpenViews.Front);
    });

    [Fact]
    public void AQuestionAboutAProxyCommand_IsAskedInAnOpenWindow_AndMovesOnWithTheUser() => app.Run(first =>
    {
        WindowDriver second = first.OpenAnother();
        string command = "proxy-" + Unique();
        Task<bool> asked = ProxyCommand.Approve(command, CancellationToken.None);
        second.Until(() => WindowDriver.Texts(second.Dialogs).Any(text => text.Contains(command, StringComparison.Ordinal)), "the question");
        Assert.False(first.Dialogs.IsVisible);

        // The window closes without an answer. The connection still waits for one, so another window asks.
        second.Window.Close();
        first.Until(() => WindowDriver.Texts(first.Dialogs).Any(text => text.Contains(command, StringComparison.Ordinal)), "the question in the other window");
        Assert.False(asked.IsCompleted);
        first.Click(first.Find<Button>("secondary", first.Dialogs));
        first.Until(() => asked.IsCompleted, "the answer");
        Assert.False(asked.Result);
    });

    [Fact]
    public void BitwardensPassword_IsAskedForInAnOpenWindow() => app.Run(first =>
    {
        WindowDriver second = first.OpenAnother();
        second.Window.Close();
        first.Settle();

        Task<string?> asked = PasswordManagers.AskBitwardenPassword!(CancellationToken.None);
        first.Until(() => first.Dialogs.IsVisible, "the question");
        first.Type(first.Find<TextBox>("secret", first.Dialogs), "for the test only");
        first.Click(first.Find<Button>("primary", first.Dialogs));
        first.Until(() => asked.IsCompleted, "the answer");
        Assert.Equal("for the test only", asked.Result);
    });

    [Fact]
    public void AQuestionWithNoWindowLeft_IsAnsweredWithNo() => app.Run(window =>
    {
        window.Window.Close();
        window.Settle();
        Task<bool> command = ProxyCommand.Approve("proxy-" + Unique(), CancellationToken.None);
        Task<string?> password = PasswordManagers.AskBitwardenPassword!(CancellationToken.None);
        window.Until(() => command.IsCompleted && password.IsCompleted, "the answers");
        Assert.False(command.Result);
        Assert.Null(password.Result);
    });

    /// <summary>
    /// Android makes a new screen for the app when it was swiped away and is opened again, and shows on it what the
    /// app gives it. A window stands for each of the two screens here.
    /// </summary>
    [EngineFact]
    public void TheView_IsShownOnANewScreen_WithItsTerminalsAsTheyWere() => app.Run(window =>
    {
        using var server = new GreetingServer();
        MainView view = window.View;
        _ = view.Workspace.OpenAsync(server.Entry);
        window.Until(() => view.Workspace.LiveConnections == 1, "the connection");
        var pane = (TerminalPane)Assert.Single(Assert.Single(view.Workspace.Tabs).AllPanes);
        window.Until(() => HasText(pane, GreetingServer.Greeting), "the greeting");
        TerminalSession? session = pane.View.Session;

        var screen = new Window { Width = 500, Height = 700 };
        try
        {
            // The old screen is still there when the new one asks for its content.
            screen.Content = view.OffScreen();
            screen.Show();
            window.Settle();
            Assert.Null(window.Window.Content);
            Assert.Same(screen, TopLevel.GetTopLevel(pane.View));

            // The same connection, with what it had shown, and it goes on.
            Assert.Same(session, pane.View.Session);
            Assert.Equal(1, view.Workspace.LiveConnections);
            server.Say("still here");
            window.Until(() => HasText(pane, "still here"), "what the server said next");
            Assert.True(HasText(pane, GreetingServer.Greeting));
        }
        finally
        {
            window.Window.Content = view.OffScreen();
            screen.Close();
        }
    });
}
