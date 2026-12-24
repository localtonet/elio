using Elio.Terminal;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Importing color themes: whatever the files and the themes in them are called, none takes the place of one that is
/// there already, and each is listed under the name that the import gives back for it, since that is the one that is
/// said to be in use.
/// </summary>
public sealed class OwnThemesTests : IDisposable
{
    public void Dispose()
    {
        TestData.Delete(TerminalTheme.OwnFolder);
        TerminalTheme.Reload();
    }

    private static string Alacritty(uint background) => $"[colors.primary]\nbackground = \"#{background:x6}\"\nforeground = \"#eeeeee\"\n";

    private static string Kitty(string name, uint background) => $"## name: {name}\nbackground #{background:x6}\nforeground #eeeeee\n";

    private static string Scheme(string name, uint background) => $"{{ \"name\": \"{name}\", \"background\": \"#{background:x6}\", \"foreground\": \"#eeeeee\" }}";

    // Imports a file the way the window does, and gives back what its themes are called. They have to be listed under
    // these names, with their own colors, once the folder is read again as it is at the next start.
    private static string[] Import(string file, string text)
    {
        List<TerminalTheme> before = [.. TerminalTheme.All];
        List<TerminalTheme> listed = [.. before];
        IReadOnlyList<TerminalTheme> themes = OwnThemes.AddAsync(file, text, listed).GetAwaiter().GetResult();
        TerminalTheme.Reload();

        Assert.Equal(TerminalThemeFile.Read(text, "x").Select(theme => theme.Background), themes.Select(theme => theme.Background));
        foreach (TerminalTheme theme in (TerminalTheme[])[.. themes, .. before])
        {
            TerminalTheme there = Assert.Single(TerminalTheme.All, t => t.Name == theme.Name);
            Assert.True(there.LooksLike(theme), $"The theme {theme.Name} has become another one.");
        }

        return [.. themes.Select(theme => theme.Name)];
    }

    private static int Files => Directory.Exists(TerminalTheme.OwnFolder) ? Directory.GetFiles(TerminalTheme.OwnFolder).Length : 0;

    [Fact]
    public void FilesThatAreCalledTheSame_AreAllKept()
    {
        Assert.Equal(["alacritty"], Import("alacritty.toml", Alacritty(0x101010)));
        Assert.Equal(["alacritty (1)"], Import("alacritty.toml", Alacritty(0x202020)));
        Assert.Equal(["alacritty (2)"], Import("alacritty.toml", Alacritty(0x303030)));
        Assert.Equal(3, Files);

        // Each file is still the one that was picked.
        Assert.Equal(Alacritty(0x202020), File.ReadAllText(Path.Combine(TerminalTheme.OwnFolder, "alacritty (1).toml")));
    }

    [Fact]
    public void ThemesThatCallThemselvesTheSame_AreAllListed()
    {
        // The files' names come in the other order than the files do, which must make no difference.
        Assert.Equal(["Dusk"], Import("z.conf", Kitty("Dusk", 0x101010)));
        Assert.Equal(["Dusk (1)"], Import("a.conf", Kitty("Dusk", 0x202020)));
        Assert.Equal(["Dusk (2)"], Import("b.json", Scheme("Dusk", 0x303030)));
    }

    [Fact]
    public void TheSameThemeAgain_IsTheOneThatIsThere()
    {
        Import("alacritty.toml", Alacritty(0x101010));
        Import("alacritty.toml", Alacritty(0x202020));
        Assert.Equal(["alacritty"], Import("alacritty.toml", Alacritty(0x101010)));
        Assert.Equal(["alacritty (1)"], Import("alacritty.toml", Alacritty(0x202020)));
        Assert.Equal(2, Files);
    }

    [Fact]
    public void AThemeWithTheNameOfOneOfElios_LeavesThatOneAlone()
    {
        TerminalTheme midnight = TerminalTheme.Named("Midnight");
        Assert.Equal(["Midnight (1)"], Import("Midnight.conf", Kitty("Midnight", 0x101010)));
        Assert.Same(midnight, TerminalTheme.Named("Midnight"));
    }

    [Fact]
    public void AFileOfManyThemes_AddsThoseThatAreNew_EachUnderANameOfItsOwn()
    {
        Import("dusk.json", Scheme("Dusk", 0x101010));
        string many = $"{{ \"schemes\": [ {Scheme("Dawn", 0x202020)}, {Scheme("Dusk", 0x303030)}, {Scheme("Dusk", 0x101010)}, {Scheme("Dawn", 0x404040)}, {Scheme("Noon", 0x505050)} ] }}";
        Assert.Equal(["Dawn", "Dusk (1)", "Dusk", "Dawn (1)", "Noon"], Import("settings.json", many));
        Assert.Equal(["Dawn", "Dusk (1)", "Dusk", "Dawn (1)", "Noon"], Import("settings.json", many));
        Assert.Equal(2, Files);
    }

    [Theory]
    [InlineData("notes.txt", "Buy milk.")]
    [InlineData("half.toml", "[colors.primary]\nbackground = \"#101010\"\n")]
    public void AFileThatIsNoTheme_AddsNothing(string file, string text)
    {
        Assert.Empty(Import(file, text));
        Assert.Equal(0, Files);
    }

    [Fact]
    public void WhateverIsImported_NothingIsLostAndEveryThemeIsUnderItsName()
    {
        // Few names and few colors, so that they meet in every way there is, those of Elio's own way of numbering too.
        var random = new Random(7);
        string[] names = ["Dusk", "dusk", "Dusk (1)", "Dusk (1) (1)", "Midnight", "a|b", "Schön"];
        string[] files = ["Dusk", "Dusk.toml", "Dusk (1).toml", "dusk.json", "Midnight.conf", "con", "..", "a/../Dusk.toml"];
        uint[] colors = [0x101010, 0x202020, 0x303030];
        T Any<T>(T[] of) => of[random.Next(of.Length)];
        for (int round = 0; round < 150; round++)
        {
            string text = random.Next(4) switch
            {
                0 => Alacritty(Any(colors)),
                1 => Kitty(Any(names), Any(colors)),
                2 => Scheme(Any(names), Any(colors)),
                _ => $"{{ \"schemes\": [ {Scheme(Any(names), Any(colors))}, {Scheme(Any(names), Any(colors))} ] }}",
            };
            Assert.NotEmpty(Import(Any(files), text));
        }
    }
}
