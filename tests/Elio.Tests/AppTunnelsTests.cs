using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The app's side of the tunnels, with a stand-in for the connection and for the UI thread: what counts as an open
/// connection, how listeners are told, and which forwards are left for a terminal to set up.
/// </summary>
public sealed class AppTunnelsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly PortForward Web = PortForward.TryParse("L 8080:localhost:80")!;
    private static readonly PortForward Database = PortForward.TryParse("L 5433:db.internal:5432")!;
    private static readonly PortForward Proxy = PortForward.TryParse("D 1080")!;

    /// <summary>A connection on which every forward starts, but for the one the test names.</summary>
    private sealed class Connection(PortForward? taken) : ITunnelConnection
    {
        public CancellationToken Lost => CancellationToken.None;

        public string? LostReason => null;

        public Task<TunnelListener> StartAsync(PortForward forward) =>
            taken is not null && ForwardKey.Of(forward) == ForwardKey.Of(taken)
                ? Task.FromException<TunnelListener>(new SocketException((int)SocketError.AddressAlreadyInUse))
                : Task.FromResult(new TunnelListener(forward.BindAddress, forward.BindPort));

        public Task StopAsync(PortForward forward) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Tunnels whose logins always succeed, and whose news waits in a queue as it would for the UI thread.</summary>
    private sealed class World
    {
        private readonly ConcurrentQueue<Action> _posted = new();

        public World(PortForward? taken = null) =>
            Tunnels = new AppTunnels((_, _, _, _) => Task.FromResult<ITunnelConnection>(new Connection(taken)), _posted.Enqueue);

        public AppTunnels Tunnels { get; }

        public int Waiting => _posted.Count;

        /// <summary>Does the one thing the UI thread has been handed.</summary>
        public void Deliver()
        {
            Assert.True(_posted.TryDequeue(out Action? action));
            action();
        }
    }

    private static HostEntry Server(string name, params PortForward[] forwards) =>
        new() { Name = name, Address = name + ".example", User = "elio", Forwards = [.. forwards] };

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Patience, "Waited too long for: " + what);
            await Task.Delay(5);
        }
    }

    private static Task UntilListening(World world, int count) =>
        Until(() => world.Tunnels.Tunnels.Count(tunnel => tunnel.Status.State == TunnelState.Listening) == count, $"{count} tunnels to listen");

    [Fact]
    public async Task OpenConnections_CountsServers_AndRunningCountsTunnels()
    {
        var world = new World();
        HostEntry build = Server("build", Web, Proxy);
        HostEntry files = Server("files", Database);
        Assert.Equal(0, world.Tunnels.OpenConnections);
        Assert.Equal(0, world.Tunnels.Running);

        world.Tunnels.Start(build, build.Forwards);
        world.Tunnels.Start(files, files.Forwards);
        await UntilListening(world, 3);

        // The two forwards of one server share its connection.
        Assert.Equal(2, world.Tunnels.OpenConnections);
        Assert.Equal(3, world.Tunnels.Running);

        world.Tunnels.Stop(build.Id, Web);
        Assert.Equal(2, world.Tunnels.OpenConnections);
        Assert.Equal(2, world.Tunnels.Running);

        world.Tunnels.Stop(build.Id);
        Assert.Equal(1, world.Tunnels.OpenConnections);
        Assert.Equal(1, world.Tunnels.Running);

        await world.Tunnels.StopAllAsync();
        Assert.Equal(0, world.Tunnels.OpenConnections);
        Assert.Equal(0, world.Tunnels.Running);
        Assert.Empty(world.Tunnels.Tunnels);
    }

    [Fact]
    public async Task ATunnelThatFailed_IsNoOpenConnection_AndStillSaysWhy()
    {
        var world = new World(taken: Web);
        HostEntry build = Server("build", Web);

        world.Tunnels.Start(build, build.Forwards);
        await Until(() => world.Tunnels.Tunnels is [{ Status.State: TunnelState.Failed }], "the tunnel to fail");

        Assert.Equal(0, world.Tunnels.OpenConnections);
        Assert.Equal(0, world.Tunnels.Running);
        Assert.Equal("The port is in use by another program, or access is not allowed.", Assert.Single(world.Tunnels.Tunnels).Status.Reason);
    }

    [Fact]
    public async Task Changed_IsRaisedWhereTheListenersDraw_AndOnceForWhatPiledUp()
    {
        var world = new World();
        HostEntry build = Server("build", Web, Proxy);
        int raised = 0;
        world.Tunnels.Changed += () => raised++;

        world.Tunnels.Start(build, build.Forwards);
        await UntilListening(world, 2);

        // Starting, logging in and each forward coming up were changes on threads of their own. None of them was
        // told to the listeners there, and all of them wait as one piece of news.
        Assert.Equal(0, raised);
        Assert.Equal(1, world.Waiting);

        world.Deliver();
        Assert.Equal(1, raised);

        // What changes after the news was delivered is news again, and again one piece of it.
        world.Tunnels.Stop(build.Id);
        Assert.Equal(1, world.Waiting);
        world.Deliver();
        Assert.Equal(2, raised);
        await world.Tunnels.StopAllAsync();
    }

    [Fact]
    public async Task LeftForTerminal_IsEveryForwardButThoseATunnelHas()
    {
        var world = new World(taken: Database);
        HostEntry build = Server("build", Web, Database, Proxy);
        HostEntry other = Server("other", Web);
        Assert.Equal([Web, Database, Proxy], world.Tunnels.LeftForTerminal(build));

        world.Tunnels.Start(build, [Web, Database]);
        await Until(
            () => world.Tunnels.Tunnels.Count(tunnel => tunnel.Status.State is TunnelState.Listening or TunnelState.Failed) == 2,
            "one tunnel to listen and the other to fail");

        // The tunnel has the first one's port. The second did not start, so its port is free for the terminal.
        Assert.Equal([Database, Proxy], world.Tunnels.LeftForTerminal(build));

        // Another server's forward on the same port is not this server's tunnel.
        Assert.Equal([Web], world.Tunnels.LeftForTerminal(other));

        world.Tunnels.Stop(build.Id, Web);
        Assert.Equal([Web, Database, Proxy], world.Tunnels.LeftForTerminal(build));
        await world.Tunnels.StopAllAsync();
    }

    [Fact]
    public void LeftForTerminal_OfALibraryWrittenByHand_LeavesOutWhatIsNoForward()
    {
        var world = new World();
        HostEntry holes = Server("holes", Web);
        holes.Forwards.Insert(0, null!);
        HostEntry none = Server("none");
        none.Forwards = null!;

        Assert.Equal([Web], world.Tunnels.LeftForTerminal(holes));
        Assert.Empty(world.Tunnels.LeftForTerminal(none));
    }
}
