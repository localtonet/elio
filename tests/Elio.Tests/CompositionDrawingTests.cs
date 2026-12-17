using System.Text;
using Elio.Terminal;
using Elio.UI.Terminal;
using SkiaSharp;

namespace Elio.Tests;

/// <summary>
/// What an input method is composing, pinyin or kana for example, is in no program's output: Windows leaves showing it to
/// the window it is typed in. So the terminal draws it, and has to keep it on the row of the cursor and in sight.
/// </summary>
public sealed class CompositionDrawingTests
{
    private const int Columns = 20;

    [Fact]
    public void ItStartsAtTheCursor_WithItsOwnCursorWhereTheInputMethodHasIt()
    {
        Assert.Equal(("nihao", 3, 5, 8), TerminalRenderer.PlaceComposition(new Composition("nihao", 5), 3, Columns));
        Assert.Equal(("nihao", 3, 5, 5), TerminalRenderer.PlaceComposition(new Composition("nihao", 2), 3, Columns));
    }

    [Fact]
    public void WideCharacters_TakeTwoCells() =>
        Assert.Equal(("にほn", 3, 5, 7), TerminalRenderer.PlaceComposition(new Composition("にほn", 2), 3, Columns));

    [Fact]
    public void NearTheEdge_ItMovesLeftToStayInSight() =>
        Assert.Equal(("nihao", 15, 5, 20), TerminalRenderer.PlaceComposition(new Composition("nihao", 5), 18, Columns));

    [Fact]
    public void LongerThanTheRow_ItKeepsItsEnd()
    {
        (string text, int column, int cells, int cursor) = TerminalRenderer.PlaceComposition(new Composition(new string('あ', 12) + "n", 13), 4, Columns);

        Assert.Equal(new string('あ', 9) + "n", text);
        Assert.Equal((1, 19, 20), (column, cells, cursor));
    }

    [Theory]
    [InlineData(-1, 3)]
    [InlineData(99, 5)]
    public void ACursorOutsideTheText_IsKeptInIt(int reported, int expected) =>
        Assert.Equal(expected, TerminalRenderer.PlaceComposition(new Composition("ni", reported), 3, Columns).Cursor);

    [EngineFact]
    public async Task ItIsDrawn_EvenWhereAProgramHidesTheCursor_AndLeavesNothingBehind()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), Columns, 2);
        terminal.Feed(Encoding.UTF8.GetBytes("$ \u001b[?25l"));

        TerminalFonts fonts = TerminalFonts.For(1, 14);
        using var renderer = new TerminalRenderer(fonts, true, [], 0);

        byte[] before = Draw(renderer, terminal, null);
        byte[] composing = Draw(renderer, terminal, new Composition("ni", 2));
        byte[] after = Draw(renderer, terminal, null);

        Assert.NotEqual(before, composing);
        Assert.Equal(before, after);
    }

    private static byte[] Draw(TerminalRenderer renderer, TerminalSession terminal, Composition? composition)
    {
        using var bitmap = new SKBitmap((int)(Columns * renderer.Fonts.CellWidth), (int)(2 * renderer.Fonts.CellHeight));
        using var canvas = new SKCanvas(bitmap);
        Assert.NotNull(renderer.Draw(canvas, terminal, bitmap.Width, bitmap.Height, focused: true, cursorOn: true, ghost: null, composition: composition));
        return bitmap.Bytes;
    }
}
