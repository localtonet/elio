using System.Text;

namespace Elio.Core;

/// <content>Turning a file that another program wrote into text, whichever way that program wrote its letters down.</content>
public static partial class HostImport
{
    /// <summary>
    /// The text of a file that some other program wrote. A mark at the file's start says UTF-8 or UTF-16 where
    /// there is one, which is how Windows writes a .rdp file. Without a mark the bytes are UTF-8 in nearly every
    /// file there is. Where they are not, the program wrote in the code page of the Windows it ran on, and such
    /// a file is most often imported on the computer that wrote it, so this computer's code page is tried.
    /// </summary>
    public static string TextOf(byte[] file)
    {
        ReadOnlySpan<byte> bytes = file;
        if (bytes.StartsWith<byte>([0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.StartsWith<byte>([0xFF, 0xFE])) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith<byte>([0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(bytes[2..]);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Nothing comes back where the computer's own code page is UTF-8 already, or where it has none because
            // it is not Windows. Latin-1 reads every byte as some letter, so a name comes out with a wrong letter
            // in it rather than with a hole.
            Encoding own = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.Latin1;
            return own.GetString(bytes);
        }
    }
}
