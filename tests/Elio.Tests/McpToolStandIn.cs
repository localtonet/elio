using System.Text;
using System.Text.Json;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The end of an AI tool that talks to a window of Elio: what it starts as its MCP server, `elio --mcp --window`, running here
/// instead of in a process of its own.
/// </summary>
internal sealed class McpToolStandIn : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly System.IO.Pipelines.Pipe _said = new();
    private readonly System.IO.Pipelines.Pipe _heard = new();
    private readonly StreamReader _answers;

    public McpToolStandIn(string address)
    {
        _answers = new StreamReader(_heard.Reader.AsStream());
        Exit = McpServer.PassOnAsync(address, _said.Reader.AsStream(), _heard.Writer.AsStream());
    }

    /// <summary>A call of one of Elio's tools, as it goes over the line.</summary>
    public static string Call(string tool, object? arguments = null, object? id = null) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id ?? 1, method = "tools/call", @params = new { name = tool, arguments } });

    /// <summary>What a call came to.</summary>
    public static (string Text, bool Failed) Said(JsonElement reply)
    {
        JsonElement result = reply.GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!, result.GetProperty("isError").GetBoolean());
    }

    public Task<int> Exit { get; }

    public async Task SayAsync(string line) => await _said.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));

    public async Task<JsonElement> HearAsync()
    {
        string? line = await _answers.ReadLineAsync().WaitAsync(Patience);
        using JsonDocument document = JsonDocument.Parse(line!);
        return document.RootElement.Clone();
    }

    /// <summary>Calls one of Elio's tools and waits for the answer, with nothing else under way.</summary>
    public async Task<(string Text, bool Failed)> CallAsync(string tool, object? arguments = null)
    {
        await SayAsync(Call(tool, arguments)).ConfigureAwait(false);
        return Said(await HearAsync().ConfigureAwait(false));
    }

    public async ValueTask DisposeAsync()
    {
        await _said.Writer.CompleteAsync();
        await Exit.WaitAsync(Patience);
    }
}
