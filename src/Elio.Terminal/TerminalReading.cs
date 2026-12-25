using System.Text;
using Elio.Terminal.Native;

namespace Elio.Terminal;

/// <content>The end of what a terminal shows, as text for a program to read.</content>
public sealed partial class TerminalSession
{
    /// <summary>
    /// The last lines of the terminal with those of its history before them. Rows the terminal wrapped are joined into the
    /// lines they were printed as, and the empty rows below the last line are left out. While a full-screen program is
    /// showing, these are the lines of its screen.
    /// </summary>
    /// <param name="mostCharacters">How long the text may be. Where the lines come to more, the last ones are kept.</param>
    public unsafe string LastLines(int lines, int mostCharacters)
    {
        if (lines <= 0 || mostCharacters <= 0) return string.Empty;

        lock (_terminalGate)
        {
            Ghostty.Scrollbar bar = default;
            if (_disposed != 0 || Ghostty.TerminalGet(_terminal, Ghostty.TerminalDataScrollbar, &bar) != Ghostty.Success || bar.Total == 0) return string.Empty;

            long total = (long)bar.Total;

            // A screen can be all empty rows below a prompt at its top, and a line can take several rows. How many rows
            // that makes is only known once they have been read, so it is tried with more until there are enough.
            for (long rows = lines + _rows; ; rows *= 2)
            {
                long first = Math.Max(0, total - rows);
                SearchText read = ReadText(Ghostty.PointTagScreen, first, total - 1, wholeLines: true);

                int end = read.Lines;
                while (end > 0 && read.Line(end - 1).IsEmpty) end--;

                int start = end;
                int length = 0;
                while (start > 0 && end - start < lines && length < mostCharacters) length += read.Line(--start).Length + 1;

                if (first > 0 && end - start < lines && length < mostCharacters) continue;

                var text = new StringBuilder(length);
                for (int line = start; line < end; line++) text.Append(read.Line(line)).Append('\n');
                if (text.Length > 0) text.Length--;
                if (text.Length <= mostCharacters) return text.ToString();

                // Never the second half of a character that is made of two.
                int cut = text.Length - mostCharacters;
                if (char.IsLowSurrogate(text[cut])) cut++;
                return text.ToString(cut, text.Length - cut);
            }
        }
    }

    /// <summary>
    /// Whether the program tells pasted text from typed text. One that does takes a line break in what is pasted for a
    /// line break. To one that does not it is Enter.
    /// </summary>
    public unsafe bool TellsPasteApart
    {
        get
        {
            lock (_terminalGate)
            {
                if (_disposed != 0) return false;

                var mode = new Ghostty.ModeConfig { Mode = Ghostty.ModeBracketedPaste };
                return Ghostty.TerminalGet(_terminal, Ghostty.TerminalDataMode, &mode) == Ghostty.Success && mode.Value != 0;
            }
        }
    }
}
