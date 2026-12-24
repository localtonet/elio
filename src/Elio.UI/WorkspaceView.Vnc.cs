using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

// A desktop over VNC is shown the way a Remote Desktop session is. VNC encrypts nothing, so besides being a server of its
// own it can be opened on an SSH server or a Localtonet device, whose connection then carries it.
public partial class WorkspaceView
{
    // What is remembered of a server that asks for no password, in the place where others have the fingerprint of their
    // key. Agreed to for the way through SSH it does not count for the other: on that one anybody in between could be the
    // server.
    private const string NoPassword = "no password", NoPasswordThroughSsh = "no password, through SSH", AsksForPassword = "asks for a password";

    /// <summary>Opens the desktop that a VNC server on this SSH server or Localtonet device shows.</summary>
    public async Task OpenVncAsync(HostEntry host)
    {
        if (host.Kind != HostKind.Ssh || !await EnsureSecretsAsync(host)) return;

        AddTab(CreateVncPane(host, interactive: true));
        LayoutChanged();
    }

    private RdpPane CreateVncPane(HostEntry host, bool interactive)
    {
        var pane = new RdpPane(host) { Owner = this, Vnc = true, Tunneled = host.Kind == HostKind.Ssh };

        // Many of these servers keep the size they have, so they are often shown a little smaller or larger than they are.
        RenderOptions.SetBitmapInterpolationMode(pane.View, BitmapInterpolationMode.HighQuality);
        pane.View.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        pane.CloseButton.Click += (_, _) => _ = pane.Owner.ClosePaneAsync(pane.Tab, pane);

        // A restored tab asks for nothing by itself.
        bool approval = host.Localtonet && KnownSecret(host) is null;
        bool ready = pane.Tunneled
            ? VncLoginOf(host) is not null && !approval && !MissingSecrets(host).Any()
            : KnownSecret(host) is not null || MayGoWithoutPassword(VncPlace(host, host.Port), throughSsh: false);
        if (interactive || ready) _ = ConnectVncAsync(pane, interactive, interactive ? VncLoginOf(host) : null);
        else pane.ShowStatus(
            approval ? L.T("The connection to {0} needs approval in the browser.", host.Name) : L.T("A password is needed for {0}.", host.Name),
            L.T("Connect"),
            () => _ = pane.Owner.ConnectVncAsync(pane, interactive: true));
        return pane;
    }

    /// <param name="change">Through SSH, the port and the login to show, to be changed or put right. Null asks only where none are known.</param>
    private async Task ConnectVncAsync(RdpPane pane, bool interactive, DesktopLogin? change = null)
    {
        HostEntry host = pane.Host;
        void Offer(string message, DesktopLogin? change = null) => pane.ShowStatus(message, L.T("Reconnect"), () => _ = pane.Owner.ConnectVncAsync(pane, interactive: true, change));

        await pane.EndSessionAsync();

        // A server of its own says itself whether it wants a password, and is asked about then. Through SSH the port has
        // to be known first, so the password is asked for along with it.
        Guid id = pane.Tunneled ? DesktopLogin.VncSecretId(host.Id) : ServerSecrets.PasswordId(host);
        var login = new DesktopLogin(host.User, KnownSecret(host) ?? string.Empty, host.Port);
        if (pane.Tunneled)
        {
            DesktopLogin? kept = VncLoginOf(host);
            if ((interactive && !await EnsureSecretsAsync(host)) || ((kept is null || change is not null) && (!interactive || (kept = await AskVncLoginAsync(host, change ?? DesktopLogin.Read(KeptUnder(id)))) is null)))
            {
                Offer(L.T("A password is needed for {0}.", host.Name));
                return;
            }

            login = kept;
        }

        var cancel = new CancellationTokenSource();
        pane.ConnectCancel = cancel;
        void Waiting(string text) => pane.ShowStatus(text, L.T("Give up"), () => cancel.Cancel());
        Waiting(L.T("Connecting to {0}...", host.Name));

        SshTunnel? tunnel = null;
        try
        {
            if (pane.Tunneled)
            {
                tunnel = await WithLoginChecksAsync(
                    host,
                    () => { },
                    (text, _) => Dispatcher.UIThread.Post(() => { if (pane.ConnectCancel == cancel && pane.Session is null) Waiting(text); }),
                    (path, policy) => SshTunnel.OpenAsync(path, policy, login.Port, cancel.Token),
                    cancel.Token);
            }

            SshEndpoint place = VncPlace(host, login.Port);
            var target = new VncTarget(tunnel is null ? host.Address : "127.0.0.1", tunnel?.LocalPort ?? login.Port)
            {
                Connect = tunnel is null ? null : tunnel.ConnectAsync,
                User = login.User,
                Password = await PasswordToSendAsync(login.Password, cancel.Token),
                AllowUnprotected = MayGoWithoutPassword(place, pane.Tunneled),

                // A phone's clipboard is not shared with a desktop. What is on it is typed there instead.
                Clipboard = !AppServices.MobileLayout,
            };

            VncSession? session = null;
            while (session is null)
            {
                try
                {
                    session = await VncConnector.ConnectAsync(target, cancel.Token);
                }
                catch (VncUnprotectedException ex) when (interactive)
                {
                    // One that was turned down is not sent by itself, but there is one.
                    bool passwordKnown = target.Password is not null || (!pane.Tunneled && KeptUnder(id) is { Length: > 0 });
                    if (!await pane.Owner.ConfirmNoPasswordAsync(place, host.Name, pane.Tunneled, passwordKnown))
                    {
                        Offer(ex.Message);
                        return;
                    }

                    target = target with { AllowUnprotected = true };
                }
                catch (VncLoginNeededException ex) when (interactive && !pane.Tunneled && !ex.NeedsUser)
                {
                    if (!await AskSecretAsync(host, L.T("Password")))
                    {
                        Offer(L.T("A password is needed for {0}.", host.Name));
                        return;
                    }

                    login = login with { Password = KnownSecret(host) ?? string.Empty };
                    target = target with { Password = await PasswordToSendAsync(login.Password, cancel.Token) };
                }
            }

            Store(id);
            if (cancel.IsCancellationRequested) await session.DisposeAsync();
            cancel.Token.ThrowIfCancellationRequested();

            // Agreed to while it had none. Should the password be gone again one day, that is asked about anew.
            if (!session.Unprotected && MayGoWithoutPassword(place, throughSsh: true)) AppServices.KnownHosts.Trust(place.Host, place.Port, "vnc", AsksForPassword);

            pane.Session = session;
            pane.Tunnel = tunnel;
            tunnel = null;
            pane.View.Attach(session);
            pane.ShowStatus(L.T("Connecting to {0}...", host.Name), L.T("Give up"), () => _ = EndAsync());
            session.FrameChanged += Arrived;
            if (target.Clipboard) ShareText(pane, session);
            session.Start();
            if (pane.Tab?.Active == pane) pane.View.Focus();
            _ = WatchRdpAsync(pane, session, message => Offer(message));

            async Task EndAsync()
            {
                await pane.EndSessionAsync();
                Offer(L.T("Connection closed."));
            }

            // The wait is over with the first picture, before which there can be a pointer.
            void Arrived()
            {
                if (!session.HasPicture) return;
                session.FrameChanged -= Arrived;
                Dispatcher.UIThread.Post(() =>
                {
                    if (pane.Session == session) pane.HideStatus();
                });
            }
        }
        catch (VncLoginNeededException ex)
        {
            Offer(
                !ex.NeedsUser ? L.T("A password is needed for {0}.", host.Name)
                : pane.Tunneled ? L.T("The server asks for a user name as well as a password.")
                : L.T("The server asks for a user name as well as a password.") + " " + L.T("Enter the user name in its settings and open it again."),
                change: login);
        }
        catch (RdpLoginException ex)
        {
            if (pane.Tunneled)
            {
                Offer(ex.Message, change: RefusedDesktop(id, login));
            }
            else
            {
                Refuse(id, login.Password);
                Offer(ex.Message);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Given up, or the pane was closed.
            Offer(L.T("Connection closed."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Offer(tunnel is not null && ex is VncNoAnswerException
                ? L.T("Nothing answers VNC on {0}. Check that a VNC server is running there, and its port: 5901 for display :1. On a Mac, turn on Screen Sharing under System Settings > General > Sharing.", host.Name)
                : L.T("Could not open: {0}", ErrorText.Of(ex)),

                // The way there is open, so it is the port or the login that may be wrong.
                change: tunnel is not null ? login : null);
        }
        finally
        {
            tunnel?.Dispose();
        }
    }

    // What the vault keeps can be a reference to a password manager. No password at all is null, for the server to be
    // left again if it wants one.
    private static async Task<string?> PasswordToSendAsync(string? kept, CancellationToken cancellation) =>
        string.IsNullOrEmpty(kept) ? null : await PasswordManagers.ResolveStoredAsync(kept, cancellation) ?? kept;

    // Remembered under the computer's own name also where the way leads through SSH: the address connected to then says
    // nothing of it.
    private static SshEndpoint VncPlace(HostEntry host, int port) =>
        new(host.Localtonet ? host.Address.Replace(' ', '-') + ".localtonet" : host.Address, port, host.User);

    // Whether it was agreed before that this server lets anyone in.
    private static bool MayGoWithoutPassword(SshEndpoint place, bool throughSsh) =>
        AppServices.KnownHosts.Fingerprint(place.Host, place.Port) is { } known && (known == NoPassword || (throughSsh && known == NoPasswordThroughSsh));

    /// <summary>
    /// A server that asks for no password has nothing to show who it is either. That is asked about like a key seen for the
    /// first time, and the answer is remembered where the keys are.
    /// </summary>
    /// <param name="passwordKnown">There is a password for it, so it has asked for one before.</param>
    private async Task<bool> ConfirmNoPasswordAsync(SshEndpoint place, string name, bool throughSsh, bool passwordKnown)
    {
        await _hostKeyQuestion.WaitAsync();
        try
        {
            if (MayGoWithoutPassword(place, throughSsh)) return true;

            bool changed = passwordKnown || AppServices.KnownHosts.Fingerprint(place.Host, place.Port) == AsksForPassword;
            if (!await (changed
                ? _dialogs.ConfirmAsync(
                    L.T("Password no longer asked for"),
                    L.T("{0} should ask for a password, but its VNC server lets anyone in. This is normal if its settings were changed; otherwise another computer may be answering in its place, or someone may be intercepting the connection.", name),
                    L.T("Connect anyway"),
                    danger: true)
                : _dialogs.ConfirmAsync(
                    L.T("Connecting for the first time"),
                    L.T("The VNC server on {0} does not ask for a password. Everyone who can reach it can see and use that desktop, and nothing shows that it is the right one.\n\nContinue if you expected this.", name),
                    L.T("Trust and connect"))))
            {
                return false;
            }

            AppServices.KnownHosts.Trust(place.Host, place.Port, "vnc", throughSsh ? NoPasswordThroughSsh : NoPassword);
            return true;
        }
        finally
        {
            _hostKeyQuestion.Release();
        }
    }

    private DesktopLogin? VncLoginOf(HostEntry host) => DesktopLogin.Read(SecretOf(DesktopLogin.VncSecretId(host.Id)));

    private async Task<DesktopLogin?> AskVncLoginAsync(HostEntry host, DesktopLogin? before)
    {
        CredentialField[] fields =
        [
            new(L.T("Password"), Secret: true, before?.Password, Optional: true),
            new(L.T("User name"), Secret: false, before?.User, Optional: true, Placeholder: L.T("Only for a Mac")),
            new(L.T("Port"), Secret: false, (before?.Port ?? DesktopLogin.UsualVncPort).ToString(CultureInfo.InvariantCulture)),
        ];

        DesktopLogin? login = null;
        CredentialAnswer? answer = null;
        while (login is null)
        {
            answer = await _dialogs.AskCredentialsAsync(
                host.Name,
                L.T("The password of the VNC server on that computer. Leave it empty if there is none. The port is 5900 plus the number of the display: 5901 for display :1."),
                fields,
                AppServices.Vault.IsAvailable,
                remembered: true,
                confirm: L.T("Connect"));
            if (answer is null) return null;

            // A port that is none brings the form back with what was typed.
            if (DesktopLogin.PortFrom(answer.Values[2]) is int port) login = new(answer.Values[1], answer.Values[0], port);
            else fields = [.. fields.Select((field, i) => field with { Value = answer.Values[i] })];
        }

        Remember(DesktopLogin.VncSecretId(host.Id), login.Write(), answer!.Remember);
        return login;
    }

    // Text copied on either computer can be pasted on the other, but only while the desktop is what is being worked in.
    // What is copied here for something else stays here. And VNC cannot show who the server is, so one in a tab that
    // nobody looks at has no say in what is on the clipboard here.
    private static void ShareText(RdpPane pane, VncSession session)
    {
        const int JustNow = 2000;
        bool working = false, reading = false;
        long worked = 0;
        uint seen = 0;
        string? last = null;

        async Task OfferAsync(uint copy)
        {
            if (reading || TopLevel.GetTopLevel(pane.View)?.Clipboard is not { } clipboard) return;
            reading = true;
            try
            {
                string? text = (await clipboard.TryGetTextAsync())?.Replace("\r\n", "\n");
                seen = copy;
                if (string.IsNullOrEmpty(text) || text == last || pane.Session != session) return;
                last = text;
                session.SetClipboard(text);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Another program has the clipboard open. Windows is asked again shortly, others when the desktop is next
                // turned to.
            }
            finally
            {
                reading = false;
            }
        }

        async Task TakeAsync()
        {
            string? text = session.TakeClipboard()?.Replace("\r\n", "\n");
            if (string.IsNullOrEmpty(text) || Environment.TickCount64 - worked > JustNow || TopLevel.GetTopLevel(pane.View)?.Clipboard is not { } clipboard) return;
            try
            {
                last = text;
                await clipboard.SetTextAsync(OperatingSystem.IsWindows() ? text.Replace("\n", "\r\n") : text);
                if (OperatingSystem.IsWindows()) seen = GetClipboardSequenceNumber();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Lost to whoever has the clipboard open; copying again on the desktop sends it again.
            }
        }

        void Look()
        {
            bool before = working;
            working = pane.View.IsFocused && TopLevel.GetTopLevel(pane.View) is { } top && top is not Window { IsActive: false };
            if (!working) return;
            worked = Environment.TickCount64;

            // Windows says cheaply whether something was copied. Elsewhere the clipboard is read when the desktop is
            // turned to, since until then nothing can have been copied in another program.
            uint copy = OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;
            if (OperatingSystem.IsWindows() ? copy != seen : !before) _ = OfferAsync(copy);
        }

        session.ClipboardReceived += () => Dispatcher.UIThread.Post(() => _ = TakeAsync());
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (pane.Session != session) timer.Stop();
            else Look();
        };
        timer.Start();
    }
}
