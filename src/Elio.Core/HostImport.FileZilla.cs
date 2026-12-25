using System.Globalization;
using System.Xml.Linq;

namespace Elio.Core;

/// <content>FileZilla's Site Manager, as it is kept in sitemanager.xml and written when the sites are exported. Its folders become groups here.</content>
public static partial class HostImport
{
    // The number FileZilla writes for a site reached over SSH.
    private const int FileZillaSftp = 1;

    /// <summary>
    /// The SFTP and FTP sites of FileZilla's Site Manager, in groups named after its folders. Sites of every other kind,
    /// which are web addresses and cloud storage, are left out. Passwords are not read.
    /// </summary>
    /// <exception cref="ImportFormatException">The text is not XML, or is not a FileZilla file that holds sites.</exception>
    public static HostLibrary FromFileZilla(string xml)
    {
        XElement root = LoadImportedXml(xml, "FileZilla");
        if (root.Name.LocalName != "FileZilla3" || root.Element("Servers") is not XElement servers) throw NotAListFrom("FileZilla");

        var library = new HostLibrary();
        ReadFileZillaFolder(servers, [], library, new ImportedFolders(library));
        return library;
    }

    // This calls itself for each folder inside a folder. LoadImportedXml has already turned away anything nested deep enough for that to matter.
    private static void ReadFileZillaFolder(XElement folder, List<string> path, HostLibrary library, ImportedFolders folders)
    {
        foreach (XElement child in folder.Elements())
        {
            if (child.Name.LocalName == "Folder")
            {
                // A folder without a name adds nothing to the path, so what it holds lands in the folder around it.
                ReadFileZillaFolder(child, [.. path, OwnText(child)], library, folders);
                continue;
            }

            if (child.Name.LocalName != "Server") continue;

            // Only the fields named here are looked at. The password sits beside them and is never asked for.
            string Field(string name) => child.Element(name)?.Value.Trim() ?? string.Empty;

            // A site that names no protocol is FTP to FileZilla.
            if (!int.TryParse(Field("Protocol"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int protocol)) protocol = 0;
            FtpEncryption? ftp = EncryptionOfFileZilla(protocol);
            if ((protocol != FileZillaSftp && ftp is null) || Field("Host") is not { Length: > 0 } address) continue;

            // Old versions wrote a site's name the way a folder's is written, as the element's own text.
            string name = Field("Name") is { Length: > 0 } named ? named : OwnText(child);
            library.Hosts.Add(ftp is { } encryption
                ? ImportedFtp(name, address, Field("Port"), Field("User"), encryption, FolderOfFileZilla(Field("RemoteDir")), Field("EncodingType") == "Custom" ? Field("CustomEncoding") : null, folders.Place(path))
                : ImportedSsh(name, address, PortOr(Field("Port"), ConnectionResolver.DefaultSshPort), Field("User"), Field("Keyfile"), folders.Place(path)));
        }
    }

    // FTP is there in four forms: encrypted if the server knows how, from the start, in any case, and never. The other
    // numbers are not FTP.
    private static FtpEncryption? EncryptionOfFileZilla(int protocol) => protocol switch
    {
        0 => FtpEncryption.WhenOffered,
        3 => FtpEncryption.FromTheStart,
        4 => FtpEncryption.Required,
        6 => FtpEncryption.None,
        _ => null,
    };

    /// <summary>
    /// The folder a site opens in. FileZilla writes the kind of its server first, then what comes before the first folder,
    /// and then each folder with its length in front: "1 0 4 home 3 web" is /home/web.
    /// </summary>
    /// <returns>Null for a server whose folders are written in another way, and for what cannot be read.</returns>
    private static string? FolderOfFileZilla(string text)
    {
        if (!text.StartsWith("1 0 ", StringComparison.Ordinal) && !text.StartsWith("0 0 ", StringComparison.Ordinal)) return null;

        ReadOnlySpan<char> rest = text.AsSpan(4);
        string path = string.Empty;
        while (rest.Length > 0)
        {
            int space = rest.IndexOf(' ');
            if (space < 1 || !int.TryParse(rest[..space], NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length < 1 || length > rest.Length - space - 1) return null;

            path += string.Concat("/", rest.Slice(space + 1, length));
            rest = rest[(space + 1 + length)..].TrimStart(' ');
        }

        return path;
    }

    /// <summary>
    /// The text an element holds itself, in front of or between the elements inside it. That is where FileZilla
    /// writes a folder's name. The text of the elements inside is left alone.
    /// </summary>
    private static string OwnText(XElement element) =>
        element.Nodes().OfType<XText>().Select(text => text.Value.Trim()).FirstOrDefault(text => text.Length > 0) ?? string.Empty;
}
