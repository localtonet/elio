using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Files;

namespace Elio.UI;

// A server's files as another user, through sudo, and the files of a server that has no SFTP. Both go through the
// server's own shell commands, in a pane that says so for as long as it is open.
public partial class WorkspaceView
{
    /// <summary>Lets a file pane lead on to the same files as another user and, where SFTP is missing, to them through shell commands.</summary>
    private static void OfferOtherWays(FilesPane pane)
    {
        // Both take a shell, which an FTP server has none of.
        FilesView view = pane.View;
        if (pane.Host.Kind == HostKind.Ssh) view.Remote.OtherUserRequested += () => _ = pane.Owner.OpenFilesAsUserAsync(pane.Host, view.Remote.CurrentPath);
        if (pane.Other is HostEntry other)
        {
            // Copying from one server to the other needs SFTP on both, so there is nothing to offer in its place here.
            if (other.Kind == HostKind.Ssh) view.Local.OtherUserRequested += () => _ = pane.Owner.OpenFilesAsUserAsync(other, view.Local.CurrentPath);
            return;
        }

        view.Remote.Failed += problem =>
        {
            if (problem is SftpMissingException)
                view.Remote.Offer(L.T("This server does not offer SFTP, but its files can also be worked on through shell commands."), L.T("Use shell commands"), () => _ = pane.Owner.OpenFilesThroughShellAsync(pane));
        };
    }

    /// <summary>Asks which user to work as, and opens the server's files as that user in a new tab, at the folder shown now.</summary>
    private async Task OpenFilesAsUserAsync(HostEntry host, string folder)
    {
        string? user = "root";
        while (true)
        {
            user = await _dialogs.AskTextAsync(L.T("Open as another user"), L.T("User on {0}, through sudo", host.Name), user, L.T("Open"));
            if (user is null) return;
            if (ShellSudo.IsValidUser(user)) break;

            await _dialogs.ShowMessageAsync(L.T("Open as another user"), L.T("This is not a user name that can be used here."));
        }

        if (!await EnsureSecretsAsync(host)) return;

        AddTab(CreateShellFilesPane(host, new ShellSudo(user), folder.Length > 0 ? folder : null));
        LayoutChanged();
    }

    /// <summary>Puts the files of a server without SFTP, reached through its shell commands, where the pane is that could not open them.</summary>
    private async Task OpenFilesThroughShellAsync(FilesPane pane)
    {
        if (!await CanCloseAsync([pane]) || !await EnsureSecretsAsync(pane.Host)) return;

        // The pane or its tab may have been closed while a question was open.
        if (!_tabs.Contains(pane.Tab) || !pane.Tab.AllPanes.Contains(pane)) return;
        await ReplaceFilesAsync(pane, CreateShellFilesPane(pane.Host, null, null));
    }

    /// <param name="sudo">
    /// Who to work as, or null for the user who logs in. The password sudo wants is kept in it and nowhere else, so it goes
    /// when the pane does. A layout that is saved with this pane in it brings back the usual one, as the user who logs in.
    /// </param>
    private FilesPane CreateShellFilesPane(HostEntry host, ShellSudo? sudo, string? path)
    {
        FilesView? view = null;
        void Report(string text, Uri? url) => Dispatcher.UIThread.Post(() => view?.Remote.ShowNotice(text));

        // A Localtonet device is logged in to with a name that is no account's.
        string login = host.Localtonet ? string.Empty : Resolve(host).User;
        string note = sudo is not null ? L.T("Working as {0} on {1}, through sudo.", sudo.User, host.Name)
            : login.Length > 0 ? L.T("Working as {0} on {1}, through shell commands: the server has no SFTP.", login, host.Name)
            : L.T("Working on {0} through shell commands: the server has no SFTP.", host.Name);

        // The name is what the editor puts before the path of a file, and folders gone to often are kept for each user.
        string name = sudo is null ? host.Name : $"{sudo.User}@{host.Name}";
        string key = sudo is null ? host.Id.ToString("N") : $"{host.Id:N}:{sudo.User}";
        var server = new FileServer(name, static _ => throw new NotSupportedException(), Key: key)
        {
            Shell = new ShellAccess(cancellation => ConnectShellFilesAsync(host, sudo, Report, cancellation), note),
        };

        view = new FilesView(server, null, _dialogs);
        var pane = new FilesPane(host, view) { Owner = this, OtherUser = sudo?.User };
        view.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        ListenToSides(pane);
        OfferOtherWays(pane);

        _ = view.StartAsync(connect: true, connectOther: true, path);
        return pane;
    }

    // Asks on the UI thread, because the transfer queue calls this from its own.
    private Task<ShellConnection> ConnectShellFilesAsync(HostEntry host, ShellSudo? sudo, Action<string, Uri?> report, CancellationToken cancellation) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            string? password = null;
            ShellConnection connection = await WithLoginChecksAsync(host, () => { }, report, (path, policy) =>
            {
                // What logs in to a Localtonet device is a ticket for that one connection and nobody's password, so sudo is
                // never given it. Nor is it given what opens a private key: an endpoint keeps that apart from a password.
                password = host.Localtonet ? null : path[^1].Password;
                return ShellConnection.ConnectAsync(path, policy, sudo, cancellation);
            }, cancellation);

            try
            {
                await OpenShellFilesAsync(connection, host, sudo, password, cancellation);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        });

    /// <summary>
    /// Runs the first command, which finds out whether sudo wants a password. If so it gets the one the server was logged
    /// in to with, since that is the one most servers ask for, and only where there is none or it was not accepted is the user
    /// asked. No password is tried twice by itself: a server locks an account after a few wrong ones.
    /// </summary>
    private async Task OpenShellFilesAsync(ShellConnection connection, HostEntry host, ShellSudo? sudo, string? password, CancellationToken cancellation)
    {
        while (true)
        {
            try
            {
                // Given up while a question was open: what was answered is there for whoever connects next.
                cancellation.ThrowIfCancellationRequested();
                await connection.OpenAsync(cancellation);
                return;
            }
            catch (ShellFilesException ex) when (sudo is not null && ex.Kind is ShellFailure.SudoPasswordNeeded or ShellFailure.SudoPasswordWrong)
            {
                if (password is not null && !sudo!.HasPassword)
                {
                    sudo.UsePassword(password);
                    continue;
                }

                string whose = L.T("That is usually your own password there and not the one of {0}. It is kept until this pane is closed, and it is not saved.", sudo!.User);
                SecretAnswer? answer = await _dialogs.AskSecretAsync(L.T("Password for sudo on {0}", host.Name), $"{ex.Message} {whose}", offerRemember: false);
                sudo.UsePassword((answer ?? throw new OperationCanceledException(L.T("Login cancelled."))).Secret);
            }
        }
    }

    // What stopping transfers costs. Over SFTP a file carries on from where it was; through shell commands it cannot.
    private static string StoppingText(IEnumerable<ContentPane> panes, int running) =>
        panes.OfType<FilesPane>().Any(p => !p.View.Queue.CanPause && p.View.Queue.Jobs.Any(j => !j.IsFinished))
            ? L.T("{0} transfers will be stopped. Files that are not finished will have to start over.", running)
            : L.T("{0} transfers will be stopped. Unfinished files can be resumed later.", running);
}
