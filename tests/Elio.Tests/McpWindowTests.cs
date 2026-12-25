using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using static Elio.Tests.McpToolStandIn;

namespace Elio.Tests;

/// <summary>
/// An AI tool that runs in Elio's own window: nothing it asks for is done before the user has agreed to exactly that, and
/// what it says gets to the window through a copy of Elio that only passes it on.
/// </summary>
public sealed class McpWindowTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>A window whose user is a line of code.</summary>
    private sealed class Window : IMcpWindow
    {
        public List<McpTerminal> Terminals { get; } = [];

        public List<McpRequest> Asked { get; } = [];

        public List<string> Done { get; } = [];

        public Func<McpRequest, CancellationToken, Task<bool>> Answer { get; set; } = (_, _) => Task.FromResult(true);

        public Func<HostEntry, string, CancellationToken, Task<CommandResult>> Run { get; set; } =
            (_, _, _) => Task.FromResult(new CommandResult(0, "fine\n", string.Empty, TimeSpan.FromSeconds(1), null));

        public Task<IReadOnlyList<McpTerminal>> TerminalsAsync() => Task.FromResult<IReadOnlyList<McpTerminal>>(Terminals);

        public Task<bool> AskAsync(McpRequest request, CancellationToken cancellation)
        {
            lock (Asked) Asked.Add(request);
            return Answer(request, cancellation);
        }

        public Task<CommandResult> RunAsync(HostEntry server, string command, CancellationToken cancellation)
        {
            lock (Done) Done.Add($"{server.Name}: {command}");
            return Run(server, command, cancellation);
        }

        public Task<FileTransferResult> MoveAsync(HostEntry server, bool upload, string localPath, string remotePath, bool overwrite, CancellationToken cancellation)
        {
            lock (Done) Done.Add($"{server.Name}: {(upload ? "send" : "save")} {localPath} {remotePath} {overwrite}");
            return Task.FromResult(new FileTransferResult(5, upload ? remotePath : localPath, TimeSpan.FromSeconds(1), null));
        }
    }

    private static async Task<JsonElement> AskAsync(Window window, string line)
    {
        byte[]? reply = await McpServer.HandleAsync(line, new McpCaller(Window: window), CancellationToken.None).WaitAsync(Patience);
        using JsonDocument document = JsonDocument.Parse(reply!);
        return document.RootElement.Clone();
    }

    private static async Task<(string Text, bool Failed)> CallAsync(Window window, string tool, object? arguments = null) => Said(await AskAsync(window, Call(tool, arguments)));

    private static HostEntry SaveHost(string name, HostKind kind = HostKind.Ssh)
    {
        HostLibrary library = Stores.Hosts().Load();
        var host = new HostEntry { Name = name, Kind = kind, Address = "10.0.0.5", User = "deploy" };
        library.Hosts.Add(host);
        Stores.Hosts().Save(library);
        return host;
    }

    private string Log => File.Exists(Path.Combine(DataDirectory, "mcp-commands.log")) ? File.ReadAllText(Path.Combine(DataDirectory, "mcp-commands.log")) : string.Empty;

    // ---- What the user is asked ----------------------------------------------------------

    // Neither the switch in Settings nor the box on the server is on, which is how every server starts out.
    [Fact]
    public async Task ACommand_IsAskedAboutAndThenRun()
    {
        SaveHost("web");
        var window = new Window();

        (string text, bool failed) = await CallAsync(window, "run_command", new { server = "WEB", command = "systemctl status nginx" });

        McpRequest asked = Assert.Single(window.Asked);
        Assert.Equal((McpStep.RunCommand, "web", "systemctl status nginx"), (asked.Step, asked.Server.Name, asked.Text));
        Assert.Equal(["web: systemctl status nginx"], window.Done);
        Assert.False(failed);
        Assert.Contains("exit code: 0", text, StringComparison.Ordinal);
        Assert.Contains("fine", text, StringComparison.Ordinal);
        Assert.EndsWith("\tweb\texit 0\tsystemctl status nginx\n", Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("run_command")]
    [InlineData("read_file")]
    [InlineData("list_directory")]
    [InlineData("upload_file")]
    [InlineData("download_file")]
    [InlineData("read_terminal")]
    public async Task WhatTheUserTurnsDown_IsNotDone(string tool)
    {
        HostEntry web = SaveHost("web");
        bool read = false;
        var window = new Window { Answer = (_, _) => Task.FromResult(false) };
        window.Terminals.Add(new McpTerminal(web, InFront: true, (_, _) => { read = true; return "secret"; }));

        string local = Path.Combine(Path.GetTempPath(), "report.txt");
        (string text, bool failed) = await CallAsync(window, tool, new { server = "web", command = "reboot", path = "/etc/shadow", local_path = local, remote_path = "/tmp/report.txt" });

        Assert.Single(window.Asked);
        Assert.True(failed);
        Assert.Contains("did not allow", text, StringComparison.Ordinal);
        Assert.Empty(window.Done);
        Assert.False(read);

        // Nothing was done, so there is nothing to write down.
        Assert.Empty(Log);
    }

    [Theory]
    [InlineData("read_file", "/etc/nginx/nginx.conf", "/etc/nginx/nginx.conf", "head -c 65536 -- /etc/nginx/nginx.conf")]
    [InlineData("list_directory", "/var/log", "/var/log", "ls -la -- /var/log")]
    [InlineData("list_directory", "", "~", "ls -la")]
    public async Task LookingAround_IsAskedAboutByItsPath(string tool, string path, string shown, string command)
    {
        SaveHost("web");
        var window = new Window();

        await CallAsync(window, tool, new { server = "web", path });

        Assert.Equal(shown, Assert.Single(window.Asked).Text);
        Assert.Equal([$"web: {command}"], window.Done);
    }

    [Theory]
    [InlineData("upload_file", true)]
    [InlineData("download_file", false)]
    public async Task MovingAFile_IsAskedAboutWithWhereItGoes(string tool, bool upload)
    {
        SaveHost("web");
        var window = new Window();
        string local = Path.Combine(Path.GetTempPath(), "report.txt");

        (string text, bool failed) = await CallAsync(window, tool, new { server = "web", local_path = local, remote_path = "/tmp/report.txt", overwrite = true });

        McpRequest asked = Assert.Single(window.Asked);
        Assert.Equal(upload ? McpStep.SendFile : McpStep.SaveFile, asked.Step);
        Assert.Equal(upload ? $"{local}\n→ /tmp/report.txt" : $"/tmp/report.txt\n→ {local}", asked.Text);
        Assert.True(asked.Replaces);
        Assert.Equal([$"web: {(upload ? "send" : "save")} {local} /tmp/report.txt True"], window.Done);
        Assert.False(failed);
        Assert.Contains("5 bytes", text, StringComparison.Ordinal);
    }

    // The user would agree to something that is refused anyway.
    [Fact]
    public async Task AFileOfElioItself_IsRefusedWithoutAsking()
    {
        SaveHost("web");
        var window = new Window();

        (_, bool failed) = await CallAsync(window, "upload_file", new { server = "web", local_path = Path.Combine(DataDirectory, "vault.json"), remote_path = "/tmp/v" });

        Assert.True(failed);
        Assert.Empty(window.Asked);
        Assert.Empty(window.Done);
    }

    [Theory]
    [InlineData("nowhere", "There is no server")]
    [InlineData("twin", "More than one server")]
    [InlineData("desktop", "is not an SSH server")]
    [InlineData("", "A server is needed")]
    public async Task AServerThatCannotBeMeant_IsToldWithoutAsking(string server, string expected)
    {
        SaveHost("twin");
        SaveHost("Twin");
        SaveHost("desktop", HostKind.Rdp);
        var window = new Window();

        (string text, bool failed) = await CallAsync(window, "run_command", new { server, command = "uptime" });

        Assert.True(failed);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Empty(window.Asked);
    }

    // ---- The terminals beside it ----------------------------------------------------------

    [Fact]
    public async Task ServersWithATerminalOpen_AreMarked_AndOneThatIsNotSavedIsThereToo()
    {
        HostEntry web = SaveHost("web");
        SaveHost("db");
        var typed = new HostEntry { Name = "root@10.9.9.9", Kind = HostKind.Ssh, Address = "10.9.9.9", User = "root" };
        var window = new Window();
        window.Terminals.Add(new McpTerminal(web, InFront: false, (_, _) => string.Empty));
        window.Terminals.Add(new McpTerminal(typed, InFront: true, (_, _) => string.Empty));
        window.Terminals.Add(new McpTerminal(new HostEntry { Name = "PowerShell", Kind = HostKind.Local, Address = "pwsh" }, InFront: false, (_, _) => string.Empty));

        (string text, bool failed) = await CallAsync(window, "list_servers");

        Assert.False(failed);
        Assert.Empty(window.Asked);
        using JsonDocument list = JsonDocument.Parse(text);
        Dictionary<string, JsonElement> servers = list.RootElement.EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal(["db", "root@10.9.9.9", "web"], servers.Keys.Order(StringComparer.Ordinal));
        Assert.True(servers["web"].GetProperty("terminal_open").GetBoolean());
        Assert.False(servers["web"].TryGetProperty("in_front_of_the_user", out _));
        Assert.True(servers["root@10.9.9.9"].GetProperty("in_front_of_the_user").GetBoolean());
        Assert.False(servers["db"].TryGetProperty("terminal_open", out _));

        await CallAsync(window, "run_command", new { server = "root@10.9.9.9", command = "uptime" });
        Assert.Equal(["root@10.9.9.9: uptime"], window.Done);
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData(12, 12)]
    [InlineData(-3, 1)]
    [InlineData(1_000_000, 5000)]
    public async Task TheTerminalInFront_IsReadOnceTheUserAgrees(int? lines, int expected)
    {
        int askedFor = 0;
        var window = new Window();
        window.Terminals.Add(new McpTerminal(new HostEntry { Name = "other", Kind = HostKind.Ssh }, InFront: false, (_, _) => "the wrong one"));
        window.Terminals.Add(new McpTerminal(new HostEntry { Name = "web", Kind = HostKind.Ssh }, InFront: true, (count, _) => { askedFor = count; return "$ make\nerror 2"; }));

        (string text, bool failed) = await CallAsync(window, "read_terminal", lines is null ? null : new { lines });

        McpRequest asked = Assert.Single(window.Asked);
        Assert.Equal((McpStep.ReadTerminal, "web", expected), (asked.Step, asked.Server.Name, asked.Lines));
        Assert.Equal(expected, askedFor);
        Assert.False(failed);
        Assert.Equal("terminal: web\n\n$ make\nerror 2", text);

        // That it was read is written down, and what was in it is not.
        Assert.Contains($"read the last {expected} lines", Log, StringComparison.Ordinal);
        Assert.DoesNotContain("error 2", Log + File.ReadAllText(Path.Combine(DataDirectory, "mcp-activity.jsonl")), StringComparison.Ordinal);
    }

    // ---- What goes wrong -------------------------------------------------------------------

    [Fact]
    public async Task ACommandThatWasStopped_TellsWhatItHadPrinted()
    {
        SaveHost("web");
        var window = new Window { Run = (_, _, _) => throw new CommandStoppedException("half of it", "a complaint", CancellationToken.None) };

        (string text, bool failed) = await CallAsync(window, "run_command", new { server = "web", command = "make" });

        Assert.True(failed);
        Assert.Contains("half of it", text, StringComparison.Ordinal);
        Assert.Contains("a complaint", text, StringComparison.Ordinal);
        Assert.EndsWith("\tweb\tfailed\tmake\n", Log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConnectionThatFails_IsTheAnswer()
    {
        SaveHost("web");
        var window = new Window { Run = (_, _, _) => throw new IOException("No route to host") };

        (string text, bool failed) = await CallAsync(window, "run_command", new { server = "web", command = "uptime" });

        Assert.True(failed);
        Assert.Contains("No route to host", text, StringComparison.Ordinal);
    }

    // ---- What the tool is told ---------------------------------------------------------------

    [Fact]
    public async Task TheToolInTheWindow_IsToldThatTheUserIsAsked()
    {
        var window = new Window();

        JsonElement hello = await AskAsync(window, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        JsonElement tools = (await AskAsync(window, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")).GetProperty("result").GetProperty("tools");

        string instructions = hello.GetProperty("result").GetProperty("instructions").GetString()!;
        Assert.InRange(instructions.Length, 100, 4096);
        Assert.Equal(["download_file", "list_directory", "list_servers", "read_file", "read_terminal", "run_command", "upload_file"], tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(tools.EnumerateArray().Where(t => t.GetProperty("name").GetString() != "list_servers"), t => Assert.Contains("asks the user first", t.GetProperty("description").GetString(), StringComparison.Ordinal));

        // The switches in Settings do not count here, so nothing may send the user to them.
        Assert.DoesNotContain("settings", tools.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // The tools that Elio serves without a window stay as they were.
    [Fact]
    public async Task OtherTools_HaveNoTerminalToRead()
    {
        byte[]? tools = await McpServer.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        byte[]? hello = await McpServer.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        byte[]? call = await McpServer.HandleAsync(Call("read_terminal"));

        Assert.DoesNotContain("read_terminal", Encoding.UTF8.GetString(tools!), StringComparison.Ordinal);
        Assert.DoesNotContain("instructions", Encoding.UTF8.GetString(hello!), StringComparison.Ordinal);
        Assert.Contains("There is no such tool", Encoding.UTF8.GetString(call!), StringComparison.Ordinal);
    }

    // ---- The way from the tool to the window ---------------------------------------------------

    [Fact]
    public async Task WhatTheToolSays_ReachesTheWindow_AndTheAnswerComesBack()
    {
        SaveHost("web");
        var window = new Window();
        using var server = new McpWindowServer(window);
        await using var tool = new McpToolStandIn(server.Address);

        await tool.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        Assert.Equal("elio", (await tool.HearAsync()).GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        await tool.SayAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await tool.SayAsync(Call("run_command", new { server = "web", command = "echo 'çığ' \"→\"" }, id: "a-1"));
        JsonElement answer = await tool.HearAsync();

        Assert.Equal("a-1", answer.GetProperty("id").GetString());
        Assert.False(Said(answer).Failed);
        Assert.Equal(["web: echo 'çığ' \"→\""], window.Done);
    }

    // One question that waits for the user must not hold up what needs none.
    [Fact]
    public async Task CallsAreAnsweredSideBySide()
    {
        SaveHost("web");
        var answer = new TaskCompletionSource<bool>();
        var window = new Window { Answer = (_, _) => answer.Task };
        using var server = new McpWindowServer(window);
        await using var tool = new McpToolStandIn(server.Address);

        await tool.SayAsync(Call("run_command", new { server = "web", command = "uptime" }, id: 1));
        await tool.SayAsync(Call("list_servers", id: 2));
        Assert.Equal(2, (await tool.HearAsync()).GetProperty("id").GetInt32());

        answer.SetResult(true);
        Assert.Equal(1, (await tool.HearAsync()).GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData(7)]
    [InlineData("seven")]
    public async Task ACallThatIsTakenBack_IsStoppedAndGetsNoAnswer(object id)
    {
        SaveHost("web");
        var stopped = new TaskCompletionSource();
        var window = new Window
        {
            Answer = async (_, cancellation) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                finally
                {
                    stopped.SetResult();
                }

                return true;
            },
        };
        using var server = new McpWindowServer(window);
        await using var tool = new McpToolStandIn(server.Address);

        await tool.SayAsync(Call("run_command", new { server = "web", command = "uptime" }, id));
        while (window.Asked.Count == 0) await Task.Delay(10);
        await tool.SayAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = id, reason = "Esc" } }));
        await stopped.Task.WaitAsync(Patience);

        await tool.SayAsync("""{"jsonrpc":"2.0","id":99,"method":"ping"}""");
        Assert.Equal(99, (await tool.HearAsync()).GetProperty("id").GetInt32());
        Assert.Empty(window.Done);
    }

    [Fact]
    public async Task WhenTheToolIsGone_WhatItAskedForEnds()
    {
        SaveHost("web");
        var running = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        var window = new Window
        {
            Run = async (_, _, cancellation) =>
            {
                running.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                finally
                {
                    stopped.SetResult();
                }

                throw new InvalidOperationException();
            },
        };
        using var server = new McpWindowServer(window);
        await using (var tool = new McpToolStandIn(server.Address))
        {
            await tool.SayAsync(Call("run_command", new { server = "web", command = "sleep 1000" }));
            await running.Task.WaitAsync(Patience);
        }

        await stopped.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task WhenTheWindowIsGone_TheToolsCopyOfElioEnds()
    {
        var window = new Window();
        var server = new McpWindowServer(window);
        string address = server.Address;
        await using var tool = new McpToolStandIn(address);
        await tool.SayAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await tool.HearAsync();

        server.Dispose();

        Assert.Equal(0, await tool.Exit.WaitAsync(Patience));
    }

    [Fact]
    public async Task WithoutAWindow_TheToolIsNotServedInAnotherWay()
    {
        Assert.Equal(1, await McpServer.PassOnAsync(string.Empty, Stream.Null, Stream.Null).WaitAsync(Patience));
    }

    [Fact]
    public async Task AMessageThatIsNoMessage_DoesNotEndTheConnection()
    {
        var window = new Window();
        using var server = new McpWindowServer(window);
        await using var tool = new McpToolStandIn(server.Address);

        await tool.SayAsync("this is no message");
        Assert.True((await tool.HearAsync()).TryGetProperty("error", out _));
        await tool.SayAsync("[1, 2]");
        Assert.True((await tool.HearAsync()).TryGetProperty("error", out _));

        await tool.SayAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        Assert.Equal(3, (await tool.HearAsync()).GetProperty("id").GetInt32());
    }
}
