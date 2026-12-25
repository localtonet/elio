using System.Text.Json;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// What Elio gives the user to copy into an AI tool. The forms were tried on the tools themselves (Claude Code 2.1, Codex
/// 0.178, Gemini CLI 0.74, Grok 1.0); these tests keep them as they were then. Only those for Antigravity CLI have not been
/// tried: they are what Google's page on MCP servers said in December 2026, https://antigravity.google/docs/mcp.
/// </summary>
public sealed class McpSetupTests : TempDataDirectoryTest
{
    private const string Address = "https://mcp.example.com/mcp/0123456789abcdef0123456789abcdef";
    private const string Secret = "feedfacefeedfacefeedfacefeedface";

    private static McpTool Tool(string name) => McpSetup.Tools.Single(t => t.Name.StartsWith(name, StringComparison.Ordinal));

    private static string Elsewhere(string tool) => Tool(tool).Elsewhere!(Address, Secret).Texts[0].Text;

    [Fact]
    public void ToolsThatTakeAHeader_GetTheSecretInIt()
    {
        Assert.Equal($"claude mcp add --scope user --transport http elio {Address} --header \"Authorization: Bearer {Secret}\"", Elsewhere("Claude Code"));
        Assert.Equal($"agy mcp add --type http --header \"Authorization: Bearer {Secret}\" elio {Address}", Elsewhere("Antigravity"));
        Assert.Equal($"gemini mcp add --scope user --transport http --header \"Authorization: Bearer {Secret}\" elio {Address}", Elsewhere("Gemini"));
        Assert.Equal($"grok mcp add --transport http elio {Address} --header \"Authorization: Bearer {Secret}\"", Elsewhere("Grok Build"));
        Assert.Equal($"[mcp_servers.elio]\nurl = \"{Address}\"\nhttp_headers = {{ Authorization = \"Bearer {Secret}\" }}\ntool_timeout_sec = 660\n", Elsewhere("Codex"));
    }

    [Theory]
    [InlineData("ChatGPT")]
    [InlineData("Grok on the web")]
    public void ToolsThatTakeNoHeader_GetItInTheAddress(string tool)
    {
        Assert.Null(Tool(tool).Here);
        Assert.Contains(Tool(tool).Elsewhere!(Address, Secret).Texts, t => t.Text == Address + "/" + Secret);
    }

    [Fact]
    public void EveryTool_CanBeConnectedFromElsewhere_WithTheAddressAndTheSecret()
    {
        Assert.All(McpSetup.Tools, tool =>
        {
            string all = string.Join('\n', tool.Elsewhere!(Address, Secret).Texts.Select(t => t.Text));
            Assert.Contains(Address, all, StringComparison.Ordinal);
            Assert.Contains(Secret, all, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AProgramOnThisComputer_NeedsNoSecret()
    {
        string program = OperatingSystem.IsWindows() ? @"C:\Program Files\Elio\elio.exe" : "/opt/It's/elio";
        string quoted = OperatingSystem.IsWindows() ? "\"" + program + "\"" : @"'/opt/It'\''s/elio'";

        // The quotes around the dashes keep PowerShell from dropping them. Gemini takes none at all.
        Assert.Equal($"claude mcp add --scope user elio \"--\" {quoted} --mcp", Tool("Claude Code").Here!(program).Texts[0].Text);
        Assert.Equal($"codex mcp add elio \"--\" {quoted} --mcp", Tool("Codex").Here!(program).Texts[0].Text);
        Assert.Equal($"agy mcp add elio \"--\" {quoted} --mcp", Tool("Antigravity").Here!(program).Texts[0].Text);
        Assert.Equal($"gemini mcp add --scope user elio {quoted} --mcp", Tool("Gemini").Here!(program).Texts[0].Text);
    }

    [Theory]
    [InlineData("Cursor")]
    [InlineData("GitHub Copilot")]
    [InlineData("Claude on the web")]
    [InlineData("Another tool")]
    public void Configurations_AreJsonThatNamesTheProgram(string tool)
    {
        const string program = "C:\\Users\\Şule\\elio.exe";

        string text = Tool(tool).Here!(program).Texts[0].Text;

        Assert.Contains("Şule", text, StringComparison.Ordinal);
        using JsonDocument json = JsonDocument.Parse(text);
        JsonElement elio = json.RootElement.GetProperty("mcpServers").GetProperty("elio");
        Assert.Equal(program, elio.GetProperty("command").GetString());
        Assert.Equal("--mcp", elio.GetProperty("args")[0].GetString());
    }

    [Fact]
    public void OpenTo_CountsTheSwitchesAndTheBoxes()
    {
        HostLibrary library = Stores.Hosts().Load();
        library.Hosts.Add(new HostEntry { Name = "everywhere", Kind = HostKind.Ssh, Address = "a", AllowMcpCommands = true, AllowMcpRemote = true });
        library.Hosts.Add(new HostEntry { Name = "here", Kind = HostKind.Ssh, Address = "b", AllowMcpCommands = true });
        library.Hosts.Add(new HostEntry { Name = "files", Kind = HostKind.Ssh, Address = "c", AllowMcpFiles = true, AllowMcpRemote = true });
        Stores.Hosts().Save(library);
        (bool commands, bool files) = (AppServices.Settings.McpRunCommands, AppServices.Settings.McpTransferFiles);
        try
        {
            (AppServices.Settings.McpRunCommands, AppServices.Settings.McpTransferFiles) = (true, false);

            Assert.Equal(["everywhere", "here"], McpServer.OpenTo(elsewhere: false));
            Assert.Equal(["everywhere"], McpServer.OpenTo(elsewhere: true));
        }
        finally
        {
            (AppServices.Settings.McpRunCommands, AppServices.Settings.McpTransferFiles) = (commands, files);
        }
    }
}
