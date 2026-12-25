using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Elio.Core;

/// <content>WinSCP's saved sites, from the WinSCP.ini it keeps or exports, and from the registry where it keeps them otherwise.</content>
public static partial class HostImport
{
    private const string WinScpSessionsKey = @"Software\Martin Prikryl\WinSCP 2\Sessions";
    private const string WinScpSessionsSection = @"Sessions\";

    // The entry that holds what a new site starts out with. It is not a site itself.
    private const string WinScpDefaults = "Default Settings";

    // The only values of a site that are taken out of the file. The password is not among them, so it is never kept, not even to be thrown away.
    private static readonly HashSet<string> WinScpValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "HostName", "PortNumber", "UserName", "FSProtocol", "PublicKeyFile", "IsWorkspace", "Ftps", "RemoteDirectory",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The sites in a WinSCP.ini that are reached over SSH, which is what SFTP and SCP run on, or over FTP. A site saved
    /// as "prod/web1" is web1 in the folder prod, and the folder becomes a group. WebDAV and S3 sites are left out.
    /// Passwords are not read.
    /// </summary>
    /// <exception cref="ImportFormatException">The text has no section for a site, so it is not a WinSCP configuration.</exception>
    public static HostLibrary FromWinScpIni(string text)
    {
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? session = null;
        bool any = false;

        void EndSession()
        {
            if (session is not null) AddWinScpSession(library, folders, session, values.GetValueOrDefault);
            session = null;
            values.Clear();
        }

        foreach (string raw in WithoutEncodingMark(text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                EndSession();

                // Each site has a section of its own directly under Sessions. A backslash in a site's name is
                // written as an escape, so a second one here would start something that is not a site.
                string section = line[1..^1];
                if (section.Length > WinScpSessionsSection.Length
                    && section.StartsWith(WinScpSessionsSection, StringComparison.OrdinalIgnoreCase)
                    && !section[WinScpSessionsSection.Length..].Contains('\\'))
                {
                    session = section[WinScpSessionsSection.Length..];
                    any = true;
                }
            }
            else if (session is not null && !line.StartsWith(';') && line.IndexOf('=') is > 0 and var equals && line[..equals].TrimEnd() is var key && WinScpValues.Contains(key))
            {
                values[key] = line[(equals + 1)..].TrimStart();
            }
        }

        EndSession();
        if (!any) throw NotAListFrom("WinSCP");
        return library;
    }

    /// <summary>
    /// The same sites from the registry, which is where WinSCP keeps them unless it was told to use a file.
    /// Nothing is found, and nothing goes wrong, on a computer that never ran WinSCP.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static HostLibrary FromWinScpRegistry()
    {
        if (!OperatingSystem.IsWindows()) return new HostLibrary();

        using RegistryKey? sessions = Registry.CurrentUser.OpenSubKey(WinScpSessionsKey);
        return sessions is null ? new HostLibrary() : ReadWinScpSessions(sessions);
    }

    /// <summary>The sites under a registry key that holds one key for each of them, as WinSCP's Sessions key does.</summary>
    [SupportedOSPlatform("windows")]
    internal static HostLibrary ReadWinScpSessions(RegistryKey sessions)
    {
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        foreach (string name in sessions.GetSubKeyNames())
        {
            using RegistryKey? session = sessions.OpenSubKey(name);
            if (session is null) continue;

            // The registry keeps numbers as numbers and the file keeps them as text. They are read as text either way.
            AddWinScpSession(library, folders, name, value => session.GetValue(value) switch
            {
                string text => text,
                int number => number.ToString(CultureInfo.InvariantCulture),
                _ => null,
            });
        }

        return library;
    }

    /// <summary>
    /// Adds one saved site, given its name as WinSCP wrote it and a way to look up its values. The file and the
    /// registry hold the same names and values, so both are read through this.
    /// </summary>
    private static void AddWinScpSession(HostLibrary library, ImportedFolders folders, string escapedName, Func<string, string?> value)
    {
        string[] path = UnescapeWinScp(escapedName).Split('/');
        if (path.Length == 1 && path[0].Trim().Equals(WinScpDefaults, StringComparison.OrdinalIgnoreCase)) return;

        // Only the values named here are looked up, in the registry as in the file. The password is never asked for.
        string Text(string key) => UnescapeWinScp(value(key) ?? string.Empty).Trim();
        bool Number(string key, out int number) => int.TryParse(value(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

        // 0 is SCP, 1 is SFTP that may fall back to SCP, and 2 is SFTP alone: all three run over SSH. 5 is FTP, and the
        // other numbers are WebDAV and S3. A site that names none is one that was left at SFTP.
        const int Ftp = 5;
        if (Number("FSProtocol", out int protocol) && protocol is not (0 or 1 or 2 or Ftp)) return;

        // A workspace is the set of tabs that were open, saved under numbers instead of names. Each of them is
        // a site that is in the list already, or a connection nobody chose to keep.
        if (Number("IsWorkspace", out int workspace) && workspace != 0) return;

        string address = Text("HostName"), user = Text("UserName");

        // A host name saved as "user@host" is taken apart by WinSCP when it loads the site, at the last "@".
        if (address.LastIndexOf('@') is >= 0 and var at) (user, address) = (address[..at], address[(at + 1)..]);
        if (address.Length == 0) return;

        if (protocol == Ftp)
        {
            // 1 is encrypted from the start, 2 and 3 are encrypted once the server was asked. What WinSCP begins with is no
            // encryption at all, so that says nothing about what somebody wanted.
            Number("Ftps", out int encrypted);
            FtpEncryption encryption = encrypted switch { 1 => FtpEncryption.FromTheStart, 2 or 3 => FtpEncryption.Required, _ => FtpEncryption.WhenOffered };
            library.Hosts.Add(ImportedFtp(path[^1].Trim(), address, value("PortNumber"), user, encryption, Text("RemoteDirectory"), null, folders.Place(path[..^1])));
            return;
        }

        library.Hosts.Add(ImportedSsh(
            path[^1].Trim(),
            address,
            PortOr(value("PortNumber"), ConnectionResolver.DefaultSshPort),
            user,

            // WinSCP lets the path name variables such as %USERPROFILE%, and fills them in when it connects.
            Environment.ExpandEnvironmentVariables(Text("PublicKeyFile")),
            folders.Place(path[..^1])));
    }

    /// <summary>
    /// Undoes the way WinSCP writes names and values, where every character it does not trust in a registry key
    /// is a percent sign and two hex digits. A plus sign stays a plus sign.
    /// </summary>
    internal static string UnescapeWinScp(string text)
    {
        if (!text.Contains('%')) return text;

        // Read as bytes first, because one letter outside ASCII is spread over several escapes.
        var bytes = new List<byte>(text.Length);
        int copied = 0;
        for (int i = 0; i + 2 < text.Length; i++)
        {
            if (text[i] != '%' || !byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte escaped)) continue;

            bytes.AddRange(Encoding.UTF8.GetBytes(text[copied..i]));
            bytes.Add(escaped);
            i += 2;
            copied = i + 1;
        }

        bytes.AddRange(Encoding.UTF8.GetBytes(text[copied..]));
        byte[] all = [.. bytes];

        // Text with letters outside ASCII is written as UTF-8 with its byte order mark in front. Without the
        // mark the bytes are in whatever code page that Windows used, which nothing in the text names.
        ReadOnlySpan<byte> mark = [0xEF, 0xBB, 0xBF];
        if (all.AsSpan().StartsWith(mark)) return Encoding.UTF8.GetString(all, mark.Length, all.Length - mark.Length);

        try
        {
            return StrictUtf8.GetString(all);
        }
        catch (DecoderFallbackException)
        {
            // Western European is the likeliest code page, and reads every byte as some letter.
            return Encoding.Latin1.GetString(all);
        }
    }
}
