using System.Globalization;
using System.Text;
using System.Text.Unicode;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// Reads what an FTP server says and writes what it is told, names of files above all, in the character set it has them
/// in. The protocol is older than any agreement on that, so without one chosen by the user it is found out on the way.
/// </summary>
/// <remarks>
/// Whatever a name is read as, it goes back as the bytes it came as, so that the file can be asked for. A name that the
/// set has no letters for is not sent at all: with question marks in their place it could be that of another file.
/// </remarks>
internal sealed class FtpText(Encoding? chosen)
{
    // Bytes that are no letter in a set that has letters for everything else are kept as halves of a pair, which no text
    // from anywhere else holds.
    private const char Kept = '\uDC00';

    private volatile Encoding? _old;

    /// <summary>Whether the server has said that its names are in UTF-8. Single ones that are not are left over from before.</summary>
    public bool IsUtf8Promised { get; set; }

    /// <summary>Whether the user has said which set it is.</summary>
    public bool IsChosen => chosen is not null;

    /// <summary>Looks at a whole list before any of it is read, so that all of its names are read alike.</summary>
    public void LookAt(ReadOnlySpan<byte> bytes)
    {
        // One name that cannot be UTF-8 settles it for all of them. Such a server most likely has the set that was usual
        // where its users are, and those are mostly where this one is too.
        if (chosen is null && _old is null && !IsUtf8Promised && !Utf8.IsValid(bytes)) _old = UsualHere();
    }

    public string Read(ReadOnlySpan<byte> bytes)
    {
        LookAt(bytes);
        return (chosen ?? _old) is { } known ? known.GetString(bytes) : Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : ReadKeeping(bytes);
    }

    /// <exception cref="IOException">There is something in it that the set has no letter for.</exception>
    public byte[] Write(string text)
    {
        if ((chosen ?? _old) is { } known)
        {
            byte[] written = known.GetBytes(text);
            return known.GetString(written) == text ? written : throw new IOException(L.T("That name is not valid."));
        }

        var bytes = new List<byte>(text.Length);
        Span<byte> one = stackalloc byte[4];
        for (int i = 0; i < text.Length;)
        {
            if (Rune.TryGetRuneAt(text, i, out Rune rune))
            {
                bytes.AddRange(one[..rune.EncodeToUtf8(one)]);
                i += rune.Utf16SequenceLength;
            }
            else
            {
                int kept = text[i++] - Kept;
                bytes.Add(kept is >= 0x80 and <= 0xFF ? (byte)kept : throw new IOException(L.T("That name is not valid.")));
            }
        }

        return [.. bytes];
    }

    private static string ReadKeeping(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(bytes.Length);
        while (bytes.Length > 0)
        {
            if (Rune.DecodeFromUtf8(bytes, out Rune rune, out int length) == System.Buffers.OperationStatus.Done)
            {
                text.Append(rune.ToString());
            }
            else
            {
                length = 1;
                text.Append((char)(Kept + bytes[0]));
            }

            bytes = bytes[length..];
        }

        return text.ToString();
    }

    private static Encoding UsualHere()
    {
        int page = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        return (page > 0 ? Charsets.Find("CP" + page.ToString(CultureInfo.InvariantCulture)) : null) ?? Encoding.Latin1;
    }
}
