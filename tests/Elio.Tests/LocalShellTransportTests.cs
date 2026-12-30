using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>Programs on a real pseudo terminal of the system the tests run on.</summary>
public sealed class LocalShellTransportTests
{
    private static Task<string> OutputOfAsync(string commandLine, int columns, int rows) => ProgramStandIn.OutputOfAsync(LocalShellTransport.Start(commandLine, columns, rows));

    /// <summary>
    /// The size is passed on again only when it changes, so one that did not arrive at the start stays wrong until then.
    /// macOS refuses a size that comes too early, and a shell there took its terminal to be 0 by 0.
    /// </summary>
    [Fact]
    public async Task AProgramKnowsTheSizeOfItsTerminal_WithoutAResize()
    {
        string said = await OutputOfAsync(OperatingSystem.IsWindows() ? "cmd.exe /d /c mode con" : "sh -c \"sleep 0.3; stty size\"", 111, 33);

        // Without what Windows adds to move the cursor, which has numbers of its own.
        string text = Regex.Replace(said, @"\x1b\[[0-9;?]*[ -/]*[@-~]", " ");
        Assert.Matches(@"\b33\D+111\b", text);
    }

    [Fact]
    public async Task AProgramThatEndsAtOnce_KeepsItsOutput()
    {
        for (int i = 0; i < 20; i++) Assert.Contains($"line-{i}", await OutputOfAsync(OperatingSystem.IsWindows() ? $"cmd.exe /d /c echo line-{i}" : $"echo line-{i}", 80, 25));
    }

    // ---- What only a terminal of the shell's own can do ---------------------------------------

    // On a Mac the usual shell, which takes its terminal as it finds it. The sh there makes the terminal its own by itself.
    private static LocalShellTransport StartShell(string script) =>
        LocalShellTransport.StartProgram(OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/sh", ["-c", script], 80, 25);

    /// <summary>The terminal sends the signal, and only to programs whose terminal it is.</summary>
    [UnixFact]
    public async Task CtrlC_EndsWhatRunsInTheShell()
    {
        await using LocalShellTransport shell = StartShell("echo begun; sleep 20; echo went on");
        await ReadUntilAsync(shell, "begun");

        await shell.WriteAsync(new byte[] { 3 }, CancellationToken.None);

        Assert.DoesNotContain("went on", await ReadUntilAsync(shell, "went on"), StringComparison.Ordinal);
    }

    [UnixFact]
    public async Task WhatRunsInAShell_EndsWithIt()
    {
        int program;
        await using (LocalShellTransport shell = StartShell("sleep 60 & echo \"number:$!;\"; wait"))
            program = int.Parse(Regex.Match(await ReadUntilAsync(shell, ";"), @"number:(\d+);").Groups[1].Value, CultureInfo.InvariantCulture);

        for (int i = 0; i < 100 && Runs(program); i++) await Task.Delay(100);
        Assert.False(Runs(program), "It still runs after its terminal was closed.");
    }

    private static bool Runs(int program)
    {
        try
        {
            using Process process = Process.GetProcessById(program);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Everything up to that text, or up to the end if it does not come.
    private static async Task<string> ReadUntilAsync(LocalShellTransport shell, string text)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var said = new StringBuilder();
        byte[] buffer = new byte[4096];
        int count;
        while (!said.ToString().Contains(text, StringComparison.Ordinal) && (count = await shell.ReadAsync(buffer, limit.Token)) > 0) said.Append(Encoding.UTF8.GetString(buffer, 0, count));
        return said.ToString();
    }

    // ---- A program with its arguments one by one ----------------------------------------------

    private static readonly string[] Awkward =
    [
        "plain", "two words", "", "C:\\Program Files\\Elio\\", "ends in \\", "a&b|c<d>e^f(g)!h", "x=1,y;z", "'single'", "ğüşiöç → 日本", "--flag=['a','b c']", "*.cs", "$HOME `pwd`",
    ];

    [Fact]
    public async Task AProgram_FindsTheArgumentsItWasGiven()
    {
        // Two that a batch file could not take, and a program can.
        string[] arguments = [.. Awkward, "say \"hi\" \\\"there\\\\\"", "100%PATH%"];

        string said = await ProgramStandIn.OutputOfAsync(LocalShellTransport.StartProgram(ProgramStandIn.DotnetHost(), [.. ProgramStandIn.Start, .. arguments], 200, 40));

        Assert.Equal(arguments, ProgramStandIn.Said(said, "argument"));
    }

    [Fact]
    public async Task AScriptThatStartsAProgram_PassesTheArgumentsOn()
    {
        string folder = Directory.CreateTempSubdirectory("elio scripts & more ").FullName;
        try
        {
            string script = ProgramStandIn.MakeScript(folder, "a tool");

            string said = await ProgramStandIn.OutputOfAsync(LocalShellTransport.StartProgram(script, Awkward, 200, 40));

            Assert.Equal(Awkward, ProgramStandIn.Said(said, "argument"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AProgram_StartsInTheFolderAndWithTheVariablesItIsGiven()
    {
        string folder = Directory.CreateTempSubdirectory("elio ğüş ").FullName;
        try
        {
            var variables = new Dictionary<string, string> { ["ELIO_TEST_SAYS"] = "a value = with \"things\" in it" };

            string said = await ProgramStandIn.OutputOfAsync(LocalShellTransport.StartProgram(ProgramStandIn.DotnetHost(), ProgramStandIn.Start, 200, 40, folder, variables));
            string elsewhere = await ProgramStandIn.OutputOfAsync(LocalShellTransport.StartProgram(ProgramStandIn.DotnetHost(), ProgramStandIn.Start, 200, 40, Path.Combine(folder, "gone")));

            Assert.EndsWith(Path.GetFileName(folder), Assert.Single(ProgramStandIn.Said(said, "folder")), StringComparison.Ordinal);
            Assert.Equal(variables["ELIO_TEST_SAYS"], Assert.Single(ProgramStandIn.Said(said, "variable")));

            // One that is not there any more is no reason not to start.
            Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Assert.Single(ProgramStandIn.Said(elsewhere, "folder")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AProgramThatIsNotThere_SaysSo() =>
        Assert.Throws<IOException>(() => LocalShellTransport.StartProgram(Path.Combine(Path.GetTempPath(), "elio-no-such-program"), [], 80, 25));

    [Theory]
    [InlineData("say \"hi\"")]
    [InlineData("%PATH%")]
    [InlineData("two\nlines")]
    public void WhatABatchFileCannotBeGivenSafely_IsRefused(string argument)
    {
        Assert.Throws<IOException>(() => CommandLine.ForWindows(@"C:\tools\tool.cmd", ["fine", argument]));
        Assert.Throws<IOException>(() => CommandLine.ForWindows(@"C:\tools\TOOL.BAT", [argument]));

        // The program behind it is not run by cmd.exe.
        Assert.NotEmpty(CommandLine.ForWindows(@"C:\tools\tool.exe", [argument]));
    }

    [Fact]
    public async Task PlainKeyboard_MatchesWhetherTheLocalShellRunsOnWindows()
    {
        await using LocalShellTransport shell = LocalShellTransport.Start(OperatingSystem.IsWindows() ? "cmd.exe /d /c echo ok" : "echo ok", 80, 25);
        Assert.Equal(OperatingSystem.IsWindows(), shell.PlainKeyboard);
    }

    [WindowsFact]
    public async Task Escape_ReachesAProgramOnWindowsConPty_EvenAfterKittyKeyboardModeIsRequested()
    {
        if (!Engine.IsAvailable) return;

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        LocalShellTransport shell = LocalShellTransport.StartProgram(
            ProgramStandIn.DotnetHost(),
            [ProgramStandIn.Start[0], "fake-plugin", "kitty-escape"],
            80,
            25);

        await using var session = new TerminalSession(shell, 80, 25);
        session.Printed += () =>
        {
            var text = new StringBuilder();
            for (int row = 0; row < 25; row++) text.AppendLine(string.Concat(session.RowCells(row) ?? []));
            string screen = text.ToString();
            if (screen.Contains("READY", StringComparison.Ordinal)) ready.TrySetResult(screen);
            if (screen.Contains("GOT:27;", StringComparison.Ordinal)) received.TrySetResult();
        };
        session.Start();

        string readyScreen = await ready.Task.WaitAsync(limit.Token);
        Assert.DoesNotContain("[>1u", readyScreen, StringComparison.Ordinal);
        Assert.Equal(KittyKeyboardFlags.None, session.KeyboardFlags);
        Assert.True(session.SendKey(TerminalKey.Escape, TerminalMods.None, 0, null));
        await received.Task.WaitAsync(limit.Token);
    }
}
