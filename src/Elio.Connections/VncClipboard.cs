using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Elio.Connections;

/// <summary>
/// The clipboard in the words of VNC, of which there are two kinds. The old one sends every text copied, in Latin-1. In
/// the newer one, which TigerVNC, RealVNC and QEMU speak among others, a side only says that something was copied, and
/// sends the text, in any language, once the other side asks for it to paste.
/// </summary>
internal static class VncClipboard
{
    /// <summary>What a viewer names among its encodings to be spoken to in the newer way.</summary>
    public const int Newer = unchecked((int)0xC0A1E5CE);

    /// <summary>The first four bytes of a message in the newer way: what it is about, and what it says of it.</summary>
    public const uint Text = 1, Abilities = 1u << 24, Request = 1u << 25, Peek = 1u << 26, Notify = 1u << 27, Provide = 1u << 28;

    /// <summary>
    /// A text as the old way has it. A character that Latin-1 does not know becomes the letter it is made from, as g for ğ,
    /// or a question mark.
    /// </summary>
    public static byte[] InLatin1(string text)
    {
        var message = new byte[8 + text.Length];
        message[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), text.Length);
        Encoding.Latin1.GetBytes(text, message.AsSpan(8));
        return message;
    }

    /// <summary>A message in the newer way, which the length below zero marks.</summary>
    public static byte[] Message(uint flags, ReadOnlySpan<byte> rest = default)
    {
        var message = new byte[12 + rest.Length];
        message[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), -(4 + rest.Length));
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(8), flags);
        rest.CopyTo(message.AsSpan(12));
        return message;
    }

    /// <summary>What Elio can do, and how much text it takes without having asked.</summary>
    public static byte[] OwnAbilities()
    {
        Span<byte> most = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(most, VncLimits.LargestClipboard);
        return Message(Abilities | Text | Request | Peek | Notify | Provide, most);
    }

    /// <summary>The text itself, with the line ends of Windows and the zero at its end that belong to it here.</summary>
    public static byte[] Provided(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\0");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);

        // Flushed and not finished, as other viewers send it: LibVNCServer, which x11vnc and many others are made with,
        // takes the proper end of the stream for an error and closes the connection.
        using var packed = new MemoryStream();
        using var zlib = new ZLibStream(packed, CompressionLevel.Fastest);
        zlib.Write(length);
        zlib.Write(bytes);
        zlib.Flush();
        return Message(Provide | Text, packed.GetBuffer().AsSpan(0, (int)packed.Length));
    }

    /// <summary>
    /// The text in what a server provided, or null if it is too long or none. The block is whole and what follows it is
    /// not touched by what is in it, so a broken one costs a copied text and not the session. However far it would
    /// inflate, no more is taken out of it than the text may be long.
    /// </summary>
    public static string? Read(byte[] packed)
    {
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
            Span<byte> length = stackalloc byte[4];
            zlib.ReadExactly(length);
            uint count = BinaryPrimitives.ReadUInt32BigEndian(length);
            if (count > VncLimits.LargestClipboard) return null;

            var text = new byte[count];
            zlib.ReadExactly(text);
            return Encoding.UTF8.GetString(text).TrimEnd('\0');
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return null;
        }
    }
}
