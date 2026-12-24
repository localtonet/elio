using System.Globalization;
using System.Text;
using Elio.Core;

namespace Elio.Terminal;

/// <summary>
/// What a Ymodem sender says about a file before it sends it, in the block numbered zero: the name, then, after a
/// zero byte, the size in decimal, the time it was last changed in octal seconds, and more that Elio has no use for.
/// </summary>
/// <param name="Name">
/// The name, made fit to be shown. It is still the other side's word: whoever saves the file has to keep it inside the
/// folder the user agreed to, by the rules of the file system there.
/// </param>
/// <param name="Size">The size in bytes, or -1 if none was given.</param>
/// <param name="Modified">When the file was last changed, if that was given.</param>
internal sealed record YmodemFile(string Name, long Size, DateTimeOffset? Modified)
{
    /// <summary>The longest name that is passed on, in characters and in the bytes it takes as UTF-8.</summary>
    internal const int MaxNameLength = 120;
    internal const int MaxNameBytes = 200;

    // The part after the last dot is kept when a name is cut, if it is no longer than the kinds of file people know.
    private const int MaxEndingLength = 16;

    // The last second a date here can hold. A time past it is not a time, whatever the other side says.
    private static readonly long LastSecond = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>Reads the data of a block numbered zero. Everything in it comes from the other side and is treated so.</summary>
    public static YmodemFile Parse(ReadOnlySpan<byte> block)
    {
        int zero = block.IndexOf((byte)0);
        ReadOnlySpan<byte> name = zero >= 0 ? block[..zero] : block;
        long size = -1;
        DateTimeOffset? modified = null;

        if (zero >= 0)
        {
            ReadOnlySpan<byte> details = block[(zero + 1)..];
            int end = details.IndexOf((byte)0);
            if (end >= 0) details = details[..end];

            size = Number(Field(ref details), 10);
            long seconds = Number(Field(ref details), 8);
            if (seconds > 0 && seconds <= LastSecond) modified = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return new YmodemFile(CleanName(Encoding.UTF8.GetString(name)), size, modified);
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> rest)
    {
        int space = rest.IndexOf((byte)' ');
        ReadOnlySpan<byte> field = space >= 0 ? rest[..space] : rest;
        rest = space >= 0 ? rest[(space + 1)..] : [];
        return field;
    }

    // Digits only, and nothing that does not fit: a number that cannot be true is no number, which is -1.
    private static long Number(ReadOnlySpan<byte> digits, int radix)
    {
        if (digits.IsEmpty) return -1;

        long value = 0;
        foreach (byte b in digits)
        {
            int digit = b - '0';
            if (digit < 0 || digit >= radix || value > (long.MaxValue - digit) / radix) return -1;
            value = value * radix + digit;
        }

        return value;
    }

    /// <summary>
    /// A name as the other side gave it, made fit to be shown and to become a file's name: without the characters
    /// that steer a terminal or turn the reading direction around, and no longer than a name may be.
    /// </summary>
    /// <remarks>
    /// Turning the direction around is how a name is made to look as if it ended in something harmless. The length is
    /// cut here because nothing after this cuts it, and a name of a thousand characters neither fits a question to the
    /// user nor a file system. Path separators are left for whoever saves the file, since they differ by system.
    /// </remarks>
    internal static string CleanName(string announced)
    {
        string name = string.Create(announced.Length, announced, static (target, source) =>
        {
            for (int i = 0; i < source.Length; i++) target[i] = Misleads(source[i]) ? '_' : source[i];
        });

        if (name.Length <= MaxNameLength && Encoding.UTF8.GetByteCount(name) <= MaxNameBytes) return name;

        // The ending says what kind of file it is, so the cut is made before it.
        int dot = name.LastIndexOf('.');
        string ending = dot > 0 && name.Length - dot <= MaxEndingLength ? name[dot..] : string.Empty;
        int keep = Math.Min(name.Length, MaxNameLength) - ending.Length;
        int room = MaxNameBytes - Encoding.UTF8.GetByteCount(ending);
        while (keep > 0 && Encoding.UTF8.GetByteCount(name.AsSpan(0, keep)) > room) keep--;

        // Not through the middle of a character that takes two places.
        if (keep > 0 && char.IsHighSurrogate(name[keep - 1])) keep--;
        return name[..keep] + ending;
    }

    private static bool Misleads(char c) =>
        char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        || c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    /// <summary>The data of the block that announces a file, written the way lrzsz writes it.</summary>
    /// <param name="size">The file's size, or -1 to say nothing about it.</param>
    /// <param name="filesLeft">How many files are still to come, this one included.</param>
    /// <param name="bytesLeft">How many bytes they hold together.</param>
    /// <exception cref="IOException">The name cannot be announced: it is empty, or too long for a block.</exception>
    public static byte[] MakeBlock(string name, long size, DateTimeOffset? modified, int filesLeft, long bytesLeft)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);

        // After the size come the time in octal seconds, the mode, a serial number nobody uses, and what is left.
        long seconds = Math.Max(0, modified?.ToUnixTimeSeconds() ?? 0);
        string details = size < 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{size} {Convert.ToString(seconds, 8)} 100644 0 {filesLeft} {bytesLeft}");

        // A block without a name is how the end of the files is said, so no file can be announced without one.
        int needed = nameBytes.Length + 1 + details.Length + 1;
        if (nameBytes.Length == 0 || nameBytes.Contains((byte)0) || needed > ModemTransfer.LargeBlock) throw new IOException(L.T("That name is not valid."));

        byte[] block = new byte[needed <= ModemTransfer.SmallBlock ? ModemTransfer.SmallBlock : ModemTransfer.LargeBlock];
        nameBytes.CopyTo(block, 0);
        Encoding.ASCII.GetBytes(details, block.AsSpan(nameBytes.Length + 1));
        return block;
    }
}
