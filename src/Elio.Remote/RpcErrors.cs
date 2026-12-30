using System.Globalization;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Remote;

/// <summary>A failure on the other side that has no type of its own here, or one whose caller has to build it from what came with it.</summary>
public sealed class RemoteFailureException(RpcError error) : IOException(error.Message)
{
    public RpcError Error { get; } = error;
}

/// <summary>
/// Exceptions across the connection. The window decides what to do by the type of an exception, so the ones it
/// decides by arrive as that type again. Those that name the server they are about are made by whoever asked,
/// which is the only one that has the server as the window knows it (see <see cref="RemoteConnector"/>).
/// </summary>
internal static class RpcErrors
{
    public const string HostKey = "hostkey";
    public const string LoginRefused = "login";
    public const string Passphrase = "passphrase";

    private const string Ftp = "ftp:";
    private const string FtpUnencrypted = "ftp.unencrypted";
    private const string SftpMissing = "sftp.missing";
    private const string RdpLogin = "rdp.login";
    private const string RdpNoAnswer = "rdp.noanswer";
    private const string RdpCertificate = "rdp.certificate";
    private const string VncLogin = "vnc.login";
    private const string VncLoginWithName = "vnc.login.name";
    private const string VncOpen = "vnc.unprotected";
    private const string VncNoAnswer = "vnc.noanswer";
    private const string Vnc = "vnc";
    private const string MacNobody = "mac.nobody";
    private const string Shell = "shell:";
    private const string KeyPassphrase = "key.passphrase";
    private const string KeyOnSecurityKey = "key.security";
    private const string Canceled = "canceled";
    private const string Io = "io";
    private const string Denied = "denied";
    private const string Invalid = "invalid";
    private const string NotSupported = "unsupported";
    private const string Timeout = "timeout";

    public static RpcError Write(Exception ex)
    {
        if (ex is RemoteFailureException passed) return passed.Error;

        var error = new RpcError
        {
            Message = ex.Message,
            Type = ex switch
            {
                FtpUnencryptedException => FtpUnencrypted,
                FtpException ftp => Ftp + ftp.Code.ToString(CultureInfo.InvariantCulture),
                SftpMissingException => SftpMissing,
                RdpLoginException => RdpLogin,
                RdpNoAnswerException => RdpNoAnswer,
                RdpCertificateRejectedException => RdpCertificate,
                VncLoginNeededException { NeedsUser: true } => VncLoginWithName,
                VncLoginNeededException => VncLogin,
                VncUnprotectedException => VncOpen,
                VncNoAnswerException => VncNoAnswer,
                VncException => Vnc,
                MacLoginWindowException => MacNobody,
                ShellFilesException shell => Shell + shell.Kind,
                SshPassPhraseNullOrEmptyException => KeyPassphrase,
                KeyOnSecurityKeyException => KeyOnSecurityKey,
                OperationCanceledException => Canceled,
                UnauthorizedAccessException => Denied,
                InvalidOperationException => Invalid,
                NotSupportedException => NotSupported,
                TimeoutException => Timeout,
                _ => Io,
            },
        };
        return error;
    }

    public static Exception Read(RpcError error) => error.Type switch
    {
        FtpUnencrypted => new FtpUnencryptedException(),
        SftpMissing => new SftpMissingException(new IOException(error.Message)),
        RdpLogin => new RdpLoginException(error.Message),
        RdpNoAnswer => new RdpNoAnswerException(new IOException(error.Message)),
        RdpCertificate => new RdpCertificateRejectedException(),
        VncLogin => new VncLoginNeededException(needsUser: false),
        VncLoginWithName => new VncLoginNeededException(needsUser: true),
        VncOpen => new VncUnprotectedException(),
        VncNoAnswer => new VncNoAnswerException(new IOException(error.Message)),
        Vnc => new VncException(error.Message),
        MacNobody => new MacLoginWindowException(),
        KeyPassphrase => new SshPassPhraseNullOrEmptyException(error.Message),
        KeyOnSecurityKey => new KeyOnSecurityKeyException(),
        string type when type.StartsWith(Shell, StringComparison.Ordinal) && Enum.TryParse(type.AsSpan(Shell.Length), out ShellFailure failure) => new ShellFilesException(failure, error.Message),
        string type when type.StartsWith(Ftp, StringComparison.Ordinal) && int.TryParse(type.AsSpan(Ftp.Length), CultureInfo.InvariantCulture, out int code) => new FtpException(error.Message, code),
        Canceled => new OperationCanceledException(error.Message),
        Denied => new UnauthorizedAccessException(error.Message),
        Invalid => new InvalidOperationException(error.Message),
        NotSupported => new NotSupportedException(error.Message),
        Timeout => new TimeoutException(error.Message),
        _ => new RemoteFailureException(error),
    };
}
