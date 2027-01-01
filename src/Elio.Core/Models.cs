using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elio.Core;

/// <summary>
/// Something that goes to the user's other devices, where a newer Elio may keep more in it than this one knows. That
/// is written back as it came, or this device would take it away from all of them.
/// </summary>
public abstract class CarriesUnknown
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }
}

/// <summary>What a saved entry connects to.</summary>
public enum HostKind
{
    Ssh,
    Telnet,
    Serial,
    Local,

    /// <summary>A Windows desktop, over the Remote Desktop Protocol.</summary>
    Rdp,

    /// <summary>A desktop of any system, over VNC.</summary>
    Vnc,

    /// <summary>The files of a server, over FTP. It has no terminal.</summary>
    Ftp,

    /// <summary>A serial server's transparent TCP port. No Telnet negotiation or remote line control.</summary>
    RawTcp,
}

public enum SerialParity
{
    None,
    Odd,
    Even,
}

public enum SerialFlow
{
    None,
    Hardware,
    Software,
}

/// <summary>What the Enter key sends down a serial line.</summary>
public enum SerialEnter
{
    Cr,
    Lf,
    CrLf,
}

public sealed class SerialSettings : CarriesUnknown
{
    public int BaudRate { get; set; } = 115200;
    public int DataBits { get; set; } = 8;
    public SerialParity Parity { get; set; }

    /// <summary>One or two.</summary>
    public int StopBits { get; set; } = 1;

    public SerialFlow Flow { get; set; }
    public SerialEnter Enter { get; set; }

    /// <summary>Devices that end lines with a bare line feed would otherwise draw a staircase.</summary>
    public bool LfToCrLf { get; set; }

    /// <summary>Shows what arrives as a hex dump instead of text.</summary>
    public bool HexDump { get; set; }
}

public sealed class HostEntry : CarriesUnknown
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    public HostKind Kind { get; set; }

    /// <summary>The server's address. For a serial entry the port's name, for a local shell its command line.</summary>
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string User { get; set; } = string.Empty;
    public string? KeyPath { get; set; }

    /// <summary>
    /// The saved identity this server logs in with, in place of its own user name, key and password. Null means
    /// the server's own, or what its group says.
    /// </summary>
    public Guid? IdentityId { get; set; }
    public Guid? GroupId { get; set; }
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// What the user wrote down about this server: what it is for, who to ask, what to mind before touching it. It is
    /// only ever shown to the user, and nothing in it is sent to the server.
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>Servers to pass through on the way, outermost first.</summary>
    public List<Guid> JumpHosts { get; set; } = [];

    public bool UseAgent { get; set; }

    /// <summary>Whether the login tries the Kerberos ticket this computer has, before any key or password.</summary>
    public bool UseKerberos { get; set; }

    /// <summary>Programs on the server may use the keys in this computer's SSH agent.</summary>
    public bool ForwardAgent { get; set; }

    /// <summary>Whether AI tools connected through `elio --mcp` may run commands on this server. The setting for all of them has to be on as well.</summary>
    public bool AllowMcpCommands { get; set; }

    /// <summary>
    /// Whether AI tools connected through `elio --mcp` may send files to this server and save files from it. Apart from
    /// <see cref="AllowMcpCommands"/>: one does not allow the other. The setting for all of them has to be on as well.
    /// </summary>
    public bool AllowMcpFiles { get; set; }

    /// <summary>
    /// Whether <see cref="AllowMcpCommands"/> and <see cref="AllowMcpFiles"/> also count for AI tools that connect from
    /// elsewhere, over HTTP or through a server that passes them along, and not only for those started on this computer.
    /// </summary>
    public bool AllowMcpRemote { get; set; }

    /// <summary>Graphical programs on the server open their windows on this computer.</summary>
    public bool ForwardX11 { get; set; }

    /// <summary>Whether the shell runs over Mosh, which survives sleep and changing networks. SSH is still used to log in.</summary>
    public bool UseMosh { get; set; }

    /// <summary>Lines typed into the shell once it opens.</summary>
    public string? LoginScript { get; set; }

    /// <summary>Runs in place of the login shell, like ssh's RemoteCommand.</summary>
    public string? RemoteCommand { get; set; }

    public List<PortForward> Forwards { get; set; } = [];
    public bool AutoReconnect { get; set; } = true;

    /// <summary>How often a quiet SSH connection sends a keep-alive, in seconds. 0 uses Elio's usual 20.</summary>
    public int KeepAliveSeconds { get; set; }

    /// <summary>Whether every session with this server saves its output to a file in the logs folder, from the first byte.</summary>
    public bool LogOutput { get; set; }

    /// <summary>Whether every session with this server is recorded as an asciicast in the logs folder.</summary>
    public bool RecordSessions { get; set; }

    /// <summary>Whether new terminals to this server open over the connection already open to it, as OpenSSH's ControlMaster does.</summary>
    public bool ShareConnection { get; set; }

    /// <summary>
    /// What the terminal calls itself to this server, which the server puts in TERM. Null means xterm-256color.
    /// Always read through <see cref="TerminalTypes.For"/>: the value may come from a file someone else made.
    /// </summary>
    public string? TerminalType { get; set; }

    /// <summary>
    /// The character set this server speaks when that is not UTF-8, by its usual name, such as ISO-8859-2 or GBK.
    /// Null means UTF-8. Always read through <see cref="Charsets.Find"/>, which takes a name it does not know for UTF-8.
    /// </summary>
    public string? Charset { get; set; }

    /// <summary>Line settings, for a serial entry.</summary>
    public SerialSettings? Serial { get; set; }

    /// <summary>How its remote desktop is shown, for an RDP entry and for a server whose desktop is opened through SSH. Null leaves all of it to Elio.</summary>
    public DesktopSettings? Desktop { get; set; }

    /// <summary>Where a local shell starts. Null means the home folder.</summary>
    public string? Directory { get; set; }

    /// <summary>Variables set for a local shell, on top of the ones Elio itself has.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Whether a local shell is only in the menu of the button that opens those, and not among the servers too.</summary>
    public bool OnlyInMenu { get; set; }

    /// <summary>What there is to say about an FTP server. Null leaves all of it to Elio.</summary>
    public FtpSettings? Ftp { get; set; }

    /// <summary>A computer on the user's Localtonet account, reached through Localtonet. <see cref="Address"/> holds its device name.</summary>
    public bool Localtonet { get; set; }

    /// <summary>Which of the signed-in Localtonet accounts the computer belongs to.</summary>
    public string? LocaltonetAccountId { get; set; }

    /// <summary>The proxy the connection is made through. Null leaves it to the group, and without one there the connection is direct.</summary>
    public ProxySettings? Proxy { get; set; }

    /// <summary>When this entry last changed, so syncing can keep the newer copy.</summary>
    public DateTime ModifiedUtc { get; set; }

    /// <summary>
    /// When this entry was last changed by an Elio that knows all of it. Versions up to 0.3.0 leave out what is in
    /// <see cref="Later"/> when they pass an entry on, whether they changed it or not, and this time with it. So when
    /// two copies are merged, that part goes by this time and not by <see cref="ModifiedUtc"/>.
    /// </summary>
    public DateTime WholeUtc { get; set; }

    // What an entry did not have in 0.3.0. Whatever is added to it from now on belongs here as well: the versions after
    // that one carry along what they do not know, but that one goes on dropping it.
    private (string? Notes, bool UseKerberos, string? TerminalType, string? Charset, DesktopSettings? Desktop, FtpSettings? Ftp, bool OnlyInMenu, Dictionary<string, JsonElement>? Unknown) Later
    {
        get => (Notes, UseKerberos, TerminalType, Charset, Desktop, Ftp, OnlyInMenu, Unknown);
        set => (Notes, UseKerberos, TerminalType, Charset, Desktop, Ftp, OnlyInMenu, Unknown) = value;
    }

    private string LaterText => $"{Notes}\n{UseKerberos}\n{TerminalType}\n{Charset}\n{DesktopSettings.TextOf(Desktop)}\n{FtpSettings.TextOf(Ftp)}\n{OnlyInMenu}\n{Unknown?.Count}";

    /// <summary>The user has changed this entry on this device.</summary>
    public void Changed(DateTime now) => ModifiedUtc = WholeUtc = now;

    /// <summary>
    /// This entry, with what came after 0.3.0 taken from another copy of it if that is the newer one there. Neither of
    /// the two is changed. Of two from the same moment the one that says more is taken, whichever is asked.
    /// </summary>
    public HostEntry CompletedFrom(HostEntry other)
    {
        if (WholeUtc > other.WholeUtc || (WholeUtc == other.WholeUtc && string.CompareOrdinal(LaterText, other.LaterText) >= 0)) return this;

        HostEntry whole = HostCopy.Of(this);
        whole.Later = other.Later;
        whole.WholeUtc = other.WholeUtc;
        return whole;
    }
}

public enum ForwardKind
{
    Local,
    Remote,
    Dynamic,
}

public sealed class PortForward : CarriesUnknown
{
    public ForwardKind Kind { get; set; }
    public string BindAddress { get; set; } = "127.0.0.1";
    public int BindPort { get; set; }
    public string TargetHost { get; set; } = string.Empty;
    public int TargetPort { get; set; }

    /// <summary>Reads the form "L 8080:localhost:80", "R 9000:localhost:3000" or "D 1080".</summary>
    public static PortForward? TryParse(string text)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2) return null;

        ForwardKind? kind = words[0].ToUpperInvariant() switch
        {
            "L" => ForwardKind.Local,
            "R" => ForwardKind.Remote,
            "D" => ForwardKind.Dynamic,
            _ => null,
        };
        return kind is ForwardKind found ? FromSpec(found, words[1]) : null;
    }

    /// <summary>Reads "[bind:]port:host:hostport", or "[bind:]port" for a dynamic forward.</summary>
    public static PortForward? FromSpec(ForwardKind kind, string spec)
    {
        if (Parts(spec) is not { } parts) return null;
        int bindParts = kind == ForwardKind.Dynamic ? parts.Length : parts.Length - 2;
        if (bindParts is < 1 or > 2) return null;
        if (!int.TryParse(parts[bindParts - 1], out int bindPort) || bindPort is < 0 or > 65535) return null;

        var forward = new PortForward { Kind = kind, BindPort = bindPort };
        if (bindParts == 2) forward.BindAddress = parts[0];
        if (kind == ForwardKind.Dynamic) return forward;

        if (!int.TryParse(parts[^1], out int targetPort) || targetPort is < 1 or > 65535 || parts[^2].Length == 0) return null;
        forward.TargetHost = parts[^2];
        forward.TargetPort = targetPort;
        return forward;
    }

    // Splits on the colons between the parts. An IPv6 address has colons of its own, so it is written in
    // brackets, "[::1]:8080", and comes out here without them.
    private static string[]? Parts(string spec)
    {
        var parts = new List<string>();
        int at = 0;
        while (true)
        {
            int end;
            if (at < spec.Length && spec[at] == '[')
            {
                int close = spec.IndexOf(']', at);
                if (close < 0 || close == at + 1) return null;
                parts.Add(spec[(at + 1)..close]);
                end = close + 1;
                if (end < spec.Length && spec[end] != ':') return null;
            }
            else
            {
                end = spec.IndexOf(':', at);
                if (end < 0) end = spec.Length;
                parts.Add(spec[at..end]);
            }

            if (end >= spec.Length) return [.. parts];
            at = end + 1;
        }
    }

    private static string Written(string address) => address.Contains(':') && !address.StartsWith('[') ? $"[{address}]" : address;

    public override string ToString() => Kind switch
    {
        ForwardKind.Dynamic => $"D {Written(BindAddress)}:{BindPort}",
        ForwardKind.Local => $"L {Written(BindAddress)}:{BindPort}:{Written(TargetHost)}:{TargetPort}",
        _ => $"R {Written(BindAddress)}:{BindPort}:{Written(TargetHost)}:{TargetPort}",
    };
}

public sealed class Snippet : CarriesUnknown
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>What is typed. Blanks written {{name}} or {{name:default}} are asked for first: see <see cref="SnippetTemplate"/>.</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>The folder the snippet is listed under, such as "Docker". Null or empty lists it at the top.</summary>
    public string? Folder { get; set; }

    /// <summary>
    /// The servers and groups the snippet is for, by id. Empty means every terminal. The palette offers a snippet for
    /// a server only where it applies; the sidebar lists them all and says which they are for.
    /// </summary>
    public List<Guid> For { get; set; } = [];
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>Text to mark in terminal output, with the color to mark it in.</summary>
public sealed class HighlightRule
{
    public string Pattern { get; set; } = string.Empty;
    public uint Color { get; set; }
}

public sealed class HostGroup : CarriesUnknown
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public Guid? ParentId { get; set; }
    public bool Collapsed { get; set; }

    // What follows is what the group's servers connect with unless they say otherwise themselves. Each one left
    // as it starts out here means the group has nothing to say about it, which is all a group was before.

    /// <summary>The saved identity the group's servers log in with.</summary>
    public Guid? IdentityId { get; set; }

    /// <summary>The user name for servers that have none of their own.</summary>
    public string? User { get; set; }

    /// <summary>The port for SSH servers that have none of their own.</summary>
    public int? Port { get; set; }

    /// <summary>Servers to pass through on the way, outermost first, for servers that name none themselves.</summary>
    public List<Guid> JumpHosts { get; set; } = [];

    /// <summary>Whether the group's servers try the keys in the SSH agent.</summary>
    public bool? UseAgent { get; set; }

    /// <summary>Whether the group's servers try the Kerberos ticket this computer has.</summary>
    public bool? UseKerberos { get; set; }

    /// <summary>Whether the group's servers run their shell over Mosh.</summary>
    public bool? UseMosh { get; set; }

    /// <summary>The proxy the group's servers connect through.</summary>
    public ProxySettings? Proxy { get; set; }
    public DateTime ModifiedUtc { get; set; }

    /// <summary>As <see cref="HostEntry.WholeUtc"/>.</summary>
    public DateTime WholeUtc { get; set; }

    // As for a server: what came after 0.3.0, which what is added from now on belongs to.
    private (bool? UseKerberos, Dictionary<string, JsonElement>? Unknown) Later
    {
        get => (UseKerberos, Unknown);
        set => (UseKerberos, Unknown) = value;
    }

    private string LaterText => $"{UseKerberos}\n{Unknown?.Count}";

    /// <summary>The user has changed this group on this device.</summary>
    public void Changed(DateTime now) => ModifiedUtc = WholeUtc = now;

    /// <summary>As <see cref="HostEntry.CompletedFrom"/>.</summary>
    public HostGroup CompletedFrom(HostGroup other)
    {
        if (WholeUtc > other.WholeUtc || (WholeUtc == other.WholeUtc && string.CompareOrdinal(LaterText, other.LaterText) >= 0)) return this;

        HostGroup whole = HostCopy.Of(this);
        whole.Later = other.Later;
        whole.WholeUtc = other.WholeUtc;
        return whole;
    }
}

/// <summary>What kind of proxy stands between this computer and the first server.</summary>
public enum ProxyKind
{
    /// <summary>The connection is direct. On a server this also overrules a proxy its group names.</summary>
    None,
    Socks5,
    Http,

    /// <summary>A program on this computer carries the connection, as OpenSSH's ProxyCommand does.</summary>
    Command,
}

/// <summary>A proxy to connect through. Its password is kept in the vault, never here.</summary>
public sealed class ProxySettings : CarriesUnknown
{
    public ProxyKind Kind { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string User { get; set; } = string.Empty;

    /// <summary>For <see cref="ProxyKind.Command"/>: the command line, with %h, %p and %r for the server's address, port and user.</summary>
    public string? Command { get; set; }

    private static readonly byte[] SecretContext = "elio-proxy-secret"u8.ToArray();

    /// <summary>
    /// Where the vault keeps the proxy password of a server or group. The vault holds one secret per id and the
    /// owner's own id is taken by its login password, so this is a second id worked out from the first: the same
    /// on every device, which lets the password sync like any other.
    /// </summary>
    public static Guid SecretId(Guid owner) =>
        new(System.Security.Cryptography.SHA256.HashData([.. SecretContext, .. owner.ToByteArray()]).AsSpan(0, 16));
}

/// <summary>
/// What the Remote Desktop of an SSH server or a Localtonet device logs in with, or its VNC server. It is kept in the
/// vault, apart from what opens the connection to the computer.
/// </summary>
public sealed record DesktopLogin(string User, string Password, int Port = DesktopLogin.UsualPort)
{
    public const int UsualPort = 3389;

    /// <summary>Where a VNC server shows its first screen. Those after it have the ports after it.</summary>
    public const int UsualVncPort = 5900;

    private static readonly byte[] SecretContext = "elio-desktop-secret"u8.ToArray();
    private static readonly byte[] VncSecretContext = "elio-vnc-secret"u8.ToArray();

    /// <summary>Where the vault keeps it: an id worked out from the server's, the same on every device.</summary>
    public static Guid SecretId(Guid host) => IdFrom(SecretContext, host);

    /// <summary>The same for the computer's VNC server, whose password is not that of its Remote Desktop.</summary>
    public static Guid VncSecretId(Guid host) => IdFrom(VncSecretContext, host);

    private static Guid IdFrom(byte[] context, Guid host) =>
        new(System.Security.Cryptography.SHA256.HashData([.. context, .. host.ToByteArray()]).AsSpan(0, 16));

    public string Write() => $"{Port}\n{User}\n{Password}";

    public static DesktopLogin? Read(string? stored) =>
        stored?.Split('\n', 3) is [var port, var user, var password] && PortFrom(port) is int number ? new(user, password, number) : null;

    /// <summary>The port as typed. Null when it is none: guessing would send the password to whatever listens there.</summary>
    public static int? PortFrom(string typed) =>
        int.TryParse(typed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535 ? port : null;

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("User = ").Append(User).Append(", Port = ").Append(Port);
        return true;
    }
}

/// <summary>What an identity logs in with.</summary>
public enum IdentityKind
{
    Password,
    Key,
}

/// <summary>
/// A named way of logging in that any number of servers can share: a user name with a password or a private key.
/// The password, or the key and its passphrase, are in the vault under <see cref="Id"/>, never here.
/// </summary>
public sealed class Identity : CarriesUnknown
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>The user name to log in as. Empty leaves that to the server or its group, so one key can serve several accounts.</summary>
    public string User { get; set; } = string.Empty;

    public IdentityKind Kind { get; set; }

    /// <summary>
    /// The public half of the key, as the line that goes into authorized_keys. It is not a secret, and is kept here
    /// so that it can be shown without opening the vault.
    /// </summary>
    public string? PublicKey { get; set; }
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>What the vault holds for an identity, as one entry so that its parts cannot drift apart while syncing.</summary>
public sealed class IdentitySecret
{
    public string? Password { get; set; }

    /// <summary>The private key, as the text of a key file.</summary>
    public string? PrivateKey { get; set; }
    public string? Passphrase { get; set; }

    /// <summary>Whether there is anything to log in with.</summary>
    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrEmpty(Password) && string.IsNullOrEmpty(PrivateKey);

    /// <summary>Reads what <see cref="Write"/> produced. Null for nothing, or for text that is not one.</summary>
    public static IdentitySecret? Read(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(stored, CoreJsonContext.Default.IdentitySecret);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public string Write() => System.Text.Json.JsonSerializer.Serialize(this, CoreJsonContext.Default.IdentitySecret);
}

/// <summary>Everything saved about the user's servers. Passwords never go in here.</summary>
public sealed class HostLibrary : IVersionedFile
{
    public const int CurrentVersion = 5;

    private int _read = 1;

    // A version of Elio from before Remote Desktop takes an entry of a kind it does not know for a local shell, and
    // would run its address as a command. A library that holds one therefore says it needs a newer Elio; one that
    // holds none stays readable by the old ones. The same goes for VNC, once more: the first versions with Remote Desktop
    // would not run such an entry, but hand it on through sync to those that do. And for FTP, which the first versions with
    // VNC hand on in the same way.
    public int SchemaVersion
    {
        get => _read > CurrentVersion ? _read : Holds(HostKind.RawTcp) ? 5 : Holds(HostKind.Ftp) ? 4 : Holds(HostKind.Vnc) ? 3 : Holds(HostKind.Rdp) ? 2 : 1;
        set => _read = value;
    }

    private bool Holds(HostKind kind) => Hosts?.Exists(host => host?.Kind == kind) == true;

    int IVersionedFile.SupportedVersion => CurrentVersion;
    public List<HostEntry> Hosts { get; set; } = [];

    /// <summary>Remote Desktop servers in a file made to be shared, apart from <see cref="Hosts"/> for the same reason.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? Desktops { get; set; }

    /// <summary>VNC servers in such a file, apart from <see cref="Desktops"/> as well, which older versions do read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? VncDesktops { get; set; }

    /// <summary>FTP servers in such a file, apart from both.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? FtpServers { get; set; }

    /// <summary>Transparent serial connections in a shared file, kept apart from the kinds older versions read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? RawTcpServers { get; set; }

    public List<HostGroup> Groups { get; set; } = [];
    public List<Snippet> Snippets { get; set; } = [];

    /// <summary>The keychain: ways of logging in that servers and groups point to.</summary>
    public List<Identity> Identities { get; set; } = [];

    /// <summary>When each removed host, group, snippet or identity was removed, so syncing doesn't bring it back.</summary>
    public Dictionary<Guid, DateTime> Deleted { get; set; } = [];
}

public sealed class KnownHostKey
{
    public string Algorithm { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
}

public sealed class KnownHostsFile : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;
    public Dictionary<string, KnownHostKey> Hosts { get; set; } = [];
}

/// <summary>What opening a server's file in a list of files does: copy it to the other side, edit it, or show it.</summary>
public enum FileDoubleClickAction { Transfer, Edit, Open }

public sealed class AppSettings : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;
    public string Theme { get; set; } = "Elio";

    /// <summary>Whether the terminal switches between two themes as the operating system goes light or dark.</summary>
    public bool FollowSystemTheme { get; set; }

    /// <summary>The terminal theme used while the operating system is light, when it is being followed.</summary>
    public string LightTheme { get; set; } = "Elio Light";

    /// <summary>The language tag the interface is shown in. Null follows the operating system.</summary>
    public string? Language { get; set; }
    public double FontSize { get; set; } = 14;

    /// <summary>
    /// The terminal's font, by the name this computer knows it under. Null is the JetBrains Mono that comes with Elio,
    /// which is also what is used where the named font is not installed: settings may be carried to another computer.
    /// </summary>
    public string? FontFamily { get; set; }
    public bool Ligatures { get; set; } = true;

    /// <summary>
    /// The shape of the terminal's cursor while the program in it has not asked for one of its own. A program that
    /// asks, as an editor does for its modes, gets what it asks for until it gives that up again.
    /// </summary>
    public TerminalCursor CursorShape { get; set; }

    /// <summary>
    /// Whether that cursor blinks. Off unless turned on, as it was before there was a choice. A program can still
    /// ask for a cursor that blinks, or for one that does not.
    /// </summary>
    public bool CursorBlink { get; set; }

    /// <summary>
    /// How much of the terminal's own background is painted, in percent. At 100 nothing behind the window shows, as
    /// it always was. Below that, what is behind the window shows through the terminal's background, behind text
    /// that stays as it is. A file can hold any number, so whoever reads this holds it between
    /// <see cref="MinBackgroundOpacity"/> and <see cref="OpaqueBackground"/>. Not used on a phone.
    /// </summary>
    public int BackgroundOpacity { get; set; } = OpaqueBackground;

    /// <summary>
    /// Whether the time each line was last written to stands beside it, at the left edge of every terminal. Off unless
    /// turned on, since it takes room from the text. The times are noted all along, so lines that came earlier have theirs.
    /// </summary>
    public bool LineTimes { get; set; }

    /// <summary>Whether the number of each line stands beside it, counted from when the terminal was opened or last cleared.</summary>
    public bool LineNumbers { get; set; }

    public const int OpaqueBackground = 100;

    // With less of it, text can no longer be read over a bright window behind the terminal.
    public const int MinBackgroundOpacity = 30;

    /// <summary>How many lines of output a terminal keeps to scroll back through. Terminals already open keep what they had.</summary>
    public int ScrollbackLines { get; set; } = DefaultScrollbackLines;

    public const int DefaultScrollbackLines = 10_000;
    public const int MinScrollbackLines = 100;

    // Every line kept is memory held for as long as the terminal is open, in every terminal.
    public const int MaxScrollbackLines = 1_000_000;
    public bool RestoreSessions { get; set; } = true;

    /// <summary>
    /// Whether a terminal goes away by itself when its shell ends, as after "exit" or Ctrl+D, and the tab with it if it
    /// was the only one there. Off unless turned on. A connection that broke stays, with its button to connect again.
    /// </summary>
    public bool CloseWhenShellEnds { get; set; }

    /// <summary>
    /// Whether closing a window asks first while it still has connections open. On unless turned off: a window closed
    /// by a slip of the hand ends every program running in its terminals.
    /// </summary>
    public bool ConfirmClose { get; set; } = true;

    /// <summary>
    /// Whether Elio keeps running, behind a notification, while connections are open and another app is in front. Only
    /// Android has the choice: without it the system ends an app soon after it is out of sight, and the connections with it.
    /// </summary>
    public bool KeepConnectionsInBackground { get; set; } = true;
    public bool CopyOnSelect { get; set; }

    /// <summary>
    /// Whether a program in a terminal can put text on the clipboard, as vim and tmux do on a server when something is
    /// copied in them. On unless turned off. It is taken only from the terminal on screen, and what is on the
    /// clipboard is never told to a program.
    /// </summary>
    public bool ProgramsMayCopy { get; set; } = true;

    /// <summary>Whether tabs working in the same git repository are kept next to each other.</summary>
    public bool GroupTabsByRepository { get; set; }

    /// <summary>
    /// The local shell that opens when the user does not say which: one found on this computer or one of their own. Null
    /// is the first one found, which also opens where the chosen one is not there.
    /// </summary>
    public Guid? DefaultShell { get; set; }

    /// <summary>Whether local shells keep running after the window closes, to be picked up by the next one.</summary>
    public bool KeepShellsRunning { get; set; }

    /// <summary>
    /// The server that passes shared terminals along, when it is not the sync server. Null uses the sync server, or the
    /// usual one where sync was never set up.
    /// </summary>
    public string? ShareServer { get; set; }

    /// <summary>How the find bar reads what is typed into it: as plain text, or as a regular expression.</summary>
    public bool FindWithRegex { get; set; }

    /// <summary>How the search bar of the file lists reads what is typed into it: as part of a name or a pattern, or as a regular expression.</summary>
    public bool FileFilterWithRegex { get; set; }

    /// <summary>The size of the text in the built-in file editor.</summary>
    public double EditorFontSize { get; set; } = 13;

    /// <summary>Whether the built-in file editor wraps long lines instead of scrolling sideways.</summary>
    public bool EditorWrap { get; set; }

    /// <summary>Whether the file lists leave out hidden files and folders: names that start with a dot, and files marked hidden on Windows.</summary>
    public bool HideHiddenFiles { get; set; }

    /// <summary>F5 copies what is chosen in a list of files to the other side, as in Norton Commander, and does not refresh the list.</summary>
    public bool CopyFilesWithF5 { get; set; }

    /// <summary>What a double click, or Enter, does with a server's file in a list of files.</summary>
    public FileDoubleClickAction FileDoubleClick { get; set; }

    /// <summary>Whether a server's files are opened beside a terminal that is opened to it over SSH.</summary>
    public bool OpenFilesWithTerminal { get; set; }

    /// <summary>
    /// Whether the list of a server's files goes where the terminal beside it goes. Off unless turned on, because a
    /// server whose shell does not say which folder it is in is then asked, by running a command nobody typed.
    /// </summary>
    public bool FilesFollowTerminal { get; set; }

    /// <summary>
    /// Whether commands typed before are offered again while typing. On unless turned off; it has a name of its own
    /// because an earlier setting for the same thing was off unless turned on, and files saved then still say so.
    /// </summary>
    public bool SuggestCommands { get; set; } = true;

    /// <summary>Whether the command being typed at a prompt is colored by what its parts are: the command, its options, strings, variables, operators.</summary>
    public bool HighlightCommands { get; set; } = true;

    /// <summary>
    /// Whether a command that cannot be found is shown in red. Off unless turned on: an alias or a function the shell
    /// knows is not on the path, and would be shown as missing too.
    /// </summary>
    public bool HighlightUnknownCommands { get; set; }

    /// <summary>
    /// Whether suggestions start out with what the shell's own history file holds, on this computer and on a server.
    /// Off unless turned on, because that copies commands typed elsewhere into Elio's own files.
    /// </summary>
    public bool SeedSuggestionsFromShellHistory { get; set; }

    /// <summary>
    /// Whether the line under a terminal says how its SSH server is doing: processor, memory, disk and load. Off
    /// unless turned on, because the numbers are read by running a command on the server every few seconds that
    /// nobody typed, and some servers record or report every command.
    /// </summary>
    public bool ShowServerStatus { get; set; }
    public bool RightClickPaste { get; set; }

    /// <summary>
    /// Whether a right click copies the selection, and clears it, instead of pasting over it. Only matters while
    /// <see cref="RightClickPaste"/> is on, which is what keeps a settings file from before this existed meaning the
    /// same thing.
    /// </summary>
    public bool RightClickCopiesSelection { get; set; }

    /// <summary>Whether the interface around the terminal is light. The terminal's own colors are its theme.</summary>
    public bool LightInterface { get; set; }

    /// <summary>
    /// Whether Elio stays shut until the device's own check succeeds: fingerprint, face or passcode. Only a phone
    /// offers it. It is a screen lock on top of the vault, which is protected the same with or without it.
    /// </summary>
    public bool LockApp { get; set; }

    /// <summary>
    /// Whether the state of the servers and what goes with them is kept on this device as it changes, to go back to after
    /// a mistake. On unless turned off, which also removes what was kept: a state has passwords and keys in it that
    /// may have been removed since. They are locked the way the vault is, and never leave the device.
    /// </summary>
    public bool KeepEarlierStates { get; set; } = true;

    /// <summary>Whether AI tools connected through `elio --mcp` may run commands on the saved servers.</summary>
    public bool McpRunCommands { get; set; }

    /// <summary>
    /// Whether AI tools connected through `elio --mcp` may send files from this computer to the saved servers and save
    /// files from them here, to the servers that allow it (<see cref="HostEntry.AllowMcpFiles"/>). Apart from
    /// <see cref="McpRunCommands"/>: running commands does not allow it, and it does not allow running commands.
    /// </summary>
    public bool McpTransferFiles { get; set; }

    /// <summary>
    /// Whether the app answers AI tools over HTTP while it is open, for a tool that runs elsewhere and cannot start
    /// `elio --mcp`, such as Claude on the web reaching this device through a tunnel. Off unless turned on. Every
    /// request has to carry a secret kept in the vault, and what it may do is still decided by the two switches above
    /// and the boxes on each server, one of which is for tools that connect from elsewhere.
    /// </summary>
    public bool McpHttpEnabled { get; set; }

    /// <summary>The AI tools that were started in the column beside the terminals, by the names Elio has for them, the last one first.</summary>
    public List<string> AiToolsUsed { get; set; } = [];

    /// <summary>The folder those tools work in. Null is the one Elio keeps for them (<see cref="ElioPaths.AiToolDirectory"/>).</summary>
    public string? AiToolFolder { get; set; }

    /// <summary>How wide the user has made that column. Null goes by how much room there is.</summary>
    public double? AiPanelWidth { get; set; }

    /// <summary>The port the HTTP MCP server listens on.</summary>
    public int McpHttpPort { get; set; } = 47900;

    /// <summary>Whether the web version is served while Elio is open.</summary>
    public bool WebEnabled { get; set; }

    public int WebPort { get; set; } = 47910;

    /// <summary>Names a tunnel or proxy reaches the web version by, separated by commas.</summary>
    public string? WebPublicHosts { get; set; }

    /// <summary>Whether a browser may have this computer run programs: a connection's proxy command.</summary>
    public bool WebRunsPrograms { get; set; }

    /// <summary>
    /// Whether the HTTP MCP server takes connections from other devices on the network too. Off, it listens only on
    /// this device's loopback address, which is all a tunnel running on the same device needs.
    /// </summary>
    public bool McpHttpAllInterfaces { get; set; }

    /// <summary>
    /// Whether Elio connects out to a server that passes AI tools along, so that one that runs elsewhere, such as Claude
    /// on the web, reaches it without a tunnel or an open port. Off unless turned on, since that server can read what
    /// passes. Only servers with <see cref="HostEntry.AllowMcpRemote"/> can be reached this way.
    /// </summary>
    public bool McpRelayEnabled { get; set; }

    /// <summary>
    /// The server that passes AI tools along, when it is not the usual one. Null uses the sync server if that is one of
    /// the user's own, and Elio's otherwise.
    /// </summary>
    public string? McpRelayServer { get; set; }

    /// <summary>A key that shows or hides the window from anywhere, such as "Ctrl+Oem3". Empty means there is none.</summary>
    public string? SummonKey { get; set; }

    /// <summary>Whether the window drops down from the top of the screen when summoned.</summary>
    public bool SummonFromTop { get; set; }
    public List<HighlightRule> Highlights { get; set; } = [];
    public bool HighlightText { get; set; }
    public string? HighlightSchemeFile { get; set; }

    /// <summary>
    /// Words or regular expressions to watch every terminal's output for. A line that matches marks its tab and asks
    /// for attention, the way a notification from the running program does.
    /// </summary>
    public List<string> Triggers { get; set; } = [];

    /// <summary>
    /// Whether what asks for attention in a tab also shows as a notification of the operating system while Elio's
    /// window is not in front. On unless turned off. Only a computer shows them; a phone is sent none.
    /// </summary>
    public bool SystemNotifications { get; set; } = true;

    /// <summary>
    /// Whether the server list has the Localtonet section: the way to sign in, and the account's devices. On unless
    /// turned off. Turning it off signs nobody out, and the palette still opens the devices.
    /// </summary>
    public bool ShowLocaltonet { get; set; } = true;

    /// <summary>How wide the user has made the server list. Null is the usual width.</summary>
    public double? ServerListWidth { get; set; }

    /// <summary>The Localtonet account Elio is signed in to, for showing. The key itself is in the vault.</summary>
    public string? LocaltonetAccount { get; set; }

    /// <summary>The Localtonet accounts Elio is signed in to. The first one is the one sync and sharing speak for.</summary>
    public List<LocaltonetLogin> LocaltonetAccounts { get; set; } = [];

    /// <summary>Where encrypted copies of the library are kept. Empty means sync is off.</summary>
    public string? SyncServer { get; set; }

    /// <summary>Whether saved passwords travel with the library. They are encrypted end to end either way.</summary>
    public bool SyncSecrets { get; set; } = true;

    /// <summary>
    /// Whether how Elio looks follows the user to their other devices, and theirs come here. Off unless turned on.
    /// Only the settings <see cref="SyncedSettings"/> lists take part.
    /// </summary>
    public bool SyncSettings { get; set; }

    /// <summary>
    /// When each of those settings was last changed, on whichever device changed it. Null until this device has
    /// taken part in a sync of them: it then takes the settings that are shared already, rather than its own.
    /// </summary>
    public Dictionary<string, DateTime>? SyncedSettingTimes { get; set; }

    /// <summary>
    /// The program a server's file is opened in for editing, with any arguments that go before the file, such as
    /// "code --wait". Empty leaves the choice to the system.
    /// </summary>
    public string EditorCommand { get; set; } = string.Empty;

    /// <summary>Whether Elio asks GitHub at startup if there is a newer version. It is the only request it makes on its own.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>When a newer version was last asked about, so that the next question is not asked too soon.</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>The newest version the user has been told about.</summary>
    public string? UpdateNoticeVersion { get; set; }

    /// <summary>When the user was last told about it, so that the same version is brought up again no more than once a day.</summary>
    public DateTimeOffset? UpdateNoticeAt { get; set; }

    /// <summary>Action name to key sequence, only for the shortcuts the user changed.</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = [];

    /// <summary>
    /// The most that all downloads together may take, in KB a second (a KB being 1024 bytes). 0 means no limit. A copy
    /// between two servers counts as a download and as an upload.
    /// </summary>
    public int DownloadLimitKb { get; set; }

    /// <summary>The most that all uploads together may take, in KB a second. 0 means no limit.</summary>
    public int UploadLimitKb { get; set; }

    /// <summary>Whether comparing the two sides of the file screen goes through the folders below them as well.</summary>
    public bool CompareSubfolders { get; set; }
}

/// <summary>One pane, or a division into two.</summary>
public sealed class PaneLayout : CarriesUnknown
{
    public Guid? HostId { get; set; }

    /// <summary>The pane shows the server's files rather than a terminal.</summary>
    public bool Files { get; set; }

    /// <summary>The pane shows the screen of the server, a Mac, rather than a terminal.</summary>
    public bool Screen { get; set; }

    /// <summary>The pane shows the Remote Desktop of the server, reached through its SSH connection.</summary>
    public bool Desktop { get; set; }

    /// <summary>The same, for the desktop that the server's VNC server shows.</summary>
    public bool Vnc { get; set; }

    /// <summary>The second server of a file pane that shows two servers side by side, in place of this computer.</summary>
    public Guid? OtherHostId { get; set; }

    /// <summary>The folder a shell was in, or the one a server's files were shown of, so it can start there again.</summary>
    public string? Directory { get; set; }

    /// <summary>The same for the second server of a file pane.</summary>
    public string? OtherDirectory { get; set; }

    /// <summary>The name of a local shell that was left running, so it can be picked up again.</summary>
    public string? ShellId { get; set; }

    public bool Horizontal { get; set; }
    public double Ratio { get; set; } = 0.5;
    public PaneLayout? First { get; set; }
    public PaneLayout? Second { get; set; }
}

public sealed class TabLayout : CarriesUnknown
{
    public PaneLayout Root { get; set; } = new();

    /// <summary>The name the user gave the tab, if they gave it one.</summary>
    public string? Title { get; set; }

    /// <summary>The color the user marked the tab with, as 0xRRGGBB.</summary>
    public uint? Color { get; set; }

    /// <summary>Pinned tabs stay at the front and are not closed along with the others.</summary>
    public bool Pinned { get; set; }
}

/// <summary>Where a window stood, and how large it was.</summary>
public sealed class WindowPlace
{
    /// <summary>Its top left corner, in the pixels of all the screens together.</summary>
    public int X { get; set; }

    public int Y { get; set; }

    /// <summary>Its size, in units that a screen with a scale of its own makes larger.</summary>
    public double Width { get; set; }

    public double Height { get; set; }

    /// <summary>It filled the screen. The rest is where it goes back to from there.</summary>
    public bool Maximized { get; set; }
}

/// <summary>The tabs that were open and where the window stood, so they can come back after a restart.</summary>
public sealed class SessionLayout : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;

    /// <summary>The server list was hidden in the window that was worked in last, and the terminals had its room.</summary>
    public bool ServersHidden { get; set; }

    public List<TabLayout> Tabs { get; set; } = [];

    /// <summary>The place among them of the tab that was in front, counting from zero.</summary>
    public int ActiveTab { get; set; }

    /// <summary>The window that was worked in last. Null on a phone, and in files from before this was kept.</summary>
    public WindowPlace? Window { get; set; }
}

/// <summary>A layout the user saved under a name, to open again whenever they like.</summary>
public sealed class SavedWorkspace : CarriesUnknown
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>The tabs as they were, in the same form the last session is kept in. Servers are named by their id.</summary>
    public List<TabLayout> Tabs { get; set; } = [];

    public DateTime SavedUtc { get; set; }

    /// <summary>When it was last saved or renamed, which is what sync compares. Files from before sync have only <see cref="SavedUtc"/>.</summary>
    public DateTime ModifiedUtc { get; set; }

    /// <summary>The time sync goes by: the later of the two, so a workspace saved before there was a separate time still counts as changed then.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime ChangedUtc => ModifiedUtc > SavedUtc ? ModifiedUtc : SavedUtc;
}

/// <summary>The workspaces saved on this device. They travel with sync, like the servers they open.</summary>
public sealed class WorkspaceFile : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;
    public List<SavedWorkspace> Workspaces { get; set; } = [];

    /// <summary>When each workspace was deleted, so that sync does not bring it back from another device.</summary>
    public Dictionary<Guid, DateTime> Deleted { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(HostLibrary))]
[JsonSerializable(typeof(KnownHostsFile))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SessionLayout))]
[JsonSerializable(typeof(WorkspaceFile))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(VaultContents))]
[JsonSerializable(typeof(IdentitySecret))]
[JsonSerializable(typeof(LocaltonetCache))]
[JsonSerializable(typeof(FrequentFoldersFile))]
[JsonSerializable(typeof(ServerSystemsFile))]
[JsonSerializable(typeof(HostAuthoritiesFile))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

/// <summary>One saved secret, with the time it was set.</summary>
public sealed class VaultEntry
{
    public string Secret { get; set; } = string.Empty;
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>What the vault file holds once decrypted.</summary>
public sealed class VaultContents
{
    public int Format { get; set; } = 2;

    /// <summary>Per server: passwords and key passphrases. These may be synced.</summary>
    public Dictionary<Guid, VaultEntry> Entries { get; set; } = [];

    public Dictionary<Guid, DateTime> Deleted { get; set; } = [];

    /// <summary>This device's own secrets, such as the Localtonet key and the sync key. Never synced.</summary>
    public Dictionary<string, string> Local { get; set; } = [];
}

/// <summary>One Localtonet account Elio is signed in to. Its key is kept in the vault, never here.</summary>
public sealed class LocaltonetLogin
{
    /// <summary>What tells the accounts apart on this computer. Empty for the first one, which predates having several.</summary>
    public string Id { get; set; } = string.Empty;

    public string? Email { get; set; }
}

/// <summary>The device list from the last time Localtonet was asked, so restored tabs can find their device.</summary>
public sealed class LocaltonetCache : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;
    public List<HostEntry> Devices { get; set; } = [];
}
