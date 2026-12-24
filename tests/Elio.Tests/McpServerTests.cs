using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// `elio --mcp`: what an AI tool on the other end of its input and output can get it to do. Most of what matters
/// is what it refuses: secrets, commands while that is switched off, servers not allowed one by one.
/// </summary>
public sealed class McpServerTests : TempDataDirectoryTest, IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TestVaultKeys _keys = new();

    public new void Dispose()
    {
        _keys.Dispose();
        base.Dispose();
    }

    private static async Task<List<JsonElement>> ConverseAsync(params string[] lines)
    {
        byte[] input = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        using var output = new MemoryStream();

        int code = await McpServer.RunAsync(new MemoryStream(input), output).WaitAsync(Patience);

        Assert.Equal(0, code);
        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                using JsonDocument document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            })
            .ToList();
    }

    private static async Task<JsonElement> AskAsync(string line) => Assert.Single(await ConverseAsync(line));

    private static string Call(string tool, object? arguments = null, int id = 1) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments } });

    // What a tool said, and whether it says it failed.
    private static async Task<(string Text, bool Failed)> CallToolAsync(string tool, object? arguments = null)
    {
        JsonElement result = (await AskAsync(Call(tool, arguments))).GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!, result.GetProperty("isError").GetBoolean());
    }

    private static int ErrorCode(JsonElement reply) => reply.GetProperty("error").GetProperty("code").GetInt32();

    private static void AllowCommands(bool allowed = true)
    {
        AppSettings settings = Stores.Settings().Load();
        settings.McpRunCommands = allowed;
        Stores.Settings().Save(settings);
    }

    // Moving files has a switch of its own, apart from the one for commands.
    private static void AllowFiles(bool allowed = true)
    {
        AppSettings settings = Stores.Settings().Load();
        settings.McpTransferFiles = allowed;
        Stores.Settings().Save(settings);
    }

    private string LogFile => Path.Combine(DataDirectory, "mcp-commands.log");

    private static HostEntry SaveHost(string name, Action<HostEntry>? change = null, HostLibrary? library = null)
    {
        library ??= Stores.Hosts().Load();
        var host = new HostEntry { Name = name, Kind = HostKind.Ssh, Address = name.ToLowerInvariant() + ".example.invalid", User = "deploy", Port = 2222 };
        change?.Invoke(host);
        library.Hosts.Add(host);
        Stores.Hosts().Save(library);
        return host;
    }

    // ---- The protocol --------------------------------------------------------------------

    [Fact]
    public async Task Initialize_AnswersWithTheVersionAskedForAndItsName()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");

        JsonElement result = reply.GetProperty("result");
        Assert.Equal("2.0", reply.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, reply.GetProperty("id").GetInt32());
        Assert.Equal("2024-11-05", result.GetProperty("protocolVersion").GetString());
        Assert.Equal("elio", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
    }

    [Fact]
    public async Task Initialize_WithoutAVersion_OffersItsOwn()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":7}}""");

        Assert.Equal("a", reply.GetProperty("id").GetString());
        Assert.Equal("2025-06-18", reply.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public async Task Ping_IsAnsweredWithAnEmptyResult()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":9,"method":"ping"}""");

        Assert.Equal(JsonValueKind.Object, reply.GetProperty("result").ValueKind);
        Assert.Empty(reply.GetProperty("result").EnumerateObject());
    }

    [Fact]
    public async Task Notifications_AndBlankLines_GetNoAnswer()
    {
        List<JsonElement> replies = await ConverseAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            "",
            "   ",
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"run_command","arguments":{"server":"x","command":"reboot"}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""");

        Assert.Equal(2, Assert.Single(replies).GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"id\":1,")]
    [InlineData("[1,2,3]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public async Task MessageThatIsNotAJsonObject_IsAParseErrorWithoutAnId(string line)
    {
        JsonElement reply = await AskAsync(line);

        Assert.Equal(-32700, ErrorCode(reply));
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("id").ValueKind);
    }

    [Fact]
    public async Task DeeplyNestedMessage_IsAParseError()
    {
        string line = new string('[', 10_000) + new string(']', 10_000);

        Assert.Equal(-32700, ErrorCode(await AskAsync(line)));
    }

    [Fact]
    public async Task UnknownMethod_IsNotFound()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":{"odd":"id"},"method":"resources/list"}""");

        Assert.Equal(-32601, ErrorCode(reply));
        Assert.Equal("id", reply.GetProperty("id").GetProperty("odd").GetString());
    }

    [Fact]
    public async Task ToolsList_OffersListingReadingRunningAndMovingFiles_AndSaysWhichOnlyRead()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""");

        Dictionary<string, bool> readOnly = reply.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!, tool => tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Equal(["download_file", "list_directory", "list_servers", "read_file", "run_command", "upload_file"], readOnly.Keys.Order(StringComparer.Ordinal));
        Assert.False(readOnly["run_command"]);
        Assert.False(readOnly["upload_file"] || readOnly["download_file"]);
        Assert.True(readOnly["list_servers"] && readOnly["read_file"] && readOnly["list_directory"]);
        Assert.All(reply.GetProperty("result").GetProperty("tools").EnumerateArray(), tool => Assert.NotEmpty(tool.GetProperty("annotations").GetProperty("title").GetString()!));
    }

    [Theory]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    public async Task ToolsList_DescribesTheArgumentsOfAFileTransfer(string name)
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""");

        JsonElement schema = reply.GetProperty("result").GetProperty("tools").EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == name).GetProperty("inputSchema");
        Assert.Equal(["server", "local_path", "remote_path", "overwrite"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal("boolean", schema.GetProperty("properties").GetProperty("overwrite").GetProperty("type").GetString());
        Assert.Equal(["server", "local_path", "remote_path"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Theory]
    [InlineData("/etc/os-release", "head -c 65536 -- /etc/os-release")]
    [InlineData("my file; rm -rf ~", "head -c 65536 -- 'my file; rm -rf ~'")]
    [InlineData("-rf", "head -c 65536 -- -rf")]
    public void ReadFile_QuotesThePath(string path, string command) =>
        Assert.Equal(command, McpServer.ReadFileCommand(path));

    [Theory]
    [InlineData("", "ls -la")]
    [InlineData("/var/log", "ls -la -- /var/log")]
    [InlineData("$(id)", "ls -la -- '$(id)'")]
    public void ListDirectory_QuotesThePath(string path, string command) =>
        Assert.Equal(command, McpServer.ListDirectoryCommand(path));

    [Fact]
    public async Task ReadFile_WithoutAPath_IsRefused()
    {
        JsonElement reply = await AskAsync("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"read_file","arguments":{"server":"web"}}}""");

        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"delete_everything"}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"arguments":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":"list_servers"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":4,"method":"tools/call"}""")]
    public async Task ToolsCall_ForNoSuchTool_IsInvalidParams(string line) =>
        Assert.Equal(-32602, ErrorCode(await AskAsync(line)));

    [Fact]
    public async Task ToolsCall_WithANameThatIsNotText_IsInvalidParamsAndTheServerCarriesOn()
    {
        List<JsonElement> replies = await ConverseAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":5}}""",
            """{"jsonrpc":"2.0","id":5,"method":"ping"}""");

        Assert.Equal(2, replies.Count);
        Assert.Equal(-32602, ErrorCode(replies[0]));
    }

    // ---- Listing servers -----------------------------------------------------------------

    [Fact]
    public async Task ListServers_ShowsWhatIsNeededToPickOneAndNoSecret()
    {
        var library = new HostLibrary();
        var group = new HostGroup { Name = "Production" };
        library.Groups.Add(group);
        HostEntry web = SaveHost("Web", h => (h.GroupId, h.Tags) = (group.Id, ["linux", "nginx"]), library);
        Stores.Localtonet().Save(new LocaltonetCache { Devices = [new HostEntry { Name = "Laptop", Kind = HostKind.Ssh, Address = "my-laptop", Localtonet = true }] });
        new Vault().Set(web.Id, "hunter2-secret");

        var (text, failed) = await CallToolAsync("list_servers");

        Assert.False(failed);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        using JsonDocument listed = JsonDocument.Parse(text);
        JsonElement[] servers = [.. listed.RootElement.EnumerateArray()];
        Assert.Equal(["Laptop", "Web"], servers.Select(s => s.GetProperty("name").GetString()));

        JsonElement laptop = servers[0];
        Assert.Equal("localtonet", laptop.GetProperty("via").GetString());
        Assert.False(laptop.TryGetProperty("port", out _));

        JsonElement server = servers[1];
        Assert.Equal(("web.example.invalid", 2222, "deploy", "Production"), (server.GetProperty("address").GetString(), server.GetProperty("port").GetInt32(), server.GetProperty("user").GetString(), server.GetProperty("group").GetString()));
        Assert.Equal(["linux", "nginx"], server.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
    }

    // ---- Running commands: everything that stops it ------------------------------------------

    [Fact]
    public async Task RunCommand_WhileTurnedOffInSettings_IsRefusedAndNothingIsRecorded()
    {
        SaveHost("Web", h => h.AllowMcpCommands = true);

        var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("turned off", text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(DataDirectory, "mcp-commands.log")));
    }

    [Fact]
    public async Task RunCommand_OnAServerNotAllowedOneByOne_IsRefused()
    {
        AllowCommands();
        SaveHost("Web");

        var (text, failed) = await CallToolAsync("run_command", new { server = "web", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("not allowed to run commands on Web", text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(DataDirectory, "mcp-commands.log")));
    }

    [Theory]
    [InlineData("Nowhere", "uptime", "There is no server named")]
    [InlineData("Twin", "uptime", "More than one server is named")]
    [InlineData("Web", "", "Both a server and a command are needed")]
    [InlineData("", "uptime", "Both a server and a command are needed")]
    public async Task RunCommand_WithoutExactlyOneServerOrACommand_IsRefused(string server, string command, string expected)
    {
        AllowCommands();
        SaveHost("Web", h => h.AllowMcpCommands = true);
        SaveHost("Twin", h => h.AllowMcpCommands = true);
        SaveHost("twin", h => h.AllowMcpCommands = true);

        var (text, failed) = await CallToolAsync("run_command", new { server, command });

        Assert.True(failed);
        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_ArgumentsThatAreNotText_AreTakenAsMissing()
    {
        AllowCommands();
        SaveHost("Web", h => h.AllowMcpCommands = true);

        var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = new[] { "rm", "-rf" } });

        Assert.True(failed);
        Assert.Contains("Both a server and a command are needed", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_WithoutASavedPassword_IsRefusedBeforeConnecting()
    {
        AllowCommands();
        SaveHost("Web", h => h.AllowMcpCommands = true);

        var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("No password is saved for Web", text, StringComparison.Ordinal);
    }

    // A port on this computer that nothing listens on: a connection to it is refused at once, and nothing leaves the machine.
    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // A server with a saved password, in a vault that is then put behind a password of its own.
    private static Vault VaultBehindAPassword(HostEntry host)
    {
        var vault = new Vault();
        vault.Set(host.Id, "the-saved-password");
        vault.SetPassword("a password for the vault");
        return vault;
    }

    [Fact]
    public async Task RunCommand_WhileTheVaultWaitsForItsPassword_SaysThat_AndNotThatNoPasswordIsSaved()
    {
        VaultPassword.CostOverride = (64, 1, 1);
        try
        {
            AllowCommands();
            HostEntry host = SaveHost("Web", h => (h.Address, h.Port, h.AllowMcpCommands) = ("127.0.0.1", ClosedPort(), true));
            VaultBehindAPassword(host);

            // `elio --mcp` has no window, so nobody can be asked for the vault's password.
            var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

            Assert.True(failed);
            Assert.Contains("vault is locked with a password", text, StringComparison.Ordinal);
            Assert.DoesNotContain("No password is saved", text, StringComparison.Ordinal);
            Assert.DoesNotContain("the-saved-password", text, StringComparison.Ordinal);
            Assert.False(File.Exists(LogFile));
        }
        finally
        {
            VaultPassword.CostOverride = null;
        }
    }

    [Fact]
    public async Task RunCommand_InsideTheApp_UsesTheVaultTheWindowOpened_AndStaysOutWhileItIsShut()
    {
        VaultPassword.CostOverride = (64, 1, 1);
        try
        {
            AllowCommands();
            HostEntry host = SaveHost("Web", h => (h.Address, h.Port, h.AllowMcpCommands) = ("127.0.0.1", ClosedPort(), true));
            VaultBehindAPassword(host);

            // The app's own vault, as it is at the next start: shut until the password is typed in the window.
            var inApp = new Vault();
            McpServer.AppVault = () => inApp;

            var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });
            Assert.True(failed);
            Assert.Contains("vault is locked with a password", text, StringComparison.Ordinal);

            Assert.True(inApp.UnlockWithPassword("a password for the vault"));
            (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

            // Past the vault now: what stops it is that this server was never connected to, so its key is not trusted.
            Assert.True(failed);
            Assert.DoesNotContain("vault is locked", text, StringComparison.Ordinal);
            Assert.DoesNotContain("No password is saved", text, StringComparison.Ordinal);
            Assert.DoesNotContain("the-saved-password", text, StringComparison.Ordinal);
        }
        finally
        {
            McpServer.AppVault = null;
            VaultPassword.CostOverride = null;
        }
    }

    [Fact]
    public async Task RunCommand_AVaultWithoutAPassword_IsReadFromItsFiles_WhateverTheAppHolds()
    {
        AllowCommands();
        HostEntry host = SaveHost("Web", h => (h.Address, h.Port, h.AllowMcpCommands) = ("127.0.0.1", ClosedPort(), true));

        // A vault the app holds that knows nothing of this server: it must not stand in for the files.
        var inApp = new Vault();
        McpServer.AppVault = () => inApp;
        try
        {
            var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });
            Assert.True(failed);
            Assert.Contains("No password is saved for Web", text, StringComparison.Ordinal);

            new Vault().Set(host.Id, "the-saved-password");
            (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

            Assert.True(failed);
            Assert.DoesNotContain("No password is saved", text, StringComparison.Ordinal);
        }
        finally
        {
            McpServer.AppVault = null;
        }
    }

    [Fact]
    public async Task RunCommand_JumpHostsThatLeadInACircle_AreRefused()
    {
        AllowCommands();
        var library = new HostLibrary();
        var a = new HostEntry { Name = "A", Kind = HostKind.Ssh, Address = "a.invalid", User = "u", AllowMcpCommands = true };
        var b = new HostEntry { Name = "B", Kind = HostKind.Ssh, Address = "b.invalid", User = "u" };
        (a.JumpHosts, b.JumpHosts) = ([b.Id], [a.Id]);
        library.Hosts.AddRange([a, b]);
        Stores.Hosts().Save(library);

        var (text, failed) = await CallToolAsync("run_command", new { server = "A", command = "uptime" }).WaitAsync(Patience);

        Assert.True(failed);
        Assert.Contains("in its own chain of jump hosts", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_OnALocaltonetDeviceWithoutAnAccessKey_IsRefused()
    {
        AllowCommands();
        Stores.Localtonet().Save(new LocaltonetCache { Devices = [new HostEntry { Name = "Laptop", Kind = HostKind.Ssh, Address = "my-laptop", Localtonet = true, AllowMcpCommands = true }] });

        var (text, failed) = await CallToolAsync("run_command", new { server = "Laptop", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("No access key is saved for Laptop", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_ThatGetsAsFarAsConnecting_IsRecordedOnOneLine()
    {
        // A port on this computer that nothing listens on: the connection is refused at once, and nothing leaves the machine.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        AllowCommands();
        HostEntry host = SaveHost("Web", h => (h.Address, h.Port, h.AllowMcpCommands) = ("127.0.0.1", port, true));
        new Vault().Set(host.Id, "password");

        var (text, failed) = await CallToolAsync("run_command", new { server = "Web\r\nforged", command = "echo one\necho two" });
        Assert.True(failed);
        Assert.Contains("no server named", text, StringComparison.Ordinal);

        (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "echo one\necho two\t\u0007" });

        Assert.True(failed);
        string[] log = File.ReadAllLines(Path.Combine(DataDirectory, "mcp-commands.log"));
        string line = Assert.Single(log);
        string[] fields = line.Split('\t');
        Assert.Equal(["Web", "failed", "echo one\\necho two\\u0009\\u0007"], fields[1..]);
    }

    // ---- Moving files: the same doors as a command, and one more ----------------------------------

    // Running commands being allowed, to the server and in Settings, is not allowing files.
    [Theory]
    [InlineData("upload_file", true)]
    [InlineData("upload_file", false)]
    [InlineData("download_file", true)]
    [InlineData("download_file", false)]
    public async Task MovingFiles_WhileTurnedOffInSettings_IsRefusedAndNothingIsRecorded(string tool, bool commandsAllowed)
    {
        AllowCommands(commandsAllowed);
        SaveHost("Web", h => (h.AllowMcpCommands, h.AllowMcpFiles) = (true, true));

        var (text, failed) = await CallToolAsync(tool, new { server = "Web", local_path = Path.Combine(LocalFiles, "a.txt"), remote_path = "/tmp/a.txt" });

        Assert.True(failed);
        Assert.Contains("Moving files is turned off", text, StringComparison.Ordinal);
        Assert.False(File.Exists(LogFile));
    }

    [Theory]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    public async Task MovingFiles_OnAServerNotAllowedOneByOne_IsRefused(string tool)
    {
        AllowFiles();
        AllowCommands();
        SaveHost("Web", h => h.AllowMcpCommands = true);

        var (text, failed) = await CallToolAsync(tool, new { server = "web", local_path = Path.Combine(LocalFiles, "a.txt"), remote_path = "/tmp/a.txt" });

        Assert.True(failed);
        Assert.Contains("not allowed to move files to or from Web", text, StringComparison.Ordinal);
        Assert.False(File.Exists(LogFile));
    }

    [Theory]
    [InlineData("upload_file", "Nowhere", "/a/b", "/c", "There is no server named")]
    [InlineData("upload_file", "Twin", "/a/b", "/c", "More than one server is named")]
    [InlineData("upload_file", "", "/a/b", "/c", "are all needed")]
    [InlineData("upload_file", "Web", "", "/c", "are all needed")]
    [InlineData("upload_file", "Web", "/a/b", "", "are all needed")]
    [InlineData("download_file", "Nowhere", "/a/b", "/c", "There is no server named")]
    [InlineData("download_file", "Twin", "/a/b", "/c", "More than one server is named")]
    [InlineData("download_file", "", "/a/b", "/c", "are all needed")]
    [InlineData("download_file", "Web", "", "/c", "are all needed")]
    [InlineData("download_file", "Web", "/a/b", "", "are all needed")]
    public async Task MovingFiles_WithoutExactlyOneServerAndBothPaths_IsRefused(string tool, string server, string local, string remote, string expected)
    {
        AllowFiles();
        SaveHost("Web", h => h.AllowMcpFiles = true);
        SaveHost("Twin", h => h.AllowMcpFiles = true);
        SaveHost("twin", h => h.AllowMcpFiles = true);

        var (text, failed) = await CallToolAsync(tool, new { server, local_path = local, remote_path = remote });

        Assert.True(failed);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.False(File.Exists(LogFile));
    }

    // The other half of being apart: a server that allows files and not commands gets files, and no command.
    [Theory]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    public async Task MovingFiles_DoNotNeedCommandsToBeAllowed_NotInSettingsAndNotOnTheServer(string tool)
    {
        AllowFiles();
        AllowCommands(false);
        SaveHost("Web", h => h.AllowMcpFiles = true);

        var (text, failed) = await CallToolAsync(tool, new { server = "Web", local_path = Path.Combine(LocalFiles, "a.txt"), remote_path = "/tmp/a.txt" });

        // It got past every door and stopped at the first thing it needs: a saved login.
        Assert.True(failed);
        Assert.Contains("No password is saved for Web", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_OnAServerThatOnlyAllowsFiles_IsRefused()
    {
        AllowCommands();
        AllowFiles();
        SaveHost("Web", h => h.AllowMcpFiles = true);

        var (text, failed) = await CallToolAsync("run_command", new { server = "Web", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("not allowed to run commands on Web", text, StringComparison.Ordinal);
        Assert.False(File.Exists(LogFile));
    }

    [Fact]
    public async Task MovingFiles_ArgumentsThatAreNotText_AreTakenAsMissing()
    {
        AllowFiles();
        SaveHost("Web", h => h.AllowMcpFiles = true);

        var (text, failed) = await CallToolAsync("upload_file", new { server = "Web", local_path = new[] { "/etc/passwd" }, remote_path = 7 });

        Assert.True(failed);
        Assert.Contains("are all needed", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    public async Task MovingFiles_WithoutASavedPassword_IsRefusedBeforeConnecting(string tool)
    {
        AllowFiles();
        SaveHost("Web", h => h.AllowMcpFiles = true);

        var (text, failed) = await CallToolAsync(tool, new { server = "Web", local_path = Path.Combine(LocalFiles, "a.txt"), remote_path = "/tmp/a.txt" });

        Assert.True(failed);
        Assert.Contains("No password is saved for Web", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    public async Task MovingFiles_OnALocaltonetDeviceWithoutAnAccessKey_IsRefused(string tool)
    {
        AllowFiles();
        Stores.Localtonet().Save(new LocaltonetCache { Devices = [new HostEntry { Name = "Laptop", Kind = HostKind.Ssh, Address = "my-laptop", Localtonet = true, AllowMcpFiles = true }] });

        var (text, failed) = await CallToolAsync(tool, new { server = "Laptop", local_path = Path.Combine(LocalFiles, "a.txt"), remote_path = "/tmp/a.txt" });

        Assert.True(failed);
        Assert.Contains("No access key is saved for Laptop", text, StringComparison.Ordinal);
    }

    // The log is written before the connection is tried, so what an AI tool asked for is on record even when nothing came of it.
    [Fact]
    public async Task Upload_ThatFailsBeforeConnecting_IsRecordedAndSaysWhy()
    {
        AllowFiles();
        HostEntry host = SaveHost("Web", h => h.AllowMcpFiles = true);
        new Vault().Set(host.Id, "password");

        var (text, failed) = await CallToolAsync("upload_file", new { server = "Web", local_path = "notes.txt", remote_path = "/tmp/notes.txt" });

        Assert.True(failed);
        Assert.Contains("has to be complete", text, StringComparison.Ordinal);
        string[] fields = Assert.Single(File.ReadAllLines(LogFile)).Split('\t');
        Assert.Equal(["Web", "failed", "upload notes.txt -> /tmp/notes.txt"], fields[1..]);
    }

    [Fact]
    public async Task Download_ThatFailsBeforeConnecting_IsRecordedAndSaysWhy()
    {
        AllowFiles();
        HostEntry host = SaveHost("Web", h => h.AllowMcpFiles = true);
        new Vault().Set(host.Id, "password");

        var (text, failed) = await CallToolAsync("download_file", new { server = "Web", local_path = "hosts", remote_path = "/etc/hosts" });

        Assert.True(failed);
        Assert.Contains("has to be complete", text, StringComparison.Ordinal);
        string[] fields = Assert.Single(File.ReadAllLines(LogFile)).Split('\t');
        Assert.Equal(["Web", "failed", "download /etc/hosts -> hosts"], fields[1..]);
    }

    // What the switches and boxes say is in that folder. Allowed to move files, a tool could otherwise allow itself the rest.
    [Theory]
    [InlineData("upload_file", "settings.json")]
    [InlineData("download_file", "settings.json")]
    [InlineData("download_file", "plugins/theirs/plugin.json")]
    public async Task MovingFiles_InElioOwnFolder_IsRefusedAndRecorded(string tool, string file)
    {
        AllowFiles();
        HostEntry host = SaveHost("Web", h => h.AllowMcpFiles = true);
        new Vault().Set(host.Id, "password");
        string path = Path.Combine(DataDirectory, file);

        var (text, failed) = await CallToolAsync(tool, new { server = "Web", local_path = path, remote_path = "/tmp/settings.json", overwrite = true });

        Assert.True(failed);
        Assert.Equal($"Elio's own data folder cannot be used: {path}", text);
        Assert.Equal("failed", Assert.Single(File.ReadAllLines(LogFile)).Split('\t')[2]);
        Assert.False(Stores.Settings().Load().McpRunCommands);
    }

    [Fact]
    public async Task Upload_ThatGetsAsFarAsConnecting_IsRecordedOnOneLineAndTheWindowIsTold()
    {
        // A port on this computer that nothing listens on: the connection is refused at once, and nothing leaves the machine.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        AllowFiles();
        HostEntry host = SaveHost("Web", h => (h.Address, h.Port, h.AllowMcpFiles) = ("127.0.0.1", port, true));
        new Vault().Set(host.Id, "password");
        string local = Path.Combine(LocalFiles, "notes.txt");
        File.WriteAllText(local, "hello");

        var (text, failed) = await CallToolAsync("upload_file", new { server = "Web", local_path = local, remote_path = "/tmp/line\nbreak.txt" });

        Assert.True(failed);
        Assert.Contains("refused", text, StringComparison.Ordinal);

        // The line in the log, with the line break in the path written out so that it stays one line. A backslash is written
        // double, so that a path of Windows cannot pass for such an escape.
        string[] fields = Assert.Single(File.ReadAllLines(LogFile)).Split('\t');
        Assert.Equal(["Web", "failed", $"upload {local.Replace("\\", "\\\\")} -> /tmp/line\\nbreak.txt"], fields[1..]);

        // And the window's view of it: it started, and it ended in failure with the reason.
        var runs = new List<JsonElement>();
        foreach (string line in File.ReadAllLines(Path.Combine(DataDirectory, "mcp-activity.jsonl")))
        {
            using JsonDocument document = JsonDocument.Parse(line);
            runs.Add(document.RootElement.Clone());
        }

        Assert.Equal(["start", "end"], runs.Select(r => r.GetProperty("t").GetString()));
        Assert.Equal($"upload {local} -> /tmp/line\nbreak.txt", runs[0].GetProperty("command").GetString());
        Assert.Equal("failed", runs[1].GetProperty("outcome").GetString());
        Assert.Contains("refused", runs[1].GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // Against a real sshd (see SshdIntegrationTests): the whole way from the AI tool's message to bytes on the server and back.
    [SshdFact]
    public async Task MovingFiles_AgainstARealServer_SendsFetchesRefusesToReplaceAndIsLogged()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;

        // The server's key is trusted the way the user trusts it in the window, because nobody here can be asked.
        var known = new KnownHosts();
        CommandResult connected = await SshCommandRunner.RunAsync([target.Endpoint()], "true", (endpoint, key) =>
        {
            known.Trust(endpoint.Host, endpoint.Port, key.Algorithm, key.Fingerprint);
            return true;
        }, CancellationToken.None).WaitAsync(Patience);
        Assert.True(connected.Succeeded, connected.Failure);

        // Both kinds of call are used, to look at what the files did on the server, so both are allowed.
        AllowFiles();
        AllowCommands();
        HostEntry host = SaveHost("Real", h => (h.Address, h.Port, h.User, h.AllowMcpCommands, h.AllowMcpFiles) = (target.Host, target.Port, target.User, true, true));
        new Vault().Set(host.Id, target.Password);

        string name = "elio-mcp-" + Guid.NewGuid().ToString("N") + ".bin";
        string local = Path.Combine(LocalFiles, "outgoing.bin");
        string back = Path.Combine(LocalFiles, "incoming", "back.bin");
        File.WriteAllBytes(local, RandomNumberGenerator.GetBytes(1_500_000));
        try
        {
            var (text, failed) = await CallToolAsync("upload_file", new { server = "real", local_path = local, remote_path = "~/" + name }).WaitAsync(Patience);
            Assert.False(failed, text);
            Assert.Contains("1500000 bytes", text, StringComparison.Ordinal);

            // It is there, and as big as it was sent.
            (text, failed) = await CallToolAsync("run_command", new { server = "Real", command = $"wc -c < ~/{name}" }).WaitAsync(Patience);
            Assert.False(failed, text);
            Assert.Contains("1500000", text, StringComparison.Ordinal);

            // What is there stays as it is, unless the AI tool says true and means it: the word "true" is not enough.
            File.WriteAllText(local, "something else");
            (text, failed) = await CallToolAsync("upload_file", new { server = "Real", local_path = local, remote_path = "~/" + name }).WaitAsync(Patience);
            Assert.True(failed);
            Assert.Contains("already exists", text, StringComparison.Ordinal);
            (text, failed) = await CallToolAsync("upload_file", new { server = "Real", local_path = local, remote_path = "~/" + name, overwrite = "true" }).WaitAsync(Patience);
            Assert.True(failed);
            Assert.Contains("already exists", text, StringComparison.Ordinal);
            (text, failed) = await CallToolAsync("upload_file", new { server = "Real", local_path = local, remote_path = "~/" + name, overwrite = true }).WaitAsync(Patience);
            Assert.False(failed, text);

            // What comes back is what replaced it, into a folder that was not there, and does not replace a file in its turn.
            (text, failed) = await CallToolAsync("download_file", new { server = "Real", local_path = back, remote_path = "~/" + name }).WaitAsync(Patience);
            Assert.False(failed, text);
            Assert.Equal("something else", File.ReadAllText(back));
            (text, failed) = await CallToolAsync("download_file", new { server = "Real", local_path = back, remote_path = "~/" + name }).WaitAsync(Patience);
            Assert.True(failed);
            Assert.Contains("already exists", text, StringComparison.Ordinal);

            // Every one of them is in the log, the refused ones too.
            string[][] logged = [.. File.ReadAllLines(LogFile).Select(line => line.Split('	')[1..])];
            Assert.All(logged, fields => Assert.Equal("Real", fields[0]));
            Assert.Equal(
                [("exit 0", "upload"), ("exit 0", "wc"), ("failed", "upload"), ("failed", "upload"), ("exit 0", "upload"), ("exit 0", "download"), ("failed", "download")],
                logged.Select(fields => (fields[1], fields[2].Split(' ')[0])));
        }
        finally
        {
            await CallToolAsync("run_command", new { server = "Real", command = $"rm -f ~/{name}" });
        }
    }

    // ---- Garbage -----------------------------------------------------------------------------

    [Fact]
    public async Task AnyLine_GetsAtMostOneWellFormedAnswer()
    {
        string[] valid =
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_servers","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"run_command","arguments":{"server":"Web","command":"ls"}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"upload_file","arguments":{"server":"Web","local_path":"/tmp/a","remote_path":"/tmp/b","overwrite":true}}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"download_file","arguments":{"server":"Web","local_path":"/tmp/a","remote_path":"/tmp/b","overwrite":"yes"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":"x","method":"ping"}""",
        ];
        SaveHost("Web", h => h.AllowMcpCommands = true);

        var random = new Random(7);
        for (int round = 0; round < 20; round++)
        {
            var lines = new List<string>();
            for (int i = 0; i < 100; i++)
            {
                byte[] bytes = random.Next(5) == 0 ? Fuzz.Garbage(random, 120) : Fuzz.Mutate(random, Encoding.UTF8.GetBytes(valid[random.Next(valid.Length)]));
                string line = Encoding.UTF8.GetString(bytes).Replace('\r', ' ').Replace('\n', ' ');
                if (line.Trim().Length > 0) lines.Add(line);
            }

            List<JsonElement> replies = await ConverseAsync([.. lines]);

            Assert.True(replies.Count == lines.Count(ExpectsAnAnswer), $"round {round}");
            Assert.All(replies, reply =>
            {
                Assert.Equal("2.0", reply.GetProperty("jsonrpc").GetString());
                Assert.True(reply.TryGetProperty("id", out _));
                Assert.True(reply.TryGetProperty("result", out _) ^ reply.TryGetProperty("error", out _));
            });
        }

        Assert.False(File.Exists(Path.Combine(DataDirectory, "mcp-commands.log")));
    }

    // Everything gets an answer except a JSON object without an id.
    private static bool ExpectsAnAnswer(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.TryGetProperty("id", out _);
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
