using Avalonia.Controls;
using Avalonia.Input.Platform;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What a program in a terminal copies reaches the clipboard from the terminal on screen, and from no other.</summary>
[Collection(WindowCollection.Name)]
public sealed class ProgramClipboardTests(WindowFixture app)
{
    private static string Copy(string text) => "\u001b]52;c;" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) + "\u0007";

    private static TerminalPane Connect(WindowDriver window, GreetingServer server, int live = 1)
    {
        TerminalPane? pane = null;
        _ = OpenAsync();
        window.Until(() => window.View.Workspace.LiveConnections == live && server.Connections == 1, "the connection");
        return pane!;

        async Task OpenAsync() => pane = await window.View.Workspace.OpenAsync(server.Entry);
    }

    private static IClipboard Clipboard(WindowDriver window) => window.Window.Clipboard!;

    private static string? OnIt(WindowDriver window) => WindowDriver.Answer(Clipboard(window).TryGetTextAsync());

    private static void Put(WindowDriver window, string text)
    {
        Task put = Clipboard(window).SetTextAsync(text);
        window.Until(() => put.IsCompleted, "the clipboard");
    }

    /// <summary>Waits until a terminal has shown what was sent to it last, by which time what came before it has been dealt with.</summary>
    private static void UntilShown(WindowDriver window, TerminalPane pane, string line) =>
        window.Until(() => Enumerable.Range(0, 24).Any(row => string.Concat(pane.View.Session!.RowCells(row) ?? []).TrimEnd() == line), $"\"{line}\" on screen");

    [EngineFact]
    public void TheTerminalOnScreen_CopiesToTheClipboard_AndSaysSo() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);
        Put(window, "what the user had");

        server.Say(Copy("caf\u00e9 from vim"));
        window.Until(() => OnIt(window) == "caf\u00e9 from vim", "the text on the clipboard");
        Assert.Contains(L.T("Copied to the clipboard: {0} characters", 13), pane.StatusBarText, StringComparison.Ordinal);
    });

    [EngineFact]
    public void ATerminalAtTheBack_LeavesTheClipboardAlone_AndSaysWhy() => app.Run(window =>
    {
        using var behind = new GreetingServer();
        using var front = new GreetingServer();
        TerminalPane back = Connect(window, behind);
        Connect(window, front, live: 2);
        Put(window, "what the user had");

        behind.Say(Copy("not asked for"));
        window.Until(() => back.StatusBarText.Contains(L.T("A program copied text while this terminal was not on screen. The clipboard was left as it was."), StringComparison.Ordinal), "the line under the terminal");
        Assert.Equal("what the user had", OnIt(window));
        Assert.False(back.Tab.NeedsAttention);
    });

    [EngineFact]
    public void TheSwitch_CountsForTerminalsAlreadyOpen() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);
        Put(window, "what the user had");

        try
        {
            AppServices.Settings.ProgramsMayCopy = false;
            AppServices.SaveSettings();
            window.Settle();
            server.Say(Copy("not allowed") + "first");
            UntilShown(window, pane, "first");
            Assert.Equal("what the user had", OnIt(window));

            AppServices.Settings.ProgramsMayCopy = true;
            AppServices.SaveSettings();
            window.Settle();
            server.Say(Copy("allowed"));
            window.Until(() => OnIt(window) == "allowed", "the text on the clipboard");
        }
        finally
        {
            AppServices.Settings.ProgramsMayCopy = true;
            AppServices.SaveSettings();
        }
    });
}
