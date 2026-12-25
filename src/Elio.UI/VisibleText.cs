using System.Globalization;
using System.Text;

namespace Elio.UI;

/// <summary>
/// Text that the user is to decide on, with nothing in it that the eye passes over. A character that cannot be seen, or that
/// changes the order in which the others are drawn, is written out as its number: a command would otherwise look like one thing
/// and be another.
/// </summary>
internal static class VisibleText
{
    // Drawn as nothing or as a gap, though by their kind they are letters, marks and symbols like any other.
    private static bool IsBlank(int c) => c is
        0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0
        or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);

    /// <summary>The same text, with line breaks left as they are.</summary>
    public static string Of(string text)
    {
        var visible = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            bool whole = Rune.DecodeFromUtf16(text.AsSpan(i), out Rune character, out int length) == System.Buffers.OperationStatus.Done;
            int number = whole ? character.Value : text[i];
            if (!whole) length = 1;

            if (number is '\n' or '\t' or ' ' || (whole && CanBeSeen(character))) visible.Append(text, i, length);
            else visible.Append(CultureInfo.InvariantCulture, $"⟨U+{number:X4}⟩");
            i += length;
        }

        return visible.ToString();
    }

    private static bool CanBeSeen(Rune character) => !IsBlank(character.Value) && Rune.GetUnicodeCategory(character) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator
        or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate);
}
