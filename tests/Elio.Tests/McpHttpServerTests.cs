using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The MCP server over HTTP, as an AI tool elsewhere reaches it through a tunnel. What matters most is what it turns
/// away: anything without the secret, before the body is even read. Behind the secret it is the same server as
/// `elio --mcp`, with the same switches.
/// </summary>
public sealed class McpHttpServerTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""";

    private static string Post(string path, string body, string extraHeaders = "") =>
        $"POST {path} HTTP/1.1\r\nHost: example.invalid\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{extraHeaders}Connection: close\r\n\r\n{body}";

    /// <summary>Sends what is given as it is and reads until the server closes the connection.</summary>
    private static async Task<string> ExchangeAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Patience);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request));
        await stream.FlushAsync();

        using var all = new MemoryStream();
        await stream.CopyToAsync(all).WaitAsync(Patience);
        return Encoding.UTF8.GetString(all.ToArray());
    }

    private static int Status(string response) => int.Parse(response.Split(' ', 3)[1], System.Globalization.CultureInfo.InvariantCulture);

    private static string Body(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    private static async Task<(int Status, string Body)> AskAsync(int port, string request)
    {
        string response = await ExchangeAsync(port, request);
        return (Status(response), Body(response));
    }

    [Fact]
    public async Task SecretInThePath_IsEnough()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, Initialize));

        Assert.Equal(200, status);
        using JsonDocument reply = JsonDocument.Parse(body);
        Assert.Equal("elio", reply.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task SecretAsBearer_IsEnough()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, string body) = await AskAsync(server.Port, Post("/mcp", Initialize, $"Authorization: Bearer {Secret}\r\n"));

        Assert.Equal(200, status);
        Assert.Contains("\"protocolVersion\"", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/mcp", "")]
    [InlineData("/mcp/", "")]
    [InlineData("/mcp/wrong", "")]
    [InlineData("/mcp/" + Secret + "0", "")]
    [InlineData("/mcp", "Authorization: Bearer wrong\r\n")]
    [InlineData("/mcp", "Authorization: Basic " + Secret + "\r\n")]
    public async Task WithoutTheSecret_NothingIsAnswered(string path, string headers)
    {
        int asked = 0;
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret, _ =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<byte[]?>("{}"u8.ToArray());
        });

        string response = await ExchangeAsync(server.Port, Post(path, Initialize, headers));

        Assert.Equal(401, Status(response));
        Assert.Contains("WWW-Authenticate: Bearer", response, StringComparison.Ordinal);
        Assert.Equal(0, asked);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/other")]
    [InlineData("/mcp/" + Secret + "/more")]
    public async Task OtherPaths_AreNotFound(string path)
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, _) = await AskAsync(server.Port, Post(path, Initialize));

        Assert.Equal(404, status);
    }

    [Fact]
    public async Task Get_IsNotOffered()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        string response = await ExchangeAsync(server.Port, $"GET /mcp/{Secret} HTTP/1.1\r\nHost: x\r\nAccept: text/event-stream\r\n\r\n");

        Assert.Equal(405, Status(response));
        Assert.Contains("Allow: POST", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABodyThatIsNotJson_IsABadRequestWithAParseError()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, "not json"));

        Assert.Equal(400, status);
        using JsonDocument reply = JsonDocument.Parse(body);
        Assert.Equal(-32700, reply.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task ANotification_IsAcceptedWithNoBody()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        Assert.Equal(202, status);
        Assert.Empty(body);
    }

    [Fact]
    public async Task ABatch_IsAnsweredInOneArray()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, """[{"jsonrpc":"2.0","id":1,"method":"ping"},{"jsonrpc":"2.0","method":"notifications/initialized"},{"jsonrpc":"2.0","id":2,"method":"ping"}]"""));

        Assert.Equal(200, status);
        using JsonDocument reply = JsonDocument.Parse(body);
        Assert.Equal(new[] { 1, 2 }, reply.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task ABodyOverTheLimit_IsRefusedUnread()
    {
        int asked = 0;
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret, _ =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<byte[]?>(null);
        });

        (int status, _) = await AskAsync(server.Port, $"POST /mcp/{Secret} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: 2000000\r\n\r\n");

        Assert.Equal(413, status);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task BothLengths_AreRefused()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);

        (int status, _) = await AskAsync(server.Port, $"POST /mcp/{Secret} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");

        Assert.Equal(400, status);
    }

    [Fact]
    public async Task AChunkedBody_IsPutTogether()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);
        string first = Initialize[..20];
        string rest = Initialize[20..];

        (int status, string body) = await AskAsync(
            server.Port,
            $"POST /mcp/{Secret} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            $"{Encoding.UTF8.GetByteCount(first):x}\r\n{first}\r\n{Encoding.UTF8.GetByteCount(rest):x};note=1\r\n{rest}\r\n0\r\n\r\n");

        Assert.Equal(200, status);
        Assert.Contains("\"serverInfo\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneConnection_CarriesOneRequestAfterAnother()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);
        string ping = """{"jsonrpc":"2.0","id":7,"method":"ping"}""";
        string keepAlive = $"POST /mcp/{Secret} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: {ping.Length}\r\n\r\n{ping}";

        string response = await ExchangeAsync(server.Port, keepAlive + Post("/mcp/" + Secret, ping));

        Assert.Equal(2, response.Split("HTTP/1.1 200 OK").Length - 1);
    }

    [Fact]
    public async Task Commands_AreStillOffUntilSwitchedOnInSettings()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);
        string call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"run_command","arguments":{"server":"web","command":"reboot"}}}""";

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, call));

        Assert.Equal(200, status);
        using JsonDocument reply = JsonDocument.Parse(body);
        JsonElement result = reply.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("turned off", result.GetProperty("content")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(DataDirectory, "mcp-commands.log")));
    }

    [Fact]
    public async Task AFailureInTheServer_CostsOneAnswer()
    {
        await using McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret, _ => throw new InvalidOperationException("boom"));

        (int status, string body) = await AskAsync(server.Port, Post("/mcp/" + Secret, Initialize));

        Assert.Equal(200, status);
        using JsonDocument reply = JsonDocument.Parse(body);
        Assert.Equal(-32603, reply.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Stopped_TakesNoMoreConnections()
    {
        McpHttpServer server = McpHttpServer.Start(IPAddress.Loopback, 0, Secret);
        int port = server.Port;
        await server.DisposeAsync();

        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Patience));
    }

    [Fact]
    public void NewSecret_IsLongAndFitsInAnAddress()
    {
        string secret = McpHttpHost.NewSecret();

        Assert.Equal(64, secret.Length);
        Assert.All(secret, c => Assert.True(char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c)));
        Assert.NotEqual(secret, McpHttpHost.NewSecret());
        Assert.Equal($"http://127.0.0.1:47900/mcp/{secret}", McpHttpHost.Address(47900, secret));
    }

    [Theory]
    [InlineData("47900", 47900)]
    [InlineData(" 8080 ", 8080)]
    [InlineData("0", null)]
    [InlineData("65536", null)]
    [InlineData("-1", null)]
    [InlineData("80a", null)]
    [InlineData("", null)]
    public void ParsePort_TakesOnlyAPort(string text, int? port) => Assert.Equal(port, McpHttpHost.ParsePort(text));

    [Fact]
    public void Settings_LeaveItOff()
    {
        var settings = new AppSettings();

        Assert.False(settings.McpHttpEnabled);
        Assert.False(settings.McpHttpAllInterfaces);
        Assert.Equal(47900, settings.McpHttpPort);
    }
}
