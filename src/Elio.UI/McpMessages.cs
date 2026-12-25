using System.Text.Json;

namespace Elio.UI;

/// <summary>
/// Answers the body of one request of the protocol's HTTP transport, whichever way it came: to the port Elio listens on
/// (<see cref="McpHttpServer"/>) or through a server that passes it on (<see cref="McpRelayClient"/>).
/// </summary>
internal static class McpMessages
{
    /// <returns>The HTTP status, and the JSON that goes with it. Null for a message that gets no answer.</returns>
    public static async Task<(int Status, byte[]? Body)> AnswerAsync(string text, Func<string, Task<byte[]?>> handle)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            // The server's own answer to a message that is not JSON, sent with the status that says the request was bad.
            return (400, await OneAsync(text, handle).ConfigureAwait(false));
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    byte[]? reply = await OneAsync(root.GetRawText(), handle).ConfigureAwait(false);
                    return (reply is null ? 202 : 200, reply);
                }

                // A batch, which earlier versions of the protocol allowed: each message is answered, in one array.
                case JsonValueKind.Array when root.GetArrayLength() > 0:
                {
                    var replies = new List<byte[]>();
                    foreach (JsonElement message in root.EnumerateArray())
                    {
                        if (await OneAsync(message.GetRawText(), handle).ConfigureAwait(false) is byte[] reply) replies.Add(reply);
                    }

                    if (replies.Count == 0) return (202, null);

                    using var all = new MemoryStream();
                    all.WriteByte((byte)'[');
                    for (int i = 0; i < replies.Count; i++)
                    {
                        if (i > 0) all.WriteByte((byte)',');
                        all.Write(replies[i]);
                    }

                    all.WriteByte((byte)']');
                    return (200, all.ToArray());
                }

                default:
                    return (400, await OneAsync(text, handle).ConfigureAwait(false));
            }
        }
    }

    // A failure inside the server must cost one answer, never the connection's task, which nobody would see fail.
    private static async Task<byte[]?> OneAsync(string message, Func<string, Task<byte[]?>> handle)
    {
        try
        {
            return await handle(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failure("Elio could not answer: " + ex.Message);
        }
    }

    /// <summary>An answer that says something went wrong inside Elio.</summary>
    /// <param name="id">The number the message goes by, as it was written there. Null where that is not known.</param>
    public static byte[] Failure(string message, string? id = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            writer.WriteRawValue(id ?? "null");
            writer.WriteStartObject("error");
            writer.WriteNumber("code", -32603);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }
}
