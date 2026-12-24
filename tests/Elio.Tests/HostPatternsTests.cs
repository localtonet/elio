using System.Globalization;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// Host patterns decide which servers a certificate authority is trusted for, so each rule OpenSSH has for them is
/// held here, and the odd inputs with them.
/// </summary>
public sealed class HostPatternsTests
{
    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("example.com", "example.org", false)]
    [InlineData("example.com", "example.co", false)]
    [InlineData("example.co", "example.com", false)]
    [InlineData("", "", true)]
    [InlineData("", "a", false)]
    [InlineData("a", "", false)]
    public void Pattern_WithoutWildcards_IsTheWholeNameOrNothing(string pattern, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.Matches(pattern, name));

    [Theory]
    [InlineData("*", "", true)]
    [InlineData("*", "anything.at.all", true)]
    [InlineData("*.example.com", "a.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", ".example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "a.example.com.evil.org", false)]
    [InlineData("*.example.com", "evil.org/a.example.com", true)]
    [InlineData("10.0.*", "10.0.3.7", true)]
    [InlineData("10.0.*", "10.0.", true)]
    [InlineData("10.0.*", "10.00.3.7", false)]
    [InlineData("10.0.*", "110.0.3.7", false)]
    [InlineData("a*", "a", true)]
    [InlineData("*a", "ba", true)]
    [InlineData("a*b*c", "abc", true)]
    [InlineData("a*b*c", "aXXbYYc", true)]
    [InlineData("a*b*c", "acb", false)]
    [InlineData("a*b*c", "abcd", false)]
    [InlineData("**", "x", true)]
    [InlineData("a**b", "ab", true)]
    [InlineData("*ab", "aab", true)]
    [InlineData("*aab", "aaab", true)]
    [InlineData("*ab*ab", "abab", true)]
    [InlineData("*ab*ab", "abxab", true)]
    [InlineData("*ab*ab", "ab", false)]
    public void Star_StandsForAnyRunOfCharacters_AlsoNone(string pattern, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.Matches(pattern, name));

    [Theory]
    [InlineData("10.0.0.?", "10.0.0.5", true)]
    [InlineData("10.0.0.?", "10.0.0.55", false)]
    [InlineData("10.0.0.?", "10.0.0.", false)]
    [InlineData("?", "", false)]
    [InlineData("?", "a", true)]
    [InlineData("??", "a", false)]
    [InlineData("web?.example.com", "web1.example.com", true)]
    [InlineData("web?.example.com", "web.example.com", false)]
    [InlineData("web?.example.com", "web12.example.com", false)]
    [InlineData("*.?", "a.b", true)]
    [InlineData("*?*", "", false)]
    [InlineData("*?*", "a", true)]
    [InlineData("?*?", "a", false)]
    [InlineData("?*?", "ab", true)]
    public void QuestionMark_StandsForExactlyOneCharacter(string pattern, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.Matches(pattern, name));

    [Theory]
    [InlineData("[a-z]", "a", false)]
    [InlineData("[a-z]", "[a-z]", true)]
    [InlineData("a.b", "aXb", false)]
    [InlineData("a+", "aa", false)]
    [InlineData("a|b", "a", false)]
    [InlineData("^a$", "a", false)]
    [InlineData("(a)", "a", false)]
    [InlineData(@"a\*", "a*", false)]
    [InlineData(@"a\*", @"a\b", true)]
    [InlineData("{a,b}", "a", false)]
    public void NothingButStarAndQuestionMark_IsSpecial(string pattern, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.Matches(pattern, name));

    // The name is the one the user typed. Whatever is in it stands for itself and never for a pattern.
    [Theory]
    [InlineData("a", "*", false)]
    [InlineData("example.com", "*.com", false)]
    [InlineData("example.com", "example.co?", false)]
    [InlineData("*", "*", true)]
    [InlineData("?", "*", true)]
    [InlineData("a?c", "a*c", true)]
    public void WildcardsInTheName_AreOrdinaryCharacters(string pattern, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.Matches(pattern, name));

    [Fact]
    public void Matches_CountsCase_BecauseTheCallerLowersWhatItWantsLowered()
    {
        Assert.False(HostPatterns.Matches("Example.com", "example.com"));
        Assert.False(HostPatterns.Matches("example.com", "Example.com"));
    }

    /// <summary>
    /// A certificate brings its own patterns. A matcher that tries every way of dividing the name between the stars
    /// does not come back from this one; it must be answered at once.
    /// </summary>
    [Fact]
    public async Task ManyStars_AgainstALongNameThatAlmostFits_AreAnsweredAtOnce()
    {
        string pattern = string.Concat(Enumerable.Repeat("*a", 40)) + "b";
        string name = new('a', 4000);

        bool answer = await Task.Run(() => HostPatterns.Matches(pattern, name)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(answer);
        Assert.True(HostPatterns.Matches(pattern, name + "b"));
    }

    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("a.example.com,b.example.com", "b.example.com", true)]
    [InlineData("a.example.com,b.example.com", "c.example.com", false)]
    [InlineData("*.example.com,10.0.*", "10.0.3.7", true)]
    [InlineData("*.example.com,10.0.*", "10.1.3.7", false)]
    public void List_TakesANameThatFitsAnyOfItsEntries(string patterns, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.ListMatches(patterns, name));

    [Theory]
    [InlineData("*.example.com,!bad.example.com", "good.example.com", true)]
    [InlineData("*.example.com,!bad.example.com", "bad.example.com", false)]
    [InlineData("!bad.example.com,*.example.com", "bad.example.com", false)]
    [InlineData("!bad.example.com,*.example.com", "good.example.com", true)]
    [InlineData("*,!*.internal,!10.*", "db.internal", false)]
    [InlineData("*,!*.internal,!10.*", "10.1.2.3", false)]
    [InlineData("*,!*.internal,!10.*", "example.com", true)]
    [InlineData("a.example.com,!a.example.com", "a.example.com", false)]
    [InlineData("!a.example.com,a.example.com", "a.example.com", false)]
    public void Exclusion_Wins_WhereverItStandsInTheList(string patterns, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.ListMatches(patterns, name));

    [Theory]
    [InlineData("!bad.example.com", "good.example.com")]
    [InlineData("!bad.example.com", "bad.example.com")]
    [InlineData("!a,!b", "c")]
    [InlineData("!*", "anything")]
    public void ListOfNothingButExclusions_TakesNoName(string patterns, string name) =>
        Assert.False(HostPatterns.ListMatches(patterns, name));

    [Theory]
    [InlineData("*.EXAMPLE.com", "Host.Example.COM", true)]
    [InlineData("HOST.example.com", "host.example.com", true)]
    [InlineData("host.example.com", "HOST.EXAMPLE.COM", true)]
    [InlineData("*,!BAD.example.com", "bad.EXAMPLE.com", false)]
    public void List_ComparesWithoutRegardToCase(string patterns, string name, bool matches) =>
        Assert.Equal(matches, HostPatterns.ListMatches(patterns, name));

    /// <summary>
    /// Only A to Z are made small. The lower case of a language would make the Kelvin sign a "k" and, in Turkish, an
    /// "I" a dotless "ı": two different names would become one, or one name two.
    /// </summary>
    [Fact]
    public void Case_IsThatOfAsciiLettersOnly_WhateverTheLanguage()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            Assert.True(HostPatterns.ListMatches("TITLE.example.com", "title.example.com"));
            Assert.True(HostPatterns.ListMatches("title.example.com", "TITLE.EXAMPLE.COM"));
            Assert.Equal("[title.example.com]:2222", HostPatterns.NameOf("TITLE.example.com", 2222));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.False(HostPatterns.ListMatches("k.example.com", "\u212A.example.com"));
        Assert.False(HostPatterns.ListMatches("\u212A.example.com", "k.example.com"));
        Assert.False(HostPatterns.ListMatches("*.exämple.com", "a.exÄmple.com"));
        Assert.True(HostPatterns.ListMatches("*.exämple.com", "A.exämple.COM"));
        Assert.Equal("abcxyz-09.ÄÖ\u212A", HostPatterns.LowerAscii("ABCxyz-09.ÄÖ\u212A"));
    }

    [Theory]
    [InlineData("example.com", 22, "example.com")]
    [InlineData("Example.COM", 22, "example.com")]
    [InlineData("example.com", 2222, "[example.com]:2222")]
    [InlineData("Example.COM", 2222, "[example.com]:2222")]
    [InlineData("10.0.0.5", 22, "10.0.0.5")]
    [InlineData("10.0.0.5", 65535, "[10.0.0.5]:65535")]
    [InlineData("::1", 22, "::1")]
    [InlineData("::1", 2222, "[::1]:2222")]
    public void Name_OfAServer_HasItsPortInBracketsUnlessItIs22(string host, int port, string name) =>
        Assert.Equal(name, HostPatterns.NameOf(host, port));

    [Theory]
    [InlineData("[example.com]:2222", "example.com", 2222, true)]
    [InlineData("[example.com]:2222", "example.com", 22, false)]
    [InlineData("[example.com]:2222", "example.com", 2223, false)]
    [InlineData("example.com", "example.com", 22, true)]
    [InlineData("example.com", "example.com", 2222, false)]
    [InlineData("[example.com]:22", "example.com", 22, false)]
    [InlineData("*", "example.com", 2222, true)]
    [InlineData("*.example.com", "a.example.com", 2222, false)]
    [InlineData("[*.example.com]:2222", "a.example.com", 2222, true)]
    [InlineData("[*.example.com]:*", "a.example.com", 2222, true)]
    [InlineData("[*.example.com]:*", "a.example.com", 22, false)]
    [InlineData("[*]:22?2", "a.example.com", 2222, true)]
    [InlineData("[127.0.0.1]:2223", "127.0.0.1", 2223, true)]
    [InlineData("127.0.0.1", "127.0.0.1", 2223, false)]
    [InlineData("*,![example.com]:2222", "example.com", 2222, false)]
    [InlineData("*,![example.com]:2222", "example.com", 22, true)]
    [InlineData("*,!example.com", "example.com", 2222, true)]
    public void Port_OtherThan22_IsPartOfTheNameAPatternHasToFit(string patterns, string host, int port, bool matches) =>
        Assert.Equal(matches, HostPatterns.ListMatches(patterns, HostPatterns.NameOf(host, port)));

    [Theory]
    [InlineData("", "example.com")]
    [InlineData(",", "example.com")]
    [InlineData(",,,", "example.com")]
    [InlineData("!", "example.com")]
    [InlineData("!!example.com", "example.com")]
    [InlineData(" example.com", "example.com")]
    [InlineData("example.com ", "example.com")]
    [InlineData("example.com,", "example.co")]
    [InlineData("example.com\0", "example.com")]
    [InlineData("example.com", "example.com\0")]
    public void OddLists_TakeNoNameTheyDoNotSpellOut(string patterns, string name) =>
        Assert.False(HostPatterns.ListMatches(patterns, name));

    [Fact]
    public void EmptyEntry_FitsOnlyAnEmptyName()
    {
        Assert.True(HostPatterns.ListMatches("", ""));
        Assert.True(HostPatterns.ListMatches("a,,b", ""));
        Assert.False(HostPatterns.ListMatches("a,!,b", ""));
        Assert.True(HostPatterns.ListMatches("a,,b", "b"));
    }
}
