namespace Elio.Core;

/// <summary>What the vault keeps for one server, each thing under an id of its own.</summary>
public static class ServerSecrets
{
    private static readonly byte[] VncContext = "elio-vnc-password"u8.ToArray();

    /// <summary>
    /// Where the vault keeps what opens a server: under the server's own id, unless it is a VNC server. The password of
    /// one of those belongs to no user, and it is answered in a way that whoever listens can take apart. So a server that
    /// is changed from another kind, here or on another device, must not show it the password it had before.
    /// </summary>
    public static Guid PasswordId(HostEntry server) => server.Kind == HostKind.Vnc ? VncPasswordId(server.Id) : server.Id;

    private static Guid VncPasswordId(Guid server) =>
        new(System.Security.Cryptography.SHA256.HashData([.. VncContext, .. server.ToByteArray()]).AsSpan(0, 16));

    /// <summary>
    /// Every id the vault may hold something under for a server: its password or the passphrase of its key file, its
    /// password as a VNC server, the password of its proxy, the logins of its desktops over RDP and over VNC, and the
    /// key its one-time codes are worked out from. Deleting a server and copying one both go through this list, so that
    /// nothing of a server stays behind in the vault after it and nothing is left out of its copy. A group has only the
    /// password of a proxy, and an identity what comes first and last here, under ids that are worked out in the same way,
    /// so for them the list is good too.
    /// </summary>
    public static IReadOnlyList<Guid> IdsOf(Guid owner) =>
        [owner, VncPasswordId(owner), ProxySettings.SecretId(owner), DesktopLogin.SecretId(owner), DesktopLogin.VncSecretId(owner), OneTimeKey.SecretId(owner)];
}
