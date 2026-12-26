using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>Emptying the screen and the history as the user does it, and at the prompt of cmd.exe, which has no key for it.</summary>
[Collection(WindowCollection.Name)]
public sealed class ClearScreenWindowTests(WindowFixture app)
{
    private const string Prompt = @"C:\Users\me>";

    // A terminal in a window of its own that has the keyboard, connected to what the test gives it.
    private static void WithTerminal(WindowDriver window, ITerminalTransport transport, Action<TerminalView, Window> test) =>
        WithTerminal(window, transport, new TerminalView(), test);

    internal static void WithTerminal(WindowDriver window, ITerminalTransport transport, TerminalView view, Action<TerminalView, Window> test)
    {
        var own = new Window { Content = view, Width = 700, Height = 300 };
        own.Show();
        try
        {
            view.Connect((_, _, _) => Task.FromResult(transport));
            window.Until(() => view.Session is not null, "the terminal");
            view.Focus();
            test(view, own);
        }
        finally
        {
            Task closed = view.CloseAsync();
            window.Until(() => closed.IsCompleted, "the end of the terminal");
            own.Close();
        }
    }

    private static string Row(TerminalView view, int row) => string.Concat(view.Session!.RowCells(row) ?? []).TrimEnd();

    private static List<string> Written(TerminalView view) => Enumerable.Range(0, (int)view.Session!.ScrollPosition.Visible).Select(row => Row(view, row)).Where(text => text.Length > 0).ToList();

    private static long History(TerminalView view) => view.Session!.ScrollPosition.Total - view.Session.ScrollPosition.Visible;

    // What the terminal sent up to now, by the answer to a question it is asked.
    internal static string Sent(WindowDriver window, ScriptedTransport transport)
    {
        const string Answer = "\u001b[0n";
        transport.Say("\u001b[5n");
        var sent = new List<byte>();
        window.Until(() =>
        {
            sent.AddRange(transport.HeardSoFar());
            return Encoding.UTF8.GetString([.. sent]).EndsWith(Answer, StringComparison.Ordinal);
        }, "what the terminal sent");
        return Encoding.UTF8.GetString([.. sent])[..^Answer.Length];
    }

    [EngineFact]
    public void AtThePromptOfCmd_ItsOwnCommandIsTyped_AndTheLineAgain() => app.Run(window =>
    {
        var transport = new ScriptedTransport { KeepsScreen = true };
        WithTerminal(window, transport, (view, own) =>
        {
            transport.Say("Microsoft Windows\r\n\r\n" + Prompt);
            Assert.Empty(Sent(window, transport));

            // With nothing typed.
            view.Clear();
            Assert.Equal("cls\r", Sent(window, transport));
            Assert.Empty(Written(view));

            // In the middle of a line.
            transport.Say(Prompt);
            own.KeyTextInput("dir /s");
            transport.Say("dir /s");
            Assert.Equal("dir /s", Sent(window, transport));
            view.Clear();
            Assert.Equal(new string('\x7f', 6) + "cls\rdir /s", Sent(window, transport));
            Assert.Empty(Written(view));
        });
    });

    [EngineFact]
    public void ALineOfCmdThatIsNotKnown_IsLeftAlone() => app.Run(window =>
    {
        var transport = new ScriptedTransport { KeepsScreen = true };
        WithTerminal(window, transport, (view, own) =>
        {
            // One from its history: what cmd shows is not what was typed.
            transport.Say("Microsoft Windows\r\n\r\n" + Prompt);
            own.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            own.KeyReleaseQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            transport.Say("ipconfig /all");
            Assert.NotEmpty(Sent(window, transport));

            view.Clear();
            Assert.Empty(Sent(window, transport));
            Assert.Equal(Prompt + "ipconfig /all", Assert.Single(Written(view)));
            Assert.Equal(Prompt + "ipconfig /all", Row(view, 2));
        });
    });

    /// <summary>cmd.exe took the key other shells clear their screen at for a part of the command, and showed it as "^L".</summary>
    [EngineFact]
    public void TheRealCmd_ShowsItsPromptAndNothingElse() => app.Run(window =>
    {
        if (!OperatingSystem.IsWindows()) return;

        var variables = new Dictionary<string, string> { ["PROMPT"] = "$P$G" };
        WithTerminal(window, LocalShellTransport.Start("cmd.exe /d", 80, 12, Environment.SystemDirectory, variables), (view, own) =>
        {
            window.Until(() => Written(view) is [.., string last] && last.EndsWith('>'), "the prompt");
            string prompt = Written(view)[^1];
            own.KeyTextInput("for /l %i in (1,1,60) do echo line %i");
            own.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.Until(() => Written(view) is [.., "line 60", string last] && last == prompt, "sixty lines and the prompt");
            Assert.True(History(view) > 0);

            own.KeyTextInput("echo again");
            window.Until(() => Written(view)[^1] == prompt + "echo again", "what was typed");
            view.Clear();
            window.Until(() => Written(view) is [string only] && only == prompt + "echo again" && History(view) == 0, "the line at the top of an empty screen");

            // It is still the line that was typed, and runs.
            own.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.Until(() => Written(view) is [_, "again", string last] && last == prompt, "what the command says");
        });
    });

    private static TerminalPane Connect(WindowDriver window, GreetingServer server)
    {
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1 && server.Connections == 1, "the connection");
        var pane = (TerminalPane)Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes);
        window.Until(() => Written(pane.View).Contains(GreetingServer.Greeting), "what the server says");
        server.Heard();
        return pane;
    }

    [EngineFact]
    public void TheMenuOfATerminal_ClearsIt() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);

        window.Choose(pane.View, L.T("Clear screen and history"));

        window.Until(() => Written(pane.View).Count == 0, "an empty screen");
    });

    /// <summary>What takes keys from a shell can be a part of the command for a device.</summary>
    [EngineFact]
    public void ADeviceOnASerialPort_IsSentNothing() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);
        server.Say("READY> ", end: string.Empty);
        window.Until(() => pane.View.Session!.LineBeforeCursor()?.StartsWith("READY>", StringComparison.Ordinal) == true, "the prompt of the device");

        // What is at the other end makes no difference to the terminal, so a server can stand in for the device.
        server.Entry.Kind = HostKind.Serial;
        window.View.Workspace.ClearActive();
        Assert.Equal(["READY>"], Written(pane.View));
        window.Window.KeyTextInput("typed");
        string heard = string.Empty;
        window.Until(() => (heard += server.Heard()).Contains("typed", StringComparison.Ordinal), "what is typed after that");
        Assert.Equal("typed", heard);

        // Any other gets the key.
        server.Entry.Kind = HostKind.Telnet;
        window.View.Workspace.ClearActive();
        window.Until(() => server.Heard() == "\f", "the key");
        Assert.Empty(Written(pane.View));
    });
}
