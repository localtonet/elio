using Avalonia.Controls;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>When a server is asked which folder a terminal is in, what is believed, and how a list of files goes along.</summary>
public sealed class TerminalFolderTests
{
    // A terminal whose server answers what the test says, on a clock the test moves.
    private sealed class Terminal
    {
        public Terminal(bool canAsk = true) => Folder = new TerminalFolder(canAsk ? Ask : null, () => EnteredAt, () => Now);

        public TerminalFolder Folder { get; }

        public long Now { get; private set; } = 1000;

        public long EnteredAt { get; private set; }

        public List<string?> Asked { get; } = [];

        /// <summary>What the server says next. Null is what it says when it cannot tell.</summary>
        public Func<Task<string?>> Answer { get; set; } = () => Task.FromResult<string?>("/home/me");

        private Task<string?> Ask(string? known, CancellationToken cancellation)
        {
            Asked.Add(known);
            return Answer();
        }

        public void Wait(double milliseconds) => Now += (long)milliseconds;

        public void Enter()
        {
            EnteredAt = Now;
            Folder.Printed();
        }

        public Task<bool> AskAsync(string? answer)
        {
            Answer = () => Task.FromResult(answer);
            return Folder.AskAsync();
        }

        /// <summary>How many milliseconds from now the server is to be asked, or null.</summary>
        public double? Due => Folder.Due?.TotalMilliseconds;
    }

    [Fact]
    public async Task ANewTerminal_IsAskedAboutOnce_AndThenOnlyAfterSomethingWasPrinted()
    {
        var terminal = new Terminal();
        Assert.Equal(0, terminal.Due);
        Assert.True(await terminal.AskAsync("/home/me"));
        Assert.Equal("/home/me", terminal.Folder.Path);
        terminal.Wait(60_000);
        Assert.Null(terminal.Due);

        // A command: asked once its output has been at rest for a moment, and told where the terminal was before.
        terminal.Enter();
        Assert.Equal(TerminalFolder.Rest.TotalMilliseconds, terminal.Due);
        terminal.Wait(200);
        terminal.Folder.Printed();
        Assert.Equal(TerminalFolder.Rest.TotalMilliseconds, terminal.Due);
        terminal.Wait(250);
        Assert.Equal(0, terminal.Due);
        Assert.True(await terminal.AskAsync("/srv"));
        Assert.Equal([null, "/home/me"], terminal.Asked);
        Assert.Equal("/srv", terminal.Folder.Path);
        Assert.Null(terminal.Due);
    }

    [Fact]
    public async Task AScreenThatNeverRests_IsAskedAboutEverLessOften_UntilEnterIsPressed()
    {
        var terminal = new Terminal();
        await terminal.AskAsync("/home/me");

        var pauses = new List<double>();
        for (int i = 0; i < 7; i++)
        {
            terminal.Folder.Printed();
            pauses.Add(terminal.Due!.Value);
            terminal.Wait(terminal.Due!.Value);
            Assert.False(await terminal.AskAsync("/home/me"));
        }

        Assert.Equal([500, 1000, 2000, 4000, 5000, 5000, 5000], pauses);

        // The command may be what takes it elsewhere, and what it prints later is looked at soon as well.
        terminal.Wait(300);
        terminal.Enter();
        terminal.Wait(250);
        Assert.Equal(0, terminal.Due);
        await terminal.AskAsync("/home/me");
        terminal.Folder.Printed();
        Assert.Equal(1000, terminal.Due);
    }

    [Fact]
    public async Task AShellThatSaysWhereItIs_SavesTheQuestion()
    {
        var terminal = new Terminal();
        Assert.True(terminal.Folder.Said("file://web1/home/me"));
        terminal.Folder.Printed();
        terminal.Wait(1000);
        Assert.Null(terminal.Due);

        terminal.Enter();
        terminal.Wait(100);
        Assert.True(terminal.Folder.Said("file://web1/srv/my%20app"));
        Assert.Equal("/srv/my app", terminal.Folder.Path);
        Assert.False(terminal.Folder.Said("file://web1/srv/my%20app"));
        terminal.Wait(1000);
        Assert.Null(terminal.Due);

        // A program that shows no prompt of that shell, such as tmux, says nothing by itself.
        terminal.Wait(10);
        terminal.Enter();
        terminal.Wait(250);
        Assert.Equal(0, terminal.Due);
        Assert.True(await terminal.AskAsync("/var/log"));
        Assert.Equal("/var/log", terminal.Folder.Path);
    }

    [Fact]
    public void AShellOnYetAnotherComputer_IsNotBelieved()
    {
        var terminal = new Terminal();
        Assert.True(terminal.Folder.Said("/home/me"));
        Assert.True(terminal.Folder.Said("file://web1/srv"));
        Assert.False(terminal.Folder.Said("file://db1/var/lib"));
        Assert.True(terminal.Folder.Said("file://WEB1/etc"));
        Assert.True(terminal.Folder.Said("file:///tmp"));
        Assert.False(terminal.Folder.Said("file://web1"));
        Assert.False(terminal.Folder.Said("somewhere"));
        Assert.Equal("/tmp", terminal.Folder.Path);
    }

    [Fact]
    public async Task AServerThatCannotTell_IsAskedOnce_AndAgainWhenTheUserWantsItTo()
    {
        var terminal = new Terminal();
        Assert.False(await terminal.AskAsync(null));
        Assert.True(terminal.Folder.GaveUp);
        terminal.Enter();
        terminal.Wait(5000);
        Assert.Null(terminal.Due);
        Assert.False(await terminal.AskAsync("/home/me"));
        Assert.Single(terminal.Asked);

        terminal.Folder.StartOver();
        Assert.Equal(0, terminal.Due);
        Assert.True(await terminal.AskAsync("/home/me"));

        // One that could tell before is only given up when it fails several times over.
        for (int i = 0; i < 5; i++) Assert.False(await terminal.AskAsync(null));
        Assert.False(terminal.Folder.GaveUp);
        Assert.Equal("/home/me", terminal.Folder.Path);
        terminal.Answer = () => Task.FromException<string?>(new IOException("the connection broke"));
        for (int i = 0; i < 3; i++) Assert.False(await terminal.Folder.AskAsync());
        Assert.True(terminal.Folder.GaveUp);

        Assert.True(new Terminal(canAsk: false).Folder.GaveUp);
    }

    [Fact]
    public async Task WhatTheShellSaysMeanwhile_IsNewerThanTheAnswer()
    {
        var terminal = new Terminal();
        await terminal.AskAsync("/home/me");
        var answer = new TaskCompletionSource<string?>();
        terminal.Answer = () => answer.Task;
        terminal.Enter();
        Task<bool> question = terminal.Folder.AskAsync();
        Assert.Same(question, terminal.Folder.AskAsync());
        terminal.Folder.Printed();
        Assert.Null(terminal.Due);

        terminal.Wait(10);
        terminal.Folder.Said("/srv");
        answer.SetResult("/home/me");
        Assert.False(await question);
        Assert.Equal("/srv", terminal.Folder.Path);
    }

    /// <summary>The list of files that goes along, in the window.</summary>
    [Collection(WindowCollection.Name)]
    public sealed class List(WindowFixture app)
    {
        private static MemoryFileSource Server() => new MemoryFileSource().Folder("/srv").File("/srv/app.conf").Folder("/srv/data").Folder("/root").Folder("/var");

        private static FilePanel Show(WindowDriver window, MemoryFileSource source)
        {
            var panel = new FilePanel(source, window.Dialogs);
            var own = new Window { Content = panel, Width = 700, Height = 400 };
            own.Show();
            window.Settle();
            return panel;
        }

        private static void Close(FilePanel panel) => ((Window)TopLevel.GetTopLevel(panel)!).Close();

        private static void UntilAt(WindowDriver window, FilePanel panel, string path) => window.Until(() => panel.CurrentPath == path, "the folder " + path);

        [Fact]
        public void Files_BeginWhereTheTerminalIs_OrWhereTheyCan() => app.Run(window =>
        {
            FilePanel panel = Show(window, Server());
            _ = panel.StartAsync(Task.FromResult<string?>("/srv"));
            UntilAt(window, panel, "/srv");

            // They come a moment after the name of their folder, since they are put in order away from the window's thread.
            window.Until(() => panel.Rows.Count > 0, "the files in it");
            Assert.Equal(["app.conf", "data"], panel.Rows.Select(r => r.Name).Order());
            Close(panel);

            panel = Show(window, Server());
            _ = panel.StartAsync(Task.FromResult<string?>(null));
            UntilAt(window, panel, "/");
            Close(panel);

            // A folder the user may not look into: why it is not shown is said beside what is.
            MemoryFileSource source = Server();
            source.Unreadable.Add("/root");
            panel = Show(window, source);
            Task start = panel.StartAsync(Task.FromResult<string?>("/root"));
            window.Until(() => start.IsCompleted, "the start");
            Assert.Equal("/", panel.CurrentPath);
            Assert.Equal(3, panel.Rows.Count);
            Assert.Equal("/root: Permission denied", panel.StatusText);
            Close(panel);
        });

        [Fact]
        public void AListGoesAlong_AndWaitsWithItUntilThereIsOne() => app.Run(window =>
        {
            bool before = AppServices.Settings.FilesFollowTerminal;
            try
            {
                AppServices.Settings.FilesFollowTerminal = true;
                MemoryFileSource source = Server();
                FilePanel panel = Show(window, source);
                panel.GoAlong("/var");
                window.Settle();
                Assert.Empty(source.Listed);
                _ = panel.StartAsync();
                UntilAt(window, panel, "/var");

                panel.GoAlong("/srv");
                UntilAt(window, panel, "/srv");
                int listed = source.Listed.Count;
                panel.GoAlong("/srv");
                window.Settle();
                Assert.Equal(listed, source.Listed.Count);

                // Where it cannot go it stays, and says so.
                panel.GoAlong("/nowhere");
                window.Until(() => panel.StatusText == "/nowhere: No such folder", "why it stays");
                Assert.Equal("/srv", panel.CurrentPath);
                Close(panel);
            }
            finally
            {
                AppServices.Settings.FilesFollowTerminal = before;
            }
        });

        [Fact]
        public void TheButton_IsThereWithATerminalToFollow_AndIsRemembered() => app.Run(window =>
        {
            Assert.False(AppServices.Settings.FilesFollowTerminal);
            try
            {
                FilePanel panel = Show(window, Server());
                Assert.Empty(window.All<Button>("panel-follow", panel));
                panel.CanFollow = true;
                window.Settle();
                int told = 0;
                panel.FollowsChanged += () => told++;
                window.Click(window.Find<Button>("panel-follow", panel));
                Assert.True(panel.Follows);
                Assert.True(AppServices.Settings.FilesFollowTerminal);
                Assert.True(new FilePanel(Server(), window.Dialogs).Follows);
                window.Click(window.Find<Button>("panel-follow", panel));
                Assert.False(panel.Follows);
                Assert.Equal(2, told);
                Close(panel);
            }
            finally
            {
                AppServices.Settings.FilesFollowTerminal = false;
                AppServices.SaveSettings();
            }
        });
    }
}
