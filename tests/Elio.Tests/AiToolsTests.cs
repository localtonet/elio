using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What an AI tool is started with, so that it reaches the window it runs in and leaves the asking to that window.</summary>
public sealed class AiToolsTests : TempDataDirectoryTest
{
    private static readonly AiToolLink Link = new(@"C:\Program Files\Elio\elio.exe", "elio-ai-1234", @"C:\data\ai-tools\1.json");

    private static AiTool Tool(string id) => AiTools.All.Single(t => t.Id == id);

    /// <summary>A window that nobody asks anything of.</summary>
    private sealed class NoWindow : IMcpWindow
    {
        public Task<IReadOnlyList<McpTerminal>> TerminalsAsync() => Task.FromResult<IReadOnlyList<McpTerminal>>([]);

        public Task<bool> AskAsync(McpRequest request, CancellationToken cancellation) => Task.FromResult(false);

        public Task<CommandResult> RunAsync(HostEntry server, string command, CancellationToken cancellation) => throw new InvalidOperationException();

        public Task<FileTransferResult> MoveAsync(HostEntry server, bool upload, string localPath, string remotePath, bool overwrite, CancellationToken cancellation) => throw new InvalidOperationException();
    }

    [Fact]
    public void ClaudeCode_IsGivenTheWindowInAFile()
    {
        // The option for the file takes as many files as follow it, so another option has to come right after.
        Assert.Equal(["--mcp-config", Link.SettingsFile, "--allowedTools", "mcp__elio-window", "--disallowedTools", "mcp__elio"], Tool("claude").Arguments(Link, goOn: false));
        Assert.Equal(["--continue", .. Tool("claude").Arguments(Link, goOn: false)], Tool("claude").Arguments(Link, goOn: true));

        JsonElement server = Server(Tool("claude"));
        Assert.Equal("stdio", server.GetProperty("type").GetString());
        Assert.Equal(["type", "command", "args"], server.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Copilot_IsGivenTheWindowInAFile()
    {
        Assert.Equal(
            ["--continue", "--additional-mcp-config", "@" + Link.SettingsFile, "--allow-tool", "elio-window", "--allow-all-mcp-server-instructions", "--disable-mcp-server", "elio"],
            Tool("copilot").Arguments(Link, goOn: true));

        JsonElement server = Server(Tool("copilot"));
        Assert.Equal("local", server.GetProperty("type").GetString());
        Assert.Equal(["*"], server.GetProperty("tools").EnumerateArray().Select(t => t.GetString()));

        // A question waits for the user, and a command may then run for ten minutes.
        Assert.True(server.GetProperty("timeout").GetInt32() >= 20 * 60 * 1000);
    }

    [Fact]
    public void Codex_IsGivenTheWindowOnItsCommandLine()
    {
        string[] arguments = Tool("codex").Arguments(Link, goOn: true);

        Assert.Null(Tool("codex").Settings);
        Assert.Equal(["resume", "--last"], arguments[..2]);
        Assert.Contains(@"mcp_servers.elio-window.command='C:\Program Files\Elio\elio.exe'", arguments);
        Assert.Contains("mcp_servers.elio-window.args=['--mcp','--window','elio-ai-1234']", arguments);
        Assert.All(arguments[2..].Chunk(2), pair => Assert.Equal("-c", pair[0]));

        // It has to get through the batch file npm starts it by.
        Assert.Contains("mcp_servers.elio-window.command=", CommandLine.ForWindows(@"C:\npm\codex.cmd", arguments), StringComparison.Ordinal);
    }

    private static JsonElement Server(AiTool tool)
    {
        using JsonDocument settings = JsonDocument.Parse(tool.Settings!(Link));
        JsonElement server = settings.RootElement.GetProperty("mcpServers").GetProperty("elio-window").Clone();
        Assert.Equal(Link.Program, server.GetProperty("command").GetString());
        Assert.Equal(["--mcp", "--window", Link.Address], server.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        return server;
    }

    [Theory]
    [InlineData(@"C:\Users\me\elio.exe", @"'C:\Users\me\elio.exe'")]
    [InlineData("/opt/a \"b\"/elio", "'/opt/a \"b\"/elio'")]
    [InlineData("/home/o'neil/elio", "\"/home/o'neil/elio\"")]
    [InlineData("a'b\"c\\d\ne", "\"a'b\\\"c\\\\d\\u000ae\"")]
    public void AValueForCodex_IsWrittenSoThatItReadsBackTheSame(string text, string expected) => Assert.Equal(expected, AiTools.Toml(text));

    [Fact]
    public void WhatTheToolReads_IsThereForAsLongAsItRuns()
    {
        string folder = Path.Combine(DataDirectory, "ai-tools");
        string old = Path.Combine(Directory.CreateDirectory(folder).FullName, "old.json"), recent = Path.Combine(folder, "recent.json");
        File.WriteAllText(old, "{}");
        File.WriteAllText(recent, "{}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));

        string file;
        using (var run = new AiToolRun(new AiToolHere(Tool("claude"), "claude", new Dictionary<string, string>()), Link.Program, new NoWindow()))
        {
            file = run.Link.SettingsFile;
            Assert.Equal(folder, Path.GetDirectoryName(file));
            Assert.Contains(run.Link.Address, File.ReadAllText(file), StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

            // Another window's, that may still be in use, is left alone. One that a crash left behind long ago is not.
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
        }

        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task ATool_IsStartedInItsFolderWithWhatItIsTold()
    {
        string folder = Directory.CreateDirectory(Path.Combine(DataDirectory, "work here")).FullName;
        string program = ProgramStandIn.MakeScript(DataDirectory, "claude");
        using var run = new AiToolRun(new AiToolHere(Tool("claude"), program, new Dictionary<string, string> { ["ELIO_TEST_SAYS"] = "of the shell" }), Link.Program, new NoWindow());

        string said = await ProgramStandIn.OutputOfAsync(run.Start(folder, goOn: true, 200, 40));

        Assert.Equal(Tool("claude").Arguments(run.Link, goOn: true), ProgramStandIn.Said(said, "argument"));
        Assert.Equal("of the shell", Assert.Single(ProgramStandIn.Said(said, "variable")));
        Assert.EndsWith("work here", Assert.Single(ProgramStandIn.Said(said, "folder")), StringComparison.Ordinal);
    }

    // Otherwise what the window asks about would be allowed for the server that asks nobody.
    [Fact]
    public void TheWindow_DoesNotGoByTheNameElioHasInTheirSettings()
    {
        foreach (McpSetupText text in McpSetup.Tools.Where(tool => tool.Here is not null).SelectMany(tool => tool.Here!(Link.Program).Texts))
            Assert.DoesNotContain(AiTools.ServerName, text.Text, StringComparison.Ordinal);
        Assert.All(AiTools.All, tool => Assert.Contains(AiTools.ServerName, string.Join(' ', tool.Arguments(Link, goOn: false)), StringComparison.Ordinal));
        Assert.NotEqual(McpSetup.Name, AiTools.ServerName);
    }

    [Fact]
    public void TheirPages_AreTheMakersOwn()
    {
        Assert.All(AiTools.All, tool => Assert.Equal("https", tool.Page.Scheme));
        Assert.Equal(AiTools.All.Count, AiTools.All.Select(t => t.Id).Distinct().Count());
    }
}
