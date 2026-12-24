using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// The tunnels of this run of Elio: port forwards of saved servers that run without a terminal. They belong to the
/// app and not to a window, so a tunnel goes on when the window it was started from is closed, and ends with Elio.
/// Nothing here starts by itself, and nothing is kept for the next run: a tunnel runs because Start was pressed for
/// it since Elio was opened.
/// </summary>
public sealed class AppTunnels
{
    private readonly TunnelRunner _runner;
    private readonly Action<Action> _post;

    // The window Start was last pressed in for a server. What the login has to ask is asked there, and it knows the
    // passwords that were typed there and not saved. Only touched on the UI thread.
    private readonly Dictionary<Guid, WeakReference<WorkspaceView>> _startedIn = [];
    private int _changePosted;

    public AppTunnels()
    {
        _post = action => Dispatcher.UIThread.Post(action);
        _runner = new TunnelRunner(ConnectAsync);
        _runner.Changed += OnRunnerChanged;
    }

    /// <summary>For tests, which have no window to log in from and no UI thread.</summary>
    /// <param name="post">Runs what is handed to it on the thread that listeners of <see cref="Changed"/> expect.</param>
    internal AppTunnels(TunnelConnector connect, Action<Action> post)
    {
        _post = post;
        _runner = new TunnelRunner(connect);
        _runner.Changed += OnRunnerChanged;
    }

    /// <summary>
    /// Raised on the UI thread after tunnels changed: started, stopped, lost their connection or got it back. It says
    /// "look again" and not what changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>How many connections the tunnels hold open or are getting back. The forwards of a server share one.</summary>
    public int OpenConnections => _runner.OpenConnections;

    /// <summary>How many tunnels are up or getting their connection back, which is what closing Elio would end.</summary>
    public int Running => _runner.Tunnels.Count(tunnel => tunnel.Status.IsOpen);

    /// <summary>Whether closing Elio would end tunnels, and the user asked to be asked before connections are closed.</summary>
    public bool AsksBeforeClosing => AppServices.Settings.ConfirmClose && Running > 0;

    /// <summary>Every tunnel that is not simply stopped: those that run, and those that failed and still say why.</summary>
    public IReadOnlyList<TunnelInfo> Tunnels => _runner.Tunnels;

    /// <summary>
    /// Starts forwards of a server because the user asked for it in a window. Those that already run are left as they
    /// are. The server is logged in to from that window, exactly as a terminal opened there would be.
    /// </summary>
    public void Start(WorkspaceView window, HostEntry server, IEnumerable<PortForward> forwards)
    {
        _startedIn[server.Id] = new WeakReference<WorkspaceView>(window);
        Start(server, forwards);
    }

    /// <summary>The same without a window to log in from, for tests, whose connector needs none.</summary>
    internal void Start(HostEntry server, IEnumerable<PortForward> forwards) => _runner.Start(server, forwards);

    /// <summary>Stops one forward of a server. A stopped tunnel stays stopped until it is started again.</summary>
    public void Stop(Guid server, PortForward forward) => _runner.Stop(server, forward);

    /// <summary>Stops every forward of a server.</summary>
    public void Stop(Guid server) => _runner.Stop(server);

    /// <summary>Stops every tunnel, as when Elio closes. The task ends when their connections are closed.</summary>
    public Task StopAllAsync() => _runner.StopAllAsync();

    /// <summary>
    /// The forwards of a server that a terminal to it sets up itself: all but those a tunnel has. The port of such a
    /// one is taken, by Elio itself, and the terminal would report a forward that works as one that failed.
    /// </summary>
    public IReadOnlyList<PortForward> LeftForTerminal(HostEntry server) =>
        [.. (server.Forwards ?? []).Where(forward => forward is not null && !_runner.StatusOf(server.Id, forward).IsActive)];

    // Called by the runner on a thread of its own. The login belongs to a window and to the UI thread, where it can
    // ask about a host key or a password.
    private Task<ITunnelConnection> ConnectAsync(HostEntry server, int attempt, Action<string> report, CancellationToken cancellation) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceView window = WindowFor(server.Id) ?? throw new OperationCanceledException(L.T("Login cancelled."));
            return window.ConnectTunnelAsync(server, asked: attempt == 0, report, cancellation);
        });

    // The window Start was pressed in, for as long as it is open. After that the one in front will do: what is
    // saved is the same in all of them, and what was only typed in the closed one is asked for again.
    private WorkspaceView? WindowFor(Guid server) =>
        _startedIn.TryGetValue(server, out WeakReference<WorkspaceView>? started) && started.TryGetTarget(out WorkspaceView? known) && WorkspaceView.All.Contains(known)
            ? known
            : OpenViews.Front?.Workspace;

    // The runner says that something changed on whichever thread it changed on, often several times in a row.
    // Those who listen here draw, so they are told on the UI thread, and once for all that has piled up.
    private void OnRunnerChanged()
    {
        if (Interlocked.Exchange(ref _changePosted, 1) == 1) return;

        _post(() =>
        {
            Volatile.Write(ref _changePosted, 0);
            Changed?.Invoke();
        });
    }
}
