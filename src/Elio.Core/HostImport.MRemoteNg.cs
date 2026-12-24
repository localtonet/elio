using System.Xml.Linq;

namespace Elio.Core;

/// <content>mRemoteNG's connection file, confCons.xml. Its folders become groups here, and what a connection takes from its folder is filled in.</content>
public static partial class HostImport
{
    /// <summary>The settings a connection may take from the folder it is in instead of having its own, as the file writes them.</summary>
    private readonly record struct MRemoteSettings(string Protocol, string Port, string Username, string Domain);

    /// <summary>
    /// The SSH, Telnet, Remote Desktop and VNC connections of an mRemoteNG connection file, in groups named after its
    /// folders. Connections of every other kind are left out. Passwords are not read.
    /// </summary>
    /// <exception cref="ImportFormatException">The text is not XML, is not a connection file, or is one that was encrypted as a whole.</exception>
    public static HostLibrary FromMRemoteNg(string xml)
    {
        // Only the element's own name is compared, so a file whose root carries no namespace is read the same way.
        XElement root = LoadImportedXml(xml, "mRemoteNG");
        if (root.Name.LocalName != "Connections") throw NotAListFrom("mRemoteNG");

        // With this on, everything inside the root is one run of encrypted text, and no connection can be told from another.
        if (IsOn(root, "FullFileEncryption"))
        {
            throw new ImportFormatException(0, L.T("This file is encrypted as a whole, so the servers in it cannot be read. In mRemoteNG, turn off full file encryption, save the connections again, and then import the file."));
        }

        var library = new HostLibrary();
        ReadMRemoteFolder(root, null, [], library, new ImportedFolders(library));
        return library;
    }

    // This calls itself for each folder inside a folder. LoadImportedXml has already turned away anything nested deep enough for that to matter.
    private static void ReadMRemoteFolder(XElement folder, MRemoteSettings? above, List<string> path, HostLibrary library, ImportedFolders folders)
    {
        foreach (XElement node in folder.Elements().Where(element => element.Name.LocalName == "Node"))
        {
            // Only the attributes named here are looked at. The password is another one and is never asked for.
            string Own(string name) => ((string?)node.Attribute(name))?.Trim() ?? string.Empty;

            // A node marked as inheriting a setting uses its folder's, and what it holds for that setting itself
            // is whatever was there before. Nodes at the top have no folder to take anything from.
            string Setting(string name, string? fromFolder) => fromFolder is not null && IsOn(node, "Inherit" + name) ? fromFolder : Own(name);

            var settings = new MRemoteSettings(
                Setting("Protocol", above?.Protocol),
                Setting("Port", above?.Port),
                Setting("Username", above?.Username),
                Setting("Domain", above?.Domain));

            if (Own("Type").Equals("Container", StringComparison.OrdinalIgnoreCase))
            {
                ReadMRemoteFolder(node, settings, [.. path, Own("Name")], library, folders);
                continue;
            }

            // The address is never taken from the folder. A connection without one has nowhere to go.
            if (Own("Hostname") is not { Length: > 0 } address) continue;

            string name = Own("Name");
            switch (settings.Protocol.ToUpperInvariant())
            {
                case "SSH1" or "SSH2":
                    library.Hosts.Add(ImportedSsh(name, address, PortOr(settings.Port, ConnectionResolver.DefaultSshPort), settings.Username, null, folders.Place(path)));
                    break;

                case "TELNET":
                    library.Hosts.Add(ImportedTelnet(name, address, PortOr(settings.Port, UsualTelnetPort), folders.Place(path)));
                    break;

                case "RDP":
                    library.Hosts.Add(ImportedDesktop(name, address, PortOr(settings.Port, DesktopLogin.UsualPort), settings.Username, settings.Domain, folders.Place(path)));
                    break;

                case "VNC":
                    library.Hosts.Add(ImportedVnc(name, address, PortOr(settings.Port, DesktopLogin.UsualVncPort), folders.Place(path)));
                    break;

                // Web pages, external programs and the rest have nothing here that could open them.
            }
        }
    }

    // mRemoteNG reads these without minding upper and lower case, so the same is done here.
    private static bool IsOn(XElement element, string attribute) =>
        string.Equals(((string?)element.Attribute(attribute))?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
}
