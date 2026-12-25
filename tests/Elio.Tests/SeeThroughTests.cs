using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Terminal;
using SkiaSharp;

namespace Elio.Tests;

/// <summary>
/// A terminal's background can let what is behind the window show through. That is for those who turn it on: at the
/// usual 100 percent nothing is drawn differently, and below it only the terminal's own background gives way, never
/// its text, its pictures, its cursor or what a program colors itself. How it looks on a screen no test can say.
/// </summary>
public sealed class SeeThroughTests
{
    // ---- The setting ------------------------------------------------------------------------------

    [Fact]
    public void NewSettings_PaintTheWholeBackground()
    {
        Assert.Equal(100, new AppSettings().BackgroundOpacity);
        Assert.Equal(100, AppSettings.OpaqueBackground);
        Assert.Equal(30, AppSettings.MinBackgroundOpacity);
        Assert.Equal(1, TerminalAppearance.Default.BackgroundOpacity);
    }

    [Fact]
    public void SettingsSavedBeforeThereWasAChoice_PaintTheWholeBackground()
    {
        const string old = """{ "SchemaVersion": 1, "Theme": "Elio", "FontSize": 15, "Ligatures": true }""";

        foreach (AppSettings? read in (AppSettings?[])[JsonSerializer.Deserialize<AppSettings>(old), JsonSerializer.Deserialize(old, CoreJsonContext.Default.AppSettings)])
        {
            Assert.NotNull(read);
            Assert.Equal(100, read.BackgroundOpacity);
            Assert.False(SeeThrough.IsOn(read.BackgroundOpacity, phone: false));
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(55)]
    [InlineData(85)]
    [InlineData(100)]
    public void WhatWasChosen_IsRemembered(int percent)
    {
        // The way the settings file is written and read.
        string saved = JsonSerializer.Serialize(new AppSettings { BackgroundOpacity = percent }, CoreJsonContext.Default.AppSettings);
        AppSettings? back = JsonSerializer.Deserialize(saved, CoreJsonContext.Default.AppSettings);

        Assert.NotNull(back);
        Assert.Equal(percent, back.BackgroundOpacity);
    }

    [Theory]
    [InlineData(int.MinValue, 30)]
    [InlineData(-1, 30)]
    [InlineData(0, 30)]
    [InlineData(29, 30)]
    [InlineData(30, 30)]
    [InlineData(31, 31)]
    [InlineData(99, 99)]
    [InlineData(100, 100)]
    [InlineData(101, 100)]
    [InlineData(int.MaxValue, 100)]
    public void ANumberFromAFile_IsHeldToWhatItMayBe(int inFile, int used)
    {
        // A settings file can be written by hand, and a terminal nobody can read is not one to end up with.
        AppSettings settings = JsonSerializer.Deserialize($$"""{ "BackgroundOpacity": {{inFile}} }""", CoreJsonContext.Default.AppSettings)!;

        Assert.Equal(used, SeeThrough.Percent(settings.BackgroundOpacity));
        Assert.Equal(used / 100.0, SeeThrough.Fraction(settings.BackgroundOpacity, phone: false));
        Assert.InRange(SeeThrough.Fraction(settings.BackgroundOpacity, phone: false), 0.3, 1);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(250, false)]
    [InlineData(99, true)]
    [InlineData(30, true)]
    [InlineData(0, true)]
    public void OnlyANumberBelowAHundred_TurnsItOn(int percent, bool on) =>
        Assert.Equal(on, SeeThrough.IsOn(percent, phone: false));

    [Theory]
    [InlineData(100)]
    [InlineData(80)]
    [InlineData(30)]
    [InlineData(0)]
    public void OnAPhone_TheBackgroundIsAlwaysPaintedWhole(int percent)
    {
        Assert.Equal(1, SeeThrough.Fraction(percent, phone: true));
        Assert.False(SeeThrough.IsOn(percent, phone: true));
    }

    [Theory]
    [InlineData("80", 80)]
    [InlineData(" 45 ", 45)]
    [InlineData("80 %", 80)]
    [InlineData("80%", 80)]
    [InlineData("80.5", 80)]
    [InlineData("80,5", 80)]
    [InlineData("0080", 80)]
    [InlineData("100", 100)]
    [InlineData("5", 30)]
    [InlineData("0", 30)]
    [InlineData("101", 100)]
    [InlineData("1000", 100)]
    [InlineData("99999999999999999999999999", 100)]
    [InlineData("٨٠", 80)]
    [InlineData("८०", 80)]
    [InlineData("８０", 80)]
    public void ANumberTypedIntoSettings_IsTaken_AndHeldToWhatItMayBe(string typed, int taken) =>
        Assert.Equal(taken, SeeThrough.Typed(typed, current: 70));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("half")]
    [InlineData("-50")]
    [InlineData("%80")]
    [InlineData(".5")]
    public void ABoxWithNoNumberInIt_KeepsWhatWasSet(string? typed)
    {
        Assert.Equal(70, SeeThrough.Typed(typed, current: 70));

        // What was set may itself have come from a file.
        Assert.Equal(100, SeeThrough.Typed(typed, current: 250));
        Assert.Equal(30, SeeThrough.Typed(typed, current: 3));
    }

    [Fact]
    public void WhatSettingsSay_IsWhatEveryTerminalIsGiven()
    {
        int before = AppServices.Settings.BackgroundOpacity;
        try
        {
            // Phones never get less than the whole background, whatever a settings file brought along.
            AppServices.Settings.BackgroundOpacity = 60;
            Assert.Equal(AppServices.MobileLayout ? 1 : 0.6, AppServices.Appearance.BackgroundOpacity);

            AppServices.Settings.BackgroundOpacity = 100;
            Assert.Equal(1, AppServices.Appearance.BackgroundOpacity);

            AppServices.Settings.BackgroundOpacity = -400;
            Assert.Equal(AppServices.MobileLayout ? 1 : 0.3, AppServices.Appearance.BackgroundOpacity);
        }
        finally
        {
            AppServices.Settings.BackgroundOpacity = before;
        }
    }

    // ---- The window -------------------------------------------------------------------------------

    [Fact]
    public void OnlyAWindowTheSystemShowsThingsThrough_GetsLessThanTheWholeBackground()
    {
        Assert.Equal(0.8, SeeThrough.AlphaIn(WindowTransparencyLevel.Transparent, 0.8));

        // Where the system cannot do it, and where it would put a blur or a tint of its own behind the terminal.
        Assert.Equal(1, SeeThrough.AlphaIn(WindowTransparencyLevel.None, 0.8));
        Assert.Equal(1, SeeThrough.AlphaIn(WindowTransparencyLevel.Blur, 0.8));
        Assert.Equal(1, SeeThrough.AlphaIn(WindowTransparencyLevel.AcrylicBlur, 0.8));
        Assert.Equal(1, SeeThrough.AlphaIn(WindowTransparencyLevel.Mica, 0.8));
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(7.0, 1.0)]
    [InlineData(0.99, 0.99)]
    [InlineData(0.3, 0.3)]
    [InlineData(0.1, 0.3)]
    [InlineData(0.0, 0.3)]
    [InlineData(-2.0, 0.3)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.NegativeInfinity, 0.3)]
    [InlineData(double.PositiveInfinity, 1.0)]
    public void EvenThere_TheBackgroundNeverAllButGoes(double asked, double painted) =>
        Assert.Equal(painted, SeeThrough.AlphaIn(WindowTransparencyLevel.Transparent, asked));

    [Fact]
    public void AControlInNoWindow_PaintsTheWholeBackground() =>
        Assert.Equal(1, SeeThrough.AlphaFor(new Border(), 0.5));

    [Fact]
    public void TheStripAroundTheText_HasItsBackdropUnderEverythingElse_AndOnlyWhileTheSettingIsOn()
    {
        var text = new Border();
        var container = new Grid { Children = { text } };

        TerminalBackdrop.Match(container, 0x101010, 1);
        Assert.Same(text, Assert.Single(container.Children));

        TerminalBackdrop.Match(container, 0x101010, 0.8);
        Assert.Equal(2, container.Children.Count);
        Assert.IsType<TerminalBackdrop>(container.Children[0]);
        Assert.False(container.Children[0].IsHitTestVisible);
        Assert.Same(text, container.Children[1]);

        // A change of theme or of strength does not put a second one in.
        TerminalBackdrop.Match(container, 0x202020, 0.6);
        Assert.Equal(2, container.Children.Count);

        TerminalBackdrop.Match(container, 0x202020, 1);
        Assert.Same(text, Assert.Single(container.Children));
    }

    // ---- The color --------------------------------------------------------------------------------

    [Theory]
    [InlineData(1.0, 255)]
    [InlineData(0.8, 204)]
    [InlineData(0.5, 128)]
    [InlineData(0.3, 77)]
    [InlineData(0.0, 0)]
    [InlineData(4.0, 255)]
    [InlineData(-1.0, 0)]
    public void TheColor_IsTheBackgroundsOwn_AtTheChosenStrength(double strength, byte alpha)
    {
        SKColor color = SeeThrough.Color(0x1A2B3C, strength);

        Assert.Equal((0x1A, 0x2B, 0x3C), (color.Red, color.Green, color.Blue));
        Assert.Equal(alpha, color.Alpha);
    }

    private static readonly SKColor Underneath = new(200, 30, 30, 255);

    [Fact]
    public void TheBackground_TakesThePlaceOfWhatIsUnderIt_AndIsNotPaintedOverIt()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(20, 20, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);

        // What the window painted there: its own color, as solid as ever.
        canvas.Clear(Underneath);

        SeeThrough.Fill(canvas, new SKRect(0, 0, 10, 20), 0x204060, 0.5);

        // Painted over it, this would be as solid as what is under it, and reddish.
        SKColor inside = bitmap.GetPixel(4, 10);
        Assert.Equal(128, inside.Alpha);
        Assert.InRange(inside.Red, 0x20 - 2, 0x20 + 2);
        Assert.InRange(inside.Green, 0x40 - 2, 0x40 + 2);
        Assert.InRange(inside.Blue, 0x60 - 2, 0x60 + 2);

        // And nothing beside the area is touched.
        Assert.Equal(Underneath, bitmap.GetPixel(15, 10));
    }

    // ---- The terminal -----------------------------------------------------------------------------

    private const int Columns = 20;
    private const int Rows = 6;

    // A solid block of text, two cells a program colored red, an empty row, and the cursor further down.
    private const string Screen = "\u2588\u2588 \u001b[41m  \u001b[0m\u001b[4;6H";

    private static TerminalSession Terminal(TerminalRenderer renderer, string screen)
    {
        var terminal = new TerminalSession(new ScriptedTransport(), Columns, Rows);
        terminal.Resize(Columns, Rows, (int)Math.Round(renderer.Fonts.CellWidth), (int)Math.Round(renderer.Fonts.CellHeight));
        terminal.Feed(Encoding.UTF8.GetBytes(screen));
        return terminal;
    }

    private static SKBitmap Draw(TerminalRenderer renderer, TerminalSession terminal)
    {
        var bitmap = new SKBitmap(new SKImageInfo((int)(Columns * renderer.Fonts.CellWidth), (int)(Rows * renderer.Fonts.CellHeight), SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(Underneath);
        Assert.NotNull(renderer.Draw(canvas, terminal, bitmap.Width, bitmap.Height, focused: true, cursorOn: true, ghost: null));
        return bitmap;
    }

    // The middle of a cell, where no edge of a letter or of a neighbor reaches.
    private static SKColor MiddleOf(SKBitmap bitmap, TerminalRenderer renderer, int column, int row) =>
        bitmap.GetPixel((int)((column + 0.5) * renderer.Fonts.CellWidth), (int)((row + 0.5) * renderer.Fonts.CellHeight));

    [EngineFact]
    public async Task AtAHundredPercent_ATerminalIsDrawnAsItAlwaysWas()
    {
        using var usual = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0);
        using var told = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0) { BackgroundAlpha = 1 };
        Assert.Equal(1, usual.BackgroundAlpha);

        await using TerminalSession first = Terminal(usual, Screen);
        await using TerminalSession second = Terminal(told, Screen);
        using SKBitmap before = Draw(usual, first);
        using SKBitmap after = Draw(told, second);

        Assert.Equal(before.Bytes, after.Bytes);

        // Nothing of what was under the terminal is left, and nothing can be seen through.
        for (int y = 0; y < before.Height; y++)
        {
            for (int x = 0; x < before.Width; x++) Assert.Equal(255, before.GetPixel(x, y).Alpha);
        }
    }

    [EngineFact]
    public async Task BelowAHundred_OnlyTheTerminalsOwnBackgroundGivesWay()
    {
        using var renderer = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0) { BackgroundAlpha = 0.5f };
        await using TerminalSession terminal = Terminal(renderer, Screen);
        using SKBitmap drawn = Draw(renderer, terminal);
        uint background = TerminalTheme.Default.Background;

        // An empty cell: the theme's background at half strength, in place of what the window had painted.
        foreach ((int column, int row) in ((int, int)[])[(10, 0), (2, 0), (0, 1), (19, 5), (12, 3)])
        {
            SKColor empty = MiddleOf(drawn, renderer, column, row);
            Assert.Equal(128, empty.Alpha);
            Assert.InRange(empty.Red, (int)((background >> 16) & 0xFF) - 2, (int)((background >> 16) & 0xFF) + 2);
            Assert.InRange(empty.Green, (int)((background >> 8) & 0xFF) - 2, (int)((background >> 8) & 0xFF) + 2);
            Assert.InRange(empty.Blue, (int)(background & 0xFF) - 2, (int)(background & 0xFF) + 2);
        }

        // Text, what a program colored, and the cursor are as solid as ever.
        Assert.Equal(255, MiddleOf(drawn, renderer, 0, 0).Alpha);
        Assert.Equal(255, MiddleOf(drawn, renderer, 1, 0).Alpha);
        Assert.Equal(255, MiddleOf(drawn, renderer, 3, 0).Alpha);
        Assert.Equal(255, MiddleOf(drawn, renderer, 4, 0).Alpha);
        Assert.Equal(255, MiddleOf(drawn, renderer, 5, 3).Alpha);

        // The same screen with the whole background differs from it in nothing but that background.
        using var usual = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0);
        await using TerminalSession again = Terminal(usual, Screen);
        using SKBitmap solid = Draw(usual, again);
        foreach ((int column, int row) in ((int, int)[])[(0, 0), (1, 0), (3, 0), (4, 0), (5, 3)])
            Assert.Equal(MiddleOf(solid, usual, column, row), MiddleOf(drawn, renderer, column, row));
    }

    [EngineFact]
    public async Task APicture_StaysAsSolidAsItWasSent()
    {
        using var renderer = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0) { BackgroundAlpha = 0.4f };

        // A red picture of thirty by thirty points, in sixel, two rows down and three cells in.
        var picture = new StringBuilder("\r\n\r\n   \u001bP0;0;0q\"1;1;30;30#1;2;100;0;0");
        for (int band = 0; band < 30; band += 6) picture.Append("!30~-");
        await using TerminalSession terminal = Terminal(renderer, picture.Append("\u001b\\").ToString());
        using SKBitmap drawn = Draw(renderer, terminal);

        int left = (int)(3 * renderer.Fonts.CellWidth);
        int top = (int)(2 * renderer.Fonts.CellHeight);
        Assert.Equal(new SKColor(255, 0, 0, 255), drawn.GetPixel(left + 15, top + 15));
        Assert.Equal(102, MiddleOf(drawn, renderer, 15, 0).Alpha);
    }

    [EngineFact]
    public async Task APictureOfATerminal_HasItsWholeBackground_WhileTheWindowGoesOnShowingThrough()
    {
        using var usual = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0);
        using var seeThrough = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0) { BackgroundAlpha = 0.5f };
        await using TerminalSession first = Terminal(usual, Screen);
        await using TerminalSession second = Terminal(seeThrough, Screen);
        using SKBitmap solid = Draw(usual, first);

        // Taken on the thread that asks for it, which is how a picture is drawn.
        byte[]? picture = null;
        bool elsewhere = true;
        SeeThrough.Solid(() =>
        {
            Assert.True(SeeThrough.IsSolid);
            using SKBitmap taken = Draw(seeThrough, second);
            picture = taken.Bytes;

            // The window is drawn on another thread, and is not to flash solid while the picture is taken. The pool would not
            // do for one: what is given to it and waited for at once is sometimes run right here.
            var window = new Thread(() => elsewhere = SeeThrough.IsSolid);
            window.Start();
            window.Join();
        });

        Assert.Equal(solid.Bytes, picture);
        Assert.False(elsewhere);

        // And the terminal in the window is as it was.
        Assert.False(SeeThrough.IsSolid);
        using SKBitmap after = Draw(seeThrough, second);
        Assert.Equal(128, MiddleOf(after, seeThrough, 10, 0).Alpha);
    }

    [Fact]
    public void WhatFailsWhileAPictureIsTaken_DoesNotLeaveEveryTerminalSolid()
    {
        Assert.Throws<InvalidOperationException>(() => SeeThrough.Solid(() => throw new InvalidOperationException()));

        Assert.False(SeeThrough.IsSolid);
    }

    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(0f, 0f)]
    [InlineData(-3f, 0f)]
    [InlineData(9f, 1f)]
    [InlineData(float.NaN, 1f)]
    public void ARenderer_HoldsWhatItIsGiven_ToBetweenNothingAndTheWhole(float given, float taken)
    {
        using var renderer = new TerminalRenderer(TerminalFonts.For(1, 14), true, [], 0) { BackgroundAlpha = given };

        Assert.Equal(taken, renderer.BackgroundAlpha);
    }
}
