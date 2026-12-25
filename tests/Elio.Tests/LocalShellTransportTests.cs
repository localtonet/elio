using System.Text.RegularExpressions;
using Elio.Connections;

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
}
