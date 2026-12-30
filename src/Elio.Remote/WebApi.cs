using System.Text.Encodings.Web;
using System.Text.Json;

namespace Elio.Remote;

/// <summary>A program's request to the API, already let in by its key.</summary>
/// <param name="Path">What comes after <c>/api/v1</c>, such as <c>/servers</c>.</param>
public sealed record ApiRequest(string Method, string Path, string Query, byte[] Body, bool RunsCommands);

/// <summary>What the API answers: a status and, unless it is empty, JSON.</summary>
public sealed record ApiReply(int Status, byte[] Json)
{
    public static ApiReply Empty { get; } = new(204, []);

    public static ApiReply Of(Action<Utf8JsonWriter> write, int status = 200)
    {
        using var bytes = new MemoryStream();

        // Read by programs and never put into a page, so a "+" or a letter with an accent stays itself.
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            write(writer);
        return new ApiReply(status, bytes.ToArray());
    }

    /// <summary>A refusal: a short code a program can act on, and words for a person.</summary>
    public static ApiReply Error(int status, string code, string message, Action<Utf8JsonWriter>? more = null) => Of(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("error", code);
        writer.WriteString("message", message);
        more?.Invoke(writer);
        writer.WriteEndObject();
    }, status);
}

/// <summary>The program's side of the API.</summary>
public interface IWebApi
{
    Task<ApiReply> HandleAsync(ApiRequest request, CancellationToken cancellation);
}
