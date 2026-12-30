using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Remote;

/// <summary>A terminal whose connection the program holds. Its output is asked for, so a flood waits there and not here.</summary>
internal class RemoteTerminal(RpcChannel channel, TerminalDto opened) : ITerminalTransport
{
    private ReadOnlyMemory<byte> _left;
    private bool _ended;
    private bool _lost;
    private int _closed;

    protected RpcChannel Channel => channel;

    protected int Handle => opened.Handle;

    public bool ConnectionLost => _lost || (channel.Closed.IsCancellationRequested && _closed == 0);

    public string? Description => opened.Description;

    public bool KeepsScreen => opened.KeepsScreen;

    public bool PlainKeyboard => opened.PlainKeyboard;

    public bool Repeats { get; private set; }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (_left.IsEmpty)
        {
            if (_ended) return 0;

            RpcReply reply;
            try
            {
                reply = await channel.CallAsync(Ask.Read, Handle, null, default, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (channel.Closed.IsCancellationRequested)
            {
                _lost = true;
                return 0;
            }

            ReadDto read = reply.Read(RemoteJsonContext.Default.ReadDto);
            (_left, Repeats, _ended) = (reply.Payload, read.Repeats, read.Ended);
            _lost |= read.Lost;
        }

        int count = Math.Min(buffer.Length, _left.Length);
        _left.Span[..count].CopyTo(buffer.Span);
        _left = _left[count..];
        return count;
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        await channel.CallAsync(Ask.Write, Handle, null, data.ToArray(), cancellationToken).ConfigureAwait(false);

    public async ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken) =>
        await channel.CallAsync(Ask.Resize, Handle, RpcReply.Of(new SizeDto { Columns = columns, Rows = rows }, RemoteJsonContext.Default.SizeDto).Value, default, cancellationToken).ConfigureAwait(false);

    public void SetBinary(bool binary) => _ = channel.NotifyAsync(Ask.Binary, Handle, RpcReply.Of(new AnswerDto { Yes = binary }, RemoteJsonContext.Default.AnswerDto).Value);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        await channel.NotifyAsync(Ask.Close, Handle).ConfigureAwait(false);
    }
}

internal sealed class RemoteSshTerminal(RpcChannel channel, TerminalDto opened, RemoteFiles files) : RemoteTerminal(channel, opened), ISshTerminal
{
    private RemoteShellFiles? _shellFiles;

    public IShellFiles Files => _shellFiles ??= new RemoteShellFiles(files, Channel, null, 0, async cancellation =>
        (await Channel.CallAsync(Ask.ShellOver, Handle, null, default, cancellation).ConfigureAwait(false)).Read(RemoteJsonContext.Default.ShellDto).Handle);

    private readonly IReadOnlyList<string> _forwardProblems = opened.ForwardProblems ?? [];

    public IReadOnlyList<string> ForwardProblems => _forwardProblems;

    public async Task<ServerSystem> ReadSystemAsync(CancellationToken cancellation) => (await AskForAsync(Ask.System, null, cancellation).ConfigureAwait(false)).System;

    public async Task<string> ReadCommandNamesAsync(CancellationToken cancellation) => (await AskForAsync(Ask.CommandNames, null, cancellation).ConfigureAwait(false)).Text ?? string.Empty;

    public async Task<string[]> ReadShellHistoryAsync(int lines, CancellationToken cancellation) =>
        (await AskForAsync(Ask.History, new RunDto { Most = lines }, cancellation).ConfigureAwait(false)).Lines ?? [];

    public async Task<ServerStatus?> ReadStatusAsync(CancellationToken cancellation) => (await AskForAsync(Ask.Status, null, cancellation).ConfigureAwait(false)).Status;

    public async Task<CommandResult?> RunCommandAsync(string command, int most, CancellationToken cancellation) =>
        (await AskForAsync(Ask.Command, new RunDto { Command = command, Most = most }, cancellation).ConfigureAwait(false)).Result is { } result ? RemoteConnector.Result(result) : null;

    private async Task<TextDto> AskForAsync(string method, RunDto? request, CancellationToken cancellation)
    {
        System.Text.Json.JsonElement? value = request is null ? null : RpcReply.Of(request, RemoteJsonContext.Default.RunDto).Value;
        RpcReply reply = await Channel.CallAsync(method, Handle, value, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.TextDto);
    }
}
