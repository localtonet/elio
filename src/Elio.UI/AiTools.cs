using System.Text;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI;

/// <summary>What an AI tool is told so that it can reach the window it was started in.</summary>
/// <param name="Program">The Elio program it starts as its MCP server.</param>
/// <param name="Address">Where the window listens, as <see cref="McpWindowServer.Address"/> has it.</param>
/// <param name="SettingsFile">Where a tool that reads its servers from a file finds this.</param>
internal sealed record AiToolLink(string Program, string Address, string SettingsFile);

/// <summary>
/// An AI tool that can run in a window, in a terminal beside the others. It is the program its maker ships, as it is, with
/// the sign-in the user has in it. Elio starts it and hands it the servers the way any MCP server is handed to it, and has
/// no part in what the tool says to its maker.
/// </summary>
/// <param name="Id">What it goes by in the settings.</param>
/// <param name="Name">What its maker calls it. Not translated.</param>
/// <param name="Command">What it is started by in a terminal.</param>
/// <param name="Page">Where its maker says how to install it.</param>
/// <param name="Connect">The arguments that give it the window as an MCP server and have it leave the asking to Elio.</param>
/// <param name="GoOn">What goes before those to take up the last conversation it had in its folder.</param>
internal sealed record AiTool(string Id, string Name, string Command, Uri Page, Func<AiToolLink, string[]> Connect, params string[] GoOn)
{
    /// <summary>What is in the file, for a tool that reads its servers from one.</summary>
    public Func<AiToolLink, string>? Settings { get; init; }

    /// <summary>Where its own installer puts it on Windows. A window that was open by then has not heard of that folder.</summary>
    public string[] FoldersOnWindows { get; init; } = [];

    public string[] Arguments(AiToolLink link, bool goOn) => goOn ? [.. GoOn, .. Connect(link)] : Connect(link);
}

/// <summary>An AI tool as it is on this computer.</summary>
/// <param name="Path">The program. Null where it is not installed.</param>
/// <param name="Environment">What it is started with besides what Elio itself has.</param>
internal sealed record AiToolHere(AiTool Tool, string? Path, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// The AI tools that can run in a window. Only those are here that can be given an MCP server for one run: a tool that
/// takes them from its settings alone would keep the address of a window that is long closed. The others are connected
/// once and for all, as <see cref="McpSetup"/> shows.
/// </summary>
internal static class AiTools
{
    /// <summary>
    /// What the window goes by among a tool's MCP servers. It is not the name <see cref="McpSetup"/> gives Elio in a tool's
    /// own settings: the tool is told to leave the asking to this server, and that must never be taken for the other one,
    /// which asks nobody. Where a tool can be told so, the other one is left out of the run, so that it has each thing once.
    /// </summary>
    internal const string ServerName = "elio-window";

    // The user may take a while to answer, and a command may then run for ten minutes.
    private const int PatienceSeconds = 30 * 60;

    public static IReadOnlyList<AiTool> All { get; } =
    [
        new(
            "claude",
            "Claude Code",
            "claude",
            new Uri("https://code.claude.com/docs/en/setup"),
            link => ["--mcp-config", link.SettingsFile, "--allowedTools", "mcp__" + ServerName, "--disallowedTools", "mcp__" + McpSetup.Name],
            "--continue")
        {
            Settings = link => McpSetup.ForWindow(link, "stdio"),
            FoldersOnWindows = [@"%USERPROFILE%\.local\bin"],
        },
        new(
            "codex",
            "Codex",
            "codex",
            new Uri("https://developers.openai.com/codex/cli"),
            link =>
            [
                "-c", $"mcp_servers.{ServerName}.command={Toml(link.Program)}",
                "-c", $"mcp_servers.{ServerName}.args=[{Toml(McpServer.Argument)},{Toml(McpServer.WindowArgument)},{Toml(link.Address)}]",
                "-c", $"mcp_servers.{ServerName}.tool_timeout_sec={PatienceSeconds}",
                "-c", $"mcp_servers.{ServerName}.default_tools_approval_mode='approve'",
            ],
            "resume", "--last"),
        new(
            "copilot",
            "GitHub Copilot",
            "copilot",
            new Uri("https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli"),
            link => ["--additional-mcp-config", "@" + link.SettingsFile, "--allow-tool", ServerName, "--allow-all-mcp-server-instructions", "--disable-mcp-server", McpSetup.Name],
            "--continue")
        {
            Settings = link => McpSetup.ForWindow(link, "local", writer =>
            {
                writer.WriteStartArray("tools");
                writer.WriteStringValue("*");
                writer.WriteEndArray();
                writer.WriteNumber("timeout", PatienceSeconds * 1000);
            }),
            FoldersOnWindows = [@"%LOCALAPPDATA%\GitHubCopilotCLI"],
        },
    ];

    // Where the usual ways of installing any of them end up.
    private static readonly string[] UsualFoldersOnWindows = [@"%APPDATA%\npm", @"%LOCALAPPDATA%\Microsoft\WinGet\Links"];
    private static readonly string[] UsualFolders = ["%HOME%/.local/bin", "/opt/homebrew/bin", "/usr/local/bin", "%HOME%/.npm-global/bin"];

    /// <summary>Whether a tool can run in a window here at all: a phone has no program for it to start.</summary>
    public static bool CanRun => McpSetup.ProgramPath is not null;

    /// <summary>Finds which of them are installed. Replaced in tests, which cannot rely on any.</summary>
    internal static Func<CancellationToken, Task<IReadOnlyList<AiToolHere>>> Search { get; set; } = SearchHereAsync;

    /// <summary>Starts one: the run, the folder, whether it goes on with its last conversation, and the size of its terminal. Replaced in tests.</summary>
    internal static Func<AiToolRun, string, bool, int, int, ITerminalTransport> Launch { get; set; } = (run, folder, goOn, columns, rows) => run.Start(folder, goOn, columns, rows);

    internal static async Task<IReadOnlyList<AiToolHere>> SearchHereAsync(CancellationToken cancellation)
    {
        IReadOnlyDictionary<string, string> environment = await Task.Run(() => LocalPrograms.EnvironmentAsync(cancellation), cancellation).ConfigureAwait(false);

        // Not on the thread of the window: a folder on the path may be on a drive that takes its time.
        return await Task.Run(() => All.Select(tool => new AiToolHere(tool, Find(tool, environment), environment)).ToList(), cancellation).ConfigureAwait(false);
    }

    private static string? Find(AiTool tool, IReadOnlyDictionary<string, string> environment) =>
        LocalPrograms.Find(tool.Command, environment, OperatingSystem.IsWindows() ? [.. tool.FoldersOnWindows, .. UsualFoldersOnWindows] : UsualFolders);

    /// <summary>
    /// Text as a value in Codex's settings. In single quotes everything stands for itself, and such a value passes through a
    /// batch file, which is what npm starts it by on Windows. Only text that has one in it needs the other form.
    /// </summary>
    internal static string Toml(string text)
    {
        if (!text.Any(c => c == '\'' || char.IsControl(c))) return $"'{text}'";

        var quoted = new StringBuilder("\"");
        foreach (char c in text)
        {
            if (c is '"' or '\\') quoted.Append('\\').Append(c);
            else if (char.IsControl(c)) quoted.Append($"\\u{(int)c:x4}");
            else quoted.Append(c);
        }

        return quoted.Append('"').ToString();
    }
}

/// <summary>
/// One run of an AI tool in a window, from before it starts until it is over: the address it reaches the window at, and the
/// file that tells it. Both go when it ends.
/// </summary>
internal sealed class AiToolRun : IDisposable
{
    private readonly AiToolHere _here;
    private readonly McpWindowServer _server;
    private readonly AiToolLink _link;

    /// <param name="elio">The Elio program the tool is to start.</param>
    /// <param name="window">Who is asked, and through whom the servers are reached.</param>
    /// <exception cref="IOException">There is no way to be reached, or the file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    /// <exception cref="System.Net.Sockets.SocketException">The same.</exception>
    public AiToolRun(AiToolHere here, string elio, IMcpWindow window)
    {
        _here = here;
        _server = new McpWindowServer(window);
        _link = new AiToolLink(elio, _server.Address, Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json"));
        if (here.Tool.Settings is not { } settings) return;

        try
        {
            PrivateFiles.CreateDirectory(Folder);
            RemoveOld();
            using FileStream file = PrivateFiles.Open(_link.SettingsFile, FileMode.CreateNew);
            file.Write(Encoding.UTF8.GetBytes(settings(_link)));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>What the tool is told.</summary>
    internal AiToolLink Link => _link;

    // Beside the settings, and not among the temporary files, which some systems clear while programs run.
    private static string Folder => Path.Combine(ElioPaths.DataDirectory, "ai-tools");

    /// <summary>Starts the tool.</summary>
    /// <param name="goOn">Whether it takes up the last conversation it had in that folder.</param>
    /// <exception cref="IOException">It could not be started.</exception>
    /// <exception cref="ArgumentException">One of its arguments cannot be passed on safely.</exception>
    public LocalShellTransport Start(string directory, bool goOn, int columns, int rows) =>
        LocalShellTransport.StartProgram(_here.Path!, _here.Tool.Arguments(_link, goOn), columns, rows, directory, _here.Environment);

    // One that was cut short, as by a crash, leaves its file. What is in it leads nowhere any more.
    private static void RemoveOld()
    {
        DateTime oldest = DateTime.UtcNow - TimeSpan.FromDays(30);
        foreach (FileInfo file in new DirectoryInfo(Folder).EnumerateFiles("*.json").Where(f => f.LastWriteTimeUtc < oldest).ToList()) PastedLocally.Remove(file.FullName);
    }

    public void Dispose()
    {
        _server.Dispose();
        PastedLocally.Remove(_link.SettingsFile);
    }
}
