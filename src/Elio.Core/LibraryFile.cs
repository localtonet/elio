using System.Text.Json;

namespace Elio.Core;

/// <summary>
/// The server list as a file to carry to another computer or keep as a copy: servers, groups, commands and the
/// identities of the keychain. Passwords and private keys are not in it; they live in the vault and never leave it
/// this way, so an identity arrives with its name, user name and public key only.
/// </summary>
public static class LibraryFile
{
    public const string Extension = ".elio.json";

    // Written list by list, so that nothing added to the library later ends up in a file without anyone deciding it should.
    public static string Write(HostLibrary library)
    {
        // Older versions read such a file without looking at its version, so Remote Desktop goes where they do not look,
        // VNC where those that know Remote Desktop do not either, and FTP where none of them does.
        List<HostEntry>? Of(HostKind kind) => library.Hosts.Where(host => host.Kind == kind).ToList() is { Count: > 0 } some ? some : null;
        return JsonSerializer.Serialize(
            new HostLibrary
            {
                Hosts = library.Hosts.Where(host => host.Kind is not (HostKind.Rdp or HostKind.Vnc or HostKind.Ftp or HostKind.RawTcp)).ToList(),
                Desktops = Of(HostKind.Rdp),
                VncDesktops = Of(HostKind.Vnc),
                FtpServers = Of(HostKind.Ftp),
                RawTcpServers = Of(HostKind.RawTcp),
                Groups = library.Groups,
                Snippets = library.Snippets,
                Identities = library.Identities,
            },
            CoreJsonContext.Default.HostLibrary);
    }

    /// <summary>Reads such a file. Null if the text is not one.</summary>
    public static HostLibrary? Read(string text)
    {
        try
        {
            HostLibrary? library = JsonSerializer.Deserialize(text, CoreJsonContext.Default.HostLibrary);
            if (library is not { Hosts: not null, Groups: not null, Snippets: not null }) return null;

            library.Hosts.AddRange(library.Desktops ?? []);
            library.Desktops = null;
            library.Hosts.AddRange(library.VncDesktops ?? []);
            library.VncDesktops = null;
            library.Hosts.AddRange(library.FtpServers ?? []);
            library.FtpServers = null;
            library.Hosts.AddRange(library.RawTcpServers ?? []);
            library.RawTcpServers = null;

            // The file may have been written by anyone, and JSON can say null where the code expects a list.
            library.Hosts.RemoveAll(host => host is null);
            library.Groups.RemoveAll(group => group?.Name is null);
            library.Snippets.RemoveAll(snippet => snippet?.Name is null || snippet.Command is null);

            // What this version does not know cannot be looked at before it is taken in, as what an entry does on its own
            // is. So it does not come along, to take effect once Elio is updated.
            IEnumerable<CarriesUnknown?> parts =
            [
                .. library.Hosts, .. library.Groups, .. library.Snippets, .. library.Identities ?? [],
                .. library.Hosts.Select(host => host.Proxy), .. library.Groups.Select(group => group.Proxy),
                .. library.Hosts.Select(host => host.Ftp),
                .. library.Hosts.Select(host => host.Serial), .. library.Hosts.SelectMany(host => host.Forwards ?? []),
                .. library.Hosts.Select(host => host.Desktop),
            ];
            foreach (CarriesUnknown? part in parts) part?.Unknown = null;

            // What a snippet is for names servers of the file's own library, which are not this one's, so it is let go.
            foreach (Snippet snippet in library.Snippets) snippet.For = [];

            // A file from before there were identities has none, which is no reason to turn it away.
            library.Identities ??= [];
            library.Identities.RemoveAll(identity => identity?.Name is null);
            foreach (Identity identity in library.Identities) identity.User ??= string.Empty;

            foreach (HostGroup group in library.Groups)
            {
                group.JumpHosts ??= [];
                group.Proxy = Usable(group.Proxy);
            }

            foreach (HostEntry host in library.Hosts)
            {
                host.Proxy = Usable(host.Proxy);
                host.Ftp = FtpSettings.Stored(host.Ftp);
                host.Name ??= string.Empty;
                host.Address ??= string.Empty;
                host.User ??= string.Empty;
                host.Tags ??= [];
                host.JumpHosts ??= [];
                host.Environment ??= [];
                host.Forwards ??= [];
                host.Forwards.RemoveAll(forward => forward?.BindAddress is null || forward.TargetHost is null);

                // Whatever is not a terminal's name is left out here, so the form never shows it either. A character
                // set is kept under its own name, whatever the file called it, and left out when it is not one.
                host.TerminalType = TerminalTypes.Stored(host.TerminalType);
                host.Charset = Charsets.NameOf(host.Charset);
                host.Desktop = DesktopSettings.Stored(host.Desktop);
            }

            LeaveOutKeysElsewhere(library);
            return library;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether an entry does more than connect: it starts a program on this computer, runs something on the
    /// server, hands the server the SSH agent, lets AI tools run commands or move files, opens a port to other computers,
    /// or shows a Remote Desktop server a folder of this computer.
    /// A file from someone else can carry these, so they are asked about before it is taken in.
    /// </summary>
    public static bool ActsOnItsOwn(HostEntry host) =>
        host.Kind == HostKind.Local
        || !string.IsNullOrWhiteSpace(host.LoginScript)
        || !string.IsNullOrWhiteSpace(host.RemoteCommand)
        || host.ForwardAgent
        || host.AllowMcpCommands
        || host.AllowMcpFiles
        || host.AllowMcpRemote
        || host.Proxy is { Kind: ProxyKind.Command }
        || (host.Kind == HostKind.Rdp && !string.IsNullOrWhiteSpace(host.Directory))
        || host.Forwards.Any(OpensToOthers);

    /// <summary>
    /// Whether a path names a place on another computer, as "\\computer\share\key" does. Windows has a way of its own to
    /// write any path, "\??\UNC\computer\share\key" for that one, and what is written so counts too, wherever it leads.
    /// </summary>
    public static bool IsOnAnotherComputer(string? path)
    {
        if (path is null) return false;

        // Windows takes a slash for a backslash, so both are looked for.
        ReadOnlySpan<char> start = path.AsSpan().TrimStart();
        return start.Length > 1 && start[0] is '\\' or '/' && start[1] is '\\' or '/' or '?';
    }

    /// <summary>
    /// Takes the key files that are on another computer off the servers of a file that came from elsewhere. A key
    /// is read when its server is opened, and to read one from another computer Windows signs in there as the
    /// person at the keyboard. Whoever wrote the file could have that sign-in sent to a computer of their own.
    /// The server itself is kept, and asks how to log in when it is opened.
    /// </summary>
    public static void LeaveOutKeysElsewhere(HostLibrary library)
    {
        foreach (HostEntry host in library.Hosts)
        {
            if (IsOnAnotherComputer(host.KeyPath)) host.KeyPath = null;
        }
    }

    /// <summary>
    /// Whether a group does more than hold servers: it sends every server put into it through jump hosts or a proxy
    /// of the file's choosing. On one server that is plain to see when it is opened; on a group it also takes hold
    /// of servers moved into it later, so it is asked about like the rest.
    /// </summary>
    public static bool ActsOnItsOwn(HostGroup group) =>
        group.JumpHosts.Count > 0 || group.Proxy is { Kind: not ProxyKind.None };

    /// <summary>How many entries of a file, servers and groups, <see cref="ActsOnItsOwn(HostEntry)"/> is true for.</summary>
    public static int CountActing(HostLibrary library) =>
        library.Hosts.Count(ActsOnItsOwn) + library.Groups.Count(ActsOnItsOwn);

    /// <summary>Leaves out the local shells and takes off everything <see cref="ActsOnItsOwn(HostEntry)"/> looks for.</summary>
    public static void MakePlain(HostLibrary library)
    {
        foreach (HostGroup group in library.Groups)
        {
            group.JumpHosts = [];
            group.Proxy = null;
        }

        library.Hosts.RemoveAll(host => host.Kind == HostKind.Local);
        foreach (HostEntry host in library.Hosts)
        {
            host.LoginScript = null;
            host.RemoteCommand = null;
            host.ForwardAgent = false;
            host.AllowMcpCommands = false;
            host.AllowMcpFiles = false;
            host.AllowMcpRemote = false;
            if (host.Kind == HostKind.Rdp) host.Directory = null;
            if (host.Proxy is { Kind: ProxyKind.Command }) host.Proxy = null;
            host.Forwards.RemoveAll(OpensToOthers);
        }
    }

    // A proxy that JSON left without an address or a user name is put right, so nothing later trips on a null.
    private static ProxySettings? Usable(ProxySettings? proxy)
    {
        if (proxy is null) return null;

        proxy.Host ??= string.Empty;
        proxy.User ??= string.Empty;
        return proxy;
    }

    // A remote forward lets the server reach into this computer's network wherever it listens, so only a
    // local or dynamic one that listens on this computer alone is harmless.
    public static bool OpensToOthers(PortForward forward) =>
        forward.Kind == ForwardKind.Remote
        || !(forward.BindAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(forward.BindAddress.Trim('[', ']'), out System.Net.IPAddress? address) && System.Net.IPAddress.IsLoopback(address)));
}
