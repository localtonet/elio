using System.Text;
using Elio.Core;

namespace Elio.Connections;

/// <summary>Where an FTP server is, how to log in there, and what the user has agreed to about it.</summary>
/// <remarks>Not a record: those print every member they have, the password with them.</remarks>
public sealed class FtpTarget
{
    public required string Host { get; init; }
    public required int Port { get; init; }

    /// <summary>Empty logs in the way that is open to anyone, without a password.</summary>
    public string User { get; init; } = string.Empty;

    public string? Password { get; init; }
    public FtpEncryption Encryption { get; init; }

    /// <summary>The character set the server has its names in. Null leaves it to Elio to find out.</summary>
    public Encoding? Charset { get; init; }

    /// <summary>Whether to go on without encryption where the server offers none.</summary>
    public bool AllowUnencrypted { get; init; }

    /// <summary>Whether a certificate that this computer cannot vouch for is the server's. Where nobody says so, it is not.</summary>
    public HostKeyPolicy? Trust { get; init; }

    /// <summary>How long the server may take for each of its answers.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The ways to encrypt, one after the other, where they are not to be those that suit this system.</summary>
    internal FtpWay[]? Ways { get; init; }

    /// <summary>The server as exceptions name it, which end up in logs and messages.</summary>
    internal SshEndpoint Endpoint => new(Host, Port, User);
}

/// <summary>Something an FTP server would not do, or that could not be done with it. The message is for the user.</summary>
public sealed class FtpException(string message, int code = 0) : IOException(message)
{
    /// <summary>The number the server answered with, or 0 where it was not the server that refused.</summary>
    public int Code { get; } = code;
}

/// <summary>The server offers no encryption, and nobody has agreed to go without. Nothing secret was sent to it.</summary>
public sealed class FtpUnencryptedException() : Exception(L.T("This server offers no encryption."));

/// <summary>The connection is gone, or the server has stopped answering. What was under way can be taken up again over a new one.</summary>
internal sealed class FtpLostException(string message, Exception? cause = null) : IOException(message, cause);

/// <summary>
/// The connection for a file or a list broke. Whether the server said why is for whoever has the login to find out, since
/// it says so there.
/// </summary>
internal sealed class FtpDataBrokenException(Exception cause) : IOException(cause.Message, cause);

/// <summary>The server takes no encrypted connection that does not go on with the session of the login, and did not see that in this one.</summary>
internal sealed class FtpUnresumedException() : IOException;
