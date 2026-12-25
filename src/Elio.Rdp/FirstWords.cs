using System.Buffers.Binary;

namespace Elio.Rdp;

/// <summary>What the two sides say of themselves before there is a desktop, where the library has no way to choose or to read it.</summary>
internal static class FirstWords
{
    // The block in which a client says what it is, and where in it that is ([MS-RDPBCGR] 2.2.1.3.2).
    private const int Core = 0xC001, CoreLength = 234;
    private const int WidthAt = 8, HeightAt = 10, MillimetresWideAt = 216, MillimetresHighAt = 220, TurnedAt = 224, ScaleAt = 226, StoreScaleAt = 230;

    /// <summary>
    /// Changes the size of desktop a client asks for in its first settings, and says how large everything on it is to be.
    /// The library always leaves out the second. Windows would then begin with letters of the usual size, and programs
    /// that ask for it only once, when they start, would stay blurred after it is told otherwise.
    /// </summary>
    /// <param name="scale">In percent. Null leaves it unsaid.</param>
    /// <returns>False when the message is another one.</returns>
    public static bool AskForDesktop(Span<byte> message, int width, int height, int? scale)
    {
        int at = message.IndexOf("Duca"u8);
        if (at < 0) return false;

        // The blocks come after these letters and the length of them all.
        for (at += 6; at + 4 <= message.Length;)
        {
            Span<byte> block = message[at..];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);
            if (length < 4 || length > block.Length) return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(block) != Core)
            {
                at += length;
                continue;
            }

            if (length < CoreLength) return false;
            BinaryPrimitives.WriteUInt16LittleEndian(block[WidthAt..], (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(block[HeightAt..], (ushort)height);
            if (scale is not { } percent) return true;
            BinaryPrimitives.WriteInt32LittleEndian(block[MillimetresWideAt..], DisplayChannel.Millimetres(width, percent));
            BinaryPrimitives.WriteInt32LittleEndian(block[MillimetresHighAt..], DisplayChannel.Millimetres(height, percent));
            BinaryPrimitives.WriteUInt16LittleEndian(block[TurnedAt..], 0);
            BinaryPrimitives.WriteInt32LittleEndian(block[ScaleAt..], percent);
            BinaryPrimitives.WriteInt32LittleEndian(block[StoreScaleAt..], DisplayChannel.StoreScale(percent));
            return true;
        }

        return false;
    }

    /// <summary>
    /// The version of Windows a computer gives in its part of the login ([MS-NLMP] 2.2.1.2). Null when it gives none, or
    /// when this is another message.
    /// </summary>
    public static Version? WindowsOf(ReadOnlySpan<byte> login)
    {
        int at = login.IndexOf("NTLMSSP\0\u0002\0\0\0"u8);
        if (at < 0 || login.Length < at + 56) return null;

        const uint GivesVersion = 0x02000000;
        ReadOnlySpan<byte> challenge = login[at..];
        return (BinaryPrimitives.ReadUInt32LittleEndian(challenge[20..]) & GivesVersion) == 0
            ? null
            : new Version(challenge[48], challenge[49], BinaryPrimitives.ReadUInt16LittleEndian(challenge[50..]));
    }
}
