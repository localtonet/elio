using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace Elio.Tests;

// What still goes out on a channel while it is being closed. Each command and each terminal has a channel of its own on a
// connection they share, and OpenSSH ends that whole connection when it is asked for something on a channel it no longer
// has. The pretend server here is as strict.
public sealed partial class SshLoginQuestionsTests
{
    private const byte ChannelEof = 96;

    // The longest that a thread is held up. Where the order is kept, what it is held for only comes once it goes on.
    private static readonly TimeSpan HeldUp = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A server that lets anybody in and starts whatever it is asked for, on one connection. Nothing runs there: what was
    /// started is over when the test says so.
    /// </summary>
    private sealed class ChannelServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly SemaphoreSlim _refused = new(0);
        private volatile Wire? _wire;
        private volatile Channel? _last;

        /// <summary>A channel the server has. It is gone once both sides have closed it.</summary>
        private sealed class Channel(uint number)
        {
            /// <summary>The server has closed it.</summary>
            public volatile bool Over;

            /// <summary>The one number is used in both directions here.</summary>
            public uint Number => number;

            /// <summary>Done once the client has closed it.</summary>
            public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public ChannelServer()
        {
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        /// <summary>Logs in through the SSH library alone.</summary>
        public async Task<SshClient> ConnectAsync(ILoggerFactory log)
        {
            var client = new SshClient(new ConnectionInfo("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, "alice", new NoneAuthenticationMethod("alice"))
            {
                Timeout = Patience,
                LoggerFactory = log,
            });
            await Task.Run(client.Connect).WaitAsync(Patience);
            return client;
        }

        /// <summary>What was started last ends by itself, and the server closes its channel. Waits for the client to close it too, but no longer than this.</summary>
        public async Task EndAsync(TimeSpan patience)
        {
            Channel channel = _last!;
            channel.Over = true;
            await _wire!.SendAsync(new Writer().Byte(ChannelEof).UInt32(channel.Number));
            await _wire.SendAsync(new Writer().Byte(ChannelRequest).UInt32(channel.Number).Text("exit-status").Flag(false).UInt32(3));
            await _wire.SendAsync(new Writer().Byte(ChannelClose).UInt32(channel.Number));
            await Task.WhenAny(channel.Closed.Task, Task.Delay(patience));
        }

        /// <summary>Asks for something that no client knows, and so has to be refused. The result is whether it was by then.</summary>
        public async Task<bool> AskAsync(TimeSpan patience)
        {
            await _wire!.SendAsync(new Writer().Byte(ChannelRequest).UInt32(_last!.Number).Text("something@elio.test").Flag(true));
            return await _refused.WaitAsync(patience);
        }

        private async Task ServeAsync()
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                await using NetworkStream stream = client.GetStream();
                using var wire = new Wire(stream);
                _wire = wire;
                if (!await wire.ExchangeKeysAsync()) return;

                var channels = new Dictionary<uint, Channel>();
                while (await wire.ReceiveAsync() is byte[] message)
                {
                    var read = new Reader(message);
                    switch (read.Byte())
                    {
                        case ServiceRequest:
                            await wire.SendAsync(new Writer().Byte(ServiceAccept).Text(read.Text()));
                            break;

                        case LoginRequest:
                            await wire.SendAsync(new Writer().Byte(LoginSuccess));
                            break;

                        case ChannelOpen:
                            _ = read.Text();
                            uint opened = read.UInt32();
                            _last = channels[opened] = new Channel(opened);
                            await wire.SendAsync(new Writer().Byte(ChannelOpened).UInt32(opened).UInt32(opened).UInt32(1 << 21).UInt32(1 << 15));
                            break;

                        case ChannelRequest:
                            uint asked = read.UInt32();
                            if (!channels.ContainsKey(asked))
                            {
                                // What OpenSSH does, and in its words.
                                await wire.SendAsync(new Writer().Byte(Disconnect).UInt32(2).Text($"server_input_channel_req: unknown channel {asked}").Text(string.Empty));
                                return;
                            }

                            _ = read.Text();
                            if (read.Byte() != 0) await wire.SendAsync(new Writer().Byte(ChannelSuccess).UInt32(asked));
                            break;

                        case ChannelFailure:
                            _refused.Release();
                            break;

                        case ChannelClose:
                            if (!channels.Remove(read.UInt32(), out Channel? closed)) return;
                            if (!closed.Over) await wire.SendAsync(new Writer().Byte(ChannelClose).UInt32(closed.Number));
                            closed.Closed.SetResult();
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// Does something in the middle of sending a message. The library looks at whether it may send it, writes down that it
    /// does, and then sends it. So where it writes that down is a place where another thread can come in between.
    /// </summary>
    private sealed class MiddleOfSending : ILoggerFactory, ILogger
    {
        private string _message = string.Empty;
        private Action? _then;

        /// <summary>Does it for the next message of this kind, and only for that one.</summary>
        public void Of(string message, Action then)
        {
            _message = message;
            Volatile.Write(ref _then, then);
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Volatile.Read(ref _then) is null || !formatter(state, exception).Contains($"Sending message {_message}(", StringComparison.Ordinal)) return;
            Interlocked.Exchange(ref _then, null)?.Invoke();
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    // Sends a request on the channel that was opened last. Once the library has seen that the channel is open, and before
    // the request goes out, what runs there ends, and the thread that receives closes the channel.
    private static void AskAsItEnds(ChannelServer server, MiddleOfSending sending, Action ask)
    {
        bool reached = false;
        sending.Of("SSH_MSG_CHANNEL_REQUEST", () =>
        {
            reached = true;
            server.EndAsync(HeldUp).GetAwaiter().GetResult();
        });
        ask();
        Assert.True(reached);
    }

    // Something else that runs over the same connection.
    private static async Task RunAnotherAsync(SshClient client, ChannelServer server)
    {
        using SshCommand command = client.CreateCommand("another command");
        Task done = command.ExecuteAsync();
        await server.EndAsync(Patience);
        await done.WaitAsync(Patience);
        Assert.Equal(3, command.ExitStatus);
    }

    [Fact]
    public async Task ACommandCancelledAsItEnds_DoesNotEndTheConnection()
    {
        using var server = new ChannelServer();
        using var sending = new MiddleOfSending();
        using SshClient client = await server.ConnectAsync(sending);
        using SshCommand command = client.CreateCommand("a command");
        Task done = command.ExecuteAsync();

        AskAsItEnds(server, sending, () => command.CancelAsync());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => done.WaitAsync(Patience));
        await RunAnotherAsync(client, server);
    }

    [Fact]
    public async Task ATerminalResizedAsItsShellEnds_DoesNotEndTheConnection()
    {
        using var server = new ChannelServer();
        using var sending = new MiddleOfSending();
        using SshClient client = await server.ConnectAsync(sending);
        using ShellStream shell = client.CreateShellStream("xterm", 80, 24, 0, 0, 1024);

        AskAsItEnds(server, sending, () => shell.ChangeWindowSize(100, 30, 0, 0));

        await RunAnotherAsync(client, server);
    }

    [Fact]
    public async Task WhatTheServerAsksWhileAChannelIsClosed_IsRefusedWithoutWaitingForThat()
    {
        // Whoever closes a channel keeps others from sending on it until the server has closed it too. It is the thread that
        // receives that hears of that, so if it waited there to send its answer, each of the two would wait for the other.
        using var server = new ChannelServer();
        using var sending = new MiddleOfSending();
        using SshClient client = await server.ConnectAsync(sending);
        SshCommand command = client.CreateCommand("a command");
        Task done = command.ExecuteAsync();

        bool refused = false;
        sending.Of("SSH_MSG_CHANNEL_CLOSE", () => refused = server.AskAsync(Patience).GetAwaiter().GetResult());
        command.Dispose();

        Assert.True(refused);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => done.WaitAsync(Patience));
        await RunAnotherAsync(client, server);
    }
}
