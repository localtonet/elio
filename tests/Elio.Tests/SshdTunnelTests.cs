using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// Runs only against a server that carries connections through its forwards. ELIO_TEST_SSHD alone does not say that
/// it does: the image the integration workflow starts has AllowTcpForwarding off, and refuses every one of them.
/// </summary>
internal sealed class SshdForwardingFactAttribute : FactAttribute
{
    public const string Variable = "ELIO_TEST_SSHD_FORWARDING";

    public SshdForwardingFactAttribute()
    {
        if (SshdTarget.FromEnvironment() is null) Skip = $"Set {SshdTarget.Variable}=host:port:user:password to run this against a real sshd.";
        else if (Environment.GetEnvironmentVariable(Variable) != "1") Skip = $"Set {Variable}=1 as well when that sshd forwards connections (AllowTcpForwarding yes).";
    }
}

/// <summary>
/// Tunnels without a terminal against a real OpenSSH server. What any server shows is tested with ELIO_TEST_SSHD
/// alone: the listening, the stopping, the failures and the coming back after a loss. That connections are carried
/// through a forward needs a server that allows it, and is asked for with ELIO_TEST_SSHD_FORWARDING=1.
/// Everything here listens on this computer's loopback address and on no other, but for one test that only runs on Linux.
/// </summary>
public sealed class SshdTunnelTests : TempDataDirectoryTest
{
    private const string Greeting = "elio tunnel test";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly HostKeyPolicy AnyKey = (_, _) => true;

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    /// <summary>
    /// Passes connections on to the server, cuts them when told, and holds back what the server says when told. That is
    /// a network that drops or is slow, without anything being done to a server that other tests are using at the
    /// same time.
    /// </summary>
    private sealed class Relay : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _open = [];
        private readonly string _host;
        private readonly int _port;
        private volatile TaskCompletionSource? _held;
        private int _accepted;
        private int _carried;

        public Relay(string host, int port)
        {
            (_host, _port) = (host, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public int Accepted => Volatile.Read(ref _accepted);

        /// <summary>How many connections neither side has closed yet.</summary>
        public int Carried => Volatile.Read(ref _carried);

        /// <summary>From here on nothing the server says arrives, until <see cref="LetThrough"/>.</summary>
        public void Hold() => _held ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void LetThrough()
        {
            TaskCompletionSource? held = _held;
            _held = null;
            held?.TrySetResult();
        }

        public void Cut()
        {
            lock (_open)
            {
                foreach (TcpClient client in _open) client.Dispose();
                _open.Clear();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            LetThrough();
            Cut();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient near = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var far = new TcpClient();
                    lock (_open)
                    {
                        _open.Add(near);
                        _open.Add(far);
                    }

                    Interlocked.Increment(ref _carried);
                    Interlocked.Increment(ref _accepted);
                    _ = PassOnAsync(near, far);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private async Task PassOnAsync(TcpClient near, TcpClient far)
        {
            try
            {
                await far.ConnectAsync(_host, _port, _stop.Token);
                await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream(), _stop.Token), AnswerAsync(far.GetStream(), near.GetStream()));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Cut, which is what this is for.
            }
            finally
            {
                near.Dispose();
                far.Dispose();
                Interlocked.Decrement(ref _carried);
            }
        }

        private async Task AnswerAsync(NetworkStream far, NetworkStream near)
        {
            byte[] buffer = new byte[16 * 1024];
            int read;
            while ((read = await far.ReadAsync(buffer, _stop.Token)) > 0)
            {
                if (_held is { } held) await held.Task;
                await near.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
    }

    private static HostEntry Server() => new() { Name = "test sshd", Address = Target.Host, Port = Target.Port, User = Target.User };

    // Logs in to the test server the way the app logs in to a saved one, with nothing to ask anyone.
    private static TunnelRunner RunnerTo(SshEndpoint endpoint) =>
        new(async (_, _, _, cancellation) => await SshTunnelConnection.OpenAsync([endpoint], AnyKey, cancellation));

    // The port sshd listens on as the server itself sees it. Behind the port mapping of a container that need not be
    // the one this computer connects to.
    private static async Task<int> ServersOwnPortAsync()
    {
        CommandResult result = await SshCommandRunner.RunAsync([Target.Endpoint()], "echo $SSH_CONNECTION", AnyKey, CancellationToken.None).WaitAsync(Patience);
        Assert.True(result.Succeeded, result.Failure ?? result.Error);

        string[] parts = result.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(4, parts.Length);
        return int.Parse(parts[3], CultureInfo.InvariantCulture);
    }

    private static PortForward Forward(string line) => PortForward.TryParse(line) ?? throw new FormatException(line);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<TunnelStatus> SettledAsync(TunnelRunner runner, HostEntry server, PortForward forward)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            TunnelStatus status = runner.StatusOf(server.Id, forward);
            if (status.State is TunnelState.Listening or TunnelState.Failed) return status;

            Assert.True(clock.Elapsed < Patience, $"{forward} is still {status.State}.");
            await Task.Delay(20);
        }
    }

    private static async Task<TunnelStatus> ListeningAsync(TunnelRunner runner, HostEntry server, PortForward forward)
    {
        TunnelStatus status = await SettledAsync(runner, server, forward);
        Assert.True(status.State == TunnelState.Listening, $"{forward} failed: {status.Reason}");
        return status;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Patience, "Waited too long for: " + what);
            await Task.Delay(20);
        }
    }

    // The first line of what answers, or null when the connection is closed without one.
    private static async Task<string?> FirstLineAsync(Stream stream)
    {
        var line = new MemoryStream();
        byte[] one = new byte[1];
        using var limit = new CancellationTokenSource(Patience);
        try
        {
            while (line.Length < 255 && await stream.ReadAsync(one, limit.Token) == 1)
            {
                if (one[0] == '\n') return Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\r');
                line.WriteByte(one[0]);
            }
        }
        catch (IOException)
        {
            // Closed in our face.
        }

        return null;
    }

    private static Task<bool> AcceptsAsync(int port) => AcceptsAsync(IPAddress.Loopback, port);

    private static async Task<bool> AcceptsAsync(IPAddress address, int port)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(address, port).WaitAsync(Patience);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [SshdFact]
    public async Task LocalForward_Listens_AndStopClosesThePort()
    {
        int sshd = await ServersOwnPortAsync();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward($"L 0:127.0.0.1:{sshd}");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await ListeningAsync(runner, server, forward);

            // The port was left to the system, and the one it chose is what the status names.
            Assert.Equal("127.0.0.1", status.Address);
            Assert.InRange(status.Port, 1, 65535);
            Assert.Equal(1, runner.OpenConnections);
            Assert.True(await AcceptsAsync(status.Port));

            runner.Stop(server.Id, forward);
            Assert.Equal(TunnelState.Stopped, runner.StatusOf(server.Id, forward).State);
            await runner.StopAllAsync().WaitAsync(Patience);

            Assert.Equal(0, runner.OpenConnections);
            Assert.False(await AcceptsAsync(status.Port));
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdFact]
    public async Task Stop_OfOneForward_ClosesItsPortAndLeavesTheOther()
    {
        int sshd = await ServersOwnPortAsync();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward first = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        PortForward second = Forward("D 0");
        try
        {
            runner.Start(server, [first, second]);
            TunnelStatus one = await ListeningAsync(runner, server, first);
            TunnelStatus two = await ListeningAsync(runner, server, second);
            Assert.Equal(first.BindPort, one.Port);
            Assert.Equal(1, runner.OpenConnections);

            runner.Stop(server.Id, first);
            var clock = Stopwatch.StartNew();
            while (await AcceptsAsync(one.Port))
            {
                Assert.True(clock.Elapsed < Patience, "The stopped forward still listens.");
                await Task.Delay(50);
            }

            Assert.True(await AcceptsAsync(two.Port));
            Assert.Equal(TunnelState.Listening, runner.StatusOf(server.Id, second).State);

            // The port is free again, so the same forward starts once more on the connection that stayed open.
            runner.Start(server, [first]);
            Assert.Equal(first.BindPort, (await ListeningAsync(runner, server, first)).Port);
            Assert.True(await AcceptsAsync(one.Port));
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    // SSH.NET as it comes looks up every address it is to listen on, and the lookup refuses 0.0.0.0. On Linux only: the
    // firewalls of Windows and macOS may put a question on screen when a program listens to the network.
    [SshdFact]
    public async Task ForwardOnEveryAddress_ListensOnAllOfThem_AndSaysSo()
    {
        if (!OperatingSystem.IsLinux()) return;

        IPAddress[] own = [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)];
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward[] forwards = [Forward("L 0.0.0.0:0:127.0.0.1:22"), Forward("D *:0")];
        try
        {
            runner.Start(server, forwards);
            foreach (PortForward forward in forwards)
            {
                TunnelStatus status = await ListeningAsync(runner, server, forward);
                Assert.Equal("0.0.0.0", status.Address);
                Assert.NotEmpty(own);
                foreach (IPAddress address in own) Assert.True(await AcceptsAsync(address, status.Port), $"{forward} does not listen on {address}.");
            }
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdFact]
    public async Task PortThatIsTaken_SaysSo_AndTheOtherForwardListens()
    {
        int sshd = await ServersOwnPortAsync();
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward taken = Forward($"L {((IPEndPoint)holder.LocalEndpoint).Port}:127.0.0.1:{sshd}");
        PortForward free = Forward($"L 0:127.0.0.1:{sshd}");
        try
        {
            runner.Start(server, [taken, free]);
            TunnelStatus failed = await SettledAsync(runner, server, taken);
            TunnelStatus listening = await ListeningAsync(runner, server, free);

            Assert.Equal(TunnelState.Failed, failed.State);
            Assert.Equal(ErrorText.Of(new SocketException((int)SocketError.AddressAlreadyInUse)), failed.Reason);
            Assert.True(await AcceptsAsync(listening.Port));
            Assert.Equal(1, runner.OpenConnections);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
            holder.Stop();
        }
    }

    [SshdFact]
    public async Task PortThatATerminalForwards_SaysThatATerminalHasIt_AndIsFreeOnceThatTerminalCloses()
    {
        int sshd = await ServersOwnPortAsync();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        PortForward elsewhere = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        try
        {
            await using (SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, AnyKey, [forward], CancellationToken.None).WaitAsync(Patience))
            {
                Assert.Empty(shell.ForwardProblems);
                Assert.True(SshPortForwards.ATerminalListensOn(forward));
                Assert.False(SshPortForwards.ATerminalListensOn(elsewhere));

                // The same port asked for on every address would meet the terminal's listener too.
                Assert.True(SshPortForwards.ATerminalListensOn(Forward($"D *:{forward.BindPort}")));
                Assert.False(SshPortForwards.ATerminalListensOn(Forward($"R {forward.BindPort}:127.0.0.1:{sshd}")));

                runner.Start(server, [forward, elsewhere]);
                TunnelStatus failed = await SettledAsync(runner, server, forward);
                Assert.Equal(TunnelState.Failed, failed.State);
                Assert.Equal(L.T("A terminal that is open already forwards this port. Close it to run this forward without one."), failed.Reason);
                await ListeningAsync(runner, server, elsewhere);
            }

            // The terminal took its forward with it, so the port is free and the same forward runs as a tunnel.
            Assert.False(SshPortForwards.ATerminalListensOn(forward));
            runner.Start(server, [forward]);
            Assert.Equal(forward.BindPort, (await ListeningAsync(runner, server, forward)).Port);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdFact]
    public async Task WrongPassword_FailsTheTunnelAndSaysWhy()
    {
        TunnelRunner runner = RunnerTo(Target.Endpoint("not the password " + Guid.NewGuid()));
        HostEntry server = Server();
        PortForward forward = Forward("D 0");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await SettledAsync(runner, server, forward);

            Assert.Equal(TunnelState.Failed, status.State);
            Assert.False(string.IsNullOrWhiteSpace(status.Reason));
            Assert.Equal(0, runner.OpenConnections);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdFact]
    public async Task ConnectionThatBreaks_IsNoticed_AndTheTunnelComesBackOnTheSamePort()
    {
        int sshd = await ServersOwnPortAsync();
        using var relay = new Relay(Target.Host, Target.Port);
        TunnelRunner runner = RunnerTo(new SshEndpoint("127.0.0.1", relay.Port, Target.User, Target.Password));
        HostEntry server = Server();
        PortForward forward = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        var states = new List<TunnelState>();
        runner.Changed += () =>
        {
            TunnelState state = runner.StatusOf(server.Id, forward).State;
            lock (states)
            {
                if (states.Count == 0 || states[^1] != state) states.Add(state);
            }
        };
        try
        {
            runner.Start(server, [forward]);
            await ListeningAsync(runner, server, forward);
            Assert.Equal(1, relay.Accepted);

            relay.Cut();
            var clock = Stopwatch.StartNew();
            while (relay.Accepted < 2 || runner.StatusOf(server.Id, forward).State != TunnelState.Listening)
            {
                Assert.True(clock.Elapsed < Patience, $"The tunnel did not come back: {runner.StatusOf(server.Id, forward)}");
                await Task.Delay(20);
            }

            // It said that it was waiting between the two times it listened, and it listens where it did before.
            lock (states)
            {
                int waited = states.IndexOf(TunnelState.Waiting);
                Assert.True(waited > states.IndexOf(TunnelState.Listening) && waited < states.LastIndexOf(TunnelState.Listening), string.Join(", ", states));
            }

            Assert.Equal(1, runner.OpenConnections);
            Assert.Equal(forward.BindPort, runner.StatusOf(server.Id, forward).Port);
            Assert.True(await AcceptsAsync(forward.BindPort));
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    // SSH.NET cannot be told to stop connecting, so a login that was given up goes on for as long as it takes. What
    // comes of it must not stay open: nobody would know of it, and nobody could close it.
    [SshdFact]
    public async Task Stop_BeforeTheServerHasAnswered_SendsNoPasswordAndLeavesNoConnection()
    {
        using var relay = new Relay(Target.Host, Target.Port);
        int keysSeen = 0;
        var endpoint = new SshEndpoint("127.0.0.1", relay.Port, Target.User, Target.Password);
        var runner = new TunnelRunner(async (_, _, _, cancellation) => await SshTunnelConnection.OpenAsync(
            [endpoint],
            (_, _) =>
            {
                Interlocked.Increment(ref keysSeen);
                return true;
            },
            cancellation));
        HostEntry server = Server();
        PortForward forward = Forward("D 0");

        relay.Hold();
        runner.Start(server, [forward]);
        await Until(() => relay.Accepted == 1, "the login to begin");
        runner.Stop(server.Id, forward);
        await runner.StopAllAsync().WaitAsync(Patience);
        Assert.Equal(TunnelState.Stopped, runner.StatusOf(server.Id, forward).State);

        // Only now does the server answer the login nobody wants any more.
        relay.LetThrough();
        await Until(() => relay.Carried == 0, "the connection that was given up to close");

        // It ended at the server's key, which comes before anything secret is sent.
        Assert.Equal(0, keysSeen);
        Assert.Equal(1, relay.Accepted);
    }

    [SshdFact]
    public async Task Stop_InTheMiddleOfTheLogin_LeavesNoConnection()
    {
        using var relay = new Relay(Target.Host, Target.Port);
        var keySeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new SshEndpoint("127.0.0.1", relay.Port, Target.User, Target.Password);
        var runner = new TunnelRunner(async (_, _, _, cancellation) => await SshTunnelConnection.OpenAsync(
            [endpoint],
            (_, _) =>
            {
                // The key is accepted, and everything the server says after it takes its time.
                relay.Hold();
                keySeen.TrySetResult();
                return true;
            },
            cancellation));
        HostEntry server = Server();
        PortForward forward = Forward("D 0");

        runner.Start(server, [forward]);
        await keySeen.Task.WaitAsync(Patience);
        runner.Stop(server.Id, forward);
        await runner.StopAllAsync().WaitAsync(Patience);
        Assert.Equal(TunnelState.Stopped, runner.StatusOf(server.Id, forward).State);
        Assert.Equal(0, runner.OpenConnections);

        // The login gets through now, and what it opens is closed again.
        relay.LetThrough();
        await Until(() => relay.Carried == 0, "the connection that was given up to close");
        Assert.Equal(1, relay.Accepted);
    }

    [SshdFact]
    public async Task RemoteForward_ListensOnTheServer_OrSaysThatTheServerRefused()
    {
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward($"R 0:127.0.0.1:{FreePort()}");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await SettledAsync(runner, server, forward);

            // Which of the two it is depends on the server: AllowTcpForwarding decides.
            if (status.State == TunnelState.Failed)
            {
                Assert.Equal(L.T("The server refused this port forward."), status.Reason);
                Assert.Equal(0, runner.OpenConnections);
                return;
            }

            Assert.Null(status.Address);
            Assert.InRange(status.Port, 1, 65535);
            Assert.Equal(1, runner.OpenConnections);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    // A terminal sets its forwards up through the same code as a tunnel, so what holds for one has to hold for the other.
    [SshdFact]
    public async Task Terminal_WithAForwardWhosePortIsTaken_ConnectsAllTheSameAndSaysSo()
    {
        int sshd = await ServersOwnPortAsync();
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        PortForward taken = Forward($"L {((IPEndPoint)holder.LocalEndpoint).Port}:127.0.0.1:{sshd}");
        PortForward free = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        try
        {
            await using (SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, AnyKey, [taken, free], CancellationToken.None).WaitAsync(Patience))
            {
                Assert.Equal([$"{taken}: {ErrorText.Of(new SocketException((int)SocketError.AddressAlreadyInUse))}"], shell.ForwardProblems);
                Assert.True(await AcceptsAsync(free.BindPort));
            }

            // Closing the terminal closes its forwards.
            Assert.False(await AcceptsAsync(free.BindPort));
        }
        finally
        {
            holder.Stop();
        }
    }

    [SshdForwardingFact]
    public async Task Terminal_CarriesAConnectionThroughItsForward()
    {
        int sshd = await ServersOwnPortAsync();
        PortForward forward = Forward($"L {FreePort()}:127.0.0.1:{sshd}");
        await using SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, AnyKey, [forward], CancellationToken.None).WaitAsync(Patience);
        Assert.Empty(shell.ForwardProblems);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, forward.BindPort).WaitAsync(Patience);

        Assert.StartsWith("SSH-2.0-", await FirstLineAsync(client.GetStream()));
    }

    [SshdForwardingFact]
    public async Task LocalForward_CarriesAConnectionToTheServersOwnSshd()
    {
        int sshd = await ServersOwnPortAsync();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward($"L 0:127.0.0.1:{sshd}");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await ListeningAsync(runner, server, forward);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, status.Port).WaitAsync(Patience);
            string? banner = await FirstLineAsync(client.GetStream());

            Assert.StartsWith("SSH-2.0-", banner);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdForwardingFact]
    public async Task DynamicForward_CarriesASocks5Connection()
    {
        int sshd = await ServersOwnPortAsync();
        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward("D 0");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await ListeningAsync(runner, server, forward);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, status.Port).WaitAsync(Patience);
            NetworkStream stream = client.GetStream();

            // Version 5, one way to log in on offer: none.
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            byte[] chosen = new byte[2];
            await stream.ReadExactlyAsync(chosen).AsTask().WaitAsync(Patience);
            Assert.Equal(new byte[] { 5, 0 }, chosen);

            // Connect to 127.0.0.1 as the server sees it, on the port its own sshd listens on.
            await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(sshd >> 8), (byte)sshd });
            byte[] reply = new byte[10];
            await stream.ReadExactlyAsync(reply).AsTask().WaitAsync(Patience);
            Assert.Equal(new byte[] { 5, 0 }, reply[..2]);

            Assert.StartsWith("SSH-2.0-", await FirstLineAsync(stream));
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
        }
    }

    [SshdForwardingFact]
    public async Task RemoteForward_CarriesAConnectionBackToThisComputer()
    {
        // What the server's port leads to: a listener here that greets whoever arrives.
        var here = new TcpListener(IPAddress.Loopback, 0);
        here.Start();
        Task greeting = Task.Run(async () =>
        {
            using TcpClient arrived = await here.AcceptTcpClientAsync();
            await arrived.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Greeting + "\n"));
        });

        TunnelRunner runner = RunnerTo(Target.Endpoint());
        HostEntry server = Server();
        PortForward forward = Forward($"R 0:127.0.0.1:{((IPEndPoint)here.LocalEndpoint).Port}");
        try
        {
            runner.Start(server, [forward]);
            TunnelStatus status = await ListeningAsync(runner, server, forward);

            // Read on the server with what bash brings along, so that no other tool has to be there. The port is a
            // number that was checked to be one, which is all of the server's answer that goes into the command.
            Assert.InRange(status.Port, 1, 65535);
            string read = $"exec 3<>/dev/tcp/127.0.0.1/{status.Port.ToString(CultureInfo.InvariantCulture)} && read -r -t 20 line <&3 && echo \"$line\"";
            CommandResult result = await SshCommandRunner.RunAsync([Target.Endpoint()], $"bash -c '{read}'", AnyKey, CancellationToken.None).WaitAsync(Patience);

            Assert.True(result.Succeeded, result.Failure ?? result.Error);
            Assert.Equal(Greeting, result.Output.Trim());
            await greeting.WaitAsync(Patience);
        }
        finally
        {
            await runner.StopAllAsync().WaitAsync(Patience);
            here.Stop();
        }
    }
}
