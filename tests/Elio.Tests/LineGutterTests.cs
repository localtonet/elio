using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Terminal;
using SkiaSharp;
using MouseButton = Avalonia.Input.MouseButton;

namespace Elio.Tests;

/// <summary>The time and the number beside each line of a terminal, and the text that makes room for them.</summary>
[Collection(WindowCollection.Name)]
public sealed class LineGutterTests(WindowFixture app)
{
    private const int Columns = 30, Rows = 6;

    private static readonly TerminalFonts Fonts = TerminalFonts.For(1, 14);

    private static SKBitmap Draw(TerminalSession terminal, LineGutter? gutter)
    {
        using var renderer = new TerminalRenderer(Fonts, true, [], 0);
        var bitmap = new SKBitmap((int)((gutter?.Width ?? 0) + (Columns * Fonts.CellWidth)), (int)(Rows * Fonts.CellHeight));
        using var canvas = new SKCanvas(bitmap);
        Assert.NotNull(renderer.Draw(canvas, terminal, bitmap.Width, bitmap.Height, focused: true, cursorOn: true, ghost: null, gutter: gutter));
        return bitmap;
    }

    // Whether anything but the background is in a part of the picture.
    private static bool Drawn(SKBitmap bitmap, float left, float right, int row)
    {
        for (int y = (int)(row * Fonts.CellHeight); y < (int)((row + 1) * Fonts.CellHeight); y++)
        for (int x = (int)MathF.Ceiling(left); x < (int)right; x++)
            if (bitmap.GetPixel(x, y) != bitmap.GetPixel(0, 0)) return true;
        return false;
    }

    private static async Task<TerminalSession> ShowAsync(string text)
    {
        var terminal = new TerminalSession(new ScriptedTransport(), Columns, Rows);
        terminal.Feed(Encoding.UTF8.GetBytes(text));
        return await Task.FromResult(terminal);
    }

    [EngineTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ItIsDrawnBesideEachLine_AndTheTextStaysAsItIs(bool times, bool numbers)
    {
        await using TerminalSession terminal = await ShowAsync("one\r\n\u001b[41m" + new string('w', 40) + "\u001b[m\r\nthree\r\n");
        using var gutter = new LineGutter(Fonts, times, numbers);
        using SKBitmap plain = Draw(terminal, null), beside = Draw(terminal, gutter);

        // The second line takes two rows and is one line. The cursor is on the fourth, and nothing has come to the last row yet.
        Assert.Equal([true, true, false, true, true, false], Enumerable.Range(0, Rows).Select(row => Drawn(beside, 0, gutter.Width, row)));

        using var text = new SKBitmap();
        Assert.True(beside.ExtractSubset(text, SKRectI.Create((int)gutter.Width, 0, plain.Width, plain.Height)));
        using SKBitmap copy = text.Copy();
        Assert.Equal(plain.Bytes, copy.Bytes);
    }

    [EngineFact]
    public async Task AProgramThatFillsTheScreen_HasNothingBesideIt()
    {
        await using TerminalSession terminal = await ShowAsync("one\r\n\u001b[?1049h\u001b[Hvim\r\n~\r\n~");
        using var gutter = new LineGutter(Fonts, times: true, numbers: true);
        using SKBitmap bitmap = Draw(terminal, gutter);

        Assert.DoesNotContain(true, Enumerable.Range(0, Rows).Select(row => Drawn(bitmap, 0, gutter.Width, row)));
        Assert.Null(gutter.WrittenAt(0));
        Assert.True(Drawn(bitmap, gutter.Width, bitmap.Width, 0));
    }

    [EngineFact]
    public void ALongNumber_IsSqueezed_AndNotCutOff()
    {
        using var gutter = new LineGutter(Fonts, times: false, numbers: true);

        float Left(long number)
        {
            using var bitmap = new SKBitmap((int)gutter.Width + 40, (int)Fonts.CellHeight);
            using (var canvas = new SKCanvas(bitmap)) gutter.Draw(canvas, [new LineMark(number, false, null)], 1, 0xFFFFFF);
            Assert.False(Drawn(bitmap, gutter.Width, bitmap.Width, 0));
            return Enumerable.Range(0, bitmap.Width).First(x => Enumerable.Range(0, bitmap.Height).Any(y => bitmap.GetPixel(x, y).Alpha > 0));
        }

        float six = Left(888_888);
        Assert.True(Left(8) > six);
        Assert.InRange(Left(88_888_888), 1, six + 2);
    }

    private static void Change(WindowDriver window, bool times, bool numbers)
    {
        (AppServices.Settings.LineTimes, AppServices.Settings.LineNumbers) = (times, numbers);
        AppServices.SaveSettings();
        window.Settle();
    }

    private static TerminalPane Connect(WindowDriver window, GreetingServer server)
    {
        TerminalPane? pane = null;
        _ = OpenAsync();
        window.Until(() => window.View.Workspace.LiveConnections == 1 && server.Connections == 1, "the connection");
        return pane!;

        async Task OpenAsync() => pane = await window.View.Workspace.OpenAsync(server.Entry);
    }

    private static string? Row(TerminalPane pane, int row) => string.Concat(pane.View.Session!.RowCells(row) ?? []).TrimEnd();

    [EngineFact]
    public void TheCommands_TurnItOnAndOff_AndTheTerminalMakesRoom() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);
        int columns = pane.View.GridSizeOnScreen!.Value.Columns;

        try
        {
            window.Run(L.T("Time beside each line on / off"));
            Assert.True(AppServices.Settings.LineTimes);
            int beside = pane.View.GridSizeOnScreen!.Value.Columns;
            Assert.InRange(beside, columns - 10, columns - 7);
            Assert.Equal(beside, pane.View.Session!.RowCells(0)!.Length);

            window.Run(L.T("Line numbers on / off"));
            Assert.True(AppServices.Settings.LineNumbers);
            Assert.InRange(pane.View.GridSizeOnScreen!.Value.Columns, columns - 17, beside - 5);

            window.Run(L.T("Time beside each line on / off"));
            window.Run(L.T("Line numbers on / off"));
            Assert.Equal(columns, pane.View.GridSizeOnScreen!.Value.Columns);
        }
        finally
        {
            Change(window, times: false, numbers: false);
        }
    });

    [EngineFact]
    public void ThePointer_FindsTheTextWhereItIsNow() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Connect(window, server);

        try
        {
            Change(window, times: true, numbers: true);
            server.Say("\u001b[2J\u001b[Hfirst second third");
            window.Until(() => Row(pane, 0) == "first second third" && pane.View.Session!.CursorCell() == (0, 1), "the line");

            // The cursor is at the beginning of the next line, and so is what is shown under it.
            Size cell = pane.View.CellSize;
            double left = pane.View.SuggestionAnchor!.Value.X;
            Assert.InRange(left, 9 * cell.Width, 18 * cell.Width);

            void DoubleClick(double x)
            {
                Point at = pane.View.TranslatePoint(new Point(x, cell.Height / 2), window.Window)!.Value;
                window.Window.MouseMove(at);
                for (int i = 0; i < 2; i++)
                {
                    window.Window.MouseDown(at, MouseButton.Left);
                    window.Window.MouseUp(at, MouseButton.Left);
                }

                window.Settle();
            }

            DoubleClick(left + (8.5 * cell.Width));
            Assert.Equal("second", pane.View.Session!.SelectedText());

            // What is beside a line counts as its beginning.
            DoubleClick(left / 2);
            Assert.Equal("first", pane.View.Session!.SelectedText());
        }
        finally
        {
            Change(window, times: false, numbers: false);
        }
    });
}
