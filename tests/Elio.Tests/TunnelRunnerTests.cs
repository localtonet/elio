using System.Diagnostics;
using System.Net.Sockets;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// The states of tunnels that run without a terminal, with a stand-in for the connection and pauses that the test
/// ends by hand. Nothing here touches the network.
/// </summary>
public sealed class TunnelRunnerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>A connection that starts and stops forwards as told, and breaks when the test says so.</summary>
    private sealed class FakeConnection : ITunnelConnection
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _lost = new();
        private readonly List<string> _listening = [];
        private readonly List<string> _log = [];

        /// <summary>What starting a forward fails with. Null lets it start.</summary>
        public Func<PortForward, Exception?> FailStart { get; set; } = _ => null;

        /// <summary>Makes a start fail the way it does on a connection that has just gone.</summary>
        public bool BreaksOnStart { get; set; }

        /// <summary>What closing waits for. A test holds this back to look at the time a connection takes to close.</summary>
        public Task Closing { get; set; } = Task.CompletedTask;

        public volatile bool ClosingBegun;

        public CancellationToken Lost => _lost.Token;

        public string? LostReason { get; private set; }

        public bool Disposed { get; private set; }

        public string[] Listening
        {
            get
            {
                lock (_gate) return [.. _listening];
            }
        }

        public string[] Log
        {
            get
            {
                lock (_gate) return [.. _log];
            }
        }

        public Task<TunnelListener> StartAsync(PortForward forward)
        {
            if (BreaksOnStart)
            {
                Break(null);
                return Task.FromException<TunnelListener>(new InvalidOperationException("Client not connected."));
            }

            if (FailStart(forward) is Exception failure) return Task.FromException<TunnelListener>(failure);

            lock (_gate)
            {
                Assert.False(Disposed);
                Assert.DoesNotContain(forward.ToString(), _listening);
                _listening.Add(forward.ToString());
                _log.Add("start " + forward);
            }

            // Port 0 leaves the choice to the system, and what it chose is what has to be shown.
            string? address = forward.Kind == ForwardKind.Remote ? null : forward.BindAddress;
            return Task.FromResult(new TunnelListener(address, forward.BindPort == 0 ? 49152 : forward.BindPort));
        }

        public Task StopAsync(PortForward forward)
        {
            lock (_gate)
            {
                Assert.True(_listening.Remove(forward.ToString()), "Stopped a forward that was not running: " + forward);
                _log.Add("stop " + forward);
            }

            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            ClosingBegun = true;
            await Closing;
            lock (_gate)
            {
                Disposed = true;
                _listening.Clear();
            }
        }

        public void Break(string? reason)
        {
            LostReason = reason;
            _lost.Cancel();
        }
    }

    /// <summary>A runner with a connector that answers as the test tells it, and pauses that wait for the test.</summary>
    private sealed class World
    {
        private readonly Lock _gate = new();
        private readonly List<FakeConnection> _connections = [];
        private readonly List<int> _attempts = [];
        private readonly List<TimeSpan> _pauses = [];
        private TaskCompletionSource? _pause;

        public World() => Runner = new TunnelRunner(ConnectAsync, DelayAsync);

        public TunnelRunner Runner { get; }

        /// <summary>What a login does, by the try it is. Null logs in at once.</summary>
        public Func<int, CancellationToken, Task<ITunnelConnection>>? Login { get; set; }

        /// <summary>Changes a connection before it is handed out.</summary>
        public Action<FakeConnection>? Prepare { get; set; }

        /// <summary>What the login says it is doing, when it says anything.</summary>
        public string? Says { get; set; }

        public FakeConnection[] Connections
        {
            get
            {
                lock (_gate) return [.. _connections];
            }
        }

        /// <summary>The tries the connector was asked for, in order: 0 for one the user asked for.</summary>
        public int[] Attempts
        {
            get
            {
                lock (_gate) return [.. _attempts];
            }
        }

        public double[] PauseSeconds
        {
            get
            {
                lock (_gate) return [.. _pauses.Select(pause => pause.TotalSeconds)];
            }
        }

        public FakeConnection NewConnection()
        {
            var connection = new FakeConnection();
            Prepare?.Invoke(connection);
            lock (_gate) _connections.Add(connection);
            return connection;
        }

        public void EndPause()
        {
            TaskCompletionSource? pause;
            lock (_gate) pause = _pause;
            Assert.NotNull(pause);
            pause.TrySetResult();
        }

        private Task<ITunnelConnection> ConnectAsync(HostEntry server, int attempt, Action<string> report, CancellationToken cancellation)
        {
            lock (_gate) _attempts.Add(attempt);
            if (Says is string text) report(text);
            return Login is null ? Task.FromResult<ITunnelConnection>(NewConnection()) : Login(attempt, cancellation);
        }

        private Task DelayAsync(TimeSpan time, CancellationToken cancellation)
        {
            var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellation.Register(() => pause.TrySetCanceled(cancellation));
            lock (_gate)
            {
                _pauses.Add(time);
                _pause = pause;
            }

            return pause.Task;
        }
    }

    private static readonly PortForward Web = PortForward.TryParse("L 8080:localhost:80")!;
    private static readonly PortForward Database = PortForward.TryParse("L 5433:db.internal:5432")!;
    private static readonly PortForward Proxy = PortForward.TryParse("D 1080")!;

    private static HostEntry Server(string name = "build", bool reconnect = true) =>
        new() { Name = name, Address = name + ".example", User = "elio", AutoReconnect = reconnect, Forwards = [Web, Database, Proxy] };

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Patience, "Waited too long for: " + what);
            await Task.Delay(5);
        }
    }

    private static Task UntilState(World world, HostEntry server, PortForward forward, TunnelState state) =>
        Until(() => world.Runner.StatusOf(server.Id, forward).State == state, $"{forward} to be {state}");

    private static SocketException Unreachable() => new((int)SocketError.HostUnreachable);

    [Fact]
    public async Task Start_LogsInAndListens()
    {
        var world = new World();
        HostEntry server = Server();
        int changes = 0;
        world.Runner.Changed += () => Interlocked.Increment(ref changes);

        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        TunnelStatus status = world.Runner.StatusOf(server.Id, Web);
        Assert.Equal(("127.0.0.1", 8080), (status.Address, status.Port));
        Assert.Equal([0], world.Attempts);
        Assert.Equal(["L 127.0.0.1:8080:localhost:80"], Assert.Single(world.Connections).Listening);
        Assert.Equal(1, world.Runner.OpenConnections);
        Assert.True(changes > 0);

        // The forwards that were not asked for stay as they were.
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Database).State);
    }

    [Fact]
    public async Task Start_WithPortZero_SaysThePortThatWasChosen()
    {
        var world = new World();
        HostEntry server = Server();
        PortForward any = PortForward.TryParse("L 0:localhost:80")!;

        world.Runner.Start(server, [any]);
        await UntilState(world, server, any, TunnelState.Listening);

        Assert.Equal(49152, world.Runner.StatusOf(server.Id, any).Port);
    }

    [Fact]
    public async Task Start_OfARemoteForward_HasNoAddressOnThisComputer()
    {
        var world = new World();
        HostEntry server = Server();
        PortForward back = PortForward.TryParse("R 9000:localhost:3000")!;

        world.Runner.Start(server, [back]);
        await UntilState(world, server, back, TunnelState.Listening);

        TunnelStatus status = world.Runner.StatusOf(server.Id, back);
        Assert.Null(status.Address);
        Assert.Equal(9000, status.Port);
    }

    [Fact]
    public async Task Start_WhileTheLoginLasts_SaysWhatItIsDoing()
    {
        var world = new World { Says = "Connecting to build...", Login = (_, _) => new TaskCompletionSource<ITunnelConnection>().Task };
        HostEntry server = Server();

        world.Runner.Start(server, [Web]);
        await Until(() => world.Runner.StatusOf(server.Id, Web).Progress is not null, "the login to say what it does");

        TunnelStatus status = world.Runner.StatusOf(server.Id, Web);
        Assert.Equal((TunnelState.Starting, "Connecting to build..."), (status.State, status.Progress));

        // Nothing is open yet, as for a terminal that is still logging in.
        Assert.Equal(0, world.Runner.OpenConnections);
        await world.Runner.StopAllAsync().WaitAsync(Patience);
    }

    [Fact]
    public async Task Start_OfAForwardThatRuns_ChangesNothing()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Runner.Start(server, [Web]);
        world.Runner.Start(server, [PortForward.TryParse("L 8080:localhost:80")!]);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        FakeConnection connection = Assert.Single(world.Connections);
        Assert.Single(connection.Log, line => line.StartsWith("start ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_ClosesTheForwardAndTheConnection()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Runner.Stop(server.Id, Web);

        // Said at once, without waiting for the port to close.
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(0, world.Runner.OpenConnections);

        await world.Runner.StopAllAsync().WaitAsync(Patience);
        Assert.True(Assert.Single(world.Connections).Disposed);
        Assert.Empty(world.Runner.Tunnels);
    }

    [Fact]
    public async Task Stop_ThenStart_ListensAgainOnANewConnection()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);
        world.Runner.Stop(server.Id, Web);
        await Until(() => world.Connections[0].Disposed, "the connection to close");

        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        Assert.Equal(2, world.Connections.Length);
        Assert.Equal(["L 127.0.0.1:8080:localhost:80"], world.Connections[1].Listening);
        Assert.Equal([0, 0], world.Attempts);
    }

    [Fact]
    public async Task Start_WhileTheConnectionCloses_IsSetUpAnewAndNotTakenForRunning()
    {
        var world = new World();
        HostEntry server = Server();
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Prepare = connection => connection.Closing = closing.Task;
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Runner.Stop(server.Id, Web);
        await Until(() => world.Connections[0].ClosingBegun, "the connection to begin closing");
        world.Prepare = null;
        world.Runner.Start(server, [Web]);

        // The old connection still holds the port, so nothing listens yet whatever the tunnel did a moment ago.
        Assert.Equal(TunnelState.Starting, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Single(world.Connections);

        closing.SetResult();
        await UntilState(world, server, Web, TunnelState.Listening);
        Assert.Equal(["L 127.0.0.1:8080:localhost:80"], world.Connections[1].Listening);
    }

    [Fact]
    public async Task TwoForwardsOfOneServer_ShareOneConnection()
    {
        var world = new World();
        HostEntry server = Server();

        world.Runner.Start(server, [Web, Proxy]);
        await UntilState(world, server, Proxy, TunnelState.Listening);
        world.Runner.Start(server, [Database]);
        await UntilState(world, server, Database, TunnelState.Listening);

        FakeConnection connection = Assert.Single(world.Connections);
        Assert.Equal(3, connection.Listening.Length);
        Assert.Equal([0], world.Attempts);
        Assert.Equal(1, world.Runner.OpenConnections);
        Assert.Equal(3, world.Runner.Tunnels.Count);
    }

    [Fact]
    public async Task Stop_OfOneForward_LeavesTheOthersAndTheConnection()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Database, TunnelState.Listening);

        world.Runner.Stop(server.Id, Web);
        FakeConnection connection = Assert.Single(world.Connections);
        await Until(() => connection.Listening.Length == 1, "the stopped forward to close");

        Assert.Equal(["L 127.0.0.1:5433:db.internal:5432"], connection.Listening);
        Assert.False(connection.Disposed);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(TunnelState.Listening, world.Runner.StatusOf(server.Id, Database).State);
        Assert.Equal(1, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task Stop_OfAServer_StopsAllItsForwards()
    {
        var world = new World();
        HostEntry server = Server();
        HostEntry other = Server("staging");

        // One after the other, so that the test knows which connection is whose.
        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Database, TunnelState.Listening);
        world.Runner.Start(other, [Proxy]);
        await UntilState(world, other, Proxy, TunnelState.Listening);
        Assert.Equal(2, world.Runner.OpenConnections);

        world.Runner.Stop(server.Id);
        await Until(() => world.Connections[0].Disposed, "the connection to close");

        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Database).State);
        Assert.Equal(TunnelState.Listening, world.Runner.StatusOf(other.Id, Proxy).State);
        Assert.False(world.Connections[1].Disposed);
        Assert.Equal(1, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task StopAll_StopsEveryTunnelAndWaitsForTheConnections()
    {
        var world = new World();
        HostEntry server = Server();
        HostEntry other = Server("staging");
        world.Runner.Start(server, [Web]);
        world.Runner.Start(other, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);
        await UntilState(world, other, Web, TunnelState.Listening);

        await world.Runner.StopAllAsync().WaitAsync(Patience);

        Assert.All(world.Connections, connection => Assert.True(connection.Disposed));
        Assert.Equal(0, world.Runner.OpenConnections);
        Assert.Empty(world.Runner.Tunnels);
    }

    [Fact]
    public async Task LoginRefused_FailsAndSaysWhy_AndIsNotTriedAgain()
    {
        var world = new World();
        HostEntry server = Server();
        var endpoint = new SshEndpoint(server.Address, 22, server.User);
        world.Login = (_, _) => Task.FromException<ITunnelConnection>(new LoginRefusedException(endpoint, "The sign-in was not accepted."));

        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Web, TunnelState.Failed);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        Assert.Equal("The sign-in was not accepted.", world.Runner.StatusOf(server.Id, Web).Reason);
        Assert.Equal(TunnelState.Failed, world.Runner.StatusOf(server.Id, Database).State);
        Assert.Equal([0], world.Attempts);
        Assert.Empty(world.PauseSeconds);
        Assert.Equal(0, world.Runner.OpenConnections);

        // A failure stays in the list, so that it can go on saying why.
        Assert.Equal(2, world.Runner.Tunnels.Count);
    }

    [Fact]
    public async Task FirstConnection_ThatCannotBeMade_FailsWithoutTryingAgain()
    {
        var world = new World { Login = (_, _) => Task.FromException<ITunnelConnection>(Unreachable()) };
        HostEntry server = Server();

        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Failed);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        Assert.Equal(ErrorText.Of(Unreachable()), world.Runner.StatusOf(server.Id, Web).Reason);
        Assert.Equal([0], world.Attempts);
        Assert.Empty(world.PauseSeconds);
    }

    [Fact]
    public async Task FailedTunnel_CanBeStartedAgain()
    {
        var world = new World { Login = (_, _) => Task.FromException<ITunnelConnection>(Unreachable()) };
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Failed);

        world.Login = null;
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        Assert.Null(world.Runner.StatusOf(server.Id, Web).Reason);
        Assert.Equal([0, 0], world.Attempts);
    }

    [Fact]
    public async Task PortThatIsTaken_FailsThatForwardAndLeavesTheOthers()
    {
        var taken = new SocketException((int)SocketError.AddressAlreadyInUse);
        var world = new World { Prepare = connection => connection.FailStart = forward => forward.BindPort == 8080 ? taken : null };
        HostEntry server = Server();

        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Web, TunnelState.Failed);
        await UntilState(world, server, Database, TunnelState.Listening);

        Assert.Equal(ErrorText.Of(taken), world.Runner.StatusOf(server.Id, Web).Reason);
        FakeConnection connection = Assert.Single(world.Connections);
        Assert.False(connection.Disposed);
        Assert.Equal(["L 127.0.0.1:5433:db.internal:5432"], connection.Listening);
        Assert.Equal(1, world.Runner.OpenConnections);
    }

    [Fact]
    public void WithNoTerminalConnected_NoPortIsTakenForATerminals()
    {
        // What a tunnel asks when it finds its port taken. With a terminal that has the port, it is the opt-in test
        // against a real server that looks.
        Assert.False(SshPortForwards.ATerminalListensOn(Web));
        Assert.False(SshPortForwards.ATerminalListensOn(PortForward.TryParse("D 0")!));
        Assert.False(SshPortForwards.ATerminalListensOn(PortForward.TryParse("R 9000:localhost:3000")!));
        Assert.False(SshPortForwards.ATerminalListensOn(new PortForward { Kind = ForwardKind.Local, BindAddress = null!, BindPort = 8080 }));
    }

    [Fact]
    public async Task WhenNoForwardStarts_TheConnectionIsClosed()
    {
        var world = new World { Prepare = connection => connection.FailStart = _ => new SocketException((int)SocketError.AddressAlreadyInUse) };
        HostEntry server = Server();

        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Database, TunnelState.Failed);
        await Until(() => world.Connections[0].Disposed, "the connection to close");

        Assert.Equal(TunnelState.Failed, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(0, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task ConnectionLost_IsSaid_AndTriedAgainWithAGrowingPause()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        // From now on no login gets through, until the test lets one.
        world.Login = (_, _) => Task.FromException<ITunnelConnection>(Unreachable());
        world.Connections[0].Break("The other side closed the connection.");
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");

        TunnelStatus status = world.Runner.StatusOf(server.Id, Web);
        Assert.Equal((TunnelState.Waiting, 1, 1, "The other side closed the connection."), (status.State, status.RetrySeconds, status.Attempt, status.Reason));

        // A tunnel that waits for its connection still counts: it comes back by itself.
        Assert.Equal(1, world.Runner.OpenConnections);
        Assert.True(world.Connections[0].Disposed);

        for (int pauses = 2; pauses <= 8; pauses++)
        {
            world.EndPause();
            await Until(() => world.PauseSeconds.Length == pauses, $"pause {pauses}");
        }

        Assert.Equal([1, 2, 4, 8, 16, 30, 30, 30], world.PauseSeconds);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], world.Attempts);

        status = world.Runner.StatusOf(server.Id, Web);
        Assert.Equal((TunnelState.Waiting, 30, 8, ErrorText.Of(Unreachable())), (status.State, status.RetrySeconds, status.Attempt, status.Reason));

        world.Login = null;
        world.EndPause();
        await UntilState(world, server, Web, TunnelState.Listening);

        Assert.Equal(2, world.Connections.Length);
        Assert.Equal(["L 127.0.0.1:8080:localhost:80"], world.Connections[1].Listening);
        Assert.Equal(8, world.Attempts[^1]);
        Assert.Equal(1, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task ConnectionLost_AfterItCameBack_StartsCountingAgain()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");
        world.EndPause();
        await Until(() => world.Connections.Length == 2 && world.Connections[1].Listening.Length == 1, "the connection to come back");

        world.Connections[1].Break(null);
        await Until(() => world.PauseSeconds.Length == 2, "the pause after the second loss");

        Assert.Equal([1, 1], world.PauseSeconds);
        Assert.Equal(1, world.Runner.StatusOf(server.Id, Web).Attempt);
    }

    [Fact]
    public async Task ConnectionLost_WithReconnectOff_Fails()
    {
        var world = new World();
        HostEntry server = Server(reconnect: false);
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Connections[0].Break("The other side closed the connection.");
        await UntilState(world, server, Web, TunnelState.Failed);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        Assert.Equal("The other side closed the connection.", world.Runner.StatusOf(server.Id, Web).Reason);
        Assert.Equal([0], world.Attempts);
        Assert.Empty(world.PauseSeconds);
        Assert.True(world.Connections[0].Disposed);
        Assert.Equal(0, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task ConnectionLost_WithNothingSaid_SaysThatItClosed()
    {
        var world = new World();
        HostEntry server = Server(reconnect: false);
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Connections[0].Break(null);
        await UntilState(world, server, Web, TunnelState.Failed);

        Assert.Equal(L.T("Connection closed."), world.Runner.StatusOf(server.Id, Web).Reason);
    }

    [Fact]
    public async Task Stop_DuringThePause_EndsTheTries()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);
        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");

        world.Runner.Stop(server.Id, Web);

        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(0, world.Runner.OpenConnections);

        // The loop ends without the pause being waited out, and without another login.
        await world.Runner.StopAllAsync().WaitAsync(Patience);
        Assert.Equal([0], world.Attempts);
        Assert.Single(world.Connections);
        Assert.Empty(world.Runner.Tunnels);
    }

    [Fact]
    public async Task Stop_DuringALoginThatTriesAgain_GivesItUp_AndClosesWhatStillComes()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        var late = new TaskCompletionSource<ITunnelConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken given = default;
        world.Login = (_, cancellation) =>
        {
            given = cancellation;
            return late.Task;
        };
        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");
        world.EndPause();
        await Until(() => world.Attempts.Length == 2, "the login that tries again");
        Assert.Equal(TunnelState.Starting, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal(1, world.Runner.OpenConnections);

        world.Runner.Stop(server.Id, Web);
        await world.Runner.StopAllAsync().WaitAsync(Patience);
        await Until(() => given.IsCancellationRequested, "the login to be told to stop");
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);

        // A login that gets through all the same is not left open.
        FakeConnection straggler = world.NewConnection();
        late.SetResult(straggler);
        await Until(() => straggler.Disposed, "the late connection to be closed");
        Assert.Empty(straggler.Log);
        Assert.Equal([0, 1], world.Attempts);
    }

    [Fact]
    public async Task Stop_DuringTheFirstLogin_GivesItUp()
    {
        var world = new World();
        HostEntry server = Server();
        CancellationToken given = default;
        world.Login = (_, cancellation) =>
        {
            given = cancellation;
            return new TaskCompletionSource<ITunnelConnection>().Task;
        };

        world.Runner.Start(server, [Web]);
        await Until(() => world.Attempts.Length == 1, "the login");
        world.Runner.Stop(server.Id, Web);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        await Until(() => given.IsCancellationRequested, "the login to be told to stop");
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Empty(world.Runner.Tunnels);
    }

    [Fact]
    public async Task LoginRefused_WhileTryingAgain_StopsTrying()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Login = (_, _) => Task.FromException<ITunnelConnection>(new OperationCanceledException(L.T("Login cancelled.")));
        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");
        world.EndPause();
        await UntilState(world, server, Web, TunnelState.Failed);
        await world.Runner.StopAllAsync().WaitAsync(Patience);

        Assert.Equal(L.T("Login cancelled."), world.Runner.StatusOf(server.Id, Web).Reason);
        Assert.Equal([0, 1], world.Attempts);
        Assert.Equal([1], world.PauseSeconds);
        Assert.Equal(0, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task NoAnswerInTime_WhileTryingAgain_IsNotTakenForTheUserGivingUp()
    {
        // How HttpClient says that a request timed out: as a cancellation, like a question that was turned down.
        var timedOut = new TaskCanceledException("The request was canceled.", new TimeoutException());
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Login = (_, _) => Task.FromException<ITunnelConnection>(timedOut);
        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");
        world.EndPause();
        await Until(() => world.PauseSeconds.Length == 2, "the second pause");

        TunnelStatus status = world.Runner.StatusOf(server.Id, Web);
        Assert.Equal((TunnelState.Waiting, 2, ErrorText.Of(timedOut)), (status.State, status.Attempt, status.Reason));

        world.Login = null;
        world.EndPause();
        await UntilState(world, server, Web, TunnelState.Listening);
    }

    [Fact]
    public async Task StoppedForward_StaysStoppedWhenTheConnectionComesBack()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web, Database]);
        await UntilState(world, server, Database, TunnelState.Listening);
        world.Runner.Stop(server.Id, Web);
        await Until(() => world.Connections[0].Listening.Length == 1, "the stopped forward to close");

        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
        world.EndPause();
        await UntilState(world, server, Database, TunnelState.Listening);

        Assert.Equal(["L 127.0.0.1:5433:db.internal:5432"], world.Connections[1].Listening);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
    }

    [Fact]
    public async Task Start_DuringThePause_TriesAtOnce()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);
        world.Connections[0].Break(null);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");

        // The pause is never ended by the test: pressing Start is what ends it.
        world.Runner.Start(server, [Database]);
        await UntilState(world, server, Database, TunnelState.Listening);

        Assert.Equal(TunnelState.Listening, world.Runner.StatusOf(server.Id, Web).State);
        Assert.Equal([0, 1], world.Attempts);
        Assert.Equal(2, world.Connections[1].Listening.Length);
    }

    [Fact]
    public async Task ForwardThatCannotStartBecauseTheConnectionWent_IsALossAndNotItsOwnFailure()
    {
        var world = new World { Prepare = connection => connection.BreaksOnStart = true };
        HostEntry server = Server();

        world.Runner.Start(server, [Web]);
        await Until(() => world.PauseSeconds.Length == 1, "the first pause");

        Assert.Equal(TunnelState.Waiting, world.Runner.StatusOf(server.Id, Web).State);

        world.Prepare = null;
        world.EndPause();
        await UntilState(world, server, Web, TunnelState.Listening);
    }

    [Fact]
    public async Task OpenConnections_CountsServersAndNotForwards()
    {
        var world = new World();
        HostEntry first = Server();
        HostEntry second = Server("staging");
        HostEntry third = Server("lab", reconnect: false);
        Assert.Equal(0, world.Runner.OpenConnections);

        world.Runner.Start(first, [Web, Database, Proxy]);
        await UntilState(world, first, Proxy, TunnelState.Listening);
        Assert.Equal(1, world.Runner.OpenConnections);

        // Again one after the other.
        world.Runner.Start(second, [Web]);
        await UntilState(world, second, Web, TunnelState.Listening);
        world.Runner.Start(third, [Web]);
        await UntilState(world, third, Web, TunnelState.Listening);
        Assert.Equal(3, world.Runner.OpenConnections);

        // One that failed holds nothing open any more.
        world.Connections[2].Break(null);
        await UntilState(world, third, Web, TunnelState.Failed);
        Assert.Equal(2, world.Runner.OpenConnections);

        world.Runner.Stop(first.Id, Web);
        Assert.Equal(2, world.Runner.OpenConnections);
        world.Runner.Stop(first.Id);
        Assert.Equal(1, world.Runner.OpenConnections);
    }

    [Fact]
    public async Task Server_StaysAsItWasStarted_UntilNothingOfItRuns()
    {
        var world = new World();
        HostEntry server = Server();
        var edited = new HostEntry { Id = server.Id, Name = "renamed", Address = "elsewhere.example", User = "elio", Forwards = [Web, Database] };
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        world.Runner.Start(edited, [Database]);
        await UntilState(world, server, Database, TunnelState.Listening);
        Assert.All(world.Runner.Tunnels, tunnel => Assert.Same(server, tunnel.Server));

        await world.Runner.StopAllAsync().WaitAsync(Patience);
        world.Runner.Start(edited, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);
        Assert.Same(edited, Assert.Single(world.Runner.Tunnels).Server);
    }

    [Fact]
    public async Task Forward_IsKnownByWhatItSays_NotByItsObject()
    {
        var world = new World();
        HostEntry server = Server();
        world.Runner.Start(server, [Web]);
        await UntilState(world, server, Web, TunnelState.Listening);

        // The library hands out new objects after every edit and sync.
        PortForward same = PortForward.TryParse("L 8080:localhost:80")!;
        Assert.Equal(TunnelState.Listening, world.Runner.StatusOf(server.Id, same).State);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, PortForward.TryParse("L 8081:localhost:80")!).State);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(Guid.NewGuid(), same).State);

        world.Runner.Stop(server.Id, same);
        Assert.Equal(TunnelState.Stopped, world.Runner.StatusOf(server.Id, Web).State);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(7, 30)]
    [InlineData(500, 30)]
    public void RetrySeconds_DoubleUpToTheLimit(int attempt, int seconds) => Assert.Equal(seconds, TunnelRunner.RetrySeconds(attempt));

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("0.0.0.0", "0.0.0.0")]
    [InlineData("", "0.0.0.0")]
    [InlineData("*", "0.0.0.0")]
    [InlineData("0", "0.0.0.0")]
    [InlineData("127.1", "127.0.0.1")]
    [InlineData("::", "::")]
    [InlineData("::1", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    public void ListenAddress_OfAnAddress_IsThatAddress(string written, string address) =>
        Assert.Equal(address, SshPortForwards.ListenAddress(written)?.ToString());

    [Theory]
    [InlineData("localhost")]
    [InlineData("gateway.lan")]
    [InlineData(" 127.0.0.1")]
    [InlineData(null)]
    public void ListenAddress_OfAName_IsLeftToTheLookup(string? written) => Assert.Null(SshPortForwards.ListenAddress(written));
}
