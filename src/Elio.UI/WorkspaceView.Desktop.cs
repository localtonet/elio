using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Rdp;

namespace Elio.UI;

// The Remote Desktop of a computer reached by SSH, a Localtonet device among them. The desktop's port is asked for
// through the SSH connection, so the computer needs no port of its own open for it.
public partial class WorkspaceView
{
    /// <param name="askLogin">Show the login and the port even when they are saved, to open with others.</param>
    public async Task OpenDesktopAsync(HostEntry host, bool askLogin = false)
    {
        if (host.Kind != HostKind.Ssh || RdpSupport.Connector is null || !await EnsureSecretsAsync(host)) return;

        AddTab(CreateDesktopPane(host, interactive: true, askLogin));
        LayoutChanged();
    }

    private RdpPane CreateDesktopPane(HostEntry host, bool interactive, bool askLogin = false)
    {
        var pane = new RdpPane(host) { Owner = this, Tunneled = true };
        pane.View.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        pane.CloseButton.Click += (_, _) => _ = pane.Owner.ClosePaneAsync(pane.Tab, pane);

        // A restored tab asks for nothing by itself.
        bool approval = host.Localtonet && KnownSecret(host) is null;
        if (interactive || (DesktopLoginOf(host) is not null && !approval && !MissingSecrets(host).Any())) _ = ConnectDesktopAsync(pane, interactive, askLogin ? DesktopLoginOf(host) : null);
        else pane.ShowStatus(
            approval ? L.T("The connection to {0} needs approval in the browser.", host.Name) : L.T("A password is needed for {0}.", host.Name),
            L.T("Connect"),
            () => _ = pane.Owner.ConnectDesktopAsync(pane, interactive: true));
        return pane;
    }

    /// <param name="change">The login and the port to show, to be changed or put right. Null asks only where none are known.</param>
    private async Task ConnectDesktopAsync(RdpPane pane, bool interactive, DesktopLogin? change = null)
    {
        HostEntry host = pane.Host;
        void Offer(string message, DesktopLogin? change = null) => pane.ShowStatus(message, L.T("Reconnect"), () => _ = pane.Owner.ConnectDesktopAsync(pane, interactive: true, change));

        await pane.EndSessionAsync();
        if (RdpSupport.Connector is not { } connector)
        {
            pane.ShowStatus(L.T("Remote Desktop is not available on this device yet."));
            return;
        }

        Guid id = DesktopLogin.SecretId(host.Id);
        DesktopLogin? login = DesktopLoginOf(host);
        if ((interactive && !await EnsureSecretsAsync(host)) || ((login is null || change is not null) && (!interactive || (login = await AskDesktopLoginAsync(host, change ?? DesktopLogin.Read(KeptUnder(id)))) is null)))
        {
            Offer(L.T("A password is needed for {0}.", host.Name));
            return;
        }

        var cancel = new CancellationTokenSource();
        pane.ConnectCancel = cancel;
        void Waiting(string text) => pane.ShowStatus(text, L.T("Give up"), () => cancel.Cancel());
        Waiting(L.T("Connecting to {0}...", host.Name));

        SshTunnel? tunnel = null;

        // Whether the desktop got as far as showing its certificate.
        bool answered = false;
        try
        {
            string password = await PasswordManagers.ResolveStoredAsync(login.Password, cancel.Token) ?? login.Password;

            tunnel = await WithLoginChecksAsync(
                host,
                () => { },
                (text, _) => Dispatcher.UIThread.Post(() => { if (pane.ConnectCancel == cancel && pane.Session is null) Waiting(text); }),
                (path, policy) => SshTunnel.OpenAsync(path, policy, login.Port, cancel.Token),
                cancel.Token);

            // A pane not yet laid out has no size. The view asks for its real one once it has.
            (int width, int height) = pane.View.Bounds is { Width: >= 200, Height: >= 200 } bounds ? RdpView.DesktopSize(bounds.Size, AppServices.MobileLayout) : (1280, 800);
            var target = new RdpTarget("127.0.0.1", tunnel.LocalPort, login.User, password, width & ~1, height)
            {
                Connect = tunnel.ConnectAsync,
                Clipboard = true,
                Sound = true,

                // The way there is the SSH connection, whose other end was already checked, and Linux needs this.
                AllowWithoutNla = true,
            };

            IRdpSession session = await connector.ConnectAsync(
                target,
                fingerprint =>
                {
                    answered = true;
                    return pane.Owner.TrustDesktopAsync(host, login.Port, fingerprint);
                },
                cancel.Token);
            Store(id);
            if (cancel.IsCancellationRequested)
            {
                await session.DisposeAsync();
                return;
            }

            pane.Session = session;
            pane.Tunnel = tunnel;
            tunnel = null;
            pane.View.Attach(session);
            session.Start();
            pane.HideStatus();
            if (pane.Tab?.Active == pane) pane.View.Focus();
            _ = WatchRdpAsync(pane, session, message => Offer(message));
        }
        catch (RdpLoginException ex)
        {
            Offer(ex.Message, change: RefusedDesktop(id, login));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Given up, or the pane was closed.
            Offer(L.T("Connection closed."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Offer(tunnel is not null && ex is RdpNoAnswerException
                ? L.T("Nothing answers Remote Desktop on {0}. On Windows, turn it on under Settings > System > Remote Desktop (Windows Home does not have it). On Linux, install a Remote Desktop server such as xrdp.", host.Name) + "\n" + ErrorText.Of(ex)
                : L.T("Could not open: {0}", ErrorText.Of(ex)),

                // Failed before the desktop showed who it is: the port or the login may be what is wrong.
                change: tunnel is not null && !answered ? login : null);
        }
        finally
        {
            tunnel?.Dispose();
        }
    }

    // The certificate is remembered under the computer's own name: the address connected to here says nothing of it.
    private Task<bool> TrustDesktopAsync(HostEntry host, int port, string fingerprint) =>
        Dispatcher.UIThread.InvokeAsync(() => ConfirmHostKeyOnceAsync(
            new SshEndpoint(host.Localtonet ? host.Address.Replace(' ', '-') + ".localtonet" : host.Address, port, host.User),
            new HostKeyInfo("rdp-tls", fingerprint)));

    private DesktopLogin? DesktopLoginOf(HostEntry host) => DesktopLogin.Read(SecretOf(DesktopLogin.SecretId(host.Id)));

    // What the form holds after a desktop has turned down its login: the port and the user as they were, with the password
    // that is saved.
    private DesktopLogin RefusedDesktop(Guid id, DesktopLogin login)
    {
        Refuse(id, login.Write());
        return login with { Password = DesktopLogin.Read(KeptUnder(id))?.Password ?? string.Empty };
    }

    // The desktop has its own login, apart from the one that opened the way to it.
    private async Task<DesktopLogin?> AskDesktopLoginAsync(HostEntry host, DesktopLogin? before)
    {
        // A device that runs its shells as whoever started it says only "device".
        string user = host.Localtonet ? (host.User == "device" ? string.Empty : host.User) : Resolve(host).User;
        CredentialField[] fields =
        [
            new(L.T("User name"), Secret: false, before?.User ?? user),
            new(L.T("Password"), Secret: true, before?.Password),
            new(L.T("Port"), Secret: false, (before?.Port ?? DesktopLogin.UsualPort).ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ];

        DesktopLogin? login = null;
        CredentialAnswer? answer = null;
        while (login is null)
        {
            answer = await _dialogs.AskCredentialsAsync(
                host.Name,
                L.T("The user name and password of that computer."),
                fields,
                AppServices.Vault.IsAvailable,
                remembered: true,
                confirm: L.T("Connect"));
            if (answer is null) return null;

            // A port that is none brings the form back with what was typed.
            if (DesktopLogin.PortFrom(answer.Values[2]) is int port) login = new(answer.Values[0], answer.Values[1], port);
            else fields = [.. fields.Select((field, i) => field with { Value = answer.Values[i] })];
        }

        Remember(DesktopLogin.SecretId(host.Id), login.Write(), answer!.Remember);
        return login;
    }
}
