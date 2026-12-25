using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Elio.Core;

/// <content>What the imports from other programs' own files share: the folders servers are sorted into, the ports left unsaid, and XML read without following anything it points to.</content>
public static partial class HostImport
{
    private const int UsualTelnetPort = 23;

    // Nobody nests folders this deep by hand. A server that sits deeper is put into the deepest folder that is
    // kept, so a file made to nest without end cannot make a tree of groups without end.
    private const int MaxFolderDepth = 64;

    // Loading XML gets slower with every level of nesting, and a few megabytes of nothing but nesting take
    // minutes. None of the programs read here writes anything that comes near this depth.
    private const int MaxXmlDepth = 128;

    /// <summary>
    /// The groups that stand for another program's folders. A group is made when the first server is put into
    /// it, so a folder that held nothing the import takes leaves no empty group behind.
    /// </summary>
    private sealed class ImportedFolders(HostLibrary library)
    {
        private readonly Dictionary<(Guid? Parent, string Name), HostGroup> _groups = [];

        /// <summary>The group at the end of a path of folder names, made along with the ones before it. Null when the path is empty.</summary>
        public Guid? Place(IEnumerable<string> path)
        {
            Guid? parent = null;
            foreach (string name in path.Select(part => part.Trim()).Where(part => part.Length > 0).Take(MaxFolderDepth))
            {
                if (!_groups.TryGetValue((parent, name), out HostGroup? group))
                {
                    _groups[(parent, name)] = group = new HostGroup { Name = name, ParentId = parent };
                    library.Groups.Add(group);
                }

                parent = group.Id;
            }

            return parent;
        }
    }

    // For text that is not the kind of file at all, where no single line is to blame.
    private static ImportFormatException NotAListFrom(string program) =>
        new(0, L.T("That file does not hold a list of servers from {0}.", program));

    // Some programs put a mark at the very start of a file to say how it is encoded, and it can survive into the text.
    private static string WithoutEncodingMark(string text) => text.StartsWith('\uFEFF') ? text[1..] : text;

    /// <summary>The root element of XML that another program wrote, or that someone made to look as if it had.</summary>
    /// <exception cref="ImportFormatException">The text is not XML, declares a document type, or is nested deeper than any of these programs nests.</exception>
    private static XElement LoadImportedXml(string xml, string program)
    {
        // A document type can name files and addresses for the reader to fetch, and entities that grow without end
        // once they are expanded. None of the programs read here writes one, so a file that has one is turned away.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        string text = WithoutEncodingMark(xml);
        try
        {
            // Read through once before anything is built from it. That takes no time worth the name, and it is
            // the place to stop a file whose nesting would keep the loading below busy for minutes.
            using (var scan = XmlReader.Create(new StringReader(text), settings))
            {
                while (scan.Read())
                {
                    if (scan.Depth > MaxXmlDepth) throw NotUnderstood(scan is IXmlLineInfo at && at.HasLineInfo() ? at.LineNumber : 0);
                }
            }

            using var reader = XmlReader.Create(new StringReader(text), settings);
            return XDocument.Load(reader).Root ?? throw NotAListFrom(program);
        }
        catch (XmlException error)
        {
            throw error.LineNumber > 0 ? NotUnderstood(error.LineNumber) : NotAListFrom(program);
        }
    }

    /// <summary>The port a file gives, or the usual one for that kind of server when it gives none that can be a port.</summary>
    private static int PortOr(string? text, int usual) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535 ? port : usual;

    /// <summary>The port in a piece of text, or null when the text is not one.</summary>
    private static int? PortIn(string text) => PortOr(text, 0) is > 0 and var port ? port : null;

    /// <summary>
    /// A Windows account with its domain in front, which is how the two are kept as one user name here. A name
    /// that says where it belongs already, as "domain\user" or "user@domain", is left as it is.
    /// </summary>
    private static string WithDomain(string user, string domain) =>
        domain.Length == 0 || user.Contains('\\') || user.Contains('@') ? user : domain + "\\" + user;

    /// <summary>A server reached over SSH. An empty name becomes the address, and an empty user the one signed in here.</summary>
    private static HostEntry ImportedSsh(string name, string address, int port, string user, string? key, Guid? group) => new()
    {
        Name = name.Length > 0 ? name : address,
        Address = address,
        Port = port,
        User = user.Length > 0 ? user : Environment.UserName,
        KeyPath = string.IsNullOrEmpty(key) ? null : key,

        // Passwords are never taken from another program's file. Without a key nothing says how to log in, and ssh itself would try the agent first.
        UseAgent = string.IsNullOrEmpty(key),
        GroupId = group,
    };

    /// <summary>A server reached over Telnet, which asks for the user itself once connected.</summary>
    private static HostEntry ImportedTelnet(string name, string address, int port, Guid? group) => new()
    {
        Name = name.Length > 0 ? name : address,
        Kind = HostKind.Telnet,
        Address = address,
        Port = port,
        GroupId = group,
    };

    /// <summary>A computer whose desktop is shown over Remote Desktop. The domain may be empty, and so may the user.</summary>
    private static HostEntry ImportedDesktop(string name, string address, int port, string user, string domain, Guid? group) => new()
    {
        Name = name.Length > 0 ? name : address,
        Kind = HostKind.Rdp,
        Address = address,
        Port = port,

        // A desktop cannot be saved here without a user, and the one signed in on this computer is the likeliest.
        User = WithDomain(user.Length > 0 ? user : Environment.UserName, domain),
        GroupId = group,

        // The dialog that saves a desktop always leaves this off, so an imported one is no different from one typed in.
        AutoReconnect = false,
    };

    /// <summary>A computer whose desktop is shown over VNC. It has no user: neither program asks for one, since most servers do not.</summary>
    private static HostEntry ImportedVnc(string name, string address, int port, Guid? group) => new()
    {
        Name = name.Length > 0 ? name : address,
        Kind = HostKind.Vnc,
        Address = address,
        Port = port,
        GroupId = group,
        AutoReconnect = false,
    };

    /// <summary>A server whose files are reached over FTP. Without a user it lets anyone in, and other programs have a name for that one.</summary>
    /// <param name="folder">Where it opens. Only a whole path is taken: what another is counted from is up to that program.</param>
    private static HostEntry ImportedFtp(string name, string address, string? port, string user, FtpEncryption encryption, string? folder, string? charset, Guid? group) => new()
    {
        Name = name.Length > 0 ? name : address,
        Kind = HostKind.Ftp,
        Address = address,
        Port = PortOr(port, FtpSettings.PortFor(encryption)),
        User = user.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ? string.Empty : user,
        Ftp = FtpSettings.Stored(new FtpSettings { Encryption = encryption }),
        Directory = folder?.StartsWith('/') == true && folder.Length > 1 ? folder : null,
        Charset = Charsets.NameOf(charset),
        GroupId = group,
        AutoReconnect = false,
    };
}
