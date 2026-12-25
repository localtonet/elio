namespace Elio.Core;

/// <content>A .rdp file, the saved connection that the Remote Desktop client of Windows opens. One file is one computer.</content>
public static partial class HostImport
{
    /// <summary>
    /// The computer a .rdp file connects to, as a library with that one server in it. The address, the port, the user,
    /// where its sound is heard and whether the clipboard is shared are taken from the file's "name:type:value" lines.
    /// The password is not read, and neither is the size: every file has one, of a window in that other program.
    /// </summary>
    /// <param name="text">The file's text. Windows writes these files as UTF-16, and decoding them is left to the caller.</param>
    /// <param name="fileName">The file's name or path. The server is called this, without the extension.</param>
    /// <exception cref="ImportFormatException">The file does not say which computer to connect to.</exception>
    public static HostLibrary FromRdpFile(string text, string fileName)
    {
        string full = string.Empty, user = string.Empty, domain = string.Empty;
        string? serverPort = null;
        var desktop = new DesktopSettings();

        foreach (string line in WithoutEncodingMark(text).Split('\n'))
        {
            // The value is everything after the second colon, and may hold colons of its own.
            int type = line.IndexOf(':');
            int value = type < 0 ? -1 : line.IndexOf(':', type + 1);
            if (value < 0) continue;

            // Only these lines have their value taken out. The password is on another line and is passed over.
            switch (line[..type].Trim().ToLowerInvariant())
            {
                case "full address":
                    full = line[(value + 1)..].Trim();
                    break;

                case "server port":
                    serverPort = line[(value + 1)..].Trim();
                    break;

                case "username":
                    user = line[(value + 1)..].Trim();
                    break;

                case "domain":
                    domain = line[(value + 1)..].Trim();
                    break;

                case "audiomode":
                    desktop.Sound = line[(value + 1)..].Trim() switch { "1" => DesktopSound.There, "2" => DesktopSound.Nowhere, _ => DesktopSound.Here };
                    break;

                case "redirectclipboard":
                    desktop.OwnClipboard = line[(value + 1)..].Trim() == "0";
                    break;
            }
        }

        (string address, int? port) = SplitRdpAddress(full);
        if (address.Length == 0)
        {
            throw new ImportFormatException(0, L.T("This file does not say which computer to connect to. Its \"full address\" line is missing or empty."));
        }

        HostEntry host = ImportedDesktop(
            Path.GetFileNameWithoutExtension(fileName).Trim(),
            address,

            // A port written after the address overrules the line that gives the port on its own.
            port ?? PortOr(serverPort, DesktopLogin.UsualPort),
            user,
            domain,
            group: null);
        host.Desktop = DesktopSettings.Stored(desktop);
        return new HostLibrary { Hosts = [host] };
    }

    /// <summary>
    /// Takes "host", "host:port", "[IPv6]" and "[IPv6]:port" apart. An IPv6 address is full of colons itself, so
    /// it can only carry a port when it stands in square brackets.
    /// </summary>
    private static (string Address, int? Port) SplitRdpAddress(string value)
    {
        value = value.Trim();
        if (value.StartsWith('[') && value.IndexOf(']') is > 0 and var close)
        {
            string after = value[(close + 1)..];
            return (value[1..close].Trim(), after.StartsWith(':') ? PortIn(after[1..]) : null);
        }

        // Several colons without brackets are an IPv6 address on its own.
        int colon = value.LastIndexOf(':');
        if (colon < 0 || value.IndexOf(':') != colon) return (value, null);

        return (value[..colon].Trim(), PortIn(value[(colon + 1)..]));
    }
}
