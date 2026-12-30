using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.Localtonet;

namespace Elio.UI;

/// <summary>
/// Elio as a Model Context Protocol server, for AI tools that can use one. Started with `elio --mcp`, it
/// speaks JSON-RPC over its input and output and shows no window. The app itself can also answer the same messages
/// while it is open, for an AI tool that runs somewhere else, such as Claude on the web: over HTTP
/// (<see cref="McpHttpServer"/>), or through a server that passes them along (<see cref="McpRelayClient"/>).
/// </summary>
/// <remarks>
/// It can always list the saved servers, without anything secret. Running commands on them is off until
/// the user turns it on in Settings and again for each server it is to reach, and even then it only reaches
/// servers Elio has connected to before: the password or key must already be saved, and the server's key
/// already trusted. It never asks anyone anything, because there is nobody at this end to ask, so every
/// command it runs is written to a log in the data folder instead.
///
/// The computers on the user's Localtonet accounts are servers too, switched on the same two ways. They are
/// reached through Localtonet, and only with an access key saved in the vault: without one the connection has
/// to be approved in the browser, which nobody here can do. Their key is the one Localtonet recorded when the
/// computer was paired, so there is no host key to have trusted before.
///
/// Sending a file to a server and fetching one from it are allowed apart from commands, the same two ways: a switch of their
/// own in Settings, and again for each server. One does not allow the other. They go over SFTP, never replace a file unless
/// asked to, take only complete paths on this computer, and are written to the same log as the commands.
///
/// A tool that connects from elsewhere is held to all of that and to one thing more: the server also has to be open to
/// such tools, which is a box of its own. It is told of no other servers either, since their names and addresses would
/// leave this computer with the answer.
///
/// A tool that runs in Elio's own window is the one case where there is somebody to ask, so none of these switches count
/// for it: the user is asked there about every single thing it wants to do. That part is in McpServer.Window.cs.
/// </remarks>
public static partial class McpServer
{
    private const string ProtocolVersion = "2025-06-18";
    private const string ListTool = "list_servers";
    private const string RunTool = "run_command";
    private const string ReadTool = "read_file";
    private const string ListDirectoryTool = "list_directory";
    private const string UploadTool = "upload_file";
    private const string DownloadTool = "download_file";
    internal const int MaxOutputCharacters = 64 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    // A file can be large, and one that is cut short is picked up again by the next try.
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(10);
    private static readonly string TransferTookTooLong = $"The transfer did not finish within {TransferTimeout.TotalMinutes:0} minutes and was stopped. What had arrived is kept, so trying again carries on from there.";

    private const int ParseError = -32700;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;

    /// <summary>
    /// The app's own vault, while this runs inside the app. A vault behind a password of its own is opened in the
    /// window, the one place that password can be asked for, and a second copy read from the files would stay shut
    /// however open the window's is. Null in `elio --mcp`, which has no window to ask in.
    /// </summary>
    internal static Func<Vault>? AppVault { get; set; }

    /// <summary>What a tool is told when the vault waits for a password that nobody at this end can be asked for.</summary>
    internal const string VaultWaitsForPassword =
        "Elio's vault is locked with a password of its own, and saved passwords and keys cannot be used until it is typed. "
        + "Only Elio's window can ask for it: the user has to open Elio and unlock the vault, and an AI tool that starts Elio itself (elio --mcp) cannot use saved passwords while the vault has one. "
        + "The user can take the password off again in Elio with \"Remove the vault's password\" in the command palette.";

    /// <summary>
    /// The vault as it is on disk now, read afresh so that what the window saved a moment ago is seen. Where it is
    /// behind a password and this runs inside the app, the app's own vault takes its place: that one is open once the
    /// user has typed the password, and shut for tools too until then.
    /// </summary>
    private static Vault CurrentVault()
    {
        var vault = new Vault();
        return vault.PasswordEnabled && AppVault?.Invoke() is { } inApp ? inApp : vault;
    }

    public static async Task<int> RunAsync(Stream input, Stream output)
    {
        // Nobody is here to agree to a proxy command, so only one the user already let run in Elio may run.
        ProxyCommand.Approve = (command, _) =>
        {
            var vault = new Vault();
            return Task.FromResult(vault.IsAvailable && vault.GetLocal(ProxyCommand.ApprovalName(command)) is not null);
        };

        using var reader = new StreamReader(input, new UTF8Encoding(false));
        while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            byte[]? reply = await HandleAsync(line).ConfigureAwait(false);
            if (reply is null) continue;

            await output.WriteAsync(reply).ConfigureAwait(false);
            output.WriteByte((byte)'\n');
            await output.FlushAsync().ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>Answers one JSON-RPC message from a tool on this computer.</summary>
    /// <returns>The reply as JSON, or null for a notification, which gets none.</returns>
    internal static Task<byte[]?> HandleAsync(string line) => HandleAsync(line, new McpCaller(), CancellationToken.None);

    /// <summary>Answers one JSON-RPC message from a tool that connected from elsewhere.</summary>
    internal static Task<byte[]?> HandleFromElsewhereAsync(string line) => HandleAsync(line, new McpCaller(Elsewhere: true), CancellationToken.None);

    /// <param name="caller">Who the message is from, which decides what is let through and whether anyone is asked.</param>
    /// <param name="cancellation">The tool has taken the message back. Whatever it set off is stopped, and it gets no answer.</param>
    internal static async Task<byte[]?> HandleAsync(string line, McpCaller caller, CancellationToken cancellation)
    {
        JsonDocument request;
        try
        {
            request = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return Reply(null, writer => WriteError(writer, ParseError, "The message is not valid JSON."));
        }

        using (request)
        {
            JsonElement root = request.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Reply(null, writer => WriteError(writer, ParseError, "The message is not a JSON object."));

            JsonElement? id = root.TryGetProperty("id", out JsonElement given) ? given.Clone() : null;
            string method = root.TryGetProperty("method", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : string.Empty;
            JsonElement parameters = root.TryGetProperty("params", out JsonElement supplied) ? supplied : default;

            // A message without an id expects no answer, whatever it says.
            if (id is null) return null;

            switch (method)
            {
                case "initialize":
                    string version = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("protocolVersion", out JsonElement asked) && asked.ValueKind == JsonValueKind.String
                        ? asked.GetString()!
                        : ProtocolVersion;
                    return Reply(id, writer => WriteInitialize(writer, version, caller.Window is null ? null : WindowInstructions));

                case "ping":
                    return Reply(id, writer =>
                    {
                        writer.WriteStartObject("result");
                        writer.WriteEndObject();
                    });

                case "tools/list":
                    return Reply(id, caller.Window is null ? WriteTools : WriteWindowTools);

                case "tools/call":
                    (string text, bool failed)? outcome = await CallAsync(parameters, caller, cancellation).ConfigureAwait(false);
                    if (cancellation.IsCancellationRequested) return null;
                    return outcome is var (text, failed)
                        ? Reply(id, writer => WriteToolResult(writer, text, failed))
                        : Reply(id, writer => WriteError(writer, InvalidParams, "There is no such tool."));

                default:
                    return Reply(id, writer => WriteError(writer, MethodNotFound, $"Unknown method: {method}"));
            }
        }
    }

    private static byte[] Reply(JsonElement? id, Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            if (id is JsonElement value) value.WriteTo(writer);
            else writer.WriteNullValue();
            body(writer);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteError(Utf8JsonWriter writer, int code, string message)
    {
        writer.WriteStartObject("error");
        writer.WriteNumber("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
    }

    /// <param name="instructions">What the tool is told about using these tools, beyond what each says about itself.</param>
    private static void WriteInitialize(Utf8JsonWriter writer, string version, string? instructions)
    {
        writer.WriteStartObject("result");
        writer.WriteString("protocolVersion", version);
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("tools");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartObject("serverInfo");
        writer.WriteString("name", "elio");
        writer.WriteString("version", typeof(McpServer).Assembly.GetName().Version?.ToString() ?? "0");
        writer.WriteEndObject();
        if (instructions is not null) writer.WriteString("instructions", instructions);
        writer.WriteEndObject();
    }

    private static void WriteTools(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("result");
        writer.WriteStartArray("tools");

        writer.WriteStartObject();
        writer.WriteString("name", ListTool);
        writer.WriteString("description", "Lists the servers saved in Elio and the computers on its Localtonet accounts: name, kind, address, user, group and tags. Never includes passwords or keys.");
        writer.WriteStartObject("inputSchema");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteEndObject();
        writer.WriteEndObject();
        WriteAnnotations(writer, "List servers", readOnly: true);
        writer.WriteEndObject();

        // Two read-only tools, so that an AI tool can look around without being handed a shell. They run as commands
        // all the same, with the same permissions, limits and log as run_command, on servers with a POSIX shell.
        WriteServerTool(writer, ReadTool, "Read a file on a server", "Reads a text file on a saved server or a Localtonet device, at most the first 64 KB. Needs the same permissions as run_command, and is logged the same way.", "path", "The file's path on the server.");
        WriteServerTool(writer, ListDirectoryTool, "List a folder on a server", "Lists a folder on a saved server or a Localtonet device, with sizes, dates and permissions (ls -la). Needs the same permissions as run_command, and is logged the same way.", "path", "The folder's path on the server. Empty for the home folder.");

        writer.WriteStartObject();
        writer.WriteString("name", RunTool);
        writer.WriteString("description", "Runs one command over SSH on a saved server, or on a Localtonet device, and returns its exit code and output. Works only if the user has allowed it in Elio's settings and for that server, and has connected to that server from Elio before (a Localtonet device needs an access key saved in Elio instead). Every command is written to a log the user can read.");
        writer.WriteStartObject("inputSchema");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteStartObject("server");
        writer.WriteString("type", "string");
        writer.WriteString("description", "The server's name as list_servers gives it.");
        writer.WriteEndObject();
        writer.WriteStartObject("command");
        writer.WriteString("type", "string");
        writer.WriteString("description", "The command line to run.");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartArray("required");
        writer.WriteStringValue("server");
        writer.WriteStringValue("command");
        writer.WriteEndArray();
        writer.WriteEndObject();
        WriteAnnotations(writer, "Run a command on a server", readOnly: false);
        writer.WriteEndObject();

        // Files are moved over SFTP, between this computer and the server. They are allowed apart from commands: by a switch
        // of their own in Settings and by a box of their own on each server.
        WriteTransferTool(
            writer,
            UploadTool,
            "Send a file to a server",
            "Sends one file from this computer to a saved server or a Localtonet device, over SFTP, and says how many bytes arrived. Works only if the user has allowed moving files in Elio's settings and for that server, and has connected to that server from Elio before (a Localtonet device needs an access key saved in Elio instead). A file already at the destination is not replaced unless overwrite is true. Every transfer is written to the same log as the commands.",
            "The file to send, on this computer, as a complete path (C:\\... on Windows, /... elsewhere). A relative path, a network path and Elio's own data folder are refused.",
            "Where to put it on the server. A folder, or a path ending in /, gets the file inside it under its own name. ~ stands for the home folder.",
            "Replace the file if it is already there. Without it, a file that exists is left alone and the call fails.");
        WriteTransferTool(
            writer,
            DownloadTool,
            "Save a file from a server",
            "Saves one file from a saved server or a Localtonet device on this computer, over SFTP, and says where it was saved and how big it is. Works only if the user has allowed moving files in Elio's settings and for that server, and has connected to that server from Elio before (a Localtonet device needs an access key saved in Elio instead). A file already at the destination is not replaced unless overwrite is true. Every transfer is written to the same log as the commands.",
            "Where to save it on this computer, as a complete path (C:\\... on Windows, /... elsewhere). A folder, or a path ending in a separator, gets the file inside it under its own name; folders that are missing are made. A relative path, a network path and Elio's own data folder are refused.",
            "The file to fetch, on the server. ~ stands for the home folder.",
            "Replace the file if it is already there. Without it, a file that exists is left alone and the call fails.");

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteTransferTool(Utf8JsonWriter writer, string name, string title, string description, string localDescription, string remoteDescription, string overwriteDescription)
    {
        static void Property(Utf8JsonWriter writer, string name, string type, string description)
        {
            writer.WriteStartObject(name);
            writer.WriteString("type", type);
            writer.WriteString("description", description);
            writer.WriteEndObject();
        }

        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("description", description);
        writer.WriteStartObject("inputSchema");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        Property(writer, "server", "string", "The server's name as list_servers gives it.");
        Property(writer, "local_path", "string", localDescription);
        Property(writer, "remote_path", "string", remoteDescription);
        Property(writer, "overwrite", "boolean", overwriteDescription);
        writer.WriteEndObject();
        writer.WriteStartArray("required");
        writer.WriteStringValue("server");
        writer.WriteStringValue("local_path");
        writer.WriteStringValue("remote_path");
        writer.WriteEndArray();
        writer.WriteEndObject();
        WriteAnnotations(writer, title, readOnly: false);
        writer.WriteEndObject();
    }

    private static void WriteServerTool(Utf8JsonWriter writer, string name, string title, string description, string argument, string argumentDescription)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("description", description);
        writer.WriteStartObject("inputSchema");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteStartObject("server");
        writer.WriteString("type", "string");
        writer.WriteString("description", "The server's name as list_servers gives it.");
        writer.WriteEndObject();
        writer.WriteStartObject(argument);
        writer.WriteString("type", "string");
        writer.WriteString("description", argumentDescription);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartArray("required");
        writer.WriteStringValue("server");
        writer.WriteEndArray();
        writer.WriteEndObject();
        WriteAnnotations(writer, title, readOnly: true);
        writer.WriteEndObject();
    }

    // Hints for the AI tool's own prompts: a title to show instead of the name, and that a read-only tool may be let
    // through more easily than one that changes things.
    private static void WriteAnnotations(Utf8JsonWriter writer, string title, bool readOnly)
    {
        writer.WriteStartObject("annotations");
        writer.WriteString("title", title);
        writer.WriteBoolean("readOnlyHint", readOnly);
        if (!readOnly) writer.WriteBoolean("destructiveHint", true);
        writer.WriteBoolean("openWorldHint", false);
        writer.WriteEndObject();
    }

    /// <summary>The command read_file runs: the first 64 KB of the file, the path quoted so the shell takes it as one word.</summary>
    internal static string ReadFileCommand(string path) => $"head -c {MaxOutputCharacters} -- {Elio.Terminal.ShellQuote.Posix(path)}";

    /// <summary>The command list_directory runs, for the home folder when no path is given.</summary>
    internal static string ListDirectoryCommand(string path) => path.Length == 0 ? "ls -la" : $"ls -la -- {Elio.Terminal.ShellQuote.Posix(path)}";

    private static void WriteToolResult(Utf8JsonWriter writer, string text, bool failed)
    {
        writer.WriteStartObject("result");
        writer.WriteStartArray("content");
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteBoolean("isError", failed);
        writer.WriteEndObject();
    }

    /// <returns>What the tool said and whether it failed, or null if there is no tool by that name.</returns>
    private static async Task<(string Text, bool Failed)?> CallAsync(JsonElement parameters, McpCaller caller, CancellationToken cancellation)
    {
        // A name that is not text names no tool. It must not throw: that would end the whole server over one message.
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String) return null;

        var arguments = new Arguments(parameters.TryGetProperty("arguments", out JsonElement given) ? given : default);
        bool elsewhere = caller.Elsewhere;

        // A phone in a pocket would fall asleep in the middle of it.
        using IDisposable? awake = elsewhere ? AppServices.KeepAwake?.Invoke() : null;

        // Read fresh each time: the user may have added a server or changed the setting since the last call.
        HostLibrary library = Stores.Hosts().Load();

        // The computers on the user's Localtonet accounts, as the window last listed them.
        IReadOnlyList<HostEntry> devices = Stores.Localtonet().Load().Devices;
        if (caller.Window is { } window) return await CallInWindowAsync(window, library, devices, name.GetString()!, arguments, cancellation).ConfigureAwait(false);

        string server = arguments.Text("server");
        return name.GetString() switch
        {
            ListTool => ListServers(library, devices, elsewhere),
            RunTool => await RunCommandAsync(library, devices, elsewhere, server, arguments.Text("command")).ConfigureAwait(false),
            ReadTool => arguments.Text("path") is { Length: > 0 } file
                ? await RunCommandAsync(library, devices, elsewhere, server, ReadFileCommand(file)).ConfigureAwait(false)
                : ("A path is needed.", true),
            ListDirectoryTool => await RunCommandAsync(library, devices, elsewhere, server, ListDirectoryCommand(arguments.Text("path"))).ConfigureAwait(false),
            UploadTool => await MoveFileAsync(library, devices, elsewhere, upload: true, server, arguments.Text("local_path"), arguments.Text("remote_path"), arguments.Flag("overwrite")).ConfigureAwait(false),
            DownloadTool => await MoveFileAsync(library, devices, elsewhere, upload: false, server, arguments.Text("local_path"), arguments.Text("remote_path"), arguments.Flag("overwrite")).ConfigureAwait(false),
            _ => null,
        };
    }

    /// <summary>What a call was given. An argument that is missing or of another kind than it should be reads as one that was not given.</summary>
    private readonly struct Arguments(JsonElement given)
    {
        public string Text(string key) => Find(key, JsonValueKind.String) is { } value ? value.GetString()! : string.Empty;

        // Only a real true counts. Anything else, such as the text "true", leaves a file that exists alone.
        public bool Flag(string key) => Find(key, JsonValueKind.True) is not null;

        public int? Number(string key) => Find(key, JsonValueKind.Number) is { } value && value.TryGetInt32(out int number) ? number : null;

        private JsonElement? Find(string key, JsonValueKind kind) =>
            given.ValueKind == JsonValueKind.Object && given.TryGetProperty(key, out JsonElement value) && value.ValueKind == kind ? value : null;
    }

    /// <param name="open">The terminals that are open, for a tool that runs beside them.</param>
    private static (string Text, bool Failed) ListServers(HostLibrary library, IReadOnlyList<HostEntry> devices, bool elsewhere, IReadOnlyList<McpTerminal>? open = null)
    {
        List<HostEntry> shown = library.Hosts.Concat(devices).Where(h => !elsewhere || IsOpenToElsewhere(h)).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList();

        // An empty list would read as if nothing were saved in Elio.
        if (elsewhere && shown.Count == 0)
            return ($"No server is open to AI tools that connect from elsewhere. The user can allow it in Elio for each server: edit the server, open Advanced and tick \"{ElsewhereBox}\" (for a Localtonet device, right-click it and choose Edit).", false);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (HostEntry host in shown)
            {
                writer.WriteStartObject();
                writer.WriteString("name", host.Name);
                writer.WriteString("kind", host.Kind.ToString().ToLowerInvariant());
                writer.WriteString("address", host.Address);
                if (host.Localtonet)
                {
                    // The address is what Localtonet calls the computer. It has no port or login of its own to name.
                    writer.WriteString("via", "localtonet");
                }
                else
                {
                    // What the server really connects with, which its group or its identity may have supplied.
                    ResolvedHost resolved = ConnectionResolver.Resolve(host, library);
                    if (host.Kind is HostKind.Ssh or HostKind.Telnet) writer.WriteNumber("port", resolved.Port);
                    if (resolved.User.Length > 0) writer.WriteString("user", resolved.User);
                }

                if (library.Groups.FirstOrDefault(g => g.Id == host.GroupId) is HostGroup group) writer.WriteString("group", group.Name);
                if (host.Tags.Count > 0)
                {
                    writer.WriteStartArray("tags");
                    foreach (string tag in host.Tags) writer.WriteStringValue(tag);
                    writer.WriteEndArray();
                }

                if (open?.Any(t => t.Host.Id == host.Id) == true)
                {
                    writer.WriteBoolean("terminal_open", true);
                    if (open.Any(t => t.InFront && t.Host.Id == host.Id)) writer.WriteBoolean("in_front_of_the_user", true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return (Encoding.UTF8.GetString(buffer.ToArray()), false);
    }

    private const string ElsewhereBox = "Also for AI tools that connect from elsewhere, such as Claude on the web";

    // The box only widens what the other two allow, so ticked by itself it opens nothing.
    private static bool IsOpenToElsewhere(HostEntry host) => host.AllowMcpRemote && (host.AllowMcpCommands || host.AllowMcpFiles);

    /// <summary>The names of the servers an AI tool could do something on as things are, counting the switches in Settings.</summary>
    /// <param name="elsewhere">Whether the tool would connect from elsewhere.</param>
    internal static IReadOnlyList<string> OpenTo(bool elsewhere)
    {
        AppSettings settings = AppServices.Settings;
        return Stores.Hosts().Load().Hosts.Concat(Stores.Localtonet().Load().Devices)
            .Where(h => (settings.McpRunCommands && h.AllowMcpCommands || settings.McpTransferFiles && h.AllowMcpFiles) && (!elsewhere || h.AllowMcpRemote))
            .Select(h => h.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<(string Text, bool Failed)?> RunCommandAsync(HostLibrary library, IReadOnlyList<HostEntry> devices, bool elsewhere, string serverName, string command)
    {
        if (!Stores.Settings().Load().McpRunCommands)
            return ("Running commands is turned off. The user can allow it in Elio under Settings.", true);
        if (serverName.Length == 0 || command.Length == 0) return ("Both a server and a command are needed.", true);

        (Route? route, string? problem) = await PrepareAsync(library, devices, serverName, forFiles: false, elsewhere).ConfigureAwait(false);
        if (route is null) return (problem!, true);

        // Nothing is run that cannot be written down afterwards.
        if (!CanRecord()) return ($"The command was not run, because it could not be recorded in {LogPath}.", true);

        string target = route.Target.Name;
        string run = Guid.NewGuid().ToString("N");
        Activity.Started(run, target, command);

        using var timeout = new CancellationTokenSource(CommandTimeout);
        CommandResult result = await RunOnAsync(route, command, timeout.Token).ConfigureAwait(false);

        Record(target, command, result.Failure is null ? $"exit {result.ExitCode}" : "failed");
        Activity.Ended(run, result);
        return result.Failure is not null ? (result.Failure, true) : (Describe($"exit code: {result.ExitCode}", result), result.ExitCode != 0);
    }

    private static string Describe(string outcome, CommandResult result)
    {
        var text = new StringBuilder(outcome).Append('\n');
        if (result.Output.Length > 0) text.Append("\nstdout:\n").Append(Shorten(result.Output));
        if (result.Error.Length > 0) text.Append("\nstderr:\n").Append(Shorten(result.Error));
        return text.ToString();
    }

    /// <summary>
    /// Sends a file to a server or fetches one from it. It is allowed the way a command is, in Settings and again for the
    /// server, but by switches of its own: what lets a tool run commands does not let it move files, and the other way round.
    /// </summary>
    private static async Task<(string Text, bool Failed)?> MoveFileAsync(HostLibrary library, IReadOnlyList<HostEntry> devices, bool elsewhere, bool upload, string serverName, string localPath, string remotePath, bool overwrite)
    {
        if (!Stores.Settings().Load().McpTransferFiles)
            return ("Moving files is turned off. The user can allow it in Elio under Settings.", true);
        if (serverName.Length == 0 || localPath.Length == 0 || remotePath.Length == 0)
            return ("A server, a path on this computer (local_path) and a path on the server (remote_path) are all needed.", true);

        (Route? route, string? problem) = await PrepareAsync(library, devices, serverName, forFiles: true, elsewhere).ConfigureAwait(false);
        if (route is null) return (problem!, true);

        // Nothing is moved that cannot be written down afterwards.
        if (!CanRecord()) return ($"The file was not moved, because it could not be recorded in {LogPath}.", true);

        return await RecordMoveAsync(route.Target.Name, upload, localPath, remotePath, async () =>
        {
            using var timeout = new CancellationTokenSource(TransferTimeout);
            return await TransferAsync(route, upload, localPath, remotePath, overwrite, timeout.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // Written where a command would be, so the window and the log show it the way they show everything else.
    private static async Task<(string Text, bool Failed)> RecordMoveAsync(string target, bool upload, string localPath, string remotePath, Func<Task<FileTransferResult>> move)
    {
        string what = upload ? $"upload {localPath} -> {remotePath}" : $"download {remotePath} -> {localPath}";
        string run = Guid.NewGuid().ToString("N");
        Activity.Started(run, target, what);

        FileTransferResult result = await move().ConfigureAwait(false);

        string summary = upload ? $"Sent {localPath} to {result.Path} ({result.Bytes} bytes)." : $"Saved {remotePath} as {result.Path} ({result.Bytes} bytes).";
        Record(target, what, result.Succeeded ? "exit 0" : "failed");
        Activity.Ended(run, new CommandResult(result.Succeeded ? 0 : null, result.Succeeded ? summary : string.Empty, string.Empty, result.Duration, result.Failure));
        return result.Succeeded ? (summary, false) : (result.Failure!, true);
    }

    /// <summary>Where a call is going: the server, and how to open the connection to it once everything has been checked.</summary>
    private sealed record Route(HostEntry Target, Func<CancellationToken, Task<Opened>> OpenAsync);

    /// <summary>What to connect with: the servers on the way, and what decides whether their keys are accepted. A device's link goes with it.</summary>
    private sealed class Opened(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, LocaltonetLink? link = null) : IAsyncDisposable
    {
        public IReadOnlyList<SshEndpoint> Path { get; } = path;

        public HostKeyPolicy Policy { get; } = policy;

        public ValueTask DisposeAsync() => link?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    /// <summary>
    /// Finds the one server that was named and checks that AI tools may use it, then gathers what it takes to log in to it,
    /// without connecting. Returns what is missing if something is.
    /// </summary>
    /// <param name="forFiles">Whether the call moves a file, which a server allows apart from commands, and not runs one.</param>
    /// <param name="elsewhere">Whether the tool connected from elsewhere, which a server allows apart from the rest.</param>
    private static async Task<(Route? Route, string? Problem)> PrepareAsync(HostLibrary library, IReadOnlyList<HostEntry> devices, string serverName, bool forFiles, bool elsewhere)
    {
        List<HostEntry> named = library.Hosts.Concat(devices).Where(h => h.Name.Equals(serverName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count != 1) return (null, named.Count == 0 ? $"There is no server named \"{serverName}\"." : $"More than one server is named \"{serverName}\".");

        // The setting lets AI tools in at all; which servers they may touch is chosen one by one.
        HostEntry target = named[0];
        if (!(forFiles ? target.AllowMcpFiles : target.AllowMcpCommands))
        {
            string action = forFiles ? "move files to or from" : "run commands on";
            string box = forFiles ? "AI tools may send and receive files on this server" : "AI tools may run commands on this server";
            return (null, target.Localtonet
                ? $"AI tools are not allowed to {action} {target.Name}. The user can allow it in Elio: right-click the device in the Localtonet list, choose Edit and tick \"{box}\"."
                : $"AI tools are not allowed to {action} {target.Name}. The user can allow it in Elio: edit the server, open Advanced and tick \"{box}\".");
        }

        if (elsewhere && !target.AllowMcpRemote)
        {
            return (null, target.Localtonet
                ? $"{target.Name} is not open to AI tools that connect from elsewhere. The user can allow it in Elio: right-click the device in the Localtonet list, choose Edit and tick \"{ElsewhereBox}\"."
                : $"{target.Name} is not open to AI tools that connect from elsewhere. The user can allow it in Elio: edit the server, open Advanced and tick \"{ElsewhereBox}\".");
        }

        Vault vault = CurrentVault();

        // Said before anything else: without this a tool would be told that no password is saved, and tell the user
        // to save one again.
        if (vault is { PasswordEnabled: true, IsLocked: true }) return (null, VaultWaitsForPassword);

        if (target.Localtonet)
        {
            // Without an access key the owner has to approve each connection in the browser, and there is nobody here to do that.
            if (vault.Get(target.Id) is not { } accessKey)
                return (null, $"No access key is saved for {target.Name}. The user has to add one in Elio: right-click the device in the Localtonet list and choose Enter access key, or Get access keys for all devices.");

            return (new Route(target, token => OpenDeviceAsync(target, accessKey, token)), null);
        }

        var known = new KnownHosts();
        var steps = new List<ResolvedHost>();
        string? problem = AddToPath(target, library, vault, steps, []);
        if (problem is not null) return (null, problem);

        // Passwords the vault keeps as a reference to a password manager are fetched first, through the manager's own tool.
        var fetched = new Dictionary<Guid, string>();
        foreach (ResolvedHost step in steps)
        {
            List<Guid> ids = [step.Host.Id];
            if (step.Identity is { } identity) ids.Add(identity.Id);
            if (step.ProxyOwner is Guid owner) ids.Add(ProxySettings.SecretId(owner));
            foreach (Guid id in ids)
            {
                try
                {
                    if (await PasswordManagers.ResolveStoredAsync(vault.Get(id), CancellationToken.None).ConfigureAwait(false) is string secret) fetched[id] = secret;
                }
                catch (PasswordManagerException ex)
                {
                    return (null, ex.Message);
                }
            }
        }

        // The same resolver the app's window uses: identities, group defaults and the proxy apply here too.
        List<SshEndpoint> path = SshEndpoints.ForPath(steps, id => fetched.TryGetValue(id, out string? secret) ? secret : vault.Get(id));
        for (int i = 0; i < path.Count; i++)
        {
            if (TurnedDownLately(path[i]) is not { } said) continue;

            string name = steps[i].Host.Name;
            return (null, $"{name} turned down the login with the saved password a short while ago: {said.Why} The same password is not sent again for another {Math.Ceiling(said.Left.TotalMinutes)} min, since servers lock an account after a few wrong ones. "
                + $"If it is wrong, the user has to connect to {name} in Elio and enter the right one, which is then used at once.");
        }

        HostKeyPolicy policy = (endpoint, key) => known.Check(endpoint.Host, endpoint.Port, key.Fingerprint) == HostKeyStatus.Trusted;
        return (new Route(target, _ => Task.FromResult(new Opened(path, policy))), null);
    }

    /// <summary>
    /// Reaches a Localtonet device through its node, the way the window does. The access key either opens the device or it
    /// does not: an approval page is never opened, so a key that has lapsed is a failure.
    /// </summary>
    private static async Task<Opened> OpenDeviceAsync(HostEntry device, string accessKey, CancellationToken cancellation)
    {
        DeviceSession session = await LocaltonetConnect.RequestAsync(
            new LocaltonetApi(LocaltonetApi.DefaultUrl),
            device.Address,
            accessKey,
            _ => throw new UnauthorizedAccessException("The access key saved for this device is not valid any more. The user has to enter a new one in Elio."),
            cancellation).ConfigureAwait(false);

        LocaltonetLink link = await LocaltonetLink.OpenAsync(session, cancellation).ConfigureAwait(false);
        return new Opened([link.Endpoint], link.IsDeviceKey, link);
    }

    // Logins with a password that a server turned down, with what was said about it and when. A tool that hears that a
    // command failed likes to try again at once, and so the same password is not sent to the same server again for a while.
    // Another one that has been saved meanwhile is.
    private static readonly ConcurrentDictionary<(string Host, int Port, string User, string Password), (string Why, long When)> TurnedDown = new();
    private static readonly TimeSpan PauseAfterRefusal = TimeSpan.FromMinutes(15);

    internal static void NoteRefusal(LoginRefusedException? refused)
    {
        // Where the login took a one-time code as well, the password may be right, and the next code is another one.
        if (refused is { CodeSent: false, Endpoint: { Password: { } password } server })
            TurnedDown[(server.Host, server.Port, server.User, password)] = (refused.Message, Stopwatch.GetTimestamp());
    }

    internal static (string Why, TimeSpan Left)? TurnedDownLately(SshEndpoint server)
    {
        if (server.Password is not { } password || !TurnedDown.TryGetValue((server.Host, server.Port, server.User, password), out (string Why, long When) said)) return null;

        TimeSpan left = PauseAfterRefusal - Stopwatch.GetElapsedTime(said.When);
        return left > TimeSpan.Zero ? (said.Why, left) : null;
    }

    private static async Task<CommandResult> RunOnAsync(Route route, string command, CancellationToken cancellation)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            await using Opened opened = await route.OpenAsync(cancellation).ConfigureAwait(false);
            CommandResult result = await SshCommandRunner.RunAsync(opened.Path, command, opened.Policy, cancellation).ConfigureAwait(false);
            NoteRefusal(result.Refused);
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return new CommandResult(null, string.Empty, string.Empty, Stopwatch.GetElapsedTime(started), $"The command did not finish within {CommandTimeout.TotalMinutes:0} minutes and was stopped.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new CommandResult(null, string.Empty, string.Empty, Stopwatch.GetElapsedTime(started), ex.Message);
        }
    }

    private static async Task<FileTransferResult> TransferAsync(Route route, bool upload, string localPath, string remotePath, bool overwrite, CancellationToken cancellation)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            await using Opened opened = await route.OpenAsync(cancellation).ConfigureAwait(false);
            FileTransferResult result = upload
                ? await SftpFileTransfer.UploadAsync(opened.Path, localPath, remotePath, overwrite, opened.Policy, cancellation).ConfigureAwait(false)
                : await SftpFileTransfer.DownloadAsync(opened.Path, remotePath, localPath, overwrite, opened.Policy, cancellation).ConfigureAwait(false);
            NoteRefusal(result.Refused);
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return new FileTransferResult(0, string.Empty, Stopwatch.GetElapsedTime(started), TransferTookTooLong);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new FileTransferResult(0, string.Empty, Stopwatch.GetElapsedTime(started), ex.Message);
        }
    }

    /// <summary>
    /// What the Elio window shows of this process while it works: each command as it starts, and what came back
    /// when it ended. The log below is the record; this is the view, with the output in it, kept to a size.
    /// </summary>
    private static class Activity
    {
        private const int MostOutput = 32 * 1024;
        private const long TrimAbove = 1024 * 1024;
        private const int KeepAfterTrim = 256 * 1024;

        private static string FilePath => Path.Combine(ElioPaths.DataDirectory, "mcp-activity.jsonl");

        public static void Started(string run, string server, string command) => Write(writer =>
        {
            writer.WriteString("id", run);
            writer.WriteString("t", "start");
            writer.WriteString("utc", DateTime.UtcNow);
            writer.WriteString("server", server);
            writer.WriteString("command", command);
        });

        public static void Ended(string run, CommandResult result) => Write(writer =>
        {
            writer.WriteString("id", run);
            writer.WriteString("t", "end");
            writer.WriteString("utc", DateTime.UtcNow);
            writer.WriteString("outcome", result.Failure is null ? $"exit {result.ExitCode}" : "failed");
            writer.WriteNumber("ms", (long)result.Duration.TotalMilliseconds);
            writer.WriteString("output", Cut(result.Output));
            writer.WriteString("error", Cut(result.Failure ?? result.Error));
        });

        private static string Cut(string text) => text.Length <= MostOutput ? text : text[..MostOutput] + $"\n[{text.Length - MostOutput} more characters not shown]";

        // One JSON object to a line. A failure to write it costs the view a line and nothing else: the command
        // and its record in the log do not depend on it.
        private static void Write(Action<Utf8JsonWriter> fill)
        {
            try
            {
                Directory.CreateDirectory(ElioPaths.DataDirectory);
                Trim();

                using var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    fill(writer);
                    writer.WriteEndObject();
                }

                buffer.WriteByte((byte)'\n');
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };

                // Output from a server can hold anything, so nobody else on the computer gets to read it.
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var file = new FileStream(FilePath, options);
                file.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // Keeps the newest part once the file has grown large, starting at a line's beginning.
        private static void Trim()
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists || info.Length <= TrimAbove) return;

            byte[] all = File.ReadAllBytes(FilePath);
            int from = Array.IndexOf(all, (byte)'\n', all.Length - KeepAfterTrim) + 1;
            File.WriteAllBytes(FilePath, all[from..]);
        }
    }

    /// <summary>Where every command an AI tool ran is written down, one to a line, for the user to read.</summary>
    private static string LogPath => Path.Combine(ElioPaths.DataDirectory, "mcp-commands.log");

    private static FileStream OpenLog()
    {
        Directory.CreateDirectory(ElioPaths.DataDirectory);
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };

        // The commands may say a lot about the servers, so nobody else on the computer gets to read them.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(LogPath, options);
    }

    private static bool CanRecord()
    {
        try
        {
            OpenLog().Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Adds one line: the time in UTC, the server, how it ended and the command.</summary>
    private static void Record(string server, string command, string outcome)
    {
        // A line break inside a name or a command is written as \n, so nothing in them can pass for a line of its own.
        static string OneLine(string text) => string.Concat(text.Select(c => c == '\\' ? "\\\\" : c == '\n' ? "\\n" : c == '\r' ? "\\r" : char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()));

        try
        {
            using FileStream log = OpenLog();
            log.Write(Encoding.UTF8.GetBytes($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}\t{OneLine(server)}\t{outcome}\t{OneLine(command)}\n"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It could be written a moment ago. The command has run by now, and its answer is still worth giving.
        }
    }

    // What was cut where it was read ends in a note of how much is missing, and that note is to stay.
    private const int RoomForNote = 100;

    private static string Shorten(string output) =>
        output.Length <= MaxOutputCharacters + RoomForNote ? output : output[..MaxOutputCharacters] + $"\n[{output.Length - MaxOutputCharacters} more characters not shown]";

    /// <summary>Adds the server and the jump hosts before it. Returns what is missing, or null if the path is complete.</summary>
    internal static string? AddToPath(HostEntry host, HostLibrary library, Vault vault, List<ResolvedHost> path, HashSet<Guid> visiting)
    {
        if (host.Kind != HostKind.Ssh) return $"{host.Name} is not an SSH server.";
        if (host.Localtonet) return $"{host.Name} is a Localtonet device, which cannot be a jump host.";
        if (!visiting.Add(host.Id)) return $"{host.Name} is in its own chain of jump hosts.";

        ResolvedHost resolved = ConnectionResolver.Resolve(host, library);
        foreach (Guid jump in resolved.JumpHosts)
        {
            if (library.Hosts.FirstOrDefault(h => h.Id == jump) is not HostEntry hop) return $"A jump host of {host.Name} no longer exists.";
            if (AddToPath(hop, library, vault, path, visiting) is string problem) return problem;
        }

        if (ConnectionResolver.Login(resolved, vault.Get).NeedsSecret) return $"No password is saved for {host.Name}. The user has to connect to it from Elio once.";

        path.Add(resolved);
        return null;
    }
}
