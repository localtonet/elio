using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Elio.Core;

namespace Elio.UI;

/// <summary>Something to copy into an AI tool: what it is for, and the text.</summary>
internal sealed record McpSetupText(string Label, string Text);

/// <summary>How to connect one AI tool: what to do, and what to copy for it.</summary>
internal sealed record McpSetupGuide(string Steps, IReadOnlyList<McpSetupText> Texts);

/// <summary>
/// An AI tool Elio can be connected to, and how. Each way is null where the tool has none: a tool that runs on the web
/// cannot start a program on this computer.
/// </summary>
/// <param name="Name">What its maker calls it. Not translated.</param>
/// <param name="Here">Connects a tool on this computer, given the Elio program it is to start.</param>
/// <param name="Elsewhere">Connects a tool anywhere, given the address and the secret of this Elio.</param>
internal sealed record McpTool(string Name, Func<string, McpSetupGuide>? Here, Func<string, string, McpSetupGuide>? Elsewhere);

/// <summary>
/// The commands and settings that connect AI tools to Elio, ready to be copied. Where a tool can send a header, the secret
/// goes into one and not into the address: addresses end up in logs and histories, and headers mostly do not.
/// </summary>
internal static class McpSetup
{
    /// <summary>What Elio goes by among the MCP servers in a tool's own settings. The commands below have it as well.</summary>
    internal const string Name = "elio";

    // A command may run for two minutes and a file may take ten to move. Codex gives up after one unless told otherwise.
    private const int CodexPatience = 660;

    // Made anew each time, since some of the names are translated and the language can change while Elio runs.
    public static IReadOnlyList<McpTool> Tools =>
    [
        new(
            "Claude Code",
            program => Run($"claude mcp add --scope user elio \"--\" {Quoted(program)} --mcp"),
            (address, secret) => Run($"claude mcp add --scope user --transport http elio {address} --header \"Authorization: Bearer {secret}\"")),
        new(
            "Codex",
            program => Run($"codex mcp add elio \"--\" {Quoted(program)} --mcp"),
            (address, secret) => new McpSetupGuide(
                L.T("Add this to the end of {0} on the computer Codex runs on, then start Codex again. The Codex app and the editor extension read the same file.", "~/.codex/config.toml"),
                [new("config.toml", $"[mcp_servers.elio]\nurl = \"{address}\"\nhttp_headers = {{ Authorization = \"Bearer {secret}\" }}\ntool_timeout_sec = {CodexPatience}\n")])),
        new(
            L.T("Claude on the web, desktop and phone"),
            program => new McpSetupGuide(
                L.T("In the Claude desktop app, open Settings > Developer > Edit Config, put this into the file that opens, and start the app again."),
                [new("claude_desktop_config.json", Program(program, type: null))]),
            (address, secret) => new McpSetupGuide(
                L.T("On claude.ai, open Settings > Connectors > Add custom connector. Enter the name and the address, and add the header under Request headers. The desktop and phone apps then have it too. If you are offered no headers, use the one address at the bottom instead."),
                [
                    new(L.T("Name"), "Elio"),
                    new(L.T("Address"), address),
                    new(L.T("Header name"), "Authorization"),
                    new(L.T("Header value (keep it secret)"), "Bearer " + secret),
                    WithSecret(address, secret),
                ])),
        new(
            "ChatGPT",
            null,
            (address, secret) => new McpSetupGuide(
                L.T("On chatgpt.com, open Plugins, press + and choose Add custom MCP server. Enter the address and choose No authentication: ChatGPT takes no header, so the secret is in the address."),
                [new(L.T("Name"), "Elio"), WithSecret(address, secret)])),
        new(
            "Grok Bot",
            null,
            (address, secret) => new McpSetupGuide(
                L.T("In the Grok Bot app, open Connect apps in the sidebar and choose Add a custom connector at the bottom. Enter the name, choose the type Remote HTTPS, enter the address, add the header under HTTP headers and choose Add plugin."),
                [
                    new(L.T("Name"), "Elio"),
                    new(L.T("Address"), address),
                    new(L.T("Header name"), "Authorization"),
                    new(L.T("Header value (keep it secret)"), "Bearer " + secret),
                ])),
        new(
            L.T("Grok on the web (grok.com)"),
            null,
            (address, secret) => new McpSetupGuide(
                L.T("On grok.com/connectors, choose New Connector, then Custom, and enter the address. Grok asks for no header there, so the secret is in the address."),
                [new(L.T("Name"), "Elio"), WithSecret(address, secret)])),
        new(
            "Grok Build (CLI)",
            program => Run($"grok mcp add elio \"--\" {Quoted(program)} --mcp"),
            (address, secret) => Run($"grok mcp add --transport http elio {address} --header \"Authorization: Bearer {secret}\"")),
        new(
            "Cursor",
            program => File("~/.cursor/mcp.json", Program(program, type: null)),
            (address, secret) => File("~/.cursor/mcp.json", Server(address, secret, type: null))),
        new(
            "GitHub Copilot (VS Code, CLI)",
            program => File("~/.copilot/mcp-config.json", Program(program, "stdio")),
            (address, secret) => File("~/.copilot/mcp-config.json", Server(address, secret, "http"))),
        new(
            "Antigravity CLI",
            program => Run($"agy mcp add elio \"--\" {Quoted(program)} --mcp"),
            (address, secret) => Run($"agy mcp add --type http --header \"Authorization: Bearer {secret}\" elio {address}")),

        // Google has moved most people from this one to Antigravity CLI. Organizations with a Gemini Code Assist license and
        // those who pay for an API key can still use it, so it stays.
        new(
            "Gemini CLI",
            program => Run($"gemini mcp add --scope user elio {Quoted(program)} --mcp"),
            (address, secret) => Run($"gemini mcp add --scope user --transport http --header \"Authorization: Bearer {secret}\" elio {address}")),
        new(
            L.T("Another tool"),
            program => new McpSetupGuide(
                L.T("Most tools take a configuration like this. Others ask for the program and its argument one by one."),
                [new("JSON", Program(program, type: null)), new(L.T("Program"), program), new(L.T("Argument"), McpServer.Argument)]),
            (address, secret) => new McpSetupGuide(
                L.T("Most tools take a configuration like this. Others ask for the address and a header one by one, as a server of the type HTTP or streamable HTTP. A tool that takes no header can use the one address at the bottom."),
                [
                    new("JSON", Server(address, secret, "http")),
                    new(L.T("Address"), address),
                    new(L.T("Header (keep it secret)"), "Authorization: Bearer " + secret),
                    WithSecret(address, secret),
                ])),
    ];

    /// <summary>The Elio program an AI tool on this computer has to start. Null where there is none to start, as on a phone.</summary>
    public static string? ProgramPath =>
        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? null

        // An AppImage runs from a folder that is gone once it exits; the file to start is the AppImage itself.
        : Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } appImage ? appImage : Environment.ProcessPath;

    private static McpSetupGuide Run(string command) =>
        new(L.T("Run this once in a terminal on the computer the tool runs on."), [new(L.T("Command"), command)]);

    private static McpSetupGuide File(string path, string json) =>
        new(L.T("Put this into {0} on the computer the tool runs on. If the file already lists servers, add only the \"elio\" part to them. Then start the tool again.", path), [new(path[(path.LastIndexOf('/') + 1)..], json)]);

    private static McpSetupText WithSecret(string address, string secret) => new(L.T("One address with the secret in it (keep it secret)"), $"{address}/{secret}");

    // For the shell of this computer. Two dashes in front of a program are quoted as well where they are used: PowerShell
    // otherwise drops them on the way to a tool that npm installed, and the tool then takes --mcp for an option of its own.
    private static string Quoted(string path) => OperatingSystem.IsWindows() ? $"\"{path}\"" : "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>The settings of a tool that runs in a window and is to reach that window.</summary>
    /// <param name="more">What the tool wants to know besides.</param>
    public static string ForWindow(AiToolLink link, string type, Action<Utf8JsonWriter>? more = null) =>
        Program(link.Program, type, [McpServer.Argument, McpServer.WindowArgument, link.Address], more, AiTools.ServerName);

    private static string Program(string program, string? type) => Program(program, type, [McpServer.Argument], null);

    private static string Program(string program, string? type, string[] arguments, Action<Utf8JsonWriter>? more, string name = Name) => Json(name, writer =>
    {
        if (type is not null) writer.WriteString("type", type);
        writer.WriteString("command", program);
        writer.WriteStartArray("args");
        foreach (string argument in arguments) writer.WriteStringValue(argument);
        writer.WriteEndArray();
        more?.Invoke(writer);
    });

    private static string Server(string address, string secret, string? type) => Json(Name, writer =>
    {
        if (type is not null) writer.WriteString("type", type);
        writer.WriteString("url", address);
        writer.WriteStartObject("headers");
        writer.WriteString("Authorization", "Bearer " + secret);
        writer.WriteEndObject();
    });

    private static string Json(string name, Action<Utf8JsonWriter> server)
    {
        using var buffer = new MemoryStream();

        // Read by people before a program reads it, so a name with an accent in a path stays readable.
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject(name);
            server(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
