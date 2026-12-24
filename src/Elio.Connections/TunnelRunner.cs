using System.Net.Sockets;
using Elio.Core;

namespace Elio.Connections;

/// <summary>Where a tunnel is.</summary>
public enum TunnelState
{
    /// <summary>Not running: never started, or stopped by the user.</summary>
    Stopped,

    /// <summary>Its server is being logged in to, or the forward is being set up.</summary>
    Starting,

    /// <summary>Up, and listening on the port its status names.</summary>
    Listening,

    /// <summary>The connection was lost and the next try is being waited for.</summary>
    Waiting,

    /// <summary>Gave up. The status says why.</summary>
    Failed,
}

/// <summary>What there is to say about one tunnel.</summary>
/// <param name="Address">While listening: the address listened on, on this computer. Null for a remote forward, which listens on the server.</param>
/// <param name="Port">While listening: the port listened on, which is the one the system or the server chose when the forward asked for port 0.</param>
/// <param name="Reason">Why it failed, or what was wrong with the connection that is being tried again.</param>
/// <param name="RetrySeconds">While waiting: how long the pause before the next try is.</param>
/// <param name="Attempt">While waiting, and while starting again after a loss: which try this is, counted from one.</param>
/// <param name="Progress">While starting: what the login is doing, as a terminal says it.</param>
public sealed record TunnelStatus(TunnelState State, string? Address = null, int Port = 0, string? Reason = null, int RetrySeconds = 0, int Attempt = 0, string? Progress = null)
{
    public static TunnelStatus Stopped { get; } = new(TunnelState.Stopped);

    /// <summary>Whether the tunnel is wanted: it starts, listens, or waits for its connection to come back.</summary>
    public bool IsActive => State is TunnelState.Starting or TunnelState.Listening or TunnelState.Waiting;

    /// <summary>
    /// Whether the tunnel counts as an open connection: it listens, or it lost its connection and is getting it
    /// back. One that is being started for the first time has nothing open yet, as a terminal that is still logging in.
    /// </summary>
    public bool IsOpen => State is TunnelState.Listening or TunnelState.Waiting || (State == TunnelState.Starting && Attempt > 0);
}

/// <summary>One tunnel that is not simply stopped: its server as it was when it was started, the forward, and where it is.</summary>
public sealed record TunnelInfo(HostEntry Server, PortForward Forward, TunnelStatus Status);

/// <summary>
/// Logs in to a server for its tunnels, exactly as a terminal to that server would be logged in.
/// </summary>
/// <param name="attempt">0 when the user has just asked. From 1 on it is a try to get a lost connection back, which nobody may be watching.</param>
/// <param name="report">Takes what the login is doing, to be shown while it lasts.</param>
public delegate Task<ITunnelConnection> TunnelConnector(HostEntry server, int attempt, Action<string> report, CancellationToken cancellation);

/// <summary>
/// Runs port forwards without a terminal. The forwards of one server share one connection, which is opened when the
/// first of them is started and closed when the last is stopped. Nothing here starts by itself: a tunnel runs
/// because <see cref="Start"/> was called for it, and one that was stopped stays stopped.
/// </summary>
public sealed class TunnelRunner
{
    /// <summary>The longest pause between two tries to get a connection back, as for a terminal.</summary>
    public const int MaxRetrySeconds = 30;

    private readonly TunnelConnector _connect;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Server> _servers = [];

    public TunnelRunner(TunnelConnector connect)
        : this(connect, Task.Delay)
    {
    }

    /// <param name="delay">Waits out the pause between two tries. Tests pass one that they end by hand.</param>
    internal TunnelRunner(TunnelConnector connect, Func<TimeSpan, CancellationToken, Task> delay) => (_connect, _delay) = (connect, delay);

    /// <summary>Raised after the status of any tunnel changed, on whichever thread it changed on.</summary>
    public event Action? Changed;

    /// <summary>How many servers have a connection open for their tunnels, or are getting it back.</summary>
    public int OpenConnections
    {
        get
        {
            lock (_gate) return _servers.Values.Count(server => server.Tunnels.Exists(tunnel => tunnel.Status.IsOpen));
        }
    }

    /// <summary>Every tunnel that is not simply stopped: those that run, and those that failed and still say why.</summary>
    public IReadOnlyList<TunnelInfo> Tunnels
    {
        get
        {
            lock (_gate)
            {
                return [.. from server in _servers.Values
                           from tunnel in server.Tunnels
                           where tunnel.Status.State != TunnelState.Stopped
                           select new TunnelInfo(server.Host, tunnel.Forward, tunnel.Status)];
            }
        }
    }

    /// <summary>How long the pause before a try is: a second at first, then twice as long each time.</summary>
    public static int RetrySeconds(int attempt) => Math.Min(1 << Math.Clamp(attempt - 1, 0, 16), MaxRetrySeconds);

    public TunnelStatus StatusOf(Guid server, PortForward forward)
    {
        ForwardKey key = ForwardKey.Of(forward);
        lock (_gate) return _servers.TryGetValue(server, out Server? entry) && entry.Find(key) is Tunnel tunnel ? tunnel.Status : TunnelStatus.Stopped;
    }

    /// <summary>
    /// Starts forwards of a server. Those that already run are left as they are. Only for when the user asked: the
    /// login this leads to may put questions to them.
    /// </summary>
    public void Start(HostEntry server, IEnumerable<PortForward> forwards)
    {
        lock (_gate)
        {
            if (!_servers.TryGetValue(server.Id, out Server? entry)) _servers[server.Id] = entry = new Server(server);

            // While a connection of this server is up or being made, it stays the server it was logged in as, the
            // way an open terminal does. Only a fresh start takes the server as the library has it now.
            if (entry.Loop is null) entry.Host = server;

            foreach (PortForward forward in forwards)
            {
                ForwardKey key = ForwardKey.Of(forward);
                Tunnel? tunnel = entry.Find(key);
                if (tunnel is null) entry.Tunnels.Add(tunnel = new Tunnel(key, Copy(forward)));
                if (tunnel.Wanted) continue;

                // A stop that the connection has not got round to yet is simply taken back.
                tunnel.Wanted = true;
                tunnel.Status = tunnel.Listener is TunnelListener listener ? Listening(listener) : new TunnelStatus(TunnelState.Starting);
            }

            if (!entry.AnyWanted)
            {
                if (entry.Loop is null) Prune(entry);
                return;
            }

            entry.Pulse();
            entry.Loop ??= Task.Run(() => RunAsync(entry));
        }

        Changed?.Invoke();
    }

    /// <summary>Stops one forward of a server. Its connection closes when it was the last one running.</summary>
    public void Stop(Guid server, PortForward forward) => StopWhere(server, ForwardKey.Of(forward));

    /// <summary>Stops every forward of a server.</summary>
    public void Stop(Guid server) => StopWhere(server, null);

    /// <summary>Stops every tunnel. The task ends when their connections are closed and their ports free again.</summary>
    public Task StopAllAsync()
    {
        Guid[] servers;
        Task[] loops;
        lock (_gate)
        {
            servers = [.. _servers.Keys];
            loops = [.. _servers.Values.Select(server => server.Loop).OfType<Task>()];
        }

        foreach (Guid server in servers) StopWhere(server, null);
        return Task.WhenAll(loops);
    }

    private void StopWhere(Guid server, ForwardKey? key)
    {
        lock (_gate)
        {
            if (!_servers.TryGetValue(server, out Server? entry)) return;

            // One that failed is left alone: it does not run, and goes on saying why until it is started again.
            foreach (Tunnel tunnel in entry.Tunnels.Where(t => t.Wanted))
            {
                if (key is ForwardKey only && tunnel.Key != only) continue;

                // Said at once: closing the port is the loop's work and follows right away, and a tunnel that the
                // user stopped must not look as if it still ran in between.
                tunnel.Wanted = false;
                tunnel.Status = TunnelStatus.Stopped;
            }

            if (entry.Loop is null) Prune(entry);
            else entry.Pulse();
        }

        Changed?.Invoke();
    }

    // One of these runs for a server from the first Start until none of its tunnels is wanted any more. It is the
    // only place that touches the connection, so forwards are started and stopped one after the other.
    private async Task RunAsync(Server server)
    {
        ITunnelConnection? connection = null;

        // 0 while the user's own Start is carried out. From 1 on: the tries to get a lost connection back.
        int attempt = 0;
        string? reason = null;
        try
        {
            while (true)
            {
                Task wake;
                bool wanted;
                lock (_gate)
                {
                    // Taken before anything is looked at, so that no change made after the look is slept through.
                    wake = server.Wake.Task;
                    wanted = server.AnyWanted;
                    if (!wanted && connection is null)
                    {
                        // Start looks at this under the same lock, so a tunnel started from here on gets a new loop.
                        server.Loop = null;
                        Prune(server);
                        return;
                    }

                    // The connection is about to be closed, and with it whatever listens on it. A tunnel that is
                    // started while it closes must not be taken for one that still runs.
                    if (!wanted) Forget(server);
                }

                if (!wanted)
                {
                    await CloseAsync(connection!).ConfigureAwait(false);
                    (connection, attempt, reason) = (null, 0, null);
                    continue;
                }

                if (connection is { Lost.IsCancellationRequested: true })
                {
                    (attempt, reason) = OnLost(server, connection.LostReason);

                    // The ports of the old connection have to be free before a new one listens on them again.
                    await CloseAsync(connection).ConfigureAwait(false);
                    connection = null;
                    continue;
                }

                if (connection is null)
                {
                    if (attempt > 0)
                    {
                        await PauseAsync(server, wake, attempt, reason).ConfigureAwait(false);

                        // A stop of the last tunnel ends the pause, and is seen at the top of the loop.
                        lock (_gate)
                        {
                            if (!server.AnyWanted) continue;
                        }
                    }

                    try
                    {
                        connection = await ConnectAsync(server, attempt).ConfigureAwait(false);
                        if (connection is null) continue;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // As for a terminal: a connection that the user asked for and that cannot be made is not
                        // tried again, and neither is a login that needs the user. Only a connection that was there
                        // and went is worth trying for until it comes back.
                        if (attempt == 0 || NeedsTheUser(ex))
                        {
                            Fail(server, ErrorText.Of(ex));
                            (attempt, reason) = (0, null);
                        }
                        else
                        {
                            (attempt, reason) = (attempt + 1, ErrorText.Of(ex));
                        }

                        continue;
                    }

                    (attempt, reason) = (0, null);
                }

                await ReconcileAsync(server, connection).ConfigureAwait(false);
                if (connection.Lost.IsCancellationRequested) continue;

                try
                {
                    await wake.WaitAsync(connection.Lost).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The connection broke, which the next round looks at.
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing above is expected to come here. Should something, the tunnels say so and do not go on looking
            // as if they ran. The connection is closed before another loop may be started for the same ports.
            if (connection is not null) await CloseAsync(connection).ConfigureAwait(false);
            lock (_gate)
            {
                Forget(server);
                FailWanted(server, ErrorText.Of(ex));
                server.Loop = null;
            }

            Changed?.Invoke();
        }
    }

    // A question the user turned down ends as a cancellation, and so does a request over the web that got no answer in
    // time. The second is the network's doing, which is what trying again is for.
    private static bool NeedsTheUser(Exception ex) =>
        TransferQueue.IsLoginProblem(ex) && ex is not TaskCanceledException { InnerException: TimeoutException };

    // Null when the login was given up because no tunnel of the server is wanted any more.
    private async Task<ITunnelConnection?> ConnectAsync(Server server, int attempt)
    {
        HostEntry host;
        lock (_gate)
        {
            host = server.Host;
            foreach (Tunnel tunnel in server.Tunnels.Where(t => t.Wanted)) tunnel.Status = new TunnelStatus(TunnelState.Starting, Attempt: attempt);
        }

        Changed?.Invoke();

        // Not disposed: the login may still be linking to it when it is given up, and it holds no timer.
        var cancel = new CancellationTokenSource();
        bool reporting = true;
        Task<ITunnelConnection> login;
        try
        {
            login = _connect(host, attempt, text =>
            {
                if (Volatile.Read(ref reporting)) Report(server, text);
            }, cancel.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            login = Task.FromException<ITunnelConnection>(ex);
        }

        while (true)
        {
            Task wake;
            lock (_gate)
            {
                wake = server.Wake.Task;
                if (!server.AnyWanted) break;
            }

            if (await Task.WhenAny(login, wake).ConfigureAwait(false) == login) break;
        }

        Volatile.Write(ref reporting, false);
        if (login.IsCompleted) return await login.ConfigureAwait(false);

        // Asynchronously, so that whatever the login hangs on the token does not run on this thread.
        _ = cancel.CancelAsync();
        _ = DropWhenItComesAsync(login);
        return null;
    }

    // A login that still comes through after it was given up is of no use to anyone, and must not stay open behind
    // the user's back.
    private static async Task DropWhenItComesAsync(Task<ITunnelConnection> login)
    {
        try
        {
            ITunnelConnection late = await login.ConfigureAwait(false);
            await late.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // It was told to stop, and how it stopped no longer matters.
        }
    }

    // Ends when the time is up, and sooner when a tunnel of the server is started or stopped: the user is there
    // and has just asked for something, so the next try is made now, or not at all when nothing is wanted any more.
    private async Task PauseAsync(Server server, Task wake, int attempt, string? reason)
    {
        int seconds = RetrySeconds(attempt);
        lock (_gate)
        {
            foreach (Tunnel tunnel in server.Tunnels.Where(t => t.Wanted))
                tunnel.Status = new TunnelStatus(TunnelState.Waiting, Reason: reason, RetrySeconds: seconds, Attempt: attempt);
        }

        Changed?.Invoke();

        using var sleep = new CancellationTokenSource();
        Task pause = _delay(TimeSpan.FromSeconds(seconds), sleep.Token);
        await Task.WhenAny(pause, wake).ConfigureAwait(false);
        await sleep.CancelAsync().ConfigureAwait(false);
        try
        {
            await pause.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ended early.
        }
    }

    // Brings what runs on the connection in line with what is wanted: first whatever was stopped is closed, so that
    // its port is free, then whatever was started is set up.
    private async Task ReconcileAsync(Server server, ITunnelConnection connection)
    {
        while (!connection.Lost.IsCancellationRequested)
        {
            Tunnel? tunnel;
            bool stop;
            lock (_gate)
            {
                tunnel = server.Tunnels.Find(t => !t.Wanted && t.Listener is not null);
                stop = tunnel is not null;
                tunnel ??= server.Tunnels.Find(t => t.Wanted && t.Listener is null);
            }

            if (tunnel is null) return;

            if (stop)
            {
                await connection.StopAsync(tunnel.Forward).ConfigureAwait(false);
                lock (_gate)
                {
                    tunnel.Listener = null;

                    // Started again while it was being closed: it is set up anew on the next round.
                    if (tunnel.Wanted) tunnel.Status = new TunnelStatus(TunnelState.Starting);
                }

                Changed?.Invoke();
                continue;
            }

            try
            {
                TunnelListener listener = await connection.StartAsync(tunnel.Forward).ConfigureAwait(false);
                lock (_gate)
                {
                    // When it was stopped in the meantime, the next round closes it again.
                    tunnel.Listener = listener;
                    if (tunnel.Wanted) tunnel.Status = Listening(listener);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A forward that could not start because the connection went is the connection's failure, and the
                // loop deals with that. Anything else is this forward's own, and the others go on.
                if (connection.Lost.IsCancellationRequested) return;

                lock (_gate)
                {
                    if (tunnel.Wanted) (tunnel.Wanted, tunnel.Status) = (false, new TunnelStatus(TunnelState.Failed, Reason: WhyNot(tunnel.Forward, ex)));

                    // When this was the last one wanted, the loop has a connection to close.
                    server.Pulse();
                }
            }

            Changed?.Invoke();
        }
    }

    // A port that is taken is usually taken by another program, and the usual words say so. When it is a terminal
    // of Elio that listens there, with the very forward the tunnel was to be, they would send the user looking for a
    // program that does not exist.
    private static string WhyNot(PortForward forward, Exception ex) =>
        ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied } && SshPortForwards.ATerminalListensOn(forward)
            ? L.T("A terminal that is open already forwards this port. Close it to run this forward without one.")
            : ErrorText.Of(ex);

    private (int Attempt, string? Reason) OnLost(Server server, string? why)
    {
        bool again;
        lock (_gate)
        {
            Forget(server);

            again = server.Host.AutoReconnect;
            if (again)
            {
                // Said at once, before the old connection is closed, which can take a moment.
                foreach (Tunnel tunnel in server.Tunnels.Where(t => t.Wanted))
                    tunnel.Status = new TunnelStatus(TunnelState.Waiting, Reason: why, RetrySeconds: RetrySeconds(1), Attempt: 1);
            }
            else
            {
                FailWanted(server, why ?? L.T("Connection closed."));
            }
        }

        Changed?.Invoke();
        return again ? (1, why) : (0, null);
    }

    private void Fail(Server server, string reason)
    {
        lock (_gate) FailWanted(server, reason);
        Changed?.Invoke();
    }

    // Called with the lock held. Nothing is set up on a connection that is gone or about to go.
    private static void Forget(Server server)
    {
        foreach (Tunnel tunnel in server.Tunnels) tunnel.Listener = null;
    }

    // Called with the lock held.
    private static void FailWanted(Server server, string reason)
    {
        foreach (Tunnel tunnel in server.Tunnels.Where(t => t.Wanted))
            (tunnel.Wanted, tunnel.Status) = (false, new TunnelStatus(TunnelState.Failed, Reason: reason));
    }

    private void Report(Server server, string text)
    {
        lock (_gate)
        {
            foreach (Tunnel tunnel in server.Tunnels.Where(t => t.Wanted && t.Status.State == TunnelState.Starting))
                tunnel.Status = tunnel.Status with { Progress = text };
        }

        Changed?.Invoke();
    }

    private static async Task CloseAsync(ITunnelConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A connection that will not close in good order is closed all the same.
        }
    }

    // Called with the lock held. What is simply stopped is forgotten, and a server with nothing left to say with it.
    private void Prune(Server server)
    {
        server.Tunnels.RemoveAll(tunnel => tunnel.Status.State == TunnelState.Stopped);
        if (server.Tunnels.Count == 0 && _servers.GetValueOrDefault(server.Id) == server) _servers.Remove(server.Id);
    }

    private static TunnelStatus Listening(TunnelListener listener) => new(TunnelState.Listening, listener.Address, listener.Port);

    // A copy of its own: what runs is the forward as it was when Start was pressed, whatever becomes of the object
    // in the library.
    private static PortForward Copy(PortForward forward) => new()
    {
        Kind = forward.Kind,
        BindAddress = forward.BindAddress,
        BindPort = forward.BindPort,
        TargetHost = forward.TargetHost,
        TargetPort = forward.TargetPort,
    };

    private sealed class Server(HostEntry host)
    {
        public Guid Id { get; } = host.Id;

        public HostEntry Host { get; set; } = host;

        public List<Tunnel> Tunnels { get; } = [];

        /// <summary>The loop that looks after this server's connection. Null when none runs.</summary>
        public Task? Loop { get; set; }

        /// <summary>Completed when something changed that the loop has to look at, and replaced by a new one.</summary>
        public TaskCompletionSource Wake { get; private set; } = NewWake();

        public bool AnyWanted => Tunnels.Exists(tunnel => tunnel.Wanted);

        public Tunnel? Find(ForwardKey key) => Tunnels.Find(tunnel => tunnel.Key == key);

        // Called with the lock held.
        public void Pulse()
        {
            TaskCompletionSource woken = Wake;
            Wake = NewWake();
            woken.TrySetResult();
        }

        // The loop goes on from a wake on a thread of its own, never on the thread that pressed Start or Stop.
        private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Tunnel(ForwardKey key, PortForward forward)
    {
        public ForwardKey Key { get; } = key;

        public PortForward Forward { get; } = forward;

        /// <summary>Whether the user wants it to run. Stop and every failure that is not tried again take this away.</summary>
        public bool Wanted { get; set; }

        /// <summary>Where it listens on the connection that is open now. Null when it is not set up there.</summary>
        public TunnelListener? Listener { get; set; }

        public TunnelStatus Status { get; set; } = TunnelStatus.Stopped;
    }
}
