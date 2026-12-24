using Elio.Core;
using Elio.Terminal.Native;

namespace Elio.Terminal;

/// <content>The cursor a terminal has while the program in it has not asked for one of its own.</content>
public sealed partial class TerminalSession
{
    // The one shape no program can ask for (DECSCUSR has numbers for the block, the underline and the bar only),
    // which makes it a mark: where the engine reports it, the cursor is still the one nobody asked for.
    private const CursorShape Unasked = CursorShape.HollowBlock;

    // What Settings say, read wherever a frame is put together.
    private volatile CursorShape _cursorShape = CursorShape.Block;
    private volatile bool _cursorBlinks;

    /// <summary>
    /// Says which cursor the terminal shows while the program in it has not asked for one: its shape, and whether
    /// it blinks. A program's own request wins (DECSCUSR), and when the program gives its request up again
    /// (CSI 0 q, or a reset) the cursor is the one said here again. Takes effect at once, also in a terminal that
    /// has been open for hours and has had editors come and go in it. A terminal that is never told has the block
    /// that does not blink.
    /// </summary>
    public void SetCursorDefaults(TerminalCursor shape, bool blinks)
    {
        // A number that is none of the shapes, as a settings file from elsewhere may hold, means the block.
        CursorShape chosen = shape switch
        {
            TerminalCursor.Bar => CursorShape.Bar,
            TerminalCursor.Underline => CursorShape.Underline,
            _ => CursorShape.Block,
        };

        if (_disposed != 0 || (chosen == _cursorShape && blinks == _cursorBlinks)) return;

        _cursorShape = chosen;
        _cursorBlinks = blinks;
        SignalChanged();
    }

    // The engine can be told the user's cursor itself, and would then answer truthfully when a program asks which
    // cursor it has. But it only remembers that a program has asked for a cursor, not on which of its two screens:
    // an editor that asked for a block on its own screen and left without taking that back would stop every later
    // change in Settings from reaching the terminal. So the engine is given the mark for its own cursor instead,
    // once and before a program has had its say. Each screen keeps its cursor for itself, which leaves the mark
    // on the shell's screen whatever a full-screen program asked for on its own.
    //
    // One thing is lost by it: a program that asks the terminal which cursor it has (DECRQSS) is answered by the
    // engine, which says a block where the cursor is the chosen one, whatever was chosen. That is the answer
    // every such program got before there was a choice.
    private unsafe void MarkCursorAsUnasked()
    {
        // Not checked the way the engine's other answers are: an engine that did not know this would go on
        // reporting its block, which is then drawn as a block. The shape of a cursor is not worth failing a
        // terminal for.
        int mark = (int)Unasked;
        _ = Ghostty.TerminalSet(_terminal, Ghostty.TerminalOptDefaultCursorStyle, &mark);
    }

    // The shape to draw for what the engine reports.
    private CursorShape ShapeOf(in Ghostty.RenderCursor cursor) =>
        cursor.VisualStyle == (int)Unasked ? _cursorShape : (CursorShape)cursor.VisualStyle;

    // Whether to blink. The engine says so when a program asked for a cursor that blinks, or turned the blinking
    // on by itself (mode 12), which is how many servers ask. Turning that mode off again only means back to normal,
    // and normal is what Settings say for as long as the cursor is nobody's own.
    private bool BlinksNow(in Ghostty.RenderCursor cursor) =>
        cursor.Blinking != 0 || (cursor.VisualStyle == (int)Unasked && _cursorBlinks);
}
