using Elio.UI;

namespace Elio.Tests;

/// <summary>What the user is asked to allow has to be what they see.</summary>
public sealed class VisibleTextTests
{
    [Theory]
    [InlineData("systemctl restart nginx")]
    [InlineData("echo \"ğüşiöç\" | tee 'a b.txt' && ls -la /var/log/*.gz")]
    [InlineData("for f in *; do\n\techo \"$f\"\ndone")]
    [InlineData("日本語 العربية עברית ελληνικά \ud83d\ude80")]
    [InlineData("")]
    public void WhatCanBeSeen_StaysAsItIs(string text) => Assert.Equal(text, VisibleText.Of(text));

    [Theory]
    [InlineData("rm \u202efr- /", "rm ⟨U+202E⟩fr- /")] // Writes the rest from right to left.
    [InlineData("a\u200bb", "a⟨U+200B⟩b")] // A space with no width.
    [InlineData("a\u00a0b", "a⟨U+00A0⟩b")] // A space to look at, and part of a word to a shell.
    [InlineData("a\u3000b", "a⟨U+3000⟩b")]
    [InlineData("ls\rrm", "ls⟨U+000D⟩rm")] // Goes back to the start of the line.
    [InlineData("\u001b[8mhidden", "⟨U+001B⟩[8mhidden")]
    [InlineData("a\u0000b\u007f", "a⟨U+0000⟩b⟨U+007F⟩")]
    [InlineData("so\u00adft", "so⟨U+00AD⟩ft")]
    [InlineData("a\u2028b", "a⟨U+2028⟩b")]
    [InlineData("\u3164", "⟨U+3164⟩")] // A letter by its kind, drawn as nothing.
    [InlineData("a\ufe0f", "a⟨U+FE0F⟩")]
    [InlineData("\ue000", "⟨U+E000⟩")]
    [InlineData("\udb40\udc61\udb40\udc62", "⟨U+E0061⟩⟨U+E0062⟩")] // Letters that only programs see.
    [InlineData("\udbff\udfff", "⟨U+10FFFF⟩")]
    public void WhatTheEyePassesOver_IsWrittenOut(string text, string expected) => Assert.Equal(expected, VisibleText.Of(text));

    // Half a character is no character. It is made here, since such text cannot be written down in a test's data.
    [Fact]
    public void HalfACharacter_IsWrittenOut() => Assert.Equal("a⟨U+D83D⟩b⟨U+DE80⟩", VisibleText.Of(string.Concat("a", (char)0xD83D, "b", (char)0xDE80)));
}
