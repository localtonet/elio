using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using static Elio.Tests.SshdInWindow;
using MouseButton = Avalonia.Input.MouseButton;

namespace Elio.Tests;

/// <summary>
/// The column for AI tools in the window. The tool is a line of code: what it shows and is typed goes through its terminal,
/// and what it wants done on a server through the same connection a real one uses.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class AiPanelTests : TempDataDirectoryTest
{
    private const string PasteStart = "\u001b[200~", PasteEnd = "\u001b[201~";

    // A Mac has Cmd where the others have Ctrl, and goes from pane to pane without Shift.
    private static readonly RawInputModifiers WithShift = (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | RawInputModifiers.Shift;
    private static readonly RawInputModifiers ToAnotherPane = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : WithShift;

    private readonly WindowFixture _app;

    public AiPanelTests(WindowFixture app) => _app = app;

    /// <summary>One start of a tool.</summary>
    private sealed record Started(AiToolRun Run, string Folder, bool GoOn, ScriptedTransport Terminal);

    /// <summary>The tools that are "installed" while a test runs, and what became of those that were started.</summary>
    private sealed class Tools : IDisposable
    {
        private readonly Func<CancellationToken, Task<IReadOnlyList<AiToolHere>>> _search = AiTools.Search;
        private readonly Func<AiToolRun, string, bool, int, int, ITerminalTransport> _launch = AiTools.Launch;
        private readonly Func<TopLevel, Task<string?>> _pick = AiStartView.PickFolder;
        private readonly TimeSpan _settling = AiQuestionCard.Settling;

        public List<Started> Starts { get; } = [];

        public string[] Installed { get; set; } = ["claude", "copilot"];

        public Exception? Fails { get; set; }

        /// <summary>What looking for them waits for.</summary>
        public Task Found { get; set; } = Task.CompletedTask;

        public Tools()
        {
            AiQuestionCard.Settling = TimeSpan.Zero;
            AiTools.Search = async _ =>
            {
                await Found;
                return AiTools.All.Select(t => new AiToolHere(t, Installed.Contains(t.Id) ? "/tools/" + t.Command : null, new Dictionary<string, string>())).ToList();
            };
            AiTools.Launch = (run, folder, goOn, _, _) =>
            {
                if (Fails is { } problem) throw problem;
                var terminal = new ScriptedTransport();
                lock (Starts) Starts.Add(new Started(run, folder, goOn, terminal));
                return terminal;
            };
            Forget();
        }

        private static void Forget()
        {
            AiRuns.Clear();
            AppServices.Settings.AiToolsUsed = [];
            AppServices.Settings.AiToolFolder = null;
            AppServices.Settings.AiPanelWidth = null;
        }

        public void Dispose()
        {
            AiTools.Search = _search;
            AiTools.Launch = _launch;
            AiStartView.PickFolder = _pick;
            AiQuestionCard.Settling = _settling;
            Forget();
        }
    }

    private void Run(Action<WindowDriver, Tools> test) => _app.Run(window =>
    {
        using var tools = new Tools();
        test(window, tools);
    });

    private static Started Start(WindowDriver window, Tools tools, string id = "claude", bool goOn = false)
    {
        if (!window.View.Workspace.AiPanelOpen) window.Click(window.Find<Button>("footer-ai-panel"));
        window.Settle();
        int before = tools.Starts.Count;
        window.Click(window.Find<Button>((goOn ? "ai-go-on-" : "ai-start-") + id));
        window.Until(() => tools.Starts.Count == before + 1 && window.View.Workspace.Ai!.Tool!.Terminal.Session is not null, "the tool");
        return tools.Starts[^1];
    }

    /// <summary>Has the tool show something and waits until it is on its screen, and the window has heard what else was in it.</summary>
    private static void Show(WindowDriver window, Started tool, string text)
    {
        // The end comes on its own: a terminal tells of a call or a copy only once what came with it is on the screen, and
        // reads on after that.
        string end = "shown-" + Guid.NewGuid().ToString("N")[..6];
        tool.Terminal.Say(text);
        tool.Terminal.Say("\r\n" + end);
        TerminalSession session = window.View.Workspace.Ai!.Tool!.Terminal.Session!;
        window.Until(() => session.LastLines(50, 10_000).Contains(end, StringComparison.Ordinal), "what the tool shows");
        window.Settle();
    }

    // It has places in it where a line may end, which nobody sees.
    private static string FolderShown(WindowDriver window) => window.Find<TextBlock>("ai-folder").Text!.Replace("\u200B", string.Empty, StringComparison.Ordinal);

    private static string Heard(Started tool) => Encoding.UTF8.GetString(tool.Terminal.HeardSoFar());

    private static TerminalPane OpenTerminal(WindowDriver window, GreetingServer server)
    {
        TerminalPane? pane = null;
        _ = OpenAsync();
        window.Until(() => pane?.View.Session is not null && server.Connections == 1, "the terminal");
        return pane!;

        async Task OpenAsync() => pane = await window.View.Workspace.OpenAsync(server.Entry);
    }

    /// <summary>What a call comes to, once the test has done what it takes.</summary>
    private static (string Text, bool Failed) Finished(WindowDriver window, Task<(string, bool)> call)
    {
        window.Until(() => call.IsCompleted, "the answer to the tool");
        return call.GetAwaiter().GetResult();
    }

    private static HostEntry Save(HostEntry host)
    {
        HostLibrary library = Stores.Hosts().Load();
        library.Hosts.Add(host);
        Stores.Hosts().Save(library);
        return host;
    }

    // ---- Choosing and starting one -----------------------------------------------------------

    [Fact]
    public void TheIcon_OpensTheChoiceOfTools_AndPutsItAwayAgain() => Run((window, tools) =>
    {
        window.Click(window.Find<Button>("footer-ai-panel"));

        Assert.True(window.View.Workspace.AiPanelOpen);
        Assert.Equal(L.T("AI tools"), window.Find<TextBlock>("ai-title").Text);
        Assert.True(window.Find<Button>("ai-start-claude").IsFocused);
        window.Find<Button>("ai-start-copilot");
        window.Find<Button>("ai-install-codex");
        window.Find<Button>("ai-connect");
        Assert.Empty(window.All<Button>("ai-go-on-claude"));
        Assert.Empty(window.All<Button>("ai-end"));
        Assert.Equal(ElioPaths.AiToolDirectory, FolderShown(window));
        Assert.Contains(L.T("No AI tool has run a command yet."), WindowDriver.Texts(window.Find<UserControl>("ai-commands")));
        Assert.Empty(window.All<Button>("ai-clear"));

        window.Click(window.Find<Button>("footer-ai-panel"));
        Assert.False(window.View.Workspace.AiPanelOpen);
    });

    /// <summary>
    /// The line above the terminals leads to the commands a tool ran, and they are not to be found below a page about
    /// something else then. Whoever comes to start a tool finds that page, and the commands under it, folded away.
    /// </summary>
    [Fact]
    public void TheCommands_HaveTheColumnToThemselves_WhenTheyWereAskedFor() => Run((window, tools) =>
    {
        WorkspaceView workspace = window.View.Workspace;
        UserControl List() => window.Find<UserControl>("ai-commands");
        File.AppendAllText(Path.Combine(DataDirectory, "mcp-activity.jsonl"), """{"id":"list-1","t":"start","utc":"2026-12-25T09:53:19Z","server":"web-1","command":"uptime"}""" + "\n");
        AiRuns.Read(announce: true);

        workspace.ShowAiPanel();
        window.Settle();
        Assert.Empty(window.All<Button>("ai-start-claude"));
        Assert.Contains("$ uptime", WindowDriver.Texts(List()));
        Assert.True(List().Bounds.Height > workspace.Ai!.Bounds.Height * 0.8);

        window.Click(window.Find<Button>("ai-fold"));
        window.Settle();
        window.Find<Button>("ai-start-claude");
        Assert.DoesNotContain("$ uptime", WindowDriver.Texts(List()));
        Assert.Contains($"{L.T("Commands run by AI tools")} (1)", WindowDriver.Texts(List()));

        workspace.ShowAiPanel();
        window.Settle();
        Assert.Contains("$ uptime", WindowDriver.Texts(List()));
        workspace.OpenAiTool();
        window.Settle();
        Assert.True(window.Find<Button>("ai-start-claude").IsFocused);

        workspace.ShowAiPanel();
        window.Settle();
        window.Click(window.Find<Button>("ai-clear"));
        window.Settle();
        window.Find<Button>("ai-start-claude");
        Assert.Empty(window.All<Button>("ai-fold"));
        Assert.Contains(L.T("No AI tool has run a command yet."), WindowDriver.Texts(List()));
    });

    // Looking for them takes a moment, and what is shown is made anew each time.
    [Fact]
    public void WhileToolsAreLookedFor_TheKeyboardStaysWhereItIs() => Run((window, tools) =>
    {
        TaskCompletionSource Late()
        {
            var late = new TaskCompletionSource();
            tools.Found = late.Task;
            return late;
        }

        void Find(TaskCompletionSource late)
        {
            late.SetResult();
            window.Settle();
        }

        TaskCompletionSource looking = Late();
        window.Click(window.Find<Button>("footer-ai-panel"));
        window.Find<TextBlock>("ai-searching");
        Find(looking);
        Assert.True(window.Find<Button>("ai-start-claude").IsFocused);

        looking = Late();
        window.Click(window.Find<Button>("ai-search"));
        window.Find<Button>("ai-start-copilot").Focus();
        Find(looking);
        Assert.True(window.Find<Button>("ai-start-copilot").IsFocused);

        // What had it is not there any more.
        looking = Late();
        window.Click(window.Find<Button>("ai-search"));
        window.Find<Button>("ai-start-claude").Focus();
        tools.Installed = ["copilot"];
        Find(looking);
        Assert.True(window.Find<Button>("ai-start-copilot").IsFocused);

        // The user went on elsewhere.
        looking = Late();
        window.Click(window.Find<Button>("ai-search"));
        TextBox elsewhere = window.View.HostList.GetVisualDescendants().OfType<TextBox>().First();
        elsewhere.Focus();
        Find(looking);
        Assert.True(elsewhere.IsFocused);
    });

    [Fact]
    public void WithNoneInstalled_ItSaysWhereToGetThem() => Run((window, tools) =>
    {
        tools.Installed = [];
        window.Run(L.T("AI tools beside the terminals"));

        window.Find<TextBlock>("ai-none");
        foreach (AiTool tool in AiTools.All) window.Find<Button>("ai-install-" + tool.Id);

        // One was installed meanwhile.
        tools.Installed = ["codex"];
        window.Click(window.Find<Button>("ai-search"));
        window.Find<Button>("ai-start-codex");
        Assert.Empty(window.All<TextBlock>("ai-none"));
    });

    [EngineFact]
    public void ATool_RunsInTheColumn_AndIsAheadTheNextTime() => Run((window, tools) =>
    {
        Started started = Start(window, tools, "copilot");

        AiToolView view = window.View.Workspace.Ai!.Tool!;
        Assert.Equal((ElioPaths.AiToolDirectory, false), (started.Folder, started.GoOn));
        Assert.True(Directory.Exists(ElioPaths.AiToolDirectory));
        Assert.Equal("GitHub Copilot", window.Find<TextBlock>("ai-title").Text);
        Assert.True(view.Terminal.IsFocused);
        Assert.Contains(started.Run.Link.Address, File.ReadAllText(started.Run.Link.SettingsFile), StringComparison.Ordinal);
        Assert.Equal(["copilot"], WindowDriver.Saved<AppSettings>("SettingsStore").AiToolsUsed);

        window.Window.KeyTextInput("hi");
        window.Until(() => Heard(started) == "hi", "what was typed");

        // Put away and brought back, it is still there.
        window.Click(window.Find<Button>("ai-close"));
        Assert.False(window.View.Workspace.AiPanelOpen);
        Assert.False(started.Terminal.Disposed);
        window.Click(window.Find<Button>("footer-ai-panel"));
        Assert.Same(view, window.View.Workspace.Ai.Tool);
        Assert.True(view.Terminal.IsFocused);

        window.Click(window.Find<Button>("ai-end"));
        window.Until(() => started.Terminal.Disposed, "its end");
        Assert.False(File.Exists(started.Run.Link.SettingsFile));
        Assert.True(window.Find<Button>("ai-start-copilot").IsFocused);
        Assert.Empty(window.All<Button>("ai-go-on-claude"));

        Assert.True(Start(window, tools, "copilot", goOn: true).GoOn);
    });

    [EngineFact]
    public void AToolThatEnds_LeavesWhatItShowed() => Run((window, tools) =>
    {
        Started started = Start(window, tools);
        Show(window, started, "Good bye");
        McpToolStandIn line = new(started.Run.Link.Address);

        started.Terminal.End();
        window.Until(() => window.All<Border>("ai-ended").Count == 1, "the line that says so");

        AiToolView view = window.View.Workspace.Ai!.Tool!;
        Assert.Contains(L.T("{0} has ended.", "Claude Code"), WindowDriver.Texts(window.Find<Border>("ai-ended")));
        Assert.Contains("Good bye", view.Terminal.Session!.LastLines(10, 1000), StringComparison.Ordinal);
        Assert.False(window.View.Workspace.Ai.ToolRuns);
        Assert.Empty(window.All<Button>("ai-end"));

        // Whatever it left running does not reach the window any more.
        window.Until(() => line.Exit.IsCompleted, "the end of its line to the window");
        Finish(window, line.DisposeAsync().AsTask(), "its end");

        window.Click(window.Find<Button>("ai-again"));
        window.Until(() => tools.Starts.Count == 2, "the tool again");
        window.Until(() => window.View.Workspace.Ai.Tool!.Terminal.Session is not null, "its terminal");
        tools.Starts[1].Terminal.End();
        window.Until(() => window.All<Border>("ai-ended").Count == 1, "its end");
        window.Click(window.Find<Button>("ai-choose"));
        window.Find<Button>("ai-start-claude");
    });

    [Fact]
    public void AToolThatDoesNotStart_SaysWhy() => Run((window, tools) =>
    {
        tools.Fails = new IOException("No such luck");
        window.Click(window.Find<Button>("footer-ai-panel"));
        window.Click(window.Find<Button>("ai-start-claude"));

        window.Until(() => window.All<Border>("ai-ended").Count == 1, "the line that says so");
        Assert.Contains(L.T("{0} could not be started: {1}", "Claude Code", "No such luck"), WindowDriver.Texts(window.Find<Border>("ai-ended")));
        Assert.Empty(Directory.GetFiles(Path.Combine(DataDirectory, "ai-tools")));
    });

    [EngineFact]
    public void TheFolder_CanBeChosen_AndConversationsBelongToIt() => Run((window, tools) =>
    {
        string mine = Directory.CreateDirectory(Path.Combine(DataDirectory, "mine")).FullName;
        AppServices.Settings.AiToolsUsed = ["claude"];
        window.Click(window.Find<Button>("footer-ai-panel"));
        window.Find<Button>("ai-go-on-claude");
        Assert.Empty(window.All<Button>("ai-folder-usual"));

        AiStartView.PickFolder = _ => Task.FromResult<string?>(null);
        window.Click(window.Find<Button>("ai-folder-change"));
        window.Find<Button>("ai-go-on-claude");

        AiStartView.PickFolder = _ => Task.FromResult<string?>(mine);
        window.Click(window.Find<Button>("ai-folder-change"));
        Assert.Equal(mine, FolderShown(window));
        Assert.Empty(window.All<Button>("ai-go-on-claude"));
        Assert.Equal(mine, Start(window, tools).Folder);
        window.Click(window.Find<Button>("ai-end"));

        // One that is gone is not made anew: the tool would find itself somewhere else than the user thinks.
        Directory.Delete(mine);
        window.Click(window.Find<Button>("ai-search"));
        Assert.Equal(ElioPaths.AiToolDirectory, FolderShown(window));

        Directory.CreateDirectory(mine);
        window.Click(window.Find<Button>("ai-search"));
        window.Click(window.Find<Button>("ai-folder-usual"));
        Assert.Equal(ElioPaths.AiToolDirectory, FolderShown(window));
        Assert.Null(AppServices.Settings.AiToolFolder);
    });

    // ---- What it asks ------------------------------------------------------------------------

    [EngineFact]
    public void ToReadTheTerminal_ItAsks_WithoutTakingTheKeyboard() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = OpenTerminal(window, server);
        window.Until(() => pane.View.Session!.LastLines(5, 100) == GreetingServer.Greeting, "the greeting");
        Started started = Start(window, tools);
        pane.View.Focus();
        McpToolStandIn line = new(started.Run.Link.Address);

        Task<(string, bool)> call = line.CallAsync("read_terminal");
        window.Until(() => window.All<UserControl>("ai-question-card").Count == 1, "the question");
        Assert.True(pane.View.IsFocused);
        Assert.Equal(L.T("{0} wants to read what the terminal {1} shows", "Claude Code", server.Entry.Name), window.Find<TextBlock>("ai-question").Text);
        Assert.Equal($"127.0.0.1:{server.Entry.Port}", window.Find<TextBlock>("ai-question-where").Text);
        Assert.False(call.IsCompleted);

        window.Click(window.Find<Button>("ai-once"));
        Assert.Equal(($"terminal: {server.Entry.Name}\n\n{GreetingServer.Greeting}", false), Finished(window, call));
        Assert.Empty(window.All<UserControl>("ai-question-card"));

        call = line.CallAsync("read_terminal");
        window.Until(() => window.All<UserControl>("ai-question-card").Count == 1, "the next question");
        window.Click(window.Find<Button>("ai-no"));
        Assert.True(Finished(window, call).Failed);

        call = line.CallAsync("read_terminal");
        window.Until(() => window.All<UserControl>("ai-question-card").Count == 1, "the next question");
        window.Click(window.Find<Button>("ai-always"));
        Assert.False(Finished(window, call).Failed);
        Assert.False(Finished(window, line.CallAsync("read_terminal")).Failed);

        // What was read is in the file the list below goes by, and what was turned down is not.
        Assert.Equal(3, File.ReadLines(Path.Combine(DataDirectory, "mcp-activity.jsonl")).Count(entry => entry.Contains("\"start\"", StringComparison.Ordinal)));
        Finish(window, line.DisposeAsync().AsTask(), "the end of the line");
    });

    [EngineFact]
    public void AQuestion_BringsTheColumnBack_AndPutAwayItIsNotForgotten() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = OpenTerminal(window, server);
        Started started = Start(window, tools);
        window.Click(window.Find<Button>("ai-close"));
        pane.View.Focus();
        McpToolStandIn line = new(started.Run.Link.Address);

        Task<(string, bool)> call = line.CallAsync("read_terminal");
        window.Until(() => window.View.Workspace.AiPanelOpen, "the column");
        Assert.True(pane.View.IsFocused);

        window.Click(window.Find<Button>("ai-close"));
        Assert.False(window.View.Workspace.AiPanelOpen);
        Assert.False(call.IsCompleted);
        window.Click(window.Find<Button>("notice-action"));
        Assert.True(window.Find<Button>("ai-no").IsFocused);

        // Escape goes back to the tool and leaves the question where it is.
        window.Press(PhysicalKey.Escape);
        Assert.True(window.View.Workspace.Ai!.Tool!.Terminal.IsFocused);
        Assert.False(call.IsCompleted);

        // When the tool goes, so does what it asked.
        window.Click(window.Find<Button>("ai-end"));
        window.Until(() => line.Exit.IsCompleted, "the end of the line");
        Assert.Empty(window.All<UserControl>("ai-question-card"));
        Finish(window, line.DisposeAsync().AsTask(), "its end");
        Assert.True(call.IsCompleted || !call.IsCompletedSuccessfully);
    });

    [EngineFact]
    public void AnsweredByKeyboard_TheKeyboardGoesOnToTheNextQuestion_AndThenToTheTool() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        OpenTerminal(window, server);
        Started started = Start(window, tools);
        McpToolStandIn first = new(started.Run.Link.Address), second = new(started.Run.Link.Address);
        Task<(string, bool)> one = first.CallAsync("read_terminal"), two = second.CallAsync("read_terminal");
        window.Until(() => window.All<TextBlock>("ai-question-others").Count == 1, "both questions");

        window.Press(PhysicalKey.A, WithShift);
        Assert.True(window.Find<Button>("ai-no").IsFocused);
        window.Press(PhysicalKey.Tab);
        Assert.True(window.Find<Button>("ai-once").IsFocused);
        window.Press(PhysicalKey.Space);
        window.Settle();

        // On the button that changes nothing, so that a key pressed once too often does no harm.
        Assert.True(window.Find<Button>("ai-no").IsFocused);
        window.Press(PhysicalKey.Space);
        window.Settle();
        Assert.True(window.View.Workspace.Ai!.Tool!.Terminal.IsFocused);

        Assert.Equal([false, true], new[] { Finished(window, one).Failed, Finished(window, two).Failed }.Order());
        Finish(window, first.DisposeAsync().AsTask(), "the end of the line");
        Finish(window, second.DisposeAsync().AsTask(), "the end of the line");
    });

    // ---- Keys ---------------------------------------------------------------------------------

    [EngineFact]
    public void TheShortcut_GoesToTheTool_AndFromThereBack() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = OpenTerminal(window, server);
        pane.View.Focus();
        void Shortcut() => window.Press(PhysicalKey.A, WithShift);

        Shortcut();
        Assert.True(window.Find<Button>("ai-start-claude").IsFocused);
        Start(window, tools);
        Elio.UI.Terminal.TerminalView view = window.View.Workspace.Ai!.Tool!.Terminal;
        pane.View.Focus();

        Shortcut();
        Assert.True(view.IsFocused);
        Shortcut();
        Assert.False(window.View.Workspace.AiPanelOpen);
        Assert.True(pane.View.IsFocused);
        Shortcut();
        Assert.True(view.IsFocused);

        // Round the panes, of which there is one, and the tool.
        window.Press(PhysicalKey.BracketRight, ToAnotherPane);
        Assert.True(pane.View.IsFocused);
        window.Press(PhysicalKey.BracketLeft, ToAnotherPane);
        Assert.True(view.IsFocused);
    });

    [EngineFact]
    public void WhatIsMeantForThePane_DoesNotReachOneTheUserIsNotIn() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = OpenTerminal(window, server);
        Start(window, tools);
        WorkspaceTab tab = window.View.Workspace.Tabs[0];

        foreach (PhysicalKey key in (PhysicalKey[])[PhysicalKey.D, PhysicalKey.E, PhysicalKey.F, PhysicalKey.M, PhysicalKey.B]) window.Press(key, WithShift);
        window.Settle();
        Assert.Equal([pane], tab.AllPanes);
        Assert.Null(tab.Zoomed);

        window.Press(PhysicalKey.W, WithShift);
        Assert.False(window.View.Workspace.AiPanelOpen);
        Assert.Equal([tab], window.View.Workspace.Tabs);
        Assert.True(window.View.Workspace.Ai!.ToolRuns);
        Assert.True(pane.View.IsFocused);
    });

    // ---- What goes to it from a terminal -------------------------------------------------------

    [EngineFact]
    public void WhatATerminalShows_IsPutWhereTheUserWritesToTheTool() => Run((window, tools) =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = OpenTerminal(window, server);
        server.Say("error: ```no such thing```");
        window.Until(() => pane.View.Session!.LastLines(5, 100).Contains("such", StringComparison.Ordinal), "the error");
        string expected = $"{L.T("From the terminal {0}:", server.Entry.Name)}\n````\n{GreetingServer.Greeting}\nerror: ```no such thing```\n````\n\n";

        // With none running it waits, and can be dropped.
        window.Choose(pane.View, L.T("Ask the AI tool about this"));
        Assert.Contains(L.T("Text from {0} is waiting for the tool you start.", server.Entry.Name), WindowDriver.Texts(window.Find<Border>("ai-offer")));
        Assert.Empty(window.All<Button>("ai-offer-paste"));
        window.Click(window.Find<Button>("ai-offer-drop"));
        Assert.Empty(window.All<Border>("ai-offer"));
        window.Choose(pane.View, L.T("Ask the AI tool about this"));

        // A tool that has only just started may not tell pasted text from typed text yet, and would take each line for an order.
        Started started = Start(window, tools);
        window.Click(window.Find<Button>("ai-offer-paste"));
        window.Find<Border>("ai-offer");
        Assert.Empty(Heard(started));

        Show(window, started, "\u001b[?2004h>");
        window.Click(window.Find<Button>("ai-offer-paste"));
        window.Until(() => window.All<Border>("ai-offer").Count == 0, "the text to be taken");
        string heard = string.Empty;
        window.Until(() => (heard += Heard(started)).EndsWith(PasteEnd, StringComparison.Ordinal), "the text");
        Assert.Equal($"{PasteStart}{expected}{PasteEnd}", heard.Replace("\r", "\n", StringComparison.Ordinal));
        Assert.True(window.View.Workspace.Ai!.Tool!.Terminal.IsFocused);

        // From then on it goes there at once, and what is selected goes before anything else.
        pane.View.Focus();
        TerminalSession terminal = pane.View.Session!;
        var size = new TerminalPixels(800, 400, 10, 20);
        for (int press = 0; press < 2; press++)
        {
            // The word at the start of the second line, twice as a double click.
            terminal.UpdateSelection(SelectionPhase.Press, 1, 1, 15, 25, size, 80);
            terminal.UpdateSelection(SelectionPhase.Release, 1, 1, 15, 25, size, 80);
        }

        Assert.StartsWith("error", terminal.SelectedText(), StringComparison.Ordinal);
        window.Run(L.T("Ask the AI tool about this"));
        heard = string.Empty;
        window.Until(() => (heard += Heard(started)).EndsWith(PasteEnd, StringComparison.Ordinal), "the selected text");
        Assert.Contains("error", heard, StringComparison.Ordinal);
        Assert.DoesNotContain("such thing", heard, StringComparison.Ordinal);
        Assert.Empty(window.All<Border>("ai-offer"));
    });

    [Theory]
    [InlineData("plain", "```\nplain\n```")]
    [InlineData("a `b` c", "```\na `b` c\n```")]
    [InlineData("```\nx\n```", "````\n```\nx\n```\n````")]
    [InlineData("``````", "```````\n``````\n```````")]
    public void NothingInTheText_EndsTheQuote(string text, string expected) => Assert.Equal(expected, WorkspaceView.Fenced(text));

    // ---- What comes from it ---------------------------------------------------------------------

    [EngineFact]
    public void ACall_IsHeardWhileTheColumnIsAway() => Run((window, tools) =>
    {
        Started started = Start(window, tools);
        Show(window, started, "\u001b]9;done\u0007");
        Assert.Empty(window.All<Button>("notice-action"));

        window.Click(window.Find<Button>("ai-close"));
        started.Terminal.Say("\u001b]9;I need you\u0007");
        window.Until(() => window.All<Button>("notice-action").Count == 1, "the line above the terminals");
        Assert.Contains("Claude Code: I need you", WindowDriver.Texts(window.View.Workspace));
        window.Click(window.Find<Button>("notice-action"));
        Assert.True(window.View.Workspace.Ai!.Tool!.Terminal.IsFocused);
    });

    [EngineFact]
    public void WhatItCopies_ReachesTheClipboard_WhileItCanBeSeen() => Run((window, tools) =>
    {
        static string Copy(string text) => "\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\u0007";
        IClipboard clipboard = window.Window.Clipboard!;
        string? OnIt() => WindowDriver.Answer(clipboard.TryGetTextAsync());
        Finish(window, clipboard.SetTextAsync("the user's"), "the clipboard");
        Started started = Start(window, tools);

        started.Terminal.Say(Copy("the tool's"));
        window.Until(() => OnIt() == "the tool's", "the text on the clipboard");
        Assert.Equal(L.T("Copied to the clipboard: {0} characters", 10), window.Find<TextBlock>("ai-note").Text);

        window.Click(window.Find<Button>("ai-close"));
        Show(window, started, Copy("unseen"));
        Assert.Equal("the tool's", OnIt());
    });

    [EngineFact]
    public void ItsTerminal_KeepsToItsOwnPage() => Run((window, tools) =>
    {
        try
        {
            Start(window, tools);
            AppServices.Settings.LineNumbers = AppServices.Settings.LineTimes = true;
            AppServices.Settings.FontSize = 17;
            AppServices.SaveSettings();
            window.Settle();

            Elio.UI.Terminal.TerminalAppearance appearance = window.View.Workspace.Ai!.Tool!.Terminal.Appearance;
            Assert.Equal((17d, false, false), (appearance.FontSize, appearance.LineNumbers, appearance.LineTimes));
        }
        finally
        {
            AppServices.Settings.LineNumbers = AppServices.Settings.LineTimes = false;
            AppServices.Settings.FontSize = new AppSettings().FontSize;
            AppServices.SaveSettings();
        }
    });

    // ---- The window around it --------------------------------------------------------------------

    [EngineFact]
    public void WhileItRuns_TheWindowAsksBeforeItCloses_AndTakesItAlong()
    {
        Started? started = null;
        Run((window, tools) =>
        {
            WorkspaceView workspace = window.View.Workspace;
            window.Click(window.Find<Button>("footer-ai-panel"));
            Assert.False(workspace.AsksBeforeClosing);
            started = Start(window, tools);
            Assert.True(workspace.AsksBeforeClosing);

            Assert.False(window.CloseFromOutside());
            Assert.Contains(WindowDriver.Texts(window.Dialogs), text => text.Contains('1', StringComparison.Ordinal));
            window.Press(PhysicalKey.Escape);
            Assert.False(started.Terminal.Disposed);
        });

        Assert.True(SpinWait.SpinUntil(() => started!.Terminal.Disposed, TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(started!.Run.Link.SettingsFile));
    }

    [Theory]
    [InlineData(1400, null, 588)]
    [InlineData(2600, null, 680)]
    [InlineData(900, null, 420)]
    [InlineData(700, null, 380)]
    [InlineData(1400, 500d, 500)]
    [InlineData(1400, 100d, 320)]
    [InlineData(1400, 1300d, 1080)]
    [InlineData(500, 480d, 250)]
    public void TheColumn_LeavesRoomForTheTerminals(double room, double? wanted, double expected) => Assert.Equal(expected, AiPanel.WidthIn(room, wanted), 0.5);

    [Theory]
    [InlineData(390, 390)]
    [InlineData(900, 420)]
    public void OnAPhone_ItTakesWhatThereIs(double room, double expected) => Assert.Equal(expected, AiPanel.WidthIn(room, 700, phone: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItsInnerEdge_CanBeMoved(bool fromTheRight) => Run((window, tools) =>
    {
        if (fromTheRight) window.View.FlowDirection = Avalonia.Media.FlowDirection.RightToLeft;
        window.Click(window.Find<Button>("footer-ai-panel"));
        window.Settle();
        AiPanel panel = window.View.Workspace.Ai!;
        double before = panel.Bounds.Width;
        Border handle = window.Find<Border>("ai-width");
        Point at = handle.TranslatePoint(new Point(3, 200), window.Window)!.Value;
        Point to = at + new Vector(fromTheRight ? -40 : 40, 0);

        window.Window.MouseMove(at);
        window.Window.MouseDown(at, MouseButton.Left);
        window.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.Window.MouseUp(to, MouseButton.Left);
        window.Settle();

        Assert.Equal(before - 40, panel.Bounds.Width, 4d);
        Assert.Equal(Math.Round(panel.Width), WindowDriver.Saved<AppSettings>("SettingsStore").AiPanelWidth);
    });

    // ---- On a server --------------------------------------------------------------------------------

    /// <summary>A server that is saved and whose password and key are known, with no terminal on it.</summary>
    private static void WithServer(WindowDriver window, Action<HostEntry> test) => Open(window, pane =>
    {
        HostEntry open = pane.Host;
        var other = new HostEntry { Name = "another", Address = open.Address, Port = open.Port, User = open.User, AutoReconnect = false };
        Save(other);
        AppServices.Library.Hosts.Add(other);
        AppServices.Vault.Set(ServerSecrets.PasswordId(other), SshdTarget.FromEnvironment()!.Password);
        try
        {
            test(other);
        }
        finally
        {
            AppServices.Library.Hosts.Remove(other);
            foreach (Guid id in ServerSecrets.IdsOf(other.Id)) AppServices.Vault.Remove(id);
            }
    });

    private static (string Text, bool Failed) Allowed(WindowDriver window, McpToolStandIn line, string tool, object arguments, string answer = "ai-once")
    {
        Task<(string, bool)> call = line.CallAsync(tool, arguments);
        window.Until(() => window.All<Button>(answer).Count == 1, "the question");
        window.Click(window.Find<Button>(answer));
        return Finished(window, call);
    }

    [SshdFact]
    public void ACommand_RunsOverTheOpenTerminal_OrOverAConnectionThatIsKept() => Run((window, tools) => WithServer(window, other =>
    {
        Started started = Start(window, tools);
        McpToolStandIn line = new(started.Run.Link.Address);

        // A server tells its commands the port a connection came from, so two that say the same came over the same one.
        string Over(string server, string answer = "ai-once")
        {
            (string text, bool failed) = Allowed(window, line, "run_command", new { server, command = "echo over $SSH_CONNECTION" }, answer);
            Assert.False(failed, text);
            return text[text.IndexOf("over ", StringComparison.Ordinal)..].Trim();
        }

        string kept = Over("another"), terminal = Over("a server");
        Assert.NotEqual(kept, terminal);
        Assert.Equal(kept, Over("another"));

        // Its terminal is not touched by it.
        Assert.DoesNotContain("over", Screen(window.View.Workspace.Tabs[0].Panes.First()), StringComparison.Ordinal);

        // A server that was changed in the meantime is not the one that connection leads to.
        other.Address = "no-such-server.invalid";
        (string failure, bool wrong) = Allowed(window, line, "run_command", new { server = "another", command = "echo wrong" });
        Assert.True(wrong);
        Assert.DoesNotContain("wrong", failure, StringComparison.Ordinal);
        Finish(window, line.DisposeAsync().AsTask(), "the end of the line");
    }));

    [SshdFact]
    public void APasswordThatIsNotKnown_IsAskedForInTheWindow() => Run((window, tools) => WithServer(window, other =>
    {
        foreach (Guid id in ServerSecrets.IdsOf(other.Id)) AppServices.Vault.Remove(id);
        Started started = Start(window, tools);
        McpToolStandIn line = new(started.Run.Link.Address);

        Task<(string, bool)> call = line.CallAsync("run_command", new { server = "another", command = "echo in" });
        window.Until(() => window.All<Button>("ai-once").Count == 1, "the question");
        window.Click(window.Find<Button>("ai-once"));
        window.Until(() => window.Dialogs.IsVisible, "the question for the password");
        Assert.True(window.Dialogs.Cancel());
        (string text, bool failed) = Finished(window, call);
        Assert.True(failed);
        Assert.Contains(L.T("Login cancelled."), text, StringComparison.Ordinal);

        call = line.CallAsync("run_command", new { server = "another", command = "echo in" });
        window.Until(() => window.All<Button>("ai-once").Count == 1, "the question");
        window.Click(window.Find<Button>("ai-once"));
        window.Until(() => window.Dialogs.IsVisible, "the question for the password");
        window.Window.KeyTextInput(SshdTarget.FromEnvironment()!.Password);
        window.Press(PhysicalKey.Enter);
        (text, failed) = Finished(window, call);
        Assert.False(failed, text);
        Assert.Contains("in\n", text, StringComparison.Ordinal);
        Finish(window, line.DisposeAsync().AsTask(), "the end of the line");
    }));

    [SshdFact]
    public void Files_AreSentAndSaved() => Run((window, tools) => WithServer(window, _ =>
    {
        Started started = Start(window, tools);
        McpToolStandIn line = new(started.Run.Link.Address);
        string sent = Path.Combine(LocalFiles, "sent.txt"), saved = Path.Combine(LocalFiles, "saved.txt"), remote = $"/tmp/elio-ai-{Guid.NewGuid():N}.txt";
        File.WriteAllText(sent, "ğüş 123\n");

        (string text, bool failed) = Allowed(window, line, "upload_file", new { server = "another", local_path = sent, remote_path = remote }, "ai-always");
        Assert.False(failed, text);

        // Allowed until the tool ends, and saving goes with sending.
        (text, failed) = Finished(window, line.CallAsync("download_file", new { server = "another", local_path = saved, remote_path = remote }));
        Assert.False(failed, text);
        Assert.Equal("ğüş 123\n", File.ReadAllText(saved));
        Assert.False(Allowed(window, line, "run_command", new { server = "another", command = "rm " + remote }).Failed);
        Finish(window, line.DisposeAsync().AsTask(), "the end of the line");
    }));

    [SshdFact]
    public void WhenTheToolGoes_WhatItStartedIsStopped() => Run((window, tools) => WithServer(window, _ =>
    {
        Started started = Start(window, tools);
        McpToolStandIn line = new(started.Run.Link.Address);
        string mark = "/tmp/elio-ai-" + Guid.NewGuid().ToString("N");
        Task<(string, bool)> call = line.CallAsync("run_command", new { server = "another", command = $"trap 'rm -f {mark}; exit 1' TERM HUP; touch {mark}; for i in $(seq 200); do sleep 0.1; echo $i; done" });
        window.Until(() => window.All<Button>("ai-once").Count == 1, "the question");
        window.Click(window.Find<Button>("ai-once"));

        string Found()
        {
            Task<CommandResult> look = SshCommandRunner.RunAsync([SshdTarget.FromEnvironment()!.Endpoint()], $"test -e {mark} && echo there || echo gone", (_, _) => true, CancellationToken.None);
            window.Until(() => look.IsCompleted, "a look at the server");
            return look.Result.Output.Trim();
        }

        window.Until(() => Found() == "there", "the command to run");
        window.Click(window.Find<Button>("ai-end"));
        window.Until(() => Found() == "gone", "the command to be stopped");
        window.Until(() => line.Exit.IsCompleted, "the end of the line");
        Finish(window, line.DisposeAsync().AsTask(), "its end");

    }));
}
