using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>
/// The terminal's cursor can be a block, a bar or an underline, and blink or not, as Settings say. That is the
/// cursor while the program in the terminal has not asked for one. An editor that changes the cursor with its
/// modes still gets what it asks for, and when it lets go of that, the cursor is the chosen one again.
/// </summary>
public sealed class CursorSettingTests
{
    private const string Reset = "\u001b[0 q";
    private const string SoftReset = "\u001b[!p";
    private const string FullReset = "\u001bc";
    private const string FullScreen = "\u001b[?1049h";
    private const string FullScreenOver = "\u001b[?1049l";

    private static (CursorShape Shape, bool Blinks) Cursor(TerminalSession terminal)
    {
        TerminalFrame frame = terminal.ReadFrame((_, _) => { }, FrameRead.All)!.Value;
        return (frame.CursorShape, frame.CursorBlinking);
    }

    private static (CursorShape Shape, bool Blinks) After(TerminalSession terminal, string sent)
    {
        terminal.Feed(Encoding.UTF8.GetBytes(sent));
        return Cursor(terminal);
    }

    // ---- The settings -----------------------------------------------------------------------------

    [Fact]
    public void NewSettings_HaveTheBlockThatDoesNotBlink()
    {
        var settings = new AppSettings();

        Assert.Equal(TerminalCursor.Block, settings.CursorShape);
        Assert.False(settings.CursorBlink);
        Assert.Equal(TerminalCursor.Block, TerminalAppearance.Default.CursorShape);
        Assert.False(TerminalAppearance.Default.CursorBlink);
    }

    [Fact]
    public void SettingsSavedBeforeThereWasAChoice_ReadAsTheBlockThatDoesNotBlink()
    {
        const string old = """{ "SchemaVersion": 1, "Theme": "Elio", "FontSize": 15, "Ligatures": true }""";

        foreach (AppSettings? read in (AppSettings?[])[JsonSerializer.Deserialize<AppSettings>(old), JsonSerializer.Deserialize(old, CoreJsonContext.Default.AppSettings)])
        {
            Assert.NotNull(read);
            Assert.Equal(TerminalCursor.Block, read.CursorShape);
            Assert.False(read.CursorBlink);
        }
    }

    [Theory]
    [InlineData(TerminalCursor.Block, false)]
    [InlineData(TerminalCursor.Bar, true)]
    [InlineData(TerminalCursor.Underline, false)]
    [InlineData(TerminalCursor.Underline, true)]
    public void WhatWasChosen_IsRemembered(TerminalCursor shape, bool blink)
    {
        var settings = new AppSettings { CursorShape = shape, CursorBlink = blink };

        // The way the settings file is written and read.
        string saved = JsonSerializer.Serialize(settings, CoreJsonContext.Default.AppSettings);
        AppSettings? back = JsonSerializer.Deserialize(saved, CoreJsonContext.Default.AppSettings);

        Assert.NotNull(back);
        Assert.Equal(shape, back.CursorShape);
        Assert.Equal(blink, back.CursorBlink);
    }

    [Fact]
    public void TheShape_IsSavedAsItsNumber_SoTheBlockMustStayTheFirst()
    {
        // A file from before there was a choice has no number, which reads as zero.
        Assert.Equal(0, (int)TerminalCursor.Block);
        Assert.Equal(0, (int)default(TerminalCursor));

        // And the files written since hold these, which must go on meaning the same shapes.
        Assert.Equal(1, (int)TerminalCursor.Bar);
        Assert.Equal(2, (int)TerminalCursor.Underline);
        using JsonDocument saved = JsonDocument.Parse(JsonSerializer.Serialize(new AppSettings { CursorShape = TerminalCursor.Underline }, CoreJsonContext.Default.AppSettings));
        Assert.Equal(2, saved.RootElement.GetProperty("CursorShape").GetInt32());
    }

    [EngineTheory]
    [InlineData(7)]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public async Task ANumberThatIsNoShape_IsDrawnAsTheBlock(int number)
    {
        // A settings file can come from a later version, or from someone's editor.
        AppSettings settings = JsonSerializer.Deserialize($$"""{ "CursorShape": {{number}} }""", CoreJsonContext.Default.AppSettings)!;
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        terminal.SetCursorDefaults(TerminalCursor.Bar, false);

        terminal.SetCursorDefaults(settings.CursorShape, false);

        Assert.Equal((CursorShape.Block, false), Cursor(terminal));
    }

    [Fact]
    public void WhatSettingsSay_IsWhatEveryTerminalIsGiven()
    {
        (TerminalCursor shape, bool blink) = (AppServices.Settings.CursorShape, AppServices.Settings.CursorBlink);
        try
        {
            (AppServices.Settings.CursorShape, AppServices.Settings.CursorBlink) = (TerminalCursor.Underline, true);
            Assert.Equal((TerminalCursor.Underline, true), (AppServices.Appearance.CursorShape, AppServices.Appearance.CursorBlink));

            (AppServices.Settings.CursorShape, AppServices.Settings.CursorBlink) = (TerminalCursor.Bar, false);
            Assert.Equal((TerminalCursor.Bar, false), (AppServices.Appearance.CursorShape, AppServices.Appearance.CursorBlink));
        }
        finally
        {
            (AppServices.Settings.CursorShape, AppServices.Settings.CursorBlink) = (shape, blink);
        }
    }

    // ---- In a terminal ----------------------------------------------------------------------------

    [EngineFact]
    public async Task WithNothingChosen_TheCursorIsWhatItWasBeforeThereWasAChoice_WhateverAProgramDoesToIt()
    {
        await using var untold = new TerminalSession(new ScriptedTransport(), 40, 4);
        await using var told = new TerminalSession(new ScriptedTransport(), 40, 4);
        told.SetCursorDefaults(TerminalCursor.Block, false);

        // What programs do to a cursor, one after the other, and what a terminal showed for it before this setting.
        // The blinking is one for both screens, which is why it outlives the full-screen program here.
        (string Sent, CursorShape Shape, bool Blinks)[] steps =
        [
            ("$ ", CursorShape.Block, false),
            ("\u001b[5 q", CursorShape.Bar, true),
            ("\u001b[4 q", CursorShape.Underline, false),
            (Reset, CursorShape.Block, false),
            ("\u001b[?12h", CursorShape.Block, true),
            ("\u001b[?12l", CursorShape.Block, false),
            ("\u001b[6 q", CursorShape.Bar, false),
            (SoftReset, CursorShape.Block, false),
            (FullScreen, CursorShape.Block, false),
            ("\u001b[3 q", CursorShape.Underline, true),
            (FullScreenOver, CursorShape.Block, true),
            (FullReset, CursorShape.Block, false),
        ];

        foreach ((string sent, CursorShape shape, bool blinks) in steps)
        {
            Assert.Equal((shape, blinks), After(untold, sent));
            Assert.Equal((shape, blinks), After(told, sent));
        }
    }

    [EngineTheory]
    [InlineData(TerminalCursor.Block, CursorShape.Block)]
    [InlineData(TerminalCursor.Bar, CursorShape.Bar)]
    [InlineData(TerminalCursor.Underline, CursorShape.Underline)]
    public async Task TheChosenShape_IsWhatATerminalShows_FromItsFirstFrame(TerminalCursor chosen, CursorShape shown)
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);

        terminal.SetCursorDefaults(chosen, false);

        Assert.Equal((shown, false), Cursor(terminal));
        Assert.Equal((shown, false), After(terminal, "$ ls\r\n"));
    }

    [EngineFact]
    public async Task AProgramsOwnCursor_Wins_AndItsResetGoesBackToWhatWasChosen()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        terminal.SetCursorDefaults(TerminalCursor.Bar, false);

        // As an editor does for its modes.
        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));
        Assert.Equal((CursorShape.Underline, false), After(terminal, "\u001b[4 q"));
        Assert.Equal((CursorShape.Block, true), After(terminal, "\u001b[1 q"));

        // And each of the ways a program gives the cursor back.
        Assert.Equal((CursorShape.Bar, false), After(terminal, Reset));
        Assert.Equal((CursorShape.Underline, true), After(terminal, "\u001b[3 q"));
        Assert.Equal((CursorShape.Bar, false), After(terminal, "\u001b[ q"));
        Assert.Equal((CursorShape.Underline, false), After(terminal, "\u001b[4 q"));
        Assert.Equal((CursorShape.Bar, false), After(terminal, SoftReset));
        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));
        Assert.Equal((CursorShape.Bar, false), After(terminal, FullReset));
    }

    [EngineFact]
    public async Task AChangeInSettings_ReachesAnOpenTerminalAtOnce_ButNotACursorAProgramAskedFor()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        Assert.Equal((CursorShape.Block, false), After(terminal, "$ "));

        terminal.SetCursorDefaults(TerminalCursor.Underline, false);
        Assert.Equal((CursorShape.Underline, false), Cursor(terminal));

        terminal.SetCursorDefaults(TerminalCursor.Bar, false);
        Assert.Equal((CursorShape.Bar, false), Cursor(terminal));

        // The program asks for the very block that Settings are about to be changed away from.
        terminal.SetCursorDefaults(TerminalCursor.Block, false);
        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));
        terminal.SetCursorDefaults(TerminalCursor.Underline, true);
        Assert.Equal((CursorShape.Block, false), Cursor(terminal));

        // Once it lets go, the cursor is the one chosen meanwhile.
        Assert.Equal((CursorShape.Underline, true), After(terminal, Reset));
    }

    [EngineFact]
    public async Task ACursorThatBlinksBecauseSettingsSaySo_StillStopsForAProgramThatAsksForOneThatDoesNot()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);

        terminal.SetCursorDefaults(TerminalCursor.Block, true);
        Assert.Equal((CursorShape.Block, true), Cursor(terminal));

        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));
        Assert.Equal((CursorShape.Bar, false), After(terminal, "\u001b[6 q"));
        Assert.Equal((CursorShape.Block, true), After(terminal, Reset));
        Assert.Equal((CursorShape.Underline, false), After(terminal, "\u001b[4 q"));
        Assert.Equal((CursorShape.Block, true), After(terminal, FullReset));

        terminal.SetCursorDefaults(TerminalCursor.Block, false);
        Assert.Equal((CursorShape.Block, false), Cursor(terminal));
    }

    [EngineFact]
    public async Task TheModeThatTurnsBlinkingOnAndOff_TurnsItOn_AndOffMeansBackToWhatWasChosen()
    {
        // How many servers ask for a cursor that blinks: "very visible" turns the mode on, "normal" turns it off.
        await using var steady = new TerminalSession(new ScriptedTransport(), 40, 4);
        steady.SetCursorDefaults(TerminalCursor.Bar, false);
        Assert.Equal((CursorShape.Bar, true), After(steady, "\u001b[?12h"));
        Assert.Equal((CursorShape.Bar, false), After(steady, "\u001b[?12l"));

        // Normal, for someone who chose a cursor that blinks, is one that blinks.
        await using var blinking = new TerminalSession(new ScriptedTransport(), 40, 4);
        blinking.SetCursorDefaults(TerminalCursor.Bar, true);
        Assert.Equal((CursorShape.Bar, true), After(blinking, "\u001b[?12h"));
        Assert.Equal((CursorShape.Bar, true), After(blinking, "\u001b[?12l"));
    }

    [EngineFact]
    public async Task AfterAnEditorHasComeAndGone_TheShellsCursorIsStillTheChosenOne_AndStillFollowsSettings()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        terminal.SetCursorDefaults(TerminalCursor.Bar, true);
        After(terminal, "$ nvim\r\n");

        // Its own screen, a cursor for each of its modes, and on the way out the block that "reset" is in the
        // description of an xterm, where a terminal's own cursor would have been meant.
        Assert.Equal((CursorShape.Block, false), After(terminal, FullScreen + "\u001b[2 q"));
        Assert.Equal((CursorShape.Bar, true), After(terminal, "\u001b[5 q"));
        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));

        Assert.Equal((CursorShape.Bar, true), After(terminal, FullScreenOver + "$ "));

        // The engine alone would take the editor's block for a wish that still stands, and stop listening.
        terminal.SetCursorDefaults(TerminalCursor.Underline, false);
        Assert.Equal((CursorShape.Underline, false), Cursor(terminal));
    }

    [EngineFact]
    public async Task AChangeBehindAFullScreenProgram_ShowsThere_AndIsStillThereWhenTheProgramIsGone()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        After(terminal, "$ vim\r\n" + FullScreen);

        terminal.SetCursorDefaults(TerminalCursor.Bar, false);
        Assert.Equal((CursorShape.Bar, false), Cursor(terminal));

        // The screen the shell is on was not showing when the change was made.
        Assert.Equal((CursorShape.Bar, false), After(terminal, FullScreenOver));

        // The next full-screen program starts from that screen's cursor.
        Assert.Equal((CursorShape.Bar, false), After(terminal, FullScreen));
        Assert.Equal((CursorShape.Bar, false), After(terminal, FullScreenOver + Reset));
    }

    [EngineFact]
    public async Task AChangeBehindAFullScreenProgram_LeavesACursorAloneThatWasAskedForUnderneath()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);

        // The shell's line editor asked for an underline, and then a full-screen program for a block of its own.
        After(terminal, "\u001b[4 q" + FullScreen + "\u001b[2 q");
        terminal.SetCursorDefaults(TerminalCursor.Bar, false);
        Assert.Equal((CursorShape.Block, false), Cursor(terminal));

        Assert.Equal((CursorShape.Underline, false), After(terminal, FullScreenOver));
        Assert.Equal((CursorShape.Bar, false), After(terminal, Reset));
    }

    [EngineFact]
    public async Task AChangeBehindAFullScreenProgram_WaitsForTheProgramToGo_HoweverManyFramesAreDrawnMeanwhile()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        After(terminal, FullScreen);
        terminal.SetCursorDefaults(TerminalCursor.Underline, true);

        for (int frame = 0; frame < 5; frame++) Assert.Equal((CursorShape.Underline, true), After(terminal, "x"));

        // The program asks for its own cursor only now, and still gets it.
        Assert.Equal((CursorShape.Block, false), After(terminal, "\u001b[2 q"));
        Assert.Equal((CursorShape.Underline, true), After(terminal, FullScreenOver));
    }

    [EngineTheory]
    [InlineData(TerminalCursor.Block, false)]
    [InlineData(TerminalCursor.Bar, true)]
    [InlineData(TerminalCursor.Underline, false)]
    public async Task AProgramThatAsksWhichCursorItHas_GetsTheAnswerItAlwaysGot(TerminalCursor shape, bool blink)
    {
        // The engine answers this itself, and what it has is the mark, which it calls a block that does not
        // blink. That was the truth before there was a choice and is not the whole truth now; what matters is
        // that the answer is still one a program can read, and that the cursor it asked for itself is reported right.
        var transport = new ScriptedTransport();
        await using var terminal = new TerminalSession(transport, 40, 4);
        terminal.SetCursorDefaults(shape, blink);
        terminal.Start();

        terminal.Feed("\u001bP$q q\u001b\\"u8);
        Assert.Equal("\u001bP1$r2 q\u001b\\", Encoding.ASCII.GetString(await transport.HeardAsync()));

        terminal.Feed("\u001b[5 q\u001bP$q q\u001b\\"u8);
        Assert.Equal("\u001bP1$r5 q\u001b\\", Encoding.ASCII.GetString(await transport.HeardAsync()));
    }

    [EngineFact]
    public async Task ATerminalThatIsClosed_TakesNoMoreChanges()
    {
        var terminal = new TerminalSession(new ScriptedTransport(), 40, 4);
        await terminal.DisposeAsync();

        terminal.SetCursorDefaults(TerminalCursor.Bar, true);

        Assert.Null(terminal.ReadFrame((_, _) => { }, FrameRead.All));
    }
}
