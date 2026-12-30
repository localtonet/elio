using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Files;

namespace Elio.UI;

// An FTP server has files and nothing else, so opening one opens its file pane. Who answers there is less certain than over
// SSH: its certificate may be one that nobody vouches for, or there may be none at all.
public partial class WorkspaceView
{
    // What is remembered of a server that encrypts nothing, in the place where others have the fingerprint of their
    // certificate.
    private const string NoEncryption = "no encryption";

    /// <summary>Whether a server has files to be opened: over SFTP, which comes with SSH, or over FTP.</summary>
    internal static bool HasFiles(HostEntry host) => host.Kind is HostKind.Ssh or HostKind.Ftp;

    /// <summary>A server as its side of a file pane knows it.</summary>
    /// <param name="report">Where to show how far connecting has come.</param>
    private FileServer FilesOf(HostEntry host, Action<string, Uri?> report)
    {
        string key = host.Id.ToString("N");
        if (host.Kind != HostKind.Ftp)
            return new FileServer(host.Name, async cancellation => await ConnectFilesAsync(host, report, cancellation), (command, cancellation) => RunFilesCommandAsync(host, report, command, cancellation), key);

        // The same logins for looking around and for moving files. No command can be run on such a server.
        if (AppServices.Connect.SharesFtpLogins)
            return new FileServer(host.Name, cancellation => ConnectFtpAsync(host, AppServices.Connect.FtpAsync, cancellation), Key: key);

        var server = new FtpSharing(cancellation => ConnectFtpAsync(host, DirectFtpAsync, cancellation));
        return new FileServer(host.Name, async cancellation => await server.ConnectAsync(cancellation), Key: key);
    }

    // Asks on the UI thread, because the transfer queue calls this from its own.
    private Task<T> ConnectFtpAsync<T>(HostEntry host, Func<FtpTarget, CancellationToken, Task<(T, HostKeyInfo?)>> connect, CancellationToken cancellation) =>
        Dispatcher.UIThread.InvokeAsync(() => WithFtpChecksAsync(host, connect, cancellation));

    private static async Task<(FtpConnection, HostKeyInfo?)> DirectFtpAsync(FtpTarget target, CancellationToken cancellation)
    {
        FtpConnection connection = await FtpConnection.ConnectAsync(target, cancellation);
        return (connection, connection.Certificate);
    }

    /// <summary>Connects, stopping to ask the user about a certificate nobody vouches for, about a server without encryption, and about a login that was refused.</summary>
    private async Task<T> WithFtpChecksAsync<T>(HostEntry host, Func<FtpTarget, CancellationToken, Task<(T, HostKeyInfo?)>> connect, CancellationToken cancellation)
    {
        Guid id = ServerSecrets.PasswordId(host);
        var place = new SshEndpoint(host.Address, host.Port, host.User);
        while (true)
        {
            string? kept = KnownSecret(host);
            var target = new FtpTarget
            {
                Host = host.Address,
                Port = host.Port,
                User = host.User,
                Password = await PasswordToSendAsync(kept, cancellation),
                Encryption = host.Ftp?.Encryption ?? FtpEncryption.WhenOffered,
                Charset = Charsets.Find(host.Charset),
                AllowUnencrypted = GoesWithoutEncryption(place),
                Trust = IsTrusted,
            };

            try
            {
                var (connection, certificate) = await connect(target, cancellation);
                Store(id);

                // Remembered also where nobody had to be asked, so that it stands out if the server has another one day, or none.
                if (certificate is { } shown && AppServices.KnownHosts.Check(place.Host, place.Port, shown.Fingerprint) != HostKeyStatus.Trusted)
                    AppServices.KnownHosts.Trust(place.Host, place.Port, shown.Algorithm, shown.Fingerprint);
                return connection;
            }
            catch (HostKeyRejectedException rejected)
            {
                // The connection stops first and the question comes after, so that the server does not give up meanwhile.
                if (!await ConfirmHostKeyOnceAsync(rejected.Endpoint, rejected.Key)) throw new OperationCanceledException(L.T("The server's certificate was not accepted."));
            }
            catch (FtpUnencryptedException)
            {
                if (!await ConfirmNoEncryptionAsync(place, host.Name)) throw;
            }
            catch (LoginRefusedException refused) when (host.User.Length > 0)
            {
                // Servers say no in this way to a wrong password, but also when somebody is logged in too often. So the user
                // gets to see their words, and can send the same password once more.
                Refuse(id, kept ?? string.Empty);
                if (!await AskSecretAsync(host, refused.Message)) throw new OperationCanceledException(L.T("Login cancelled."));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // The words the system has for that are in English, and the pane shows them.
                throw new OperationCanceledException(L.T("Login cancelled."), cancellation);
            }
        }
    }

    // Whether it was agreed before that nothing is encrypted on the way to this server.
    private static bool GoesWithoutEncryption(SshEndpoint place) => AppServices.KnownHosts.Fingerprint(place.Host, place.Port) == NoEncryption;

    /// <summary>
    /// A server that does not encrypt has nothing to show who it is either. That is asked about like a key seen for the first
    /// time, before any password goes there, and the answer is remembered where the keys are.
    /// </summary>
    private async Task<bool> ConfirmNoEncryptionAsync(SshEndpoint place, string name)
    {
        await _hostKeyQuestion.WaitAsync();
        try
        {
            if (GoesWithoutEncryption(place)) return true;

            bool encrypted = AppServices.KnownHosts.Fingerprint(place.Host, place.Port) is not null;
            if (!await (encrypted
                ? _dialogs.ConfirmAsync(
                    L.T("Encryption no longer offered"),
                    L.T("The connection to {0} was encrypted before, and the server does not offer that any more. This is normal if its settings were changed; otherwise another computer may be answering in its place, or someone may be intercepting the connection.", name),
                    L.T("Connect anyway"),
                    danger: true)
                : _dialogs.ConfirmAsync(
                    L.T("Connecting without encryption"),
                    L.T("{0} offers no encryption. Everyone on the way to it can read the password and the files, and nothing shows that it is the right server.\n\nContinue if you expected this.", name),
                    L.T("Connect anyway"))))
            {
                return false;
            }

            AppServices.KnownHosts.Trust(place.Host, place.Port, "ftp", NoEncryption);
            return true;
        }
        finally
        {
            _hostKeyQuestion.Release();
        }
    }
}
