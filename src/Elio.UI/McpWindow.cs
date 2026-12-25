using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>Who sent a message to <see cref="McpServer"/>, which decides what is let through and whether anyone is asked.</summary>
/// <param name="Elsewhere">The tool connected from elsewhere, over HTTP or through a server that passes messages on.</param>
/// <param name="Window">The window the tool runs in. Null for a tool with no window of Elio's around it.</param>
internal sealed record McpCaller(bool Elsewhere = false, IMcpWindow? Window = null);

/// <summary>What an AI tool in the window can want to do.</summary>
internal enum McpStep
{
    RunCommand,
    ReadFile,
    ListFolder,
    SendFile,
    SaveFile,
    ReadTerminal,
}

/// <summary>One thing an AI tool wants to do, for the user to decide on.</summary>
/// <param name="Server">The server it is about, or what the terminal to be read is connected to.</param>
/// <param name="Text">What it comes to, exactly as it will be done: the command line, or the paths. Empty for a terminal.</param>
internal sealed record McpRequest(McpStep Step, HostEntry Server, string Text)
{
    /// <summary>Whether a file that is already at the destination is replaced.</summary>
    public bool Replaces { get; init; }

    /// <summary>How many lines of a terminal are to be read.</summary>
    public int Lines { get; init; }
}

/// <summary>A terminal that is open in the window.</summary>
/// <param name="Host">What it is connected to.</param>
/// <param name="InFront">Whether it is the one the user is looking at.</param>
/// <param name="Read">Gives its last lines, with so many characters at most. Can be called from any thread.</param>
internal sealed record McpTerminal(HostEntry Host, bool InFront, Func<int, int, string> Read);

/// <summary>
/// The window an AI tool runs in, as far as the tool's calls need it: it asks the user, and reaches the servers the way its
/// terminals do. All of it can be called from any thread.
/// </summary>
internal interface IMcpWindow
{
    Task<IReadOnlyList<McpTerminal>> TerminalsAsync();

    /// <summary>Asks the user whether the tool may do this, unless they have already allowed everything of the kind.</summary>
    /// <exception cref="OperationCanceledException">The tool took it back before there was an answer.</exception>
    Task<bool> AskAsync(McpRequest request, CancellationToken cancellation);

    /// <summary>Runs a command on a server, and asks the user for whatever is missing to log in to it.</summary>
    /// <exception cref="OperationCanceledException">It was stopped, or the user gave up on the login.</exception>
    Task<CommandResult> RunAsync(HostEntry server, string command, CancellationToken cancellation);

    /// <summary>Moves a file between this computer and a server, and asks the user for whatever is missing to log in to it.</summary>
    /// <exception cref="OperationCanceledException">It was stopped, or the user gave up on the login.</exception>
    Task<FileTransferResult> MoveAsync(HostEntry server, bool upload, string localPath, string remotePath, bool overwrite, CancellationToken cancellation);
}

/// <summary>
/// Answers the AI tool that runs in a window. The tool starts `elio --mcp --window` with the address of this one, and that
/// copy passes on what the tool says (<see cref="McpServer.PassOnAsync"/>). Only programs of the same user get through.
/// </summary>
internal sealed class McpWindowServer : IDisposable
{
    private readonly McpCaller _caller;
    private readonly OwnerPipeListener _listener;
    private readonly CancellationTokenSource _stop = new();

    /// <exception cref="IOException">It is not possible to listen on this computer.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    /// <exception cref="SocketException">The same.</exception>
    public McpWindowServer(IMcpWindow window)
    {
        _caller = new McpCaller(Window: window);
        _listener = new OwnerPipeListener(OwnerPipe.AddressFor("elio-ai-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))));
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>What goes with <see cref="McpServer.WindowArgument"/>.</summary>
    public string Address => _listener.Address;

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Stream stream;
            try
            {
                stream = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or UnauthorizedAccessException or OperationCanceledException)
            {
                // One connection that went wrong while arriving, unless this is the end.
                if (_stop.IsCancellationRequested) return;
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            // A tool may connect more than once: for a second agent it starts, or to try again.
            _ = Task.Run(() => ServeAsync(stream));
        }
    }

    private async Task ServeAsync(Stream stream)
    {
        // Whatever the tool had under way ends with it, and so does a question the user was being asked for it.
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var calls = new ConcurrentDictionary<string, CancellationTokenSource>();
        using var writing = new SemaphoreSlim(1, 1);

        async Task AnswerAsync(string line, string? id)
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(gone.Token);
            if (id is not null) calls[id] = call;
            try
            {
                byte[]? reply;
                try
                {
                    reply = await McpServer.HandleAsync(line, _caller, call.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                {
                    // Without an answer the tool would wait for this one for good.
                    reply = McpMessages.Failure("Elio could not answer: " + ex.Message, id);
                }

                if (reply is null) return;

                await writing.WaitAsync(gone.Token).ConfigureAwait(false);
                try
                {
                    await stream.WriteAsync((byte[])[.. reply, (byte)'\n'], gone.Token).ConfigureAwait(false);
                    await stream.FlushAsync(gone.Token).ConfigureAwait(false);
                }
                finally
                {
                    writing.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Nobody is left to answer.
            }
            finally
            {
                if (id is not null) calls.TryRemove(id, out _);
            }
        }

        var answering = new List<Task>();
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is string line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                (string? id, string? takenBack) = About(line);
                if (takenBack is not null)
                {
                    try
                    {
                        if (calls.TryGetValue(takenBack, out CancellationTokenSource? call)) await call.CancelAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // It was answered this very moment.
                    }

                    continue;
                }

                // Side by side: the tool may ask for several things at once, and one of them can wait for the user.
                answering.RemoveAll(t => t.IsCompleted);
                answering.Add(Task.Run(() => AnswerAsync(line, id)));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The tool is gone.
        }

        await gone.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(answering).ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The number a message goes by, and the number of the earlier one it takes back, if that is what it does.</summary>
    private static (string? Id, string? TakenBack) About(string line)
    {
        try
        {
            using JsonDocument message = JsonDocument.Parse(line);
            JsonElement root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            string? id = root.TryGetProperty("id", out JsonElement given) ? given.GetRawText() : null;
            bool takesBack = root.TryGetProperty("method", out JsonElement method) && method.ValueKind == JsonValueKind.String && method.GetString() == "notifications/cancelled";
            return takesBack && root.TryGetProperty("params", out JsonElement about) && about.ValueKind == JsonValueKind.Object && about.TryGetProperty("requestId", out JsonElement which)
                ? (id, which.GetRawText())
                : (id, null);
        }
        catch (JsonException)
        {
            // Answered as what it is.
            return (null, null);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
    }
}
