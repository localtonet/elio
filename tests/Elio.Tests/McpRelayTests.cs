using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.SyncServer;
using Elio.UI;
using Microsoft.Extensions.Logging;

namespace Elio.Tests;

/// <summary>
/// AI tools that reach Elio through the sync server: the real server and the real client, on this computer's loopback.
/// What matters most is who is turned away, and that a message for one device never ends up at another.
/// </summary>
public sealed class McpRelayTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Patience);
        while (!condition()) await Task.Delay(20, limit.Token);
    }

    private static async Task<McpRelayClient> ConnectAsync(RunningSyncServer server, string key, string secret = Secret, Func<string, Task<byte[]?>>? handle = null)
    {
        McpRelayClient client = McpRelayClient.Start(server.Address, key, secret, handle);
        await UntilAsync(() => client.Connected);
        return client;
    }

    private static Func<string, Task<byte[]?>> Says(string text) => _ => Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes(text));

    private static Task<HttpResponseMessage> PostAsync(RunningSyncServer server, string address, string body = Ping, string? bearer = null, bool events = false)
    {
        HttpClient http = server.Client(bearer);
        var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (events) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // The server turns a body that is too large away without reading it, and closes the connection. A client still
        // sending then may see only that, and not the answer, so a large body waits until the server asks for it.
        request.Headers.ExpectContinue = body.Length > 64 * 1024;
        return http.SendAsync(request);
    }

    [Fact]
    public async Task AMessage_ReachesElioAndIsAnswered()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);

        using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret), """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("elio", reply.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task TheSecret_MayComeAsABearerTokenInstead()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);
        string address = McpRelayClient.Address(server.Address, key, Secret);

        using HttpResponseMessage response = await PostAsync(server, address[..address.LastIndexOf('/')], bearer: Secret);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task WithoutTheRightSecret_NothingReachesElio()
    {
        int asked = 0;
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key, handle: _ =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<byte[]?>(null);
        });
        string address = McpRelayClient.Address(server.Address, key, Secret);
        string device = address[..address.LastIndexOf('/')];

        foreach ((string path, string? bearer) in new[] { (device, (string?)null), (device + "/wrong", null), (address + "0", null), (device, "wrong"), (device + "/" + new string('a', 5000), null) })
        {
            using HttpResponseMessage response = await PostAsync(server, path, bearer: bearer);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        }

        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task TwoDevices_EachGetOnlyTheirOwn()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        (string a, string b) = (McpRelayClient.NewKey(), McpRelayClient.NewKey());
        await using McpRelayClient first = await ConnectAsync(server, a, "secret-a", Says("\"a\""));
        await using McpRelayClient second = await ConnectAsync(server, b, "secret-b", Says("\"b\""));

        using HttpResponseMessage fromA = await PostAsync(server, McpRelayClient.Address(server.Address, a, "secret-a"));
        using HttpResponseMessage fromB = await PostAsync(server, McpRelayClient.Address(server.Address, b, "secret-b"));
        using HttpResponseMessage mixed = await PostAsync(server, McpRelayClient.Address(server.Address, a, "secret-b"));

        Assert.Equal("\"a\"", await fromA.Content.ReadAsStringAsync());
        Assert.Equal("\"b\"", await fromB.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, mixed.StatusCode);
    }

    [Fact]
    public async Task WithNoDeviceThere_SaysSoAndWhenToTryAgain()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();

        using HttpResponseMessage away = await PostAsync(server, McpRelayClient.Address(server.Address, McpRelayClient.NewKey(), Secret));
        using HttpResponseMessage nonsense = await PostAsync(server, "/mcp/not-a-device/" + Secret);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, away.StatusCode);
        Assert.NotNull(away.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.NotFound, nonsense.StatusCode);
    }

    [Fact]
    public async Task WhatIsNotAPostOfJson_IsRefused()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);
        string address = McpRelayClient.Address(server.Address, key, Secret);

        using HttpResponseMessage get = await server.Client().GetAsync(address);
        using HttpResponseMessage text = await server.Client().PostAsync(address, new StringContent(Ping, Encoding.UTF8, "text/plain"));
        using HttpResponseMessage large = await PostAsync(server, address, new string(' ', (1024 * 1024) + 1));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal("POST", get.Content.Headers.Allow.Single());
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
    }

    [Fact]
    public async Task ANotification_IsAcceptedWithNoBody()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);

        using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret), """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ASlowAnswer_BecomesAnEventStreamWithSignsOfLife()
    {
        var done = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => (options.McpPlainWait, options.McpSignOfLife) = (TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)));
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key, handle: _ => done.Task);

        Task<HttpResponseMessage> asking = PostAsync(server, McpRelayClient.Address(server.Address, key, Secret), events: true);
        await Task.Delay(400);
        done.SetResult("""{"late":true}"""u8.ToArray());
        using HttpResponseMessage response = await asking.WaitAsync(Patience);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith(": ", body, StringComparison.Ordinal);
        Assert.EndsWith("event: message\ndata: {\"late\":true}\n\n", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASlowAnswer_IsWaitedForWhenTheToolTakesNoEvents()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => options.McpPlainWait = TimeSpan.FromMilliseconds(50));
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key, handle: async _ =>
        {
            await Task.Delay(300);
            return "1"u8.ToArray();
        });

        using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret));

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("1", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnAnswerThatNeverComes_IsGivenUpOn()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => options.McpCallTimeout = TimeSpan.FromMilliseconds(200));
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key, handle: _ => new TaskCompletionSource<byte[]?>().Task);

        using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret));

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task ADeviceThatDisconnects_EndsWhatWasAskedOfItAtOnce()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        McpRelayClient client = await ConnectAsync(server, key, handle: _ =>
        {
            asked.TrySetResult();
            return new TaskCompletionSource<byte[]?>().Task;
        });

        Task<HttpResponseMessage> asking = PostAsync(server, McpRelayClient.Address(server.Address, key, Secret));
        await asked.Task.WaitAsync(Patience);
        await client.DisposeAsync();

        using HttpResponseMessage response = await asking.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task ANewSecret_EndsTheOldAddressAndKeepsTheDevicePart()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();
        string key = McpRelayClient.NewKey();
        McpRelayClient old = await ConnectAsync(server, key, "old");
        await old.DisposeAsync();
        await using McpRelayClient renewed = await ConnectAsync(server, key, "new");

        using HttpResponseMessage before = await PostAsync(server, McpRelayClient.Address(server.Address, key, "old"));
        using HttpResponseMessage after = await PostAsync(server, McpRelayClient.Address(server.Address, key, "new"));

        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task TooManyRequestsForOneDevice_AreTurnedAwayAndDoNotHoldUpAnother()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => options.McpRequestsPerMinute = 2);
        (string a, string b) = (McpRelayClient.NewKey(), McpRelayClient.NewKey());
        await using McpRelayClient first = await ConnectAsync(server, a);
        await using McpRelayClient second = await ConnectAsync(server, b);

        var statuses = new List<HttpStatusCode>();

        // Enough that the minute may turn over once in the middle without the limit going unnoticed.
        for (int i = 0; i < 6; i++)
        {
            using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, a, Secret));
            statuses.Add(response.StatusCode);
        }

        using HttpResponseMessage other = await PostAsync(server, McpRelayClient.Address(server.Address, b, Secret));
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task EveryoneBehindOneAddress_IsNotCountedTogether()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => options.McpRequestsPerMinute = 1000);
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);

        // More than the rest of the server lets one address ask for in a minute.
        for (int i = 0; i < 130; i++)
        {
            using HttpResponseMessage response = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task AServerThatIsSwitchedOff_IsToldApartFromOneThatIsAway()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(options => options.McpRelay = false);

        await using McpRelayClient client = McpRelayClient.Start(server.Address, McpRelayClient.NewKey(), Secret);
        await UntilAsync(() => client.Problem is not null);

        Assert.False(client.Connected);
        Assert.Contains("does not pass AI tools along", client.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeviceWithoutAProperKey_IsRefused()
    {
        await using RunningSyncServer server = await RunningSyncServer.StartAsync();

        await using McpRelayClient client = McpRelayClient.Start(server.Address, "emk_short", Secret);
        await UntilAsync(() => client.Problem is not null);

        Assert.Contains("401", client.Problem, StringComparison.Ordinal);
    }

    // ---- What a tool from elsewhere may reach --------------------------------------------

    private static void SaveHosts(params (string Name, bool Commands, bool Remote)[] hosts)
    {
        HostLibrary library = Stores.Hosts().Load();
        foreach ((string name, bool commands, bool remote) in hosts)
            library.Hosts.Add(new HostEntry { Name = name, Kind = HostKind.Ssh, Address = name + ".example.invalid", User = "deploy", AllowMcpCommands = commands, AllowMcpRemote = remote });
        Stores.Hosts().Save(library);

        AppSettings settings = Stores.Settings().Load();
        settings.McpRunCommands = true;
        Stores.Settings().Save(settings);
    }

    private static string Call(string tool, object arguments) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });

    private static string Text(byte[]? reply)
    {
        using JsonDocument document = JsonDocument.Parse(reply!);
        return document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task FromElsewhere_OnlyServersOpenToItAreListed()
    {
        SaveHosts(("open", true, true), ("here", true, false), ("widened", false, true));

        string elsewhere = Text(await McpServer.HandleFromElsewhereAsync(Call("list_servers", new { })));
        string local = Text(await McpServer.HandleAsync(Call("list_servers", new { })));

        Assert.Contains("open", elsewhere, StringComparison.Ordinal);
        Assert.DoesNotContain("here.example", elsewhere, StringComparison.Ordinal);
        Assert.DoesNotContain("widened", elsewhere, StringComparison.Ordinal);
        Assert.Contains("here", local, StringComparison.Ordinal);
        Assert.Contains("widened", local, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FromElsewhere_WithNoServerOpen_SaysWhichBoxToTick()
    {
        SaveHosts(("here", true, false));

        string text = Text(await McpServer.HandleFromElsewhereAsync(Call("list_servers", new { })));

        Assert.Contains("Also for AI tools that connect from elsewhere", text, StringComparison.Ordinal);
        Assert.DoesNotContain("example.invalid", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FromElsewhere_ACommandOnAServerOpenOnlyHere_IsRefused()
    {
        SaveHosts(("here", true, false));

        string text = Text(await McpServer.HandleFromElsewhereAsync(Call("run_command", new { server = "here", command = "uptime" })));

        Assert.Contains("not open to AI tools that connect from elsewhere", text, StringComparison.Ordinal);
    }

    // ---- The settings --------------------------------------------------------------------

    [Theory]
    [InlineData("https://elio.example.com", true)]
    [InlineData(" http://10.0.0.5:8080/ ", true)]
    [InlineData("elio.example.com", true)]
    [InlineData("my own server", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsServer_TakesOnlyAWebAddress(string? text, bool expected) => Assert.Equal(expected, McpRelayHost.IsServer(text, out _));

    [Fact]
    public void AServerWrittenWrong_IsNotReplacedByAnother()
    {
        Assert.Null(McpRelayHost.ServerFor("my own server"));
        Assert.Equal(new Uri("https://elio.example.com/"), McpRelayHost.ServerFor("elio.example.com"));
        Assert.Equal("https://example.com/elio/mcp", McpRelayClient.Address(McpRelayHost.ServerFor("https://example.com/elio")!, "k", Secret)[..28]);
    }

    /// <summary>Keeps every line the server logs.</summary>
    private sealed class Lines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> All { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task TheSecret_IsInNoLog_EvenWhenEverythingIsLogged()
    {
        var lines = new Lines();
        await using RunningSyncServer server = await RunningSyncServer.StartAsync(logLevel: "Debug", log: lines);
        string key = McpRelayClient.NewKey();
        await using McpRelayClient client = await ConnectAsync(server, key);

        using HttpResponseMessage right = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret));
        using HttpResponseMessage wrong = await PostAsync(server, McpRelayClient.Address(server.Address, key, Secret + "0"));

        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.NotEmpty(lines.All);
        Assert.DoesNotContain(lines.All, line => line.Contains(Secret, StringComparison.Ordinal) || line.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void TheAddress_DoesNotGiveTheKeyAway()
    {
        string key = McpRelayClient.NewKey();

        string address = McpRelayClient.Address(new Uri("https://mcp.example.com"), key, Secret);

        Assert.Matches("^https://mcp\\.example\\.com/mcp/[0-9a-f]{32}/" + Secret + "$", address);
        Assert.DoesNotContain(address.Split('/')[4], key, StringComparison.Ordinal);
        Assert.NotEqual(key, McpRelayClient.NewKey());
    }
}
