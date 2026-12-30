using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

// A tunnel is a server's port forwards on a connection of their own, without a terminal. The tunnels belong to the
// app (see AppTunnels), but logging in is a window's work: it knows the passwords typed into it and has the dialogs
// to ask with. So a tunnel is logged in here, by the same steps as a terminal.
public partial class WorkspaceView
{
    // The servers this window has looked up passwords for on behalf of a tunnel.
    private readonly HashSet<Guid> _tunnelLogins = [];

    /// <summary>
    /// Logs in to a server for its tunnels exactly as a terminal to it is logged in: over the same path of jump hosts
    /// and proxy, with the same saved passwords and keys, the same check of the host key, and the same questions,
    /// asked in this window.
    /// </summary>
    /// <param name="asked">
    /// Whether the user has just pressed Start. Otherwise a lost connection is being got back, which may happen with
    /// nobody watching.
    /// </param>
    /// <param name="report">Takes what the login is doing, to be shown while it lasts.</param>
    internal async Task<ITunnelConnection> ConnectTunnelAsync(HostEntry host, bool asked, Action<string> report, CancellationToken cancellation)
    {
        if (host.Kind != HostKind.Ssh) throw new NotSupportedException(L.T("This version of Elio cannot open this kind of connection."));

        // As for a restored tab: nothing opens the browser by itself.
        if (host.Localtonet && !asked && KnownSecret(host) is null) throw new OperationCanceledException(L.T("The connection to {0} needs approval in the browser.", host.Name));

        // When Start was pressed, passwords are fetched from a password manager and missing ones asked for, as when
        // a terminal is opened. A try to get a connection back goes on with what this window already has, like a
        // terminal's. Unless this window never logged in for the tunnel, because the one that did was closed since:
        // then a password that is kept as a reference to a password manager has not been fetched here, and the
        // reference itself would be sent as the password.
        bool first = _tunnelLogins.Add(host.Id);
        bool ready = asked ? await EnsureSecretsAsync(host) : !first || await FetchManagedSecretsAsync(host);
        if (!ready)
        {
            _tunnelLogins.Remove(host.Id);
            throw new OperationCanceledException(L.T("Login cancelled."));
        }

        return await WithLoginChecksAsync<ITunnelConnection>(
            host,
            () => { },
            (text, _) => report(text),
            async (path, policy) =>
            {
                // The tunnel may have been stopped while a question was on screen. Its answer then starts nothing.
                cancellation.ThrowIfCancellationRequested();
                return await AppServices.Connect.TunnelAsync(path, policy, cancellation);
            },
            cancellation);
    }

    /// <summary>
    /// Asks before Elio closes while tunnels run, if the user wants to be asked about open connections. The tunnels
    /// are in no window, so they are asked about apart from what <see cref="ConfirmCloseAllAsync"/> asks.
    /// False when Elio is to stay open.
    /// </summary>
    /// <param name="beforeAsking">Run before the question, if there is one: the window comes forward for it.</param>
    public async Task<bool> ConfirmStoppingTunnelsAsync(Action? beforeAsking = null)
    {
        AppTunnels tunnels = AppServices.Tunnels;
        if (!tunnels.AsksBeforeClosing) return true;

        beforeAsking?.Invoke();
        return await _dialogs.ConfirmAsync(
            L.T("Close Elio?"),
            L.T("Port forwards that are running: {0}. Closing Elio stops them. Settings has a switch for this question.", tunnels.Running),
            L.T("Close"),
            danger: true,
            onTop: true);
    }
}
