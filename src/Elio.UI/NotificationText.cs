using System.Globalization;
using System.Text;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI;

/// <summary>
/// Makes a text that a server chose fit to be shown outside its terminal: on the line under a pane, and in a
/// notification of the operating system. Whatever is shown in either place goes through <see cref="Clean"/> first.
/// </summary>
/// <remarks>
/// These texts are whatever a program on the server wants them to be: what it asks to be notified of, a line of its
/// output that matched a watched word, the command line its shell reports. One may be megabytes long, may hold
/// characters that end a line or turn the text after them around, and may be written to look like a message from
/// something else. What comes out is one line of limited length that draws nowhere but where it is put. What it says
/// is still the server's, which is why a notification has the tab's name for a title, and the server no say in that.
/// </remarks>
public static class NotificationText
{
    /// <summary>
    /// How long a command has to have run for its ending to be worth pointing out. A shorter one ends while whoever
    /// started it is still waiting for it.
    /// </summary>
    public static readonly TimeSpan LongCommand = TimeSpan.FromSeconds(15);

    // Enough to know a command by, and short enough to leave the sentence around it whole.
    private const int MaxCommandLength = 80;

    /// <summary>
    /// The text as one line: line breaks, tabs and other control characters become single spaces, the characters that
    /// turn the direction of writing around are left out, and a text longer than the limit is cut and ends in "…".
    /// Null when nothing is left to see.
    /// </summary>
    /// <param name="limit">The most characters to give back, counted the way Windows counts them: in UTF-16 units.</param>
    public static string? Clean(string? text, int limit)
    {
        if (string.IsNullOrEmpty(text) || limit <= 0) return null;

        var line = new StringBuilder(Math.Min(text.Length, limit));
        Span<char> units = stackalloc char[2];
        bool gap = false;

        // Read character by character and not unit by unit, so that one written as a pair of surrogates is kept or
        // left out whole, and half a pair comes out as the replacement character. The reading stops where the limit
        // is passed, so a text of megabytes costs no more than its first line.
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (TurnsDirection(rune.Value)) continue;

            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune))
            {
                gap = line.Length > 0;
                continue;
            }

            // Kept where it has a character in front of it to work on, and nowhere else. A row of them could
            // otherwise hold spaces apart, or be all there is of a text that then shows as nothing.
            if ((gap || line.Length == 0) && WorksOnTheOneBefore(rune)) continue;

            if (line.Length + (gap ? 1 : 0) + rune.Utf16SequenceLength > limit) return Shortened(line, limit);

            if (gap) line.Append(' ');
            gap = false;
            line.Append(units[..rune.EncodeToUtf16(units)]);
        }

        return line.Length > 0 ? line.ToString() : null;
    }

    // An override, an embedding or an isolate (U+202A to U+202E, U+2066 to U+2069) can show what follows it in another
    // order than it was written in, and one that is never closed does that to whatever is put after the text as well.
    // Text written from right to left needs none of them: its letters say which way they run.
    private static bool TurnsDirection(int character) => character is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);

    // An accent, a vowel sign or a joiner: it draws on, or with, the character before it and is nothing without one.
    private static bool WorksOnTheOneBefore(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // Makes room for the mark that says there was more, without leaving half a pair of surrogates in front of it.
    private static string Shortened(StringBuilder line, int limit)
    {
        int keep = Math.Min(line.Length, limit - 1);
        if (keep > 0 && char.IsHighSurrogate(line[keep - 1])) keep--;
        while (keep > 0 && line[keep - 1] == ' ') keep--;

        line.Length = keep;
        return line.Append('…').ToString();
    }

    /// <summary>
    /// What to say about a command that ended, or null when it did not run long enough to be worth saying anything
    /// about. The command line, which few shells report, is the server's own word for what ran, and is cleaned here.
    /// </summary>
    public static string? ForFinished(CommandFinished command)
    {
        if (command.Duration < LongCommand) return null;

        string? line = Clean(command.Command, MaxCommandLength);
        if (command.ExitCode is null or 0) return line is null ? L.T("The command finished.") : L.T("The command finished: {0}", line);

        // Written the same in every language: a number that names an error is looked up, not read.
        string code = command.ExitCode.Value.ToString(CultureInfo.InvariantCulture);
        return line is null ? L.T("The command failed (exit code {0}).", code) : L.T("The command failed (exit code {0}): {1}", code, line);
    }

    /// <summary>
    /// Puts a text into a buffer of fixed size the way Windows reads one: as much of it as fits, and a zero after it.
    /// A text that is too long is cut, and never written past the end of the buffer.
    /// </summary>
    /// <returns>How many characters were written, not counting the zero.</returns>
    public static int Fill(Span<char> buffer, string text)
    {
        if (buffer.IsEmpty) return 0;

        int length = Math.Min(text.Length, buffer.Length - 1);
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;

        text.AsSpan(0, length).CopyTo(buffer);
        buffer[length] = '\0';
        return length;
    }
}
