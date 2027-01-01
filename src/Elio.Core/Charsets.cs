using System.Text;

namespace Elio.Core;

/// <summary>
/// The character sets a server can speak when it does not speak UTF-8: the ones systems wrote their letters in
/// before there was UTF-8, and old ones still do. A server entry names one, and the terminal then reads what the
/// server sends as that set and writes what is typed in it.
/// </summary>
/// <remarks>
/// <para>
/// The name can come from a server file someone else made. All it can do is pick one of the character sets .NET
/// knows, or none. A name that is misspelled, not known here, or of a set that cannot be used counts as UTF-8, so a
/// wrong name never keeps a connection from being made. What is kept and shown afterwards is the set's own name,
/// never the text the file held.
/// </para>
/// <para>
/// Only sets that leave ASCII alone are taken: every byte below 128 is the character it is in ASCII, and the other
/// way round. All that a terminal and a program exchange besides letters is ASCII, the escape sequences above all,
/// and passes through such a set untouched. That leaves out UTF-16, EBCDIC and the sets that change alphabets with
/// escape sequences of their own (ISO-2022, HZ), which would take the terminal's sequences for theirs.
/// </para>
/// </remarks>
public static class Charsets
{
    /// <summary>The name of the usual set, which a server entry stores as nothing at all.</summary>
    public const string Utf8 = "UTF-8";

    /// <summary>The longest name looked up. The real ones are far shorter.</summary>
    public const int MaxNameLength = 64;

    // A letter the server's set does not have is sent as a question mark, and bytes that are no letter of the set
    // are shown as the mark Unicode has for that. Named here because the code pages otherwise pick a look-alike
    // for a letter they lack, from a table of their own. That table turns marks no shell cares about into ones it
    // does, and even into a line break, in text that was checked before it was pasted.
    private static readonly EncoderFallback Missing = new EncoderReplacementFallback("?");
    private static readonly DecoderFallback Unreadable = new DecoderReplacementFallback("\uFFFD");

    // What the sets that switch alphabets in the middle of a text use to do it. A set that reads any of these as
    // something other than the characters they are is not one a terminal's own sequences are safe in.
    private static readonly string[] Switches =
    [
        "\u001b$@", "\u001b$A", "\u001b$B", "\u001b$(D", "\u001b(B", "\u001b(I", "\u001b(J",
        "\u001b$)A", "\u001b$)C", "\u001b$)G", "\u001b$*H", "\u001bN", "\u001bO", "\u000e\u000f", "~{", "~}", "~~", "~\n",
    ];

    /// <summary>
    /// The sets offered in the server form, under the names they usually go by, with the usual one first. Any
    /// other set .NET knows can still be named in a server file, as long as it leaves ASCII alone.
    /// </summary>
    public static IReadOnlyList<string> Common { get; } =
    [
        Utf8,
        "ISO-8859-1", "ISO-8859-2", "ISO-8859-3", "ISO-8859-4", "ISO-8859-5", "ISO-8859-6", "ISO-8859-7", "ISO-8859-8", "ISO-8859-9", "ISO-8859-13", "ISO-8859-15",
        "Windows-1250", "Windows-1251", "Windows-1252", "Windows-1253", "Windows-1254", "Windows-1255", "Windows-1256", "Windows-1257", "Windows-1258",
        "KOI8-R", "KOI8-U",
        "CP437", "CP850", "CP852", "CP857", "CP858", "CP866",
        "GBK", "GB18030", "Big5", "Shift_JIS", "EUC-JP", "EUC-KR", "TIS-620",
    ];

    // The listed name of each set, found by the number .NET files the set under, so that every other spelling of
    // a name leads to the one that is listed.
    private static readonly Lazy<Dictionary<int, string>> CommonByCodePage = new(() =>
    {
        var names = new Dictionary<int, string>();
        foreach (string name in Common)
        {
            if (Find(name) is { } known) names.TryAdd(known.CodePage, name);
        }

        return names;
    });

    /// <summary>
    /// Whether a connection of this kind has a character set to choose: one over SSH, over Telnet or on a serial
    /// line. A local shell speaks this computer's own, and Mosh carries the screen as UTF-8 whatever the server
    /// behind it speaks.
    /// </summary>
    /// <param name="overMosh">Whether the shell of an SSH entry runs over Mosh.</param>
    public static bool AppliesTo(HostKind kind, bool overMosh) =>
        kind is HostKind.Telnet or HostKind.Serial or HostKind.RawTcp || (kind == HostKind.Ssh && !overMosh);

    /// <summary>
    /// The character set of this name, ready to read and write with: bytes that are no letter of it are read as
    /// U+FFFD, and a letter it does not have is written as a question mark, so neither direction ever throws.
    /// </summary>
    /// <returns>Null for UTF-8, and for every name that is not known or whose set cannot be used.</returns>
    public static Encoding? Find(string? name)
    {
        if (name is null) return null;

        name = name.Trim();
        if (name.Length is 0 or > MaxNameLength) return null;

        return Lookup(name) is { } found && found.CodePage != Encoding.UTF8.CodePage && LeavesAsciiAlone(found) ? found : null;
    }

    /// <summary>
    /// The name a server entry keeps for a set and the form shows: the one from <see cref="Common"/> where the set
    /// is listed there, and otherwise the set's own registered name. Null for UTF-8 and for whatever
    /// <see cref="Find"/> does not take.
    /// </summary>
    public static string? NameOf(string? name) =>
        Find(name) is { } found ? CommonByCodePage.Value.GetValueOrDefault(found.CodePage) ?? found.WebName : null;

    private static Encoding? Lookup(string name)
    {
        try
        {
            // The code pages are asked directly. Registering them for the whole program would change what every
            // other lookup in it finds.
            EncodingProvider codePages = CodePagesEncodingProvider.Instance;
            if (codePages.GetEncoding(name, Missing, Unreadable) is { } byName) return byName;

            // Many sets are best known by a number .NET files under another name: CP936, CP949.
            if (CodePageNumber(name) is int number && codePages.GetEncoding(number, Missing, Unreadable) is { } byNumber) return byNumber;

            return Encoding.GetEncoding(name, Missing, Unreadable);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // This is how .NET says that it has no set of that name.
            return null;
        }
    }

    // "CP" and three to five digits. Zero is left out: it stands for whatever this computer's own code page is.
    private static int? CodePageNumber(string name) =>
        name.Length is >= 5 and <= 7
        && name.StartsWith("cp", StringComparison.OrdinalIgnoreCase)
        && name.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0
        && int.Parse(name.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture) is > 0 and var number
            ? number
            : null;

    private static bool LeavesAsciiAlone(Encoding charset)
    {
        try
        {
            Span<byte> oneByte = stackalloc byte[1];
            Span<char> oneChar = stackalloc char[1];
            Span<byte> bytes = stackalloc byte[8];
            Span<char> chars = stackalloc char[8];
            for (int value = 0; value < 128; value++)
            {
                (oneByte[0], oneChar[0]) = ((byte)value, (char)value);
                if (charset.GetChars(oneByte, chars) != 1 || chars[0] != value) return false;
                if (charset.GetBytes(oneChar, bytes) != 1 || bytes[0] != value) return false;
            }

            foreach (string text in Switches)
            {
                byte[] ascii = Encoding.ASCII.GetBytes(text);
                if (charset.GetString(ascii) != text || !charset.GetBytes(text).AsSpan().SequenceEqual(ascii)) return false;
            }

            return true;
        }
        catch (ArgumentException)
        {
            // A set that needs more room than this for one ASCII character is not one that leaves ASCII alone.
            return false;
        }
    }
}
