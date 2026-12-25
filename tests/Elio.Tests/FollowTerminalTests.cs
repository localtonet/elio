using Avalonia.Controls;
using Avalonia.Layout;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Files;
using static Elio.Tests.SshdInWindow;

namespace Elio.Tests;

/// <summary>A server's files beside a terminal that go where the terminal goes. Opt-in like <see cref="SshdIntegrationTests"/>.</summary>
[Collection(WindowCollection.Name)]
public sealed class FollowTerminalTests(WindowFixture app)
{
    // Files beside the terminal in front, and the panel with the server's.
    private static FilePanel Beside(WindowDriver window)
    {
        Task<FilesPane?> files = window.View.Workspace.OpenFilesBesideAsync();
        Finish(window, files, "the files");
        FilePanel panel = files.Result!.View.Remote;
        window.Until(() => panel.CurrentPath.Length > 0, "the list of files");
        return panel;
    }

    // Timers do not run in these tests, so what one would do is done here again and again.
    private static void UntilAt(WindowDriver window, FilePanel panel, string path) => window.Until(() =>
    {
        window.View.Workspace.AskForFolders();
        return panel.CurrentPath == path;
    }, "the files in " + path);

    private static void Follow(WindowDriver window, FilePanel panel, bool follows)
    {
        if (panel.Follows != follows) window.Click(window.Find<Button>("panel-follow", panel));
        Assert.Equal(follows, panel.Follows);
    }

    private void OnAServer(Action<WindowDriver, TerminalPane, string> test) => app.Run(window =>
    {
        Task<string> made = ShellSshdIntegrationTests.OutsideAsync("d=$(readlink -f \"$(mktemp -d)\"); mkdir \"$d/a\" \"$d/b c\"; printf %s \"$d\"");
        Finish(window, made, "a folder");
        try
        {
            Open(window, pane => test(window, pane, made.Result));
        }
        finally
        {
            AppServices.Settings.FilesFollowTerminal = false;
            AppServices.SaveSettings();
            Finish(window, ShellSshdIntegrationTests.OutsideAsync($"rm -rf -- '{made.Result}'"), "the end of the folder");
        }
    });

    [SshdFact]
    public void Files_BeginWhereTheTerminalIs_AndGoAlongOnceTheyAreTold() => OnAServer((window, terminal, folder) =>
    {
        Do(window, terminal, $"cd {folder}/a");
        FilePanel panel = Beside(window);
        Assert.Equal(folder + "/a", panel.CurrentPath);

        // Until it is turned on, the list stays where the user put it, and the server is not asked.
        Assert.False(panel.Follows);
        Do(window, terminal, $"cd {folder}");
        window.View.Workspace.AskForFolders();
        Assert.Equal(folder + "/a", terminal.Folder!.Path);
        Assert.Equal(folder + "/a", panel.CurrentPath);

        Follow(window, panel, true);
        UntilAt(window, panel, folder);

        // They come a moment after the name of their folder, since they are put in order away from the window's thread.
        window.Until(() => panel.Rows.Count > 0, "the files in it");
        Assert.Equal(["a", "b c"], panel.Rows.Select(r => r.Name).Order());
        Do(window, terminal, $"cd '{folder}/b c'");
        UntilAt(window, panel, folder + "/b c");

        // The user may look elsewhere meanwhile. The next time the terminal moves the list is with it again.
        Finish(window, panel.NavigateAsync("/"), "the top folder");
        Do(window, terminal, "true");
        window.Until(() =>
        {
            window.View.Workspace.AskForFolders();
            return terminal.Folder!.Due is null;
        }, "the question after a command that went nowhere");
        Assert.Equal("/", panel.CurrentPath);
        Do(window, terminal, "cd ../a");
        UntilAt(window, panel, folder + "/a");

        Follow(window, panel, false);
        Do(window, terminal, "cd ..");
        window.View.Workspace.AskForFolders();
        window.Settle();
        Assert.Equal(folder + "/a", panel.CurrentPath);
    });

    [SshdFact]
    public void OfTwoTerminals_TheOneInUseIsFollowed() => OnAServer((window, first, folder) =>
    {
        WorkspaceView workspace = window.View.Workspace;
        Do(window, first, $"cd {folder}/a");
        FilePanel panel = Beside(window);
        Follow(window, panel, true);
        UntilAt(window, panel, folder + "/a");

        // A second one, beside the first. The servers these tests run against do not all tell two terminals apart that
        // are asked about, so the shells say it themselves here.
        first.View.Focus();
        workspace.SplitActive(Orientation.Vertical);
        var second = (TerminalPane)workspace.Tabs[0].Active;
        window.Until(() => second.Ssh is not null && workspace.LiveConnections == 2, "the second login");
        Do(window, second, $"cd '{folder}/b c'; printf '\\033]7;file://one%s\\007' \"$PWD\"");
        UntilAt(window, panel, folder + "/b c");
        Do(window, first, "printf '\\033]7;file://one%s\\007' \"$PWD\"");
        window.Settle();
        Assert.Equal(folder + "/b c", panel.CurrentPath);
        first.View.Focus();
        UntilAt(window, panel, folder + "/a");

        // A click into the files is not a click into another terminal. Once the terminal is gone, the other one is followed.
        panel.FocusContents();
        window.Settle();
        Assert.Equal(folder + "/a", panel.CurrentPath);
        first.View.Focus();
        _ = workspace.CloseActivePaneAsync();
        UntilAt(window, panel, folder + "/b c");
        second.View.Focus();
        _ = workspace.CloseActivePaneAsync();
        window.Settle();
        Assert.Empty(window.All<Button>("panel-follow", panel));
    });

    [SshdFact]
    public void AShellThatMarksItsCommands_SaysWhereItIs() => OnAServer((window, terminal, folder) =>
    {
        window.View.Workspace.MarkCommandsInActive();
        Do(window, terminal, $"cd {folder}; ln -s 'b c' 'to 100%25'; cd 'to 100%25'");
        window.Until(() => terminal.Folder!.Path == folder + "/to 100%25", "what the shell says");
        Assert.Null(terminal.Folder!.Due);

        FilePanel panel = Beside(window);
        Assert.Equal(folder + "/to 100%25", panel.CurrentPath);
    });
}
