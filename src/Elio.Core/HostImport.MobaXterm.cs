using System.Globalization;

namespace Elio.Core;

/// <content>MobaXterm's saved sessions, from its MobaXterm.ini or from a .mxtsessions file it exports. Its folders become groups here.</content>
public static partial class HostImport
{
    // The number a session's settings begin with, which says what kind of session it is.
    private const int MobaXtermSsh = 0;
    private const int MobaXtermTelnet = 1;
    private const int MobaXtermRdp = 4;
    private const int MobaXtermVnc = 5;

    // Where each thing stands among a session's settings, with the kind counted as the first.
    private const int MobaXtermAddress = 1;
    private const int MobaXtermPort = 2;
    private const int MobaXtermUser = 3;
    private const int MobaXtermKey = 14;

    // What MobaXterm writes for no user in particular.
    private const string MobaXtermNoUser = "<default>";

    // What MobaXterm writes in place of the characters that would cut a session's line in the wrong place.
    private static readonly (string Written, string Meant)[] MobaXtermEscapes =
    [
        ("__PTVIRG__", ";"), ("__DBLQUO__", "\""), ("__PIPE__", "|"), ("__PERCENT__", "%"), ("__DIEZE__", "#"),
    ];

    /// <summary>
    /// The SSH, Telnet, Remote Desktop and VNC sessions MobaXterm has saved, in groups named after its folders.
    /// Sessions of every other kind are left out. Passwords are kept in another part of the file, which is not read.
    /// </summary>
    /// <remarks>
    /// MobaXterm does not document this file. The layout read here is the one that several independent programs
    /// which convert it agree on, and only the settings they agree on are used.
    /// </remarks>
    /// <exception cref="ImportFormatException">The text has no section of bookmarks, so it is not a file of MobaXterm's.</exception>
    public static HostLibrary FromMobaXterm(string text)
    {
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var sessions = new List<(string Name, string Line)>();
        string folder = string.Empty;
        bool bookmarks = false, any = false;

        // A section is placed once it has ended, so it does not matter where in it the folder's name is written.
        void EndSection()
        {
            string[] path = UnescapeMobaXterm(folder).Split('\\');
            foreach (var (name, line) in sessions) AddMobaXtermSession(library, folders, path, name, line);
            sessions.Clear();
            folder = string.Empty;
        }

        foreach (string raw in WithoutEncodingMark(text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                EndSection();

                // The first folder's section is "Bookmarks", and each further one has a number after it.
                string section = line[1..^1].Trim();
                bookmarks = section.Equals("Bookmarks", StringComparison.OrdinalIgnoreCase) || section.StartsWith("Bookmarks_", StringComparison.OrdinalIgnoreCase);
                any |= bookmarks;
            }
            else if (bookmarks && !line.StartsWith(';') && line.IndexOf('=') is > 0 and var equals)
            {
                string key = line[..equals].Trim(), value = line[(equals + 1)..];

                // Two lines of a section describe the folder: where it is, and its icon. Every other line is a session.
                if (key.Equals("SubRep", StringComparison.OrdinalIgnoreCase)) folder = value.Trim();
                else if (!key.Equals("ImgNum", StringComparison.OrdinalIgnoreCase)) sessions.Add((key, value));
            }
        }

        EndSection();
        if (!any) throw NotAListFrom("MobaXterm");
        return library;
    }

    private static void AddMobaXtermSession(HostLibrary library, ImportedFolders folders, string[] path, string name, string line)
    {
        // "#" cuts a session's line into parts, and the third of them holds its settings, cut by "%".
        string[] parts = line.Split('#');
        if (parts.Length < 3) return;

        string[] settings = parts[2].Split('%');
        string Setting(int index) => index < settings.Length ? UnescapeMobaXterm(settings[index]).Trim() : string.Empty;

        if (!int.TryParse(settings[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kind)) return;
        if (Setting(MobaXtermAddress) is not { Length: > 0 } address) return;

        string title = UnescapeMobaXterm(name);
        string user = Setting(MobaXtermUser);
        if (user == MobaXtermNoUser) user = string.Empty;

        switch (kind)
        {
            case MobaXtermSsh:
                // Older versions wrote fewer settings, so what stands in the key's place is only taken when it looks like a path.
                string? key = Setting(MobaXtermKey) is { } file && file.IndexOfAny(['\\', '/']) >= 0 ? ExpandMobaXtermPath(file) : null;
                library.Hosts.Add(ImportedSsh(title, address, PortOr(Setting(MobaXtermPort), ConnectionResolver.DefaultSshPort), user, key, folders.Place(path)));
                break;

            case MobaXtermTelnet:
                library.Hosts.Add(ImportedTelnet(title, address, PortOr(Setting(MobaXtermPort), UsualTelnetPort), folders.Place(path)));
                break;

            case MobaXtermRdp:
                library.Hosts.Add(ImportedDesktop(title, address, PortOr(Setting(MobaXtermPort), DesktopLogin.UsualPort), user, string.Empty, folders.Place(path)));
                break;

            // What stands in the user's place is something else for these.
            case MobaXtermVnc:
                library.Hosts.Add(ImportedVnc(title, address, PortOr(Setting(MobaXtermPort), DesktopLogin.UsualVncPort), folders.Place(path)));
                break;

            // FTP, SFTP, serial lines, local shells and the rest are left out.
        }
    }

    private static string UnescapeMobaXterm(string text)
    {
        if (!text.Contains("__", StringComparison.Ordinal)) return text;

        foreach (var (written, meant) in MobaXtermEscapes) text = text.Replace(written, meant, StringComparison.Ordinal);
        return text;
    }

    /// <summary>
    /// Puts this computer's folders where MobaXterm wrote a name of its own for them, such as _ProfileDir_ for
    /// the user's own folder. The file does not say which drive _CurrentDrive_ was. The programs that convert
    /// these files take it to be C, and so does this.
    /// </summary>
    private static string ExpandMobaXtermPath(string path) => path
        .Replace("_CurrentDrive_:", "C:", StringComparison.Ordinal)
        .Replace("_CurrentDrive_", "C:", StringComparison.Ordinal)
        .Replace("_ProfileDir_", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.Ordinal)
        .Replace("_MyDocuments_", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), StringComparison.Ordinal)
        .Replace("_AppDataDir_", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.Ordinal);
}
