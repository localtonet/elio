using System.Text;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// Reading the color schemes of other terminals. The samples at the end are files as those terminals, and the
/// collections of themes made for them, write them. What comes back is compared in the form Elio's own list of themes
/// has, name|foreground|background|cursor|selection|sixteen colors, which says all of a theme on one line.
/// </summary>
public sealed class TerminalThemeFileTests
{
    // Black and white as iTerm2 writes a color, and the two that make a file a theme: white text on black.
    private static readonly string Black = Parts("<real>0</real>", "<real>0</real>", "<real>0</real>");
    private static readonly string White = Parts("<real>1</real>", "<real>1</real>", "<real>1</real>");
    private static readonly string WhiteOnBlack = "<key>Background Color</key>" + Black + "<key>Foreground Color</key>" + White;

    // The same white on black in each format that writes a color as text. FILL is where the background goes.
    private static readonly string[] Written =
    [
        "background = FILL\nforeground = #ffffff\n",
        "background FILL\nforeground #ffffff\n",
        "{ \"background\": \"FILL\", \"foreground\": \"#ffffff\" }",
        "[colors.primary]\nbackground = \"FILL\"\nforeground = \"#ffffff\"\n",
        "[colors.primary]\nbackground = 'FILL'\nforeground = '#ffffff'\n",
    ];

    private static string[] Samples => [GhosttyCatppuccinMocha, KittyTokyoNight, ItermDracula, WindowsTerminalNord, WindowsTerminalSettings, AlacrittyRosePine];

    private static string Line(TerminalTheme theme) =>
        $"{theme.Name}|{theme.Foreground:X6}|{theme.Background:X6}|{theme.Cursor:X6}|{theme.SelectionBackground:X6}|{string.Join(',', theme.Ansi.Select(c => c.ToString("X6")))}";

    private static TerminalTheme One(string text, string name = "Sample") => Assert.Single(TerminalThemeFile.Read(text, name));

    private static string Read(string text, string name = "Sample") => Line(One(text, name));

    // Elio's own sixteen colors with some of them changed, as Line writes them: what a theme has whose file gives only those.
    private static string Palette(params (int Index, uint Color)[] given)
    {
        uint[] colors = [.. TerminalTheme.Default.Ansi];
        foreach ((int index, uint color) in given) colors[index] = color;
        return string.Join(',', colors.Select(c => c.ToString("X6")));
    }

    // A property list with the given keys and values in its top dictionary, on one line as a program would write it.
    private static string Plist(string entries) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict>{entries}</dict></plist>";

    private static string Parts(string red, string green, string blue) =>
        $"<dict><key>Red Component</key>{red}<key>Green Component</key>{green}<key>Blue Component</key>{blue}</dict>";

    // Whatever the file, a theme that comes out of it is one Elio can keep.
    private static void AssertWellFormed(TerminalTheme theme)
    {
        Assert.NotEmpty(theme.Name);
        Assert.Equal(theme.Name.Trim(), theme.Name);
        Assert.DoesNotContain(theme.Name, c => c is '|' or '\r' or '\n');
        Assert.Equal(16, theme.Ansi.Length);
        Assert.All([theme.Foreground, theme.Background, theme.Cursor, theme.SelectionBackground, .. theme.Ansi], color => Assert.True(color <= 0xFFFFFF));
    }

    [Fact]
    public void Ghostty_Theme_GivesEveryColor() =>
        Assert.Equal(
            "Catppuccin Mocha|CDD6F4|1E1E2E|F5E0DC|585B70|45475A,F38BA8,A6E3A1,F9E2AF,89B4FA,F5C2E7,94E2D5,A6ADC8,585B70,F37799,89D88B,EBD391,74A8FC,F2AEDE,6BD7CA,BAC2DE",
            Read(GhosttyCatppuccinMocha, "Catppuccin Mocha"));

    [Fact]
    public void Ghostty_TakesColorsWithoutAHash_InQuotes_AndWithAnySpacing()
    {
        const string text = """
            # One Dark, typed in by hand.
            background=282c34
              foreground   =   "#ABB2BF"
            cursor-color = 528bff

            # A comment has a line to itself, so this one makes its value something that is not a color.
            selection-background = #3e4451 # dimmed
            palette = 1=#e06c75
            palette=2=98C379
            palette = 4 = #61afef
            palette = "5=#c678dd"
            """;

        Assert.Equal($"Sample|ABB2BF|282C34|528BFF|4F545E|{Palette((1, 0xE06C75), (2, 0x98C379), (4, 0x61AFEF), (5, 0xC678DD))}", Read(text));
    }

    [Theory]
    [InlineData("palette = 16=#ff0000")]
    [InlineData("palette = 255=#ff0000")]
    [InlineData("palette = 99999999999999999999=#ff0000")]
    [InlineData("palette = -1=#ff0000")]
    [InlineData("palette = 0x1=#ff0000")]
    [InlineData("palette = one=#ff0000")]
    [InlineData("palette = =#ff0000")]
    [InlineData("palette = #ff0000")]
    [InlineData("palette = 1=")]
    [InlineData("palette = 1=red")]
    [InlineData("palette = 1")]
    [InlineData("palette =")]
    [InlineData("palette")]
    [InlineData("Palette = 1=#ff0000")]
    [InlineData("palette-1 = #ff0000")]
    public void Ghostty_PaletteLinesThatGiveNoneOfTheSixteen_ChangeNothing(string line) =>
        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read($"background = #000000\nforeground = #ffffff\n{line}\n"));

    [Fact]
    public void Ghostty_IsNotATomlFileWithTheSameKeys()
    {
        // WezTerm says background and foreground the way Ghostty does, under a heading, and its other colors in
        // lists that are not read here. Half of its scheme with Elio's own colors for the rest would be no theme.
        const string text = """
            [colors]
            ansi = ["#45475a", "#f38ba8", "#a6e3a1", "#f9e2af", "#89b4fa", "#f5c2e7", "#94e2d5", "#bac2de"]
            background = "#1e1e2e"
            brights = ["#585b70", "#f38ba8", "#a6e3a1", "#f9e2af", "#89b4fa", "#f5c2e7", "#94e2d5", "#a6adc8"]
            cursor_bg = "#f5e0dc"
            foreground = "#cdd6f4"
            selection_bg = "#585b70"

            [metadata]
            name = "Catppuccin Mocha"
            """;

        Assert.Empty(TerminalThemeFile.Read(text, "wezterm"));
    }

    [Fact]
    public void Kitty_Theme_GivesEveryColor_UnderTheNameItGivesItself() =>
        Assert.Equal(
            "Tokyo Night|C0CAF5|1A1B26|C0CAF5|283457|15161E,F7768E,9ECE6A,E0AF68,7AA2F7,BB9AF7,7DCFFF,A9B1D6,414868,F7768E,9ECE6A,E0AF68,7AA2F7,BB9AF7,7DCFFF,C0CAF5",
            Read(KittyTokyoNight, "tokyonight_night"));

    [Fact]
    public void Kitty_SettingsWithoutAName_TakeTheFilesName()
    {
        const string text = """
            # My own colors, between everything else in kitty.conf.
            font_family      JetBrains Mono
            font_size 12.0
            map ctrl+shift+equal change_font_size all +2.0
            env TERM_PROGRAM=kitty

            background            #1a1b26
            foreground            #c0caf5
            cursor                #ff9e64
            selection_background  #33467c
            """;

        Assert.Equal($"kitty|C0CAF5|1A1B26|FF9E64|33467C|{Palette()}", Read(text, "kitty"));
    }

    [Fact]
    public void Kitty_TakesTabsBetweenKeyAndColor_AndNoneAsNoColor()
    {
        const string text =
            "foreground\t#c0caf5\n" +
            "background \t #1a1b26\n" +
            "cursor none\n" +
            "selection_background none\n" +
            "   color1   #f7768e\n" +
            "color9\t#ff899d\n" +
            "color16 #ff9e64\n" +
            "color255 #ffffff\n" +
            "color #111111\n" +
            "colorful #222222\n" +
            "color-1 #333333\n" +
            "color1x #444444\n";

        Assert.Equal($"kitty|C0CAF5|1A1B26|C0CAF5|4C5064|{Palette((1, 0xF7768E), (9, 0xFF899D))}", Read(text, "kitty"));
    }

    [Theory]
    [InlineData("## name: Tokyo Night", "Tokyo Night")]
    [InlineData("## NAME:   Tokyo Night   ", "Tokyo Night")]
    [InlineData("## name: Tokyo|Night", "Tokyo Night")]
    [InlineData("## name:", "from-the-file")]
    [InlineData("## name: |", "from-the-file")]
    [InlineData("# name: Tokyo Night", "from-the-file")]
    [InlineData("## author: Somebody", "from-the-file")]
    [InlineData("name Tokyo Night", "from-the-file")]
    public void Kitty_TheNameInItsComment_IsTheThemes(string line, string expected) =>
        Assert.Equal(expected, One($"{line}\nbackground #000000\nforeground #ffffff\n", "from-the-file").Name);

    [Fact]
    public void Iterm_Scheme_GivesEveryColor() =>
        Assert.Equal(
            "Dracula|F8F8F2|282A36|BBBBBB|44475A|21222C,FF5555,50FA7B,F1FA8C,BD93F9,FF79C6,8BE9FD,F8F8F2,6272A4,FF6E6E,69FF94,FFFFA5,D6ACFF,FF92DF,A4FFFF,FFFFFF",
            Read(ItermDracula, "Dracula"));

    [Fact]
    public void Iterm_WrittenOnOneLine_WithWholeNumbersAndNumbersOutOfRange()
    {
        string text = Plist(
            "<key>Background Color</key>" + Parts("<real>0.11</real>", "<real>0.11</real>", "<real>0.18</real>") +
            "<key>Foreground Color</key>" + Parts("<integer>1</integer>", "<integer>0</integer>", "<real>1.5</real>") +
            "<key>Cursor Color</key>" + Parts("<real>-0.25</real>", "<real>5e-1</real>", "<real> 0.2 </real>"));

        Assert.Equal($"Sample|FF00FF|1C1C2E|008033|60146D|{Palette()}", Read(text));
    }

    [Fact]
    public void Iterm_AColorWithAPartMissingOrNotANumber_IsNotGiven()
    {
        // A comma for the decimal point is how many countries write a number, and not how the file does.
        string text = Plist(
            WhiteOnBlack +
            "<key>Cursor Color</key><dict><key>Red Component</key><real>1</real><key>Green Component</key><real>0</real></dict>" +
            "<key>Selection Color</key>" + Parts("<real>NaN</real>", "<real>0</real>", "<real>0</real>") +
            "<key>Ansi 1 Color</key>" + Parts("<string>1</string>", "<real>0</real>", "<real>0</real>") +
            "<key>Ansi 2 Color</key><string>#00ff00</string>" +
            "<key>Ansi 3 Color</key><dict/>" +
            "<key>Ansi 4 Color</key>" + Parts("<real>one</real>", "<real>0</real>", "<real>0</real>") +
            "<key>Ansi 5 Color</key>" + Parts("<real>0,5</real>", "<real>0</real>", "<real>0</real>") +
            "<key>Ansi 6 Color</key>" + Parts("<real/>", "<real>0</real>", "<real>0</real>") +
            "<key>Ansi 7 Color</key><array>" + Black + "</array>");

        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(text));
    }

    [Theory]
    [InlineData("Ansi Color")]
    [InlineData("Ansi  Color")]
    [InlineData("Ansi   Color")]
    [InlineData("Ansi 16 Color")]
    [InlineData("Ansi -1 Color")]
    [InlineData("Ansi 1.0 Color")]
    [InlineData("Ansi 1 Color (Dark)")]
    [InlineData("ansi 1 color")]
    [InlineData("Ansi 1")]
    [InlineData("1 Color")]
    [InlineData("Cursor Text Color")]
    [InlineData("Selected Text Color")]
    [InlineData("Background Color (Light)")]
    [InlineData("")]
    public void Iterm_KeysThatAreNoColorOfATheme_ChangeNothing(string key) =>
        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(Plist($"{WhiteOnBlack}<key>{key}</key>" + Parts("<real>1</real>", "<real>0</real>", "<real>0</real>"))));

    [Fact]
    public void Iterm_ColorsThatAreNotInTheTopDictionary_AreNotAScheme()
    {
        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(Plist(WhiteOnBlack)));

        Assert.Empty(TerminalThemeFile.Read($"<dict>{WhiteOnBlack}</dict>", "x"));
        Assert.Empty(TerminalThemeFile.Read($"<plist version=\"1.0\"><array><dict>{WhiteOnBlack}</dict></array></plist>", "x"));
        Assert.Empty(TerminalThemeFile.Read(Plist($"<key>Profile</key><dict>{WhiteOnBlack}</dict>"), "x"));
    }

    [Theory]
    [InlineData("<html><body><p>background</p></body></html>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><rect fill=\"#000000\"/></svg>")]
    [InlineData("<plist version=\"1.0\"><array><string>Background Color</string></array></plist>")]
    [InlineData("<plist version=\"1.0\"><string>Background Color</string></plist>")]
    [InlineData("<plist version=\"1.0\"><dict/></plist>")]
    [InlineData("<plist version=\"1.0\"/>")]
    public void Iterm_OtherXml_IsNotAScheme(string text) =>
        Assert.Empty(TerminalThemeFile.Read(text, "x"));

    [Fact]
    public void Iterm_ADocumentTypeWithDeclarationsOfItsOwn_IsPassedOver()
    {
        string text =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist [\n" +
            "  <!ENTITY one \"1\">\n" +
            "  <!ENTITY secret SYSTEM \"file:///nowhere/secret.txt\">\n" +
            "  <!ENTITY % more SYSTEM \"http://localhost:9/more.dtd\">\n" +
            "  %more;\n" +
            "]>\n" +
            $"<plist version=\"1.0\"><dict>{WhiteOnBlack}</dict></plist>";

        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(text));

        // With the declarations passed over, what they declare is a name that means nothing. So a color made of one
        // is not the number the file wants it to be, and a file named there is not read into the text.
        Assert.Empty(TerminalThemeFile.Read(text.Replace("<real>1</real>", "<real>&one;</real>"), "x"));
        Assert.Empty(TerminalThemeFile.Read(text.Replace("</dict></plist>", "<key>Note</key><string>&secret;</string></dict></plist>"), "x"));
    }

    [Fact]
    public void Iterm_EntitiesThatUnfoldIntoGigabytes_AreNeverUnfolded()
    {
        // Ten times ten, nine times over: unfolded, the one key would be three billion characters.
        var declarations = new StringBuilder("<!ENTITY lol0 \"lol\">");
        for (int i = 1; i < 10; i++) declarations.Append($"<!ENTITY lol{i} \"{string.Concat(Enumerable.Repeat($"&lol{i - 1};", 10))}\">");
        string text = $"<?xml version=\"1.0\"?>\n<!DOCTYPE plist [{declarations}]>\n<plist version=\"1.0\"><dict>{WhiteOnBlack}<key>&lol9;</key>{Black}</dict></plist>";

        Fuzz.Within(() =>
        {
            long allocated = Fuzz.Allocated(() => Assert.Empty(TerminalThemeFile.Read(text, "bomb")));
            Assert.True(allocated < 1024 * 1024, $"{allocated} bytes for a file of {text.Length} characters");
        });
    }

    [Fact]
    public void Iterm_NestedFarTooDeeply_IsGivenUpOn_WithoutKeepingEveryLevel()
    {
        string text = "<plist version=\"1.0\"><dict><key>Background Color</key>" + string.Concat(Enumerable.Repeat("<dict>", 170_000));

        Fuzz.Within(() =>
        {
            long allocated = Fuzz.Allocated(() => Assert.Empty(TerminalThemeFile.Read(text, "deep")));
            Assert.True(allocated < 1024 * 1024, $"{allocated} bytes for a file of {text.Length} characters");
        });
    }

    [Fact]
    public void Iterm_AnotherSettingNestedAFewLevels_IsNotInTheWay_ButHundredsOfLevelsAre()
    {
        static string Nested(int depth) =>
            Plist("<key>Tags</key>" + string.Concat(Enumerable.Repeat("<array>", depth)) + string.Concat(Enumerable.Repeat("</array>", depth)) + WhiteOnBlack);

        Assert.Single(TerminalThemeFile.Read(Nested(10), "x"));
        Assert.Empty(TerminalThemeFile.Read(Nested(500), "x"));
    }

    [Fact]
    public void WindowsTerminal_WrittenHere_IsReadBackAsItWas()
    {
        TerminalTheme[] themes = [.. TerminalTheme.All, One(KittyTokyoNight) with { Name = "\"Schön\" \\ {夜} 🌙" }];
        Assert.Equal(themes.Select(Line), TerminalThemeFile.Read(TerminalThemeFile.Write(themes), "Sample").Select(Line));
        Assert.Empty(TerminalThemeFile.Read(TerminalThemeFile.Write([]), "Sample"));
    }

    [Fact]
    public void WindowsTerminal_Scheme_GivesEveryColor_UnderItsOwnName() =>
        Assert.Equal(
            "Nord|D8DEE9|2E3440|81A1C1|434C5E|3B4252,BF616A,A3BE8C,EBCB8B,81A1C1,B48EAD,88C0D0,E5E9F0,4C566A,BF616A,A3BE8C,EBCB8B,81A1C1,B48EAD,8FBCBB,ECEFF4",
            Read(WindowsTerminalNord, "nord"));

    [Fact]
    public void WindowsTerminal_SettingsFile_GivesEachOfItsSchemes_AndNotItsProfiles() =>
        Assert.Equal(
            [
                "Campbell|CCCCCC|0C0C0C|FFFFFF|FFFFFF|0C0C0C,C50F1F,13A10E,C19C00,0037DA,881798,3A96DD,CCCCCC,767676,E74856,16C60C,F9F1A5,3B78FF,B4009E,61D6D6,F2F2F2",
                "One Half Dark|DCDFE4|282C34|FFFFFF|FFFFFF|282C34,E06C75,98C379,E5C07B,61AFEF,C678DD,56B6C2,DCDFE4,5A6374,E06C75,98C379,E5C07B,61AFEF,C678DD,56B6C2,DCDFE4",
            ],
            TerminalThemeFile.Read(WindowsTerminalSettings, "settings").Select(Line));

    [Fact]
    public void WindowsTerminal_WhatIsInTheListButIsNoScheme_IsLeftOut()
    {
        const string text = """
            {
                "schemes": [
                    null, 7, "Campbell", [], {},
                    { "name": "No foreground", "background": "#000000" },
                    { "name": "Colors that are not text", "background": 0, "foreground": 16777215 },
                    { "name": "Kept", "background": "#000", "foreground": "#FFF", "red": 255, "green": null, "blue": "navy", "cursorColor": ["#ff0000"] }
                ]
            }
            """;

        Assert.Equal($"Kept|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(text));
    }

    [Theory]
    [InlineData("\"name\": \"  One Half Dark  \",", "One Half Dark")]
    [InlineData("\"name\": \"Solarized | Dark\",", "Solarized   Dark")]
    [InlineData("\"name\": \"Two\\nLines\",", "Two Lines")]
    [InlineData("\"name\": \"\",", "from-the-file")]
    [InlineData("\"name\": \"  \",", "from-the-file")]
    [InlineData("\"name\": \"|\",", "from-the-file")]
    [InlineData("\"name\": 7,", "from-the-file")]
    [InlineData("\"name\": null,", "from-the-file")]
    [InlineData("", "from-the-file")]
    public void WindowsTerminal_ANameThatIsNoName_GivesWayToTheFiles(string property, string expected) =>
        Assert.Equal(expected, One($"{{ {property} \"background\": \"#000000\", \"foreground\": \"#ffffff\" }}", "from-the-file").Name);

    [Fact]
    public void WindowsTerminal_HalfACharacter_WhereverItIs_GivesNoThemesAndNoError()
    {
        // The first is not text that JSON can be read from. The others are JSON, and what is wrong with them shows
        // only when the name is read, or when a key is compared with the one that is looked for.
        string[] texts =
        [
            "{ \"name\": \"\uD83C\", \"background\": \"#000000\", \"foreground\": \"#ffffff\" }",
            "{ \"name\": \"\\uD83C\", \"background\": \"#000000\", \"foreground\": \"#ffffff\" }",
            "{ \"foreground\": \"#ffffff\", \"background\": \"#000000\", \"backgroun\\uD83C\": \"#000000\" }",
            "{ \"schemes\": [ { \"background\": \"#000000\", \"foregroun\\uDC00\": \"#ffffff\" } ] }",
        ];

        Assert.All(texts, text => Assert.Empty(TerminalThemeFile.Read(text, "x")));
    }

    [Fact]
    public void Alacritty_Theme_GivesEveryColor() =>
        Assert.Equal(
            "rose-pine|E0DEF4|191724|524F67|403D52|26233A,EB6F92,31748F,F6C177,9CCFD8,C4A7E7,EBBCBA,E0DEF4,6E6A86,EB6F92,31748F,F6C177,9CCFD8,C4A7E7,EBBCBA,E0DEF4",
            Read(AlacrittyRosePine, "rose-pine"));

    [Fact]
    public void Alacritty_TakesColorsWrittenWith0x_AndACursorThatFollowsTheText()
    {
        const string text = """
            # Colors (Gruvbox dark), carried over from the YAML file of an older Alacritty.
            [colors.primary]
            background = '0x282828'
            foreground = '0xebdbb2'   # fg1

            [colors.cursor]
            text = 'CellBackground'
            cursor = 'CellForeground'

            [colors.selection]
            text = 'CellBackground'
            background = 'CellForeground'

            [colors.normal]
            black   = '0x282828'
            red     = '0xcc241d'
            green   = '0x98971a'
            yellow  = '0xd79921'
            blue    = '0x458588'
            magenta = '0xb16286'
            cyan    = '0x689d6a'
            white   = '0xa89984'

            [colors.bright]
            black   = '0x928374'
            red     = '0xfb4934'
            green   = '0xb8bb26'
            yellow  = '0xfabd2f'
            blue    = '0x83a598'
            magenta = '0xd3869b'
            cyan    = '0x8ec07c'
            white   = '0xebdbb2'
            """;

        Assert.Equal(
            "gruvbox_dark|EBDBB2|282828|EBDBB2|635E51|282828,CC241D,98971A,D79921,458588,B16286,689D6A,A89984,928374,FB4934,B8BB26,FABD2F,83A598,D3869B,8EC07C,EBDBB2",
            Read(text, "gruvbox_dark"));
    }

    [Fact]
    public void Alacritty_KeysMayCarryTheirHeading()
    {
        const string text = """
            colors.cursor.cursor = "#00ff00"

            [colors]
            primary.background = "#000000"
            primary.foreground = "#ffffff"
            normal.red = "#ff0000"
            bright.white = "#eeeeee"
            """;

        Assert.Equal($"Sample|FFFFFF|000000|00FF00|4D4D4D|{Palette((1, 0xFF0000), (15, 0xEEEEEE))}", Read(text));
    }

    [Fact]
    public void Alacritty_AHeadingItCannotRead_StillEndsTheTableBeforeIt()
    {
        const string text = """
            [colors.primary]
            background = "#000000"
            foreground = "#ffffff"

            [colors.primary
            background = "#111111"

            [[colors.primary]]
            foreground = "#222222"

            [window]
            colors.primary.background = "#333333"
            """;

        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}", Read(text));
    }

    [Theory]
    [InlineData("#1e1e2e", 0x1E1E2Eu)]
    [InlineData("#1E1E2E", 0x1E1E2Eu)]
    [InlineData("1e1e2e", 0x1E1E2Eu)]
    [InlineData("1E1e2E", 0x1E1E2Eu)]
    [InlineData("0x1e1e2e", 0x1E1E2Eu)]
    [InlineData("0X1E1E2E", 0x1E1E2Eu)]
    [InlineData("#abc", 0xAABBCCu)]
    [InlineData("#F0A", 0xFF00AAu)]
    [InlineData("#000", 0x000000u)]
    [InlineData("#000000", 0x000000u)]
    [InlineData("ffffff", 0xFFFFFFu)]
    public void Colors_AreReadInEveryWayTheyAreWritten(string written, uint expected) =>
        Assert.All(Written, file => Assert.Equal(expected, One(file.Replace("FILL", written)).Background));

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("0x")]
    [InlineData("#12")]
    [InlineData("#1234")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#1e1e2e80")]
    [InlineData("abc")]
    [InlineData("0xabc")]
    [InlineData("#0x1e1e2e")]
    [InlineData("0x#1e1e2e")]
    [InlineData("##1e1e2e")]
    [InlineData("#gggggg")]
    [InlineData("#1e1e2g")]
    [InlineData("1e 1e2e")]
    [InlineData("# 1e1e2e")]
    [InlineData("+1e1e2e")]
    [InlineData("-1e1e2")]
    [InlineData("\uFF11\uFF12\uFF13\uFF14\uFF15\uFF16")]
    [InlineData("red")]
    [InlineData("none")]
    [InlineData("rgb(30, 30, 46)")]
    [InlineData("rgb:1e/1e/2e")]
    [InlineData("CellForeground")]
    public void Colors_WrittenAnyOtherWay_AreNotColors(string written) =>
        Assert.All(Written, file => Assert.Empty(TerminalThemeFile.Read(file.Replace("FILL", written), "x")));

    [Fact]
    public void Colors_WithSomethingBehindTheDigitsThatDoesNotShow_AreNotColors()
    {
        // The framework reads "12345" followed by a character of nothing as the number 12345.
        Assert.All(Written, file => Assert.Empty(TerminalThemeFile.Read(file.Replace("FILL", "12345\0"), "x")));
        Assert.All(Written, file => Assert.Empty(TerminalThemeFile.Read(file.Replace("FILL", "#12345\0"), "x")));
    }

    [Fact]
    public void TheNumberOfAColor_WithSomethingBehindItThatDoesNotShow_IsNotThatNumber()
    {
        // The same goes for which of the sixteen a line is about: "1" followed by a character of nothing is not 1.
        string unchanged = $"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette()}";

        Assert.Equal(unchanged, Read("background = #000000\nforeground = #ffffff\npalette = 1\0=#ff0000\n"));
        Assert.Equal(unchanged, Read("background #000000\nforeground #ffffff\ncolor1\0 #ff0000\n"));

        // Noughts before the number are still that number.
        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette((1, 0xFF0000))}", Read("background #000000\nforeground #ffffff\ncolor01 #ff0000\n"));
        Assert.Equal($"Sample|FFFFFF|000000|FFFFFF|4D4D4D|{Palette((15, 0xFF0000))}", Read("background = #000000\nforeground = #ffffff\npalette = 0015=#ff0000\n"));
    }

    [Theory]
    [InlineData("background = #000000\npalette = 1=#ff0000\n")]
    [InlineData("foreground = #ffffff\ncursor-color = #ffffff\n")]
    [InlineData("background #000000\ncolor1 #ff0000\n")]
    [InlineData("foreground #ffffff\ncursor #ffffff\n")]
    [InlineData("{ \"name\": \"Half\", \"background\": \"#000000\", \"red\": \"#ff0000\" }")]
    [InlineData("{ \"name\": \"Half\", \"foreground\": \"#ffffff\" }")]
    [InlineData("[colors.primary]\nbackground = '#000000'\n[colors.normal]\nred = '#ff0000'\n")]
    [InlineData("[colors.primary]\nforeground = '#ffffff'\n")]
    [InlineData("[colors.normal]\nblack = '#000000'\nwhite = '#ffffff'\n")]
    public void WithoutBothABackgroundAndAForeground_ThereIsNoTheme(string text) =>
        Assert.Empty(TerminalThemeFile.Read(text, "x"));

    [Fact]
    public void WithoutBothABackgroundAndAForeground_ThereIsNoTheme_InAPropertyListEither()
    {
        Assert.Empty(TerminalThemeFile.Read(Plist("<key>Background Color</key>" + Black + "<key>Ansi 1 Color</key>" + White), "x"));
        Assert.Empty(TerminalThemeFile.Read(Plist("<key>Foreground Color</key>" + White + "<key>Cursor Color</key>" + White), "x"));
    }

    [Fact]
    public void WithoutACursorColor_ItIsTheForeground()
    {
        Assert.All(Written, file => Assert.Equal(0xFFFFFFu, One(file.Replace("FILL", "#102030")).Cursor));
        Assert.Equal(0xFFFFFFu, One(Plist(WhiteOnBlack)).Cursor);
    }

    [Theory]
    [InlineData("000000", "ffffff", "4D4D4D")]
    [InlineData("ffffff", "000000", "B3B3B3")]
    [InlineData("1a1b26", "c0caf5", "4C5064")]
    [InlineData("282828", "ebdbb2", "635E51")]
    [InlineData("123456", "123456", "123456")]
    public void WithoutASelectionColor_ItIsTheBackgroundThreeTenthsOfTheWayToTheForeground(string background, string foreground, string expected) =>
        Assert.Equal(expected, One($"background #{background}\nforeground #{foreground}\n").SelectionBackground.ToString("X6"));

    [Fact]
    public void ColorsAFileLeavesOut_AreEliosOwn_InAListOfTheThemesOwn()
    {
        foreach (string file in (string[])[.. Written.Select(w => w.Replace("FILL", "#000000")), Plist(WhiteOnBlack)])
        {
            TerminalTheme theme = One(file);

            // Its own list: a theme that shared Elio's could change the colors of every other one.
            Assert.Equal(TerminalTheme.Default.Ansi, theme.Ansi);
            Assert.NotSame(TerminalTheme.Default.Ansi, theme.Ansi);
        }
    }

    [Theory]
    [InlineData("  Night Owl  ", "Night Owl")]
    [InlineData("a|b", "a b")]
    [InlineData("|Dark|", "Dark")]
    [InlineData("one\r\ntwo\nthree", "one  two three")]
    [InlineData("tab\there", "tab here")]
    [InlineData("", "Imported")]
    [InlineData("   ", "Imported")]
    [InlineData("|", "Imported")]
    [InlineData("\r\n", "Imported")]
    public void TheFilesName_IsTrimmed_AndCleanedOfWhatEliosListCannotHold(string name, string expected) =>
        Assert.Equal(expected, One("background #000000\nforeground #ffffff\n", name).Name);

    [Fact]
    public void TheFilesName_MayBeMissing_OrHoldLineBreaksOfOtherKinds()
    {
        const string text = "background #000000\nforeground #ffffff\n";

        Assert.Equal("Imported", One(text, null!).Name);
        Assert.Equal("line separator s", One(text, "line\u2028separator\u2029s").Name);
        Assert.Equal("next line", One(text, "next\u0085line\0").Name);
        Assert.Equal("Imported", One("{ \"name\": \" \", \"background\": \"#000000\", \"foreground\": \"#ffffff\" }", "\n").Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\r\n\r\n")]
    [InlineData("hello")]
    [InlineData("Lorem ipsum dolor sit amet, consectetur adipiscing elit.")]
    [InlineData("#")]
    [InlineData("# only a comment")]
    [InlineData("=")]
    [InlineData("= #000000")]
    [InlineData("background")]
    [InlineData("background =")]
    [InlineData("background = = =")]
    [InlineData("palette = 0=")]
    [InlineData("[")]
    [InlineData("]")]
    [InlineData("[]")]
    [InlineData("[colors.primary]")]
    [InlineData("[colors.primary]\nbackground")]
    [InlineData("{")]
    [InlineData("}")]
    [InlineData("{}")]
    [InlineData("{ \"schemes\": [] }")]
    [InlineData("{ \"schemes\": {} }")]
    [InlineData("{ \"background\": \"#000000\", \"foreground\": \"#ffffff\"")]
    [InlineData("{ 'background': '#000000', 'foreground': '#ffffff' }")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"background\"")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/* never closed")]
    [InlineData("<")]
    [InlineData("<<<<")]
    [InlineData("<plist")]
    [InlineData("<plist>")]
    [InlineData("<plist><dict>")]
    [InlineData("<plist><dict></plist>")]
    [InlineData("<?xml version=\"1.0\"?>")]
    [InlineData("<!DOCTYPE plist>")]
    public void WhatIsNotAColorScheme_GivesNoThemes(string text) =>
        Assert.Empty(TerminalThemeFile.Read(text, "x"));

    [Fact]
    public void WhatIsNotEvenText_GivesNoThemes()
    {
        string[] texts =
        [
            "\uFEFF", "\0", "\0\0\0\0", "PK\u0003\u0004\u0014\0\0\0", "bplist00\u00d1\u0001\u0002", "\uD800", "\uDC00\uD800", "{\uD800}", "<\uD800>",
            "<plist><dict><key>\uD800</key></dict></plist>", "background #000000\0\nforeground #ffffff\0\n",
        ];

        Assert.All(texts, text => Assert.Empty(TerminalThemeFile.Read(text, "x")));
        Assert.Empty(TerminalThemeFile.Read(null!, "x"));
    }

    [Fact]
    public void AMarkOrSpaceBeforeTheFirstLine_IsNotInTheWay() =>
        Assert.All(Samples, sample =>
        {
            Assert.NotEmpty(TerminalThemeFile.Read("\uFEFF" + sample, "x"));
            Assert.NotEmpty(TerminalThemeFile.Read("\r\n  \t" + sample, "x"));
            Assert.NotEmpty(TerminalThemeFile.Read("\uFEFF\n" + sample, "x"));
        });

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void LineEndingsOfAnySystem_ReadTheSame(string ending) =>
        Assert.All(Samples, sample =>
        {
            IReadOnlyList<TerminalTheme> expected = TerminalThemeFile.Read(sample.ReplaceLineEndings("\n"), "x");

            Assert.NotEmpty(expected);
            Assert.Equal(expected.Select(Line), TerminalThemeFile.Read(sample.ReplaceLineEndings(ending), "x").Select(Line));
        });

    [Fact]
    public void AFileOverAMebibyte_IsNotRead()
    {
        string longest = KittyTokyoNight + new string('\n', (1024 * 1024) - KittyTokyoNight.Length);

        Assert.Single(TerminalThemeFile.Read(longest, "x"));
        Assert.Empty(TerminalThemeFile.Read(longest + "\n", "x"));
    }

    [Theory]
    [InlineData("", "\n", "")]
    [InlineData("", " ", "")]
    [InlineData("", "#", "")]
    [InlineData("", "=", "")]
    [InlineData("", "[", "")]
    [InlineData("", "]", "")]
    [InlineData("", "[colors.primary]\n", "")]
    [InlineData("", "[colors.primary]\nbackground = '#000000'\nforeground = '#ffffff'\n", "")]
    [InlineData("", "a = 'b'\n", "")]
    [InlineData("", "a = '", "")]
    [InlineData("", "palette = 0=#000000\n", "")]
    [InlineData("", "background = #000000\nforeground = #ffffff\n", "")]
    [InlineData("", "color0 #000000\n", "")]
    [InlineData("", "## name: x\n", "")]
    [InlineData("background #000000\nforeground #ffffff\n## name: ", "x|", "")]
    [InlineData("", "{", "")]
    [InlineData("{\"schemes\":", "[", "")]
    [InlineData("", "// a comment\n", "{}")]
    [InlineData("{", "\"background\":\"#000000\",", "\"foreground\":\"#ffffff\"}")]
    [InlineData("{\"schemes\":[", "{\"background\":\"#000\",\"foreground\":\"#fff\"},", "]}")]
    [InlineData("{\"name\":\"", "\\uD83C", "\",\"background\":\"#000\",\"foreground\":\"#fff\"}")]
    [InlineData("", "<a>", "")]
    [InlineData("<plist><dict>", "<a>", "")]
    [InlineData("<plist><dict>", "<dict/>", "</dict></plist>")]
    [InlineData("<plist><dict>", "<key>k</key>", "</dict></plist>")]
    [InlineData("<plist><dict><key>", "a<!-- -->", "</key></dict></plist>")]
    [InlineData("<plist><dict><key>", "<![CDATA[a]]>", "</key></dict></plist>")]
    [InlineData("<plist><dict><key>", "&amp;", "</key></dict></plist>")]
    [InlineData("<plist><dict><key>", "&a;", "</key></dict></plist>")]
    [InlineData("<plist><dict>", "<key>Ansi 1 Color</key><dict><key>Red Component</key><real>1</real></dict>", "</dict></plist>")]
    [InlineData("<!DOCTYPE plist [", "<!ENTITY a \"b\">", "]><plist/>")]
    public void AFileAsLongAsOneMayBe_IsReadInGoodTime_WhateverItIsFullOf(string start, string unit, string end)
    {
        string text = start + string.Concat(Enumerable.Repeat(unit, ((1024 * 1024) - start.Length - end.Length) / unit.Length)) + end;

        Fuzz.Within(() => TerminalThemeFile.Read(text, "long"));
    }

    [Fact]
    public void DamagedFiles_NeverBreakIt_AndWhatComesOutIsStillATheme()
    {
        byte[][] valid = [.. Samples.Select(Encoding.UTF8.GetBytes)];
        byte[] alphabet = "<>/=\"'#{}[]:,.&;!?-_ \n\t\\0123456789abcdefxkeydictrealplistcolorpalettebackgroundforegroundschemesname|"u8.ToArray();
        var random = new Random(20261223);
        int stillThemes = 0, refused = 0;

        Fuzz.Within(() =>
        {
            for (int round = 0; round < 12_000; round++)
            {
                byte[] bytes = round % 6 == 0 ? Fuzz.Garbage(random, 300, alphabet) : Fuzz.Mutate(random, valid[random.Next(valid.Length)]);
                char[] text = Encoding.UTF8.GetChars(bytes);

                // Now and then a character of any kind, half of a pair among them: UTF-8 cannot say those, and a file
                // in another encoding can.
                if (text.Length > 0 && random.Next(4) == 0) text[random.Next(text.Length)] = (char)random.Next(char.MaxValue + 1);

                IReadOnlyList<TerminalTheme> themes = TerminalThemeFile.Read(new string(text), "fuzz");
                Assert.All(themes, AssertWellFormed);
                if (themes.Count > 0) stillThemes++;
                else refused++;
            }
        });

        // The damage is of both kinds: the kind a file survives, and the kind that leaves no color scheme.
        Assert.True(stillThemes > 1000 && refused > 1000, $"{stillThemes} files still gave a theme and {refused} gave none");
    }

    private const string GhosttyCatppuccinMocha = """
        palette = 0=#45475a
        palette = 1=#f38ba8
        palette = 2=#a6e3a1
        palette = 3=#f9e2af
        palette = 4=#89b4fa
        palette = 5=#f5c2e7
        palette = 6=#94e2d5
        palette = 7=#a6adc8
        palette = 8=#585b70
        palette = 9=#f37799
        palette = 10=#89d88b
        palette = 11=#ebd391
        palette = 12=#74a8fc
        palette = 13=#f2aede
        palette = 14=#6bd7ca
        palette = 15=#bac2de
        background = #1e1e2e
        foreground = #cdd6f4
        cursor-color = #f5e0dc
        cursor-text = #11111b
        selection-background = #585b70
        selection-foreground = #cdd6f4
        """;

    private const string KittyTokyoNight = """
        # vim:ft=kitty

        ## name: Tokyo Night
        ## license: MIT
        ## blurb: The night variant of the Tokyo Night colors.

        background #1a1b26
        foreground #c0caf5
        selection_background #283457
        selection_foreground #c0caf5
        url_color #73daca
        cursor #c0caf5
        cursor_text_color #1a1b26

        # Tabs
        active_tab_background #7aa2f7
        active_tab_foreground #16161e
        inactive_tab_background #292e42
        inactive_tab_foreground #545c7e
        #tab_bar_background #15161e

        # Windows
        active_border_color #7aa2f7
        inactive_border_color #292e42

        # normal
        color0 #15161e
        color1 #f7768e
        color2 #9ece6a
        color3 #e0af68
        color4 #7aa2f7
        color5 #bb9af7
        color6 #7dcfff
        color7 #a9b1d6

        # bright
        color8 #414868
        color9 #f7768e
        color10 #9ece6a
        color11 #e0af68
        color12 #7aa2f7
        color13 #bb9af7
        color14 #7dcfff
        color15 #c0caf5

        # extended colors
        color16 #ff9e64
        color17 #db4b4b
        """;

    private const string WindowsTerminalNord = """
        {
            "name": "Nord",
            "background": "#2E3440",
            "foreground": "#D8DEE9",
            "cursorColor": "#81A1C1",
            "selectionBackground": "#434C5E",
            "black": "#3B4252",
            "red": "#BF616A",
            "green": "#A3BE8C",
            "yellow": "#EBCB8B",
            "blue": "#81A1C1",
            "purple": "#B48EAD",
            "cyan": "#88C0D0",
            "white": "#E5E9F0",
            "brightBlack": "#4C566A",
            "brightRed": "#BF616A",
            "brightGreen": "#A3BE8C",
            "brightYellow": "#EBCB8B",
            "brightBlue": "#81A1C1",
            "brightPurple": "#B48EAD",
            "brightCyan": "#8FBCBB",
            "brightWhite": "#ECEFF4"
        }
        """;

    // A settings file of the kind that is edited by hand: comments, commas after the last items, and a profile with
    // a name, a background and a foreground of its own that is no scheme.
    private const string WindowsTerminalSettings = """
        // Windows Terminal settings.
        {
            "$schema": "https://aka.ms/terminal-profiles-schema",
            "defaultProfile": "{61c54bbd-c2c6-5271-96e7-009a87ff44bf}",
            "copyOnSelect": false,

            /* What every profile starts from, and the profiles themselves. */
            "profiles":
            {
                "defaults": { "colorScheme": "One Half Dark", },
                "list":
                [
                    {
                        "guid": "{61c54bbd-c2c6-5271-96e7-009a87ff44bf}",
                        "name": "Windows PowerShell",
                        "commandline": "powershell.exe",
                        "background": "#012456",
                        "foreground": "#EEEDF0",
                        "hidden": false,
                    },
                ]
            },

            // Schemes added by hand.
            "schemes":
            [
                {
                    "background": "#0C0C0C",
                    "black": "#0C0C0C",
                    "blue": "#0037DA",
                    "brightBlack": "#767676",
                    "brightBlue": "#3B78FF",
                    "brightCyan": "#61D6D6",
                    "brightGreen": "#16C60C",
                    "brightPurple": "#B4009E",
                    "brightRed": "#E74856",
                    "brightWhite": "#F2F2F2",
                    "brightYellow": "#F9F1A5",
                    "cursorColor": "#FFFFFF",
                    "cyan": "#3A96DD",
                    "foreground": "#CCCCCC",
                    "green": "#13A10E",
                    "name": "Campbell",
                    "purple": "#881798",
                    "red": "#C50F1F",
                    "selectionBackground": "#FFFFFF",
                    "white": "#CCCCCC",
                    "yellow": "#C19C00"
                },
                {
                    "background": "#282C34",
                    "black": "#282C34",
                    "blue": "#61AFEF",
                    "brightBlack": "#5A6374",
                    "brightBlue": "#61AFEF",
                    "brightCyan": "#56B6C2",
                    "brightGreen": "#98C379",
                    "brightPurple": "#C678DD",
                    "brightRed": "#E06C75",
                    "brightWhite": "#DCDFE4",
                    "brightYellow": "#E5C07B",
                    "cursorColor": "#FFFFFF",
                    "cyan": "#56B6C2",
                    "foreground": "#DCDFE4",
                    "green": "#98C379",
                    "name": "One Half Dark",
                    "purple": "#C678DD",
                    "red": "#E06C75",
                    "selectionBackground": "#FFFFFF",
                    "white": "#DCDFE4",
                    "yellow": "#E5C07B", // the last one, with a comma after it
                },
            ],
        }
        """;

    // Other tables of the file have a foreground and a background too, and one has the eight colors once more.
    private const string AlacrittyRosePine = """
        [colors.primary]
        foreground = "#e0def4"
        background = "#191724"
        dim_foreground = "#908caa"
        bright_foreground = "#e0def4"

        [colors.cursor]
        text = "#e0def4"
        cursor = "#524f67"

        [colors.vi_mode_cursor]
        text = "#e0def4"
        cursor = "#524f67"

        [colors.search.matches]
        foreground = "#908caa"
        background = "#26233a"

        [colors.search.focused_match]
        foreground = "#191724"
        background = "#ebbcba"

        [colors.hints.start]
        foreground = "#908caa"
        background = "#1f1d2e"

        [colors.hints.end]
        foreground = "#6e6a86"
        background = "#1f1d2e"

        [colors.line_indicator]
        foreground = "None"
        background = "None"

        [colors.footer_bar]
        foreground = "#e0def4"
        background = "#1f1d2e"

        [colors.selection]
        text = "#e0def4"
        background = "#403d52"

        [colors.normal]
        black = "#26233a"
        red = "#eb6f92"
        green = "#31748f"
        yellow = "#f6c177"
        blue = "#9ccfd8"
        magenta = "#c4a7e7"
        cyan = "#ebbcba"
        white = "#e0def4"

        [colors.bright]
        black = "#6e6a86"
        red = "#eb6f92"
        green = "#31748f"
        yellow = "#f6c177"
        blue = "#9ccfd8"
        magenta = "#c4a7e7"
        cyan = "#ebbcba"
        white = "#e0def4"

        [colors.dim]
        black = "#6e6a86"
        red = "#eb6f92"
        green = "#31748f"
        yellow = "#f6c177"
        blue = "#9ccfd8"
        magenta = "#c4a7e7"
        cyan = "#ebbcba"
        white = "#e0def4"
        """;

    // Every color of the file as iTerm2 saves it: keys in the order of the alphabet, so that "Ansi 10 Color" comes
    // before "Ansi 2 Color" and blue before red, and beside the three numbers a fourth and the name of a color space.
    private const string ItermDracula = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Ansi 0 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.17254901960784313</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.13333333333333333</real>
                <key>Red Component</key>
                <real>0.12941176470588237</real>
            </dict>
            <key>Ansi 1 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.3333333333333333</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.3333333333333333</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Ansi 10 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.5803921568627451</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>0.4117647058823529</real>
            </dict>
            <key>Ansi 11 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.6470588235294118</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Ansi 12 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.6745098039215687</real>
                <key>Red Component</key>
                <real>0.8392156862745098</real>
            </dict>
            <key>Ansi 13 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.8745098039215686</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.5725490196078431</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Ansi 14 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>0.6431372549019608</real>
            </dict>
            <key>Ansi 15 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Ansi 2 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.4823529411764706</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.9803921568627451</real>
                <key>Red Component</key>
                <real>0.3137254901960784</real>
            </dict>
            <key>Ansi 3 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.5490196078431373</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.9803921568627451</real>
                <key>Red Component</key>
                <real>0.9450980392156862</real>
            </dict>
            <key>Ansi 4 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.9764705882352941</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.5764705882352941</real>
                <key>Red Component</key>
                <real>0.7411764705882353</real>
            </dict>
            <key>Ansi 5 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.7764705882352941</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.4745098039215686</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Ansi 6 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.9921568627450981</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.9137254901960784</real>
                <key>Red Component</key>
                <real>0.5450980392156862</real>
            </dict>
            <key>Ansi 7 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.9490196078431372</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.9725490196078431</real>
                <key>Red Component</key>
                <real>0.9725490196078431</real>
            </dict>
            <key>Ansi 8 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.6431372549019608</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.4470588235294118</real>
                <key>Red Component</key>
                <real>0.3843137254901961</real>
            </dict>
            <key>Ansi 9 Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.43137254901960786</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.43137254901960786</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Background Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.21176470588235294</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.16470588235294117</real>
                <key>Red Component</key>
                <real>0.1568627450980392</real>
            </dict>
            <key>Bold Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Cursor Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.7333333333333333</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.7333333333333333</real>
                <key>Red Component</key>
                <real>0.7333333333333333</real>
            </dict>
            <key>Cursor Text Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Foreground Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.9490196078431372</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.9725490196078431</real>
                <key>Red Component</key>
                <real>0.9725490196078431</real>
            </dict>
            <key>Selected Text Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>1</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>1</real>
                <key>Red Component</key>
                <real>1</real>
            </dict>
            <key>Selection Color</key>
            <dict>
                <key>Alpha Component</key>
                <real>1</real>
                <key>Blue Component</key>
                <real>0.35294117647058826</real>
                <key>Color Space</key>
                <string>sRGB</string>
                <key>Green Component</key>
                <real>0.2784313725490196</real>
                <key>Red Component</key>
                <real>0.26666666666666666</real>
            </dict>
        </dict>
        </plist>
        """;
}
