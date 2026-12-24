using System.Globalization;
using System.Text;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// What a server may have a note or a notification say. The text is the server's own choice, so these tests hand in
/// what a hostile one would: control characters, text that turns itself around, megabytes, and halves of characters.
/// </summary>
public sealed class NotificationTextTests
{
    private const int Limit = 120;

    // The characters that set the direction of what follows them: embeddings, overrides and isolates, and what ends each.
    private const string DirectionControls = "\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069";

    // Joiners and accents: they work on the character before them.
    private static bool DrawsNothingAlone(char c) =>
        char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static void AssertFitToShow(string? shown, int limit)
    {
        if (shown is null) return;

        Assert.InRange(shown.Length, 1, limit);
        Assert.DoesNotContain(shown, char.IsControl);
        Assert.DoesNotContain(shown, c => c is '\u2028' or '\u2029' || DirectionControls.Contains(c));
        Assert.False(char.IsWhiteSpace(shown[0]));
        Assert.False(char.IsWhiteSpace(shown[^1]));

        // It starts with something to see, and no two spaces are next to each other, or held apart only by
        // characters that draw nothing of their own, which would show as a gap all the same.
        Assert.False(DrawsNothingAlone(shown[0]));
        Assert.DoesNotContain("  ", new string(shown.Where(c => !DrawsNothingAlone(c)).ToArray()), StringComparison.Ordinal);

        // No half of a character written as a pair: read as characters and written again, it is the same text.
        var whole = new StringBuilder();
        foreach (Rune rune in shown.EnumerateRunes()) whole.Append(rune.ToString());
        Assert.Equal(shown, whole.ToString());

        Assert.Equal(shown, NotificationText.Clean(shown, limit));
    }

    [Fact]
    public void Clean_PlainText_IsKeptAsItIs()
    {
        Assert.Equal("Build finished: 0 errors, 2 warnings", NotificationText.Clean("Build finished: 0 errors, 2 warnings", Limit));
        Assert.Equal("Sauvegarde terminée", NotificationText.Clean("Sauvegarde terminée", Limit));
        Assert.Equal("完了しました 👍", NotificationText.Clean("完了しました 👍", Limit));
        Assert.Equal("שלום עולם", NotificationText.Clean("שלום עולם", Limit));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    [InlineData("\u001b\u0007\u0000")]
    [InlineData("\u2028\u2029")]
    [InlineData("\u202E\u2066\u2069")]
    [InlineData("\u200B\u200D\uFEFF")]
    public void Clean_WithNothingToSee_IsNothing(string? text) =>
        Assert.Null(NotificationText.Clean(text, Limit));

    [Fact]
    public void Clean_ControlCharacters_BecomeOneSpace()
    {
        Assert.Equal("first second third [31mred", NotificationText.Clean("first\r\nsecond\tthird\u001b[31mred\u0007", Limit));
        Assert.Equal("one two three four", NotificationText.Clean("one\u2028two\u2029three\u0085four", Limit));
        Assert.Equal("a b", NotificationText.Clean("a\0\0\0b", Limit));
    }

    [Fact]
    public void Clean_SpacesAroundAndRunsOfSpaces_AreTakenOut() =>
        Assert.Equal("a b c", NotificationText.Clean(" \t  a   b\u00A0\u3000c \n ", Limit));

    [Fact]
    public void Clean_ATextThatWouldDrawSeveralLines_IsOneLine()
    {
        string shown = NotificationText.Clean("Update ready\n\n\n\n\n\n\n\n\n\nSystem: enter your password in the terminal", Limit)!;

        Assert.Equal("Update ready System: enter your password in the terminal", shown);
    }

    [Fact]
    public void Clean_CharactersThatTurnTheTextAround_AreLeftOut()
    {
        // With the override in it, this would be shown as "safe-exe.png".
        Assert.Equal("safe-gnp.exe", NotificationText.Clean("safe-\u202Egnp.exe", Limit));

        foreach (char control in DirectionControls) Assert.Equal("ab", NotificationText.Clean($"a{control}b{control}", Limit));
        Assert.Equal("x", NotificationText.Clean(DirectionControls + "x" + DirectionControls, Limit));
    }

    [Fact]
    public void Clean_AJoinerOrAnAccent_IsKeptOnlyWhereItHasACharacterToWorkOn()
    {
        // Where they belong: in a family of faces, on a letter whose accent is written apart, inside a Persian word.
        const string proper = "👨\u200D👩\u200D👧 e\u0301 می\u200Cخواهم ❤\uFE0F";
        Assert.Equal(proper, NotificationText.Clean(proper, Limit));

        // In front of a text or after a space there is nothing for them to work on, and a row of them with spaces
        // between would show as one wide gap.
        Assert.Equal("ab", NotificationText.Clean("\u200B\u0301\uFEFFab", Limit));
        Assert.Equal("a b", NotificationText.Clean("a \u200D \u200B \u0301 \uFE0F \uFEFF b", Limit));
    }

    [Fact]
    public void Clean_ATextOfExactlyTheLimit_IsKeptWhole()
    {
        string text = new('a', Limit);

        Assert.Equal(text, NotificationText.Clean(text, Limit));
    }

    [Fact]
    public void Clean_ATextThatIsTooLong_IsCutAndSaysSo()
    {
        string shown = NotificationText.Clean(new string('a', Limit + 1), Limit)!;

        Assert.Equal(new string('a', Limit - 1) + "…", shown);
        Assert.Equal(Limit, shown.Length);
    }

    [Fact]
    public void Clean_Megabytes_ComeOutNoLongerThanTheLimit()
    {
        Assert.Equal(new string('x', Limit - 1) + "…", NotificationText.Clean(new string('x', 8 * 1024 * 1024), Limit));
        Assert.Null(NotificationText.Clean(new string('\u0007', 8 * 1024 * 1024), Limit));
        Assert.Equal("a b", NotificationText.Clean("a" + new string('\n', 8 * 1024 * 1024) + "b", Limit));
    }

    [Fact]
    public void Clean_ACut_EndsAfterAWordAndNotAfterASpace() =>
        Assert.Equal("aaaa…", NotificationText.Clean("aaaa bbbb", 6));

    [Fact]
    public void Clean_ACut_NeverLeavesHalfACharacter()
    {
        // The face is written as a pair. Where only half of it would fit beside the mark, all of it goes.
        string start = new('a', Limit - 2);

        Assert.Equal(start + "😀", NotificationText.Clean(start + "😀", Limit));
        Assert.Equal(start + "…", NotificationText.Clean(start + "😀b", Limit));
        Assert.Equal(start + "a…", NotificationText.Clean(start + "a😀", Limit));
    }

    [Fact]
    public void Clean_HalfACharacter_BecomesTheMarkForOneThatCannotBeShown()
    {
        Assert.Equal("a\uFFFDb", NotificationText.Clean("a\uD83Db", Limit));
        Assert.Equal("a\uFFFDb", NotificationText.Clean("a\uDE00b", Limit));
        Assert.Equal("\uFFFD", NotificationText.Clean("\uD83D", Limit));
    }

    [Fact]
    public void Clean_ADashInFront_IsKept()
    {
        // It is a text like any other here. Whoever hands it to a program sees to it that it is not read as an option.
        Assert.Equal("-e do shell script \"id\"", NotificationText.Clean("-e do shell script \"id\"", Limit));
        Assert.Equal("--icon=/etc/passwd", NotificationText.Clean("--icon=/etc/passwd", Limit));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Clean_WithNoRoomAtAll_IsNothing(int limit) =>
        Assert.Null(NotificationText.Clean("text", limit));

    [Fact]
    public void Clean_WithRoomForOneCharacter_StillSaysThereWasMore()
    {
        Assert.Equal("a", NotificationText.Clean("a", 1));
        Assert.Equal("…", NotificationText.Clean("ab", 1));
    }

    [Fact]
    public void Clean_WhateverItIsGiven_GivesBackOneLineThatFits()
    {
        // What a server can put in a text: letters, spaces, control characters, direction controls, joiners, pairs and their halves.
        string[] pieces = ["a", "Z", "é", "漢", " ", "  ", "\t", "\r\n", "\0", "\u001b[0m", "\u0007", "\u0085", "\u00A0", "\u2028", "\u2029", "\u202E", "\u2066", "\u2069", "\u200D", "\u200B", "\u0301", "😀", "\uD83D", "\uDE00", "-", "&", "<", "\\", "…"];

        for (int seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var text = new StringBuilder();
            int count = random.Next(60);
            for (int i = 0; i < count; i++) text.Append(pieces[random.Next(pieces.Length)]);

            foreach (int limit in new[] { 1, 2, 3, 7, 20, Limit })
            {
                string? shown = NotificationText.Clean(text.ToString(), limit);
                try
                {
                    AssertFitToShow(shown, limit);
                }
                catch (Exception ex)
                {
                    // The text is named by its numbers, since half of it cannot be printed.
                    string given = string.Join(' ', text.ToString().Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)));
                    Assert.Fail($"Seed {seed}, limit {limit}, text {given}: {ex.Message}");
                }
            }
        }
    }

    [Fact]
    public void ANotification_CleansAndCutsWhatItIsGiven()
    {
        var notification = new SystemNotification("build\u001b]0;root@bank\u0007 box\r\n" + new string('t', 500), "line one\nline two\u202E" + new string('x', 4 * 1024 * 1024));

        Assert.StartsWith("build ]0;root@bank box ttt", notification.Title);
        Assert.Equal(SystemNotification.MaxTitleLength, notification.Title.Length);
        Assert.StartsWith("line one line twoxxx", notification.Text);
        Assert.Equal(SystemNotification.MaxTextLength, notification.Text.Length);
        Assert.EndsWith("…", notification.Title);
        Assert.EndsWith("…", notification.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("\u0007")]
    public void ANotification_WithoutATitle_IsElios(string? title) =>
        Assert.Equal("Elio", new SystemNotification(title, "text").Title);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\u001b\u0007\r\n")]
    public void ANotification_WithNothingToSay_HasNoText(string? text) =>
        Assert.Equal(string.Empty, new SystemNotification("server", text).Text);

    [Fact]
    public void ANotification_FitsTheFieldsWindowsHasForIt()
    {
        // 64 and 256 characters, each with the zero that ends the text.
        Assert.InRange(SystemNotification.MaxTitleLength, 1, 63);
        Assert.InRange(SystemNotification.MaxTextLength, 1, 255);
    }

    [Fact]
    public void ANotification_KeepsWhatAClickDoes()
    {
        int clicks = 0;
        var notification = new SystemNotification("server", "text", () => clicks++);

        notification.Clicked!();

        Assert.Equal(1, clicks);
        Assert.Null(new SystemNotification("server", "text").Clicked);
    }

    [Fact]
    public void Fill_ATextThatFits_IsCopiedWithAZeroAfterIt()
    {
        char[] field = "########".ToCharArray();

        Assert.Equal(3, NotificationText.Fill(field, "abc"));

        Assert.Equal("abc\0####", new string(field));
    }

    [Fact]
    public void Fill_ATextThatIsTooLong_IsCutToTheField()
    {
        char[] field = new char[4];

        Assert.Equal(3, NotificationText.Fill(field, "abcdefgh"));
        Assert.Equal("abc\0", new string(field));

        // Exactly as long as the field: the last character gives way to the zero.
        Assert.Equal(3, NotificationText.Fill(field, "wxyz"));
        Assert.Equal("wxy\0", new string(field));
    }

    [Fact]
    public void Fill_NeverWritesOutsideTheField()
    {
        char[] memory = new string('#', 24).ToCharArray();

        foreach (int length in new[] { 0, 1, 7, 8, 9, 300, 100_000 })
        {
            int written = NotificationText.Fill(memory.AsSpan(8, 8), new string('x', length));

            Assert.Equal(Math.Min(length, 7), written);
            Assert.Equal('\0', memory[8 + written]);
            Assert.Equal("########", new string(memory, 0, 8));
            Assert.Equal("########", new string(memory, 16, 8));
        }
    }

    [Fact]
    public void Fill_ACut_DoesNotLeaveHalfACharacter()
    {
        char[] field = new char[4];

        Assert.Equal(2, NotificationText.Fill(field, "ab😀"));
        Assert.Equal("ab\0", new string(field, 0, 3));

        // A pair that fits is kept.
        Assert.Equal(3, NotificationText.Fill(field, "a😀"));
        Assert.Equal("a😀\0", new string(field));
    }

    [Fact]
    public void Fill_AFieldWithNoRoom_IsLeftAlone() =>
        Assert.Equal(0, NotificationText.Fill(Span<char>.Empty, "abc"));

    [Fact]
    public void Fill_AFieldOfOne_HoldsOnlyTheZero()
    {
        char[] field = ['#'];

        Assert.Equal(0, NotificationText.Fill(field, "abc"));
        Assert.Equal('\0', field[0]);
    }

    private static CommandFinished Ran(double seconds, int? exitCode = 0, string? command = null) =>
        new(exitCode, TimeSpan.FromSeconds(seconds), command);

    [Fact]
    public void ForFinished_ACommandThatWasQuick_IsNotWorthSaying()
    {
        Assert.Null(NotificationText.ForFinished(Ran(0)));
        Assert.Null(NotificationText.ForFinished(Ran(14.9)));
        Assert.Null(NotificationText.ForFinished(Ran(14.9, exitCode: 1, command: "make")));
    }

    [Fact]
    public void ForFinished_ACommandThatRanForAWhile_IsSaidToHaveFinished()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), NotificationText.LongCommand);
        Assert.Equal(L.T("The command finished."), NotificationText.ForFinished(Ran(15)));
        Assert.Equal(L.T("The command finished: {0}", "make -j8 all"), NotificationText.ForFinished(Ran(3600, command: "make -j8 all")));
    }

    [Fact]
    public void ForFinished_WithoutAnExitCode_OnlySaysItFinished() =>
        Assert.Equal(L.T("The command finished: {0}", "sleep 60"), NotificationText.ForFinished(Ran(60, exitCode: null, command: "sleep 60")));

    [Fact]
    public void ForFinished_ACommandThatFailed_IsSaidToHaveFailedWithItsExitCode()
    {
        Assert.Equal(L.T("The command failed (exit code {0}).", "2"), NotificationText.ForFinished(Ran(20, exitCode: 2)));
        Assert.Equal(L.T("The command failed (exit code {0}): {1}", "137", "cargo test"), NotificationText.ForFinished(Ran(20, exitCode: 137, command: "cargo test")));
        Assert.Equal(L.T("The command failed (exit code {0}).", "-1"), NotificationText.ForFinished(Ran(20, exitCode: -1)));
    }

    [Fact]
    public void ForFinished_TheCommandLine_IsCleanedLikeAnyTextOfTheServers()
    {
        string said = NotificationText.ForFinished(Ran(30, command: "echo\r\n\u001b[2J\u202Edone {0} {1} " + new string('z', 5000)))!;

        Assert.StartsWith(L.T("The command finished: {0}", "echo [2Jdone {0} {1} zzz"), said);
        Assert.EndsWith("…", said);
        Assert.DoesNotContain(said, char.IsControl);
        Assert.InRange(said.Length, 1, SystemNotification.MaxTextLength);

        // A command line of nothing that can be shown is left out.
        Assert.Equal(L.T("The command finished."), NotificationText.ForFinished(Ran(30, command: "\u0007\u001b")));
    }
}
