using System.Globalization;
using System.Xml.Linq;

namespace Elio.Core;

/// <content>FileZilla's Site Manager, as it is kept in sitemanager.xml and written when the sites are exported. Its folders become groups here.</content>
public static partial class HostImport
{
    // The number FileZilla writes for a site reached over SSH. The others are FTP in its several forms, web addresses and cloud storage.
    private const int FileZillaSftp = 1;

    /// <summary>
    /// The SFTP sites of FileZilla's Site Manager, in groups named after its folders. Sites of every other kind
    /// are left out, because nothing here speaks FTP. Passwords are not read.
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

            // A site that names no protocol is plain FTP to FileZilla.
            if (!int.TryParse(Field("Protocol"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int protocol) || protocol != FileZillaSftp) continue;
            if (Field("Host") is not { Length: > 0 } address) continue;

            library.Hosts.Add(ImportedSsh(
                // Old versions wrote a site's name the way a folder's is written, as the element's own text.
                Field("Name") is { Length: > 0 } name ? name : OwnText(child),
                address,
                PortOr(Field("Port"), ConnectionResolver.DefaultSshPort),
                Field("User"),
                Field("Keyfile"),
                folders.Place(path)));
        }
    }

    /// <summary>
    /// The text an element holds itself, in front of or between the elements inside it. That is where FileZilla
    /// writes a folder's name. The text of the elements inside is left alone.
    /// </summary>
    private static string OwnText(XElement element) =>
        element.Nodes().OfType<XText>().Select(text => text.Value.Trim()).FirstOrDefault(text => text.Length > 0) ?? string.Empty;
}
