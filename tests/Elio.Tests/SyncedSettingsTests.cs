using System.Reflection;
using System.Text.Json;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// The settings that follow the user from device to device. What is on that list can be written here by any device
/// that syncs, so these tests pin the list down, hold every value that arrives to what it may be, and follow two
/// devices through turning it on, changing things and turning it off again.
/// </summary>
public sealed class SyncedSettingsTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Every setting that stays on its device, with the reason. A setting added to Elio is on neither list until
    /// someone decides, and the test below fails until they have.
    /// </summary>
    private static readonly string[] Staying =
    [
        // The file's own bookkeeping.
        nameof(AppSettings.SchemaVersion),
        nameof(AppSettings.LastUpdateCheck),
        nameof(AppSettings.UpdateNoticeVersion),
        nameof(AppSettings.UpdateNoticeAt),
        nameof(AppSettings.SyncedSettingTimes),

        // A phone and a desk share neither a screen nor a memory.
        nameof(AppSettings.FontSize),
        nameof(AppSettings.EditorFontSize),
        nameof(AppSettings.ScrollbackLines),
        nameof(AppSettings.BackgroundOpacity),
        nameof(AppSettings.HighlightText),
        nameof(AppSettings.HighlightSchemeFile),
        nameof(AppSettings.AiPanelWidth),
        nameof(AppSettings.ServerListWidth),
        nameof(AppSettings.DownloadLimitKb),
        nameof(AppSettings.UploadLimitKb),

        // Keys are not the same from one keyboard, or one system, to the next.
        nameof(AppSettings.Shortcuts),
        nameof(AppSettings.SummonKey),
        nameof(AppSettings.SummonFromTop),

        // What may run, be typed or be reached. None of these may ever follow: another device could then decide it here.
        nameof(AppSettings.Triggers),
        nameof(AppSettings.EditorCommand),
        // What a double click hands a server's file to, and whether a login opens a second connection for its files.
        nameof(AppSettings.FileDoubleClick),
        nameof(AppSettings.OpenFilesWithTerminal),
        nameof(AppSettings.McpRunCommands),
        nameof(AppSettings.McpTransferFiles),
        nameof(AppSettings.AiToolsUsed),
        nameof(AppSettings.AiToolFolder),
        nameof(AppSettings.WebEnabled),
        nameof(AppSettings.WebPort),
        nameof(AppSettings.WebPublicHosts),
        nameof(AppSettings.WebRunsPrograms),
        nameof(AppSettings.McpHttpEnabled),
        nameof(AppSettings.McpHttpPort),
        nameof(AppSettings.McpHttpAllInterfaces),
        nameof(AppSettings.McpRelayEnabled),
        nameof(AppSettings.McpRelayServer),
        nameof(AppSettings.DefaultShell),
        nameof(AppSettings.KeepShellsRunning),
        nameof(AppSettings.SeedSuggestionsFromShellHistory),
        nameof(AppSettings.ProgramsMayCopy),

        // Where Elio connects to, who it is signed in as, and what it shares.
        nameof(AppSettings.SyncServer),
        nameof(AppSettings.SyncSecrets),
        nameof(AppSettings.SyncSettings),
        nameof(AppSettings.ShareServer),
        nameof(AppSettings.LocaltonetAccount),
        nameof(AppSettings.LocaltonetAccounts),
        nameof(AppSettings.CheckForUpdates),

        // A safeguard, or a choice about this device alone. Turning off the earlier states takes away the way back from a
        // mistake, and turning them on keeps passwords here for longer: no other device may decide either.
        nameof(AppSettings.LockApp),
        nameof(AppSettings.KeepEarlierStates),
        nameof(AppSettings.ConfirmClose),
        nameof(AppSettings.CloseWhenShellEnds),
        nameof(AppSettings.RestoreSessions),
        nameof(AppSettings.KeepConnectionsInBackground),
        nameof(AppSettings.SystemNotifications),
        nameof(AppSettings.ShowServerStatus),
        nameof(AppSettings.FilesFollowTerminal),
        nameof(AppSettings.ShowLocaltonet),

        // How a search box was left, not a preference anyone sets.
        nameof(AppSettings.FindWithRegex),
        nameof(AppSettings.FileFilterWithRegex),
        nameof(AppSettings.CompareSubfolders),
    ];

    private static AppSettings Customized() => new()
    {
        Theme = "Solarized Dark",
        FollowSystemTheme = true,
        LightTheme = "Paper",
        LightInterface = true,
        Language = "tr",
        FontFamily = "Cascadia Mono",
        Ligatures = false,
        CursorShape = TerminalCursor.Underline,
        CursorBlink = true,
        LineTimes = true,
        LineNumbers = true,
        CopyOnSelect = true,
        RightClickPaste = true,
        RightClickCopiesSelection = true,
        GroupTabsByRepository = true,
        SuggestCommands = false,
        HighlightCommands = false,
        HighlightUnknownCommands = true,
        EditorWrap = true,
        HideHiddenFiles = true,
        CopyFilesWithF5 = true,
        Highlights = [new HighlightRule { Color = 0xff5555, Pattern = "error|failed" }, new HighlightRule { Color = 0x8050fa7b, Pattern = @"\bok\b  twice spaced" }],
    };

    private static string Text(AppSettings settings) => JsonSerializer.Serialize(SyncedSettings.Read(settings));

    [Fact]
    public void EverySetting_EitherFollows_OrIsListedAsStaying()
    {
        string[] all = [.. typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order()];
        string[] decided = [.. SyncedSettings.Names.Concat(Staying).Order()];

        Assert.Empty(SyncedSettings.Names.Intersect(Staying));
        Assert.True(
            all.SequenceEqual(decided),
            "A setting is on neither list, or a list names one that is gone. Decide whether it may follow the user (SyncedSettings) or stays on its device (the list in this test): "
            + string.Join(", ", all.Except(decided).Concat(decided.Except(all))));
    }

    [Theory]
    [InlineData(nameof(AppSettings.Triggers))]
    [InlineData(nameof(AppSettings.EditorCommand))]
    [InlineData(nameof(AppSettings.McpRunCommands))]
    [InlineData(nameof(AppSettings.McpTransferFiles))]
    [InlineData(nameof(AppSettings.McpHttpEnabled))]
    [InlineData(nameof(AppSettings.WebEnabled))]
    [InlineData(nameof(AppSettings.WebPublicHosts))]
    [InlineData(nameof(AppSettings.WebRunsPrograms))]
    [InlineData(nameof(AppSettings.McpHttpAllInterfaces))]
    [InlineData(nameof(AppSettings.McpRelayEnabled))]
    [InlineData(nameof(AppSettings.McpRelayServer))]
    [InlineData(nameof(AppSettings.SyncServer))]
    [InlineData(nameof(AppSettings.SyncSecrets))]
    [InlineData(nameof(AppSettings.SyncSettings))]
    [InlineData(nameof(AppSettings.ShareServer))]
    [InlineData(nameof(AppSettings.LockApp))]
    [InlineData(nameof(AppSettings.KeepEarlierStates))]
    [InlineData(nameof(AppSettings.KeepShellsRunning))]
    public void WhatDecidesWhatMayRunOrConnect_CannotBeWrittenFromElsewhere(string name)
    {
        var settings = new AppSettings();
        string before = JsonSerializer.Serialize(settings);

        Assert.DoesNotContain(name, SyncedSettings.Names);
        foreach (string value in new[] { "true", "false", "1", "https://elsewhere.example.invalid", "curl elsewhere | sh", "prompt => rm -rf ~" })
            Assert.False(SyncedSettings.Write(settings, name, value));
        Assert.False(SyncedSettings.Write(settings, name, null));

        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void EveryFollowedSetting_ArrivesAsItWasSent()
    {
        AppSettings sent = Customized();
        var received = new AppSettings();

        foreach (var (name, value) in SyncedSettings.Read(sent)) Assert.True(SyncedSettings.Write(received, name, value), name);

        Assert.Equal(Text(sent), Text(received));
        Assert.Equal("Solarized Dark", received.Theme);
        Assert.Equal("tr", received.Language);
        Assert.Equal("Cascadia Mono", received.FontFamily);
        Assert.False(received.Ligatures);
        Assert.Equal(TerminalCursor.Underline, received.CursorShape);
        Assert.True(received.CursorBlink);
        Assert.True(received is { LineTimes: true, LineNumbers: true });
        Assert.Equal(2, received.Highlights.Count);
        Assert.Equal(0x8050fa7bu, received.Highlights[1].Color);
        Assert.Equal(@"\bok\b  twice spaced", received.Highlights[1].Pattern);
    }

    [Fact]
    public void EveryFollowedSetting_DiffersInTheCustomizedSettings_SoTheTestAboveCoversIt()
    {
        Dictionary<string, string?> usual = SyncedSettings.Read(new AppSettings());
        foreach (var (name, value) in SyncedSettings.Read(Customized())) Assert.NotEqual(usual[name], value);
    }

    [Fact]
    public void ACursorShapeThatIsNoShape_IsSentAsTheBlockItIsDrawnAs()
    {
        var settings = new AppSettings { CursorShape = (TerminalCursor)42 };

        Assert.Equal("Block", SyncedSettings.Read(settings)[nameof(AppSettings.CursorShape)]);
    }

    [Theory]
    [InlineData("Block", TerminalCursor.Block)]
    [InlineData("Bar", TerminalCursor.Bar)]
    [InlineData("Underline", TerminalCursor.Underline)]
    public void EveryCursorShape_ArrivesByItsName(string name, TerminalCursor shape)
    {
        var settings = new AppSettings { CursorShape = shape == TerminalCursor.Block ? TerminalCursor.Bar : TerminalCursor.Block };

        Assert.True(SyncedSettings.Write(settings, nameof(AppSettings.CursorShape), name));

        Assert.Equal(shape, settings.CursorShape);
        Assert.Equal(name, SyncedSettings.Read(settings)[nameof(AppSettings.CursorShape)]);
    }

    [Fact]
    public void TheFontAndTheLanguage_CanGoBackToNone()
    {
        AppSettings settings = Customized();

        Assert.True(SyncedSettings.Write(settings, nameof(AppSettings.FontFamily), null));
        Assert.True(SyncedSettings.Write(settings, nameof(AppSettings.Language), null));

        Assert.Null(settings.FontFamily);
        Assert.Null(settings.Language);
    }

    [Theory]
    [InlineData(nameof(AppSettings.Ligatures), "True")]
    [InlineData(nameof(AppSettings.Ligatures), "1")]
    [InlineData(nameof(AppSettings.Ligatures), "")]
    [InlineData(nameof(AppSettings.Ligatures), null)]
    [InlineData(nameof(AppSettings.Ligatures), " true")]
    [InlineData(nameof(AppSettings.Theme), null)]
    [InlineData(nameof(AppSettings.Theme), "")]
    [InlineData(nameof(AppSettings.Theme), " padded")]
    [InlineData(nameof(AppSettings.Theme), "two\nlines")]
    [InlineData(nameof(AppSettings.Theme), "bell\a")]
    [InlineData(nameof(AppSettings.LightTheme), "tab\there")]
    [InlineData(nameof(AppSettings.FontFamily), "")]
    [InlineData(nameof(AppSettings.FontFamily), "escape\u001b[31m")]
    [InlineData(nameof(AppSettings.Language), "")]
    [InlineData(nameof(AppSettings.Language), "xx-not-a-language")]
    [InlineData(nameof(AppSettings.Language), "TR")]
    [InlineData(nameof(AppSettings.Highlights), null)]
    [InlineData(nameof(AppSettings.Highlights), "error")]
    [InlineData(nameof(AppSettings.Highlights), "ff5555 error")]
    [InlineData(nameof(AppSettings.Highlights), "00ff5555error")]
    [InlineData(nameof(AppSettings.Highlights), "00ff5555 ")]
    [InlineData(nameof(AppSettings.Highlights), "00gg5555 error")]
    [InlineData(nameof(AppSettings.Highlights), "-0ff5555 error")]
    [InlineData(nameof(AppSettings.Highlights), "00ff5555 fine\n00ff5555\tbroken")]
    [InlineData(nameof(AppSettings.Highlights), "00ff5555 carriage\rreturn")]
    [InlineData(nameof(AppSettings.CursorShape), null)]
    [InlineData(nameof(AppSettings.CursorShape), "")]
    [InlineData(nameof(AppSettings.CursorShape), "bar")]
    [InlineData(nameof(AppSettings.CursorShape), "1")]
    [InlineData(nameof(AppSettings.CursorShape), "HollowBlock")]
    [InlineData(nameof(AppSettings.CursorShape), "Bar ")]
    [InlineData(nameof(AppSettings.CursorBlink), "yes")]
    [InlineData("NoSuchSetting", "true")]
    [InlineData("theme", "Solarized Dark")]
    [InlineData("", "true")]
    public void AValueThatIsNotWhatItShouldBe_ChangesNothing(string name, string? value)
    {
        AppSettings settings = Customized();
        string before = JsonSerializer.Serialize(settings);

        Assert.False(SyncedSettings.Write(settings, name, value));

        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    // Feature: right-click-copy-or-paste, Property 7: A synced value that cannot be used changes nothing
    // Validates: Requirements 6.3
    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("TRUE")]
    [InlineData("True")]
    [InlineData("yes")]
    [InlineData(" true")]
    [InlineData("true ")]
    [InlineData(null)]
    public void ARightClickValueThatIsNotTrueOrFalse_ChangesNothing(string? text)
    {
        AppSettings settings = Customized();
        string before = JsonSerializer.Serialize(settings);

        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.RightClickCopiesSelection), text));
        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.RightClickCopiesSelection), new string('x', 300)));

        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void ARightClickValueOfTrueOrFalse_IsTaken(string text, bool expected)
    {
        var settings = new AppSettings { RightClickCopiesSelection = !expected };

        Assert.True(SyncedSettings.Write(settings, nameof(AppSettings.RightClickCopiesSelection), text));

        Assert.Equal(expected, settings.RightClickCopiesSelection);
    }

    [Fact]
    public void ANameWithoutEnd_OrRulesWithoutEnd_ChangeNothing()
    {
        AppSettings settings = Customized();
        string before = JsonSerializer.Serialize(settings);

        Assert.True(SyncedSettings.Write(new AppSettings(), nameof(AppSettings.Theme), new string('t', 200)));
        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.Theme), new string('t', 201)));
        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.FontFamily), new string('f', 201)));

        string manyRules = string.Join('\n', Enumerable.Repeat("00ff5555 error", 501));
        Assert.True(SyncedSettings.Write(new AppSettings(), nameof(AppSettings.Highlights), string.Join('\n', Enumerable.Repeat("00ff5555 error", 500))));
        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.Highlights), manyRules));
        Assert.False(SyncedSettings.Write(settings, nameof(AppSettings.Highlights), "00ff5555 " + new string('e', 50_000)));

        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void NoRules_IsAListOfRulesToo()
    {
        AppSettings settings = Customized();

        Assert.True(SyncedSettings.Write(settings, nameof(AppSettings.Highlights), string.Empty));

        Assert.Empty(settings.Highlights);
        Assert.Equal(string.Empty, SyncedSettings.Read(settings)[nameof(AppSettings.Highlights)]);
    }

    [Fact]
    public void ARuleThatCouldBeReadAsTwo_IsLeftOutOfWhatIsSent()
    {
        var settings = new AppSettings
        {
            Highlights =
            [
                new HighlightRule { Color = 1, Pattern = "kept" },
                new HighlightRule { Color = 2, Pattern = "one\n00000003 two" },
                new HighlightRule { Color = 4, Pattern = string.Empty },
                new HighlightRule { Color = 5, Pattern = "also kept" },
            ],
        };

        Assert.Equal("00000001 kept\n00000005 also kept", SyncedSettings.Read(settings)[nameof(AppSettings.Highlights)]);
    }

    // What follows stands in for two devices and the copy on the server between them: each round is one sync of one
    // device, as SyncEngine and the app do it.
    private sealed class Device
    {
        public AppSettings Settings { get; } = new();

        public SettingsFollower Follower { get; }

        public Device(Action<AppSettings>? setUp = null)
        {
            setUp?.Invoke(Settings);
            Follower = new SettingsFollower(Settings);
        }

        /// <summary>The user changes a setting here, and the app saves its settings as it does after every change.</summary>
        public bool Change(Action<AppSettings> change, DateTime when)
        {
            change(Settings);
            return Follower.NoteChanges(when);
        }

        public void TurnOn() => Change(s => s.SyncSettings = true, Now);

        /// <summary>One sync. Returns how many times something was uploaded.</summary>
        public int Sync(ref SyncDocument server, DateTime when)
        {
            int uploads = 0;
            for (int round = 0; round < 2; round++)
            {
                var local = new SyncDocument { Settings = Follower.Capture() };
                SyncDocument merged = SyncMerge.Merge(local, server, when);
                if (JsonSerializer.Serialize(merged) != JsonSerializer.Serialize(SyncMerge.Merge(server, server, when)))
                {
                    server = merged.Clone();
                    uploads++;
                }

                var (changed, hasNews) = Follower.Apply(merged.Settings, when);

                // The app saves the settings after taking some over, which looks for changes made here.
                if (changed) Assert.False(Follower.NoteChanges(when));
                if (!hasNews) break;
            }

            return uploads;
        }
    }

    [Fact]
    public void WhileItIsOff_ADeviceSaysNothing_AndTakesNothing()
    {
        var first = new Device(s => s.SyncSettings = true);
        var server = new SyncDocument();
        first.Change(s => s.Theme = "Solarized Dark", Now);
        first.Sync(ref server, Now);

        var other = new Device();
        Assert.Null(other.Follower.Capture());
        Assert.Equal(0, other.Sync(ref server, Now.AddMinutes(1)));

        Assert.Equal("Elio", other.Settings.Theme);
        Assert.Null(other.Settings.SyncedSettingTimes);
        Assert.Equal("Solarized Dark", server.Settings![nameof(AppSettings.Theme)].Value);
    }

    [Fact]
    public void TheFirstDevice_GivesItsSettings_AndTheSecondTakesThem()
    {
        var desk = new Device(s => { s.Theme = "Solarized Dark"; s.Ligatures = false; });
        var laptop = new Device(s => { s.Theme = "Dracula"; s.CopyOnSelect = true; });
        var server = new SyncDocument();

        desk.TurnOn();
        Assert.Equal(1, desk.Sync(ref server, Now));
        Assert.Equal(SyncedSettings.Names.Order(StringComparer.Ordinal), server.Settings!.Keys);

        // Turned on later, and with settings of its own that were never shared: the shared ones win all the same.
        laptop.TurnOn();
        Assert.Equal(0, laptop.Sync(ref server, Now.AddDays(3)));

        Assert.Equal("Solarized Dark", laptop.Settings.Theme);
        Assert.False(laptop.Settings.Ligatures);
        Assert.False(laptop.Settings.CopyOnSelect);
        Assert.Equal("Solarized Dark", desk.Settings.Theme);
    }

    [Fact]
    public void AfterThat_TheNewestChangeOfEachSettingWins_WhereverItWasMade()
    {
        var desk = new Device();
        var laptop = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);
        laptop.TurnOn();
        laptop.Sync(ref server, Now);

        Assert.True(laptop.Change(s => s.Theme = "Dracula", Now.AddHours(1)));
        Assert.True(desk.Change(s => s.Ligatures = false, Now.AddHours(2)));
        Assert.True(desk.Change(s => s.Theme = "Paper", Now.AddMinutes(30)));

        Assert.Equal(1, laptop.Sync(ref server, Now.AddHours(3)));
        Assert.Equal(1, desk.Sync(ref server, Now.AddHours(3)));
        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(3)));

        foreach (Device device in new[] { desk, laptop })
        {
            Assert.Equal("Dracula", device.Settings.Theme);
            Assert.False(device.Settings.Ligatures);
        }

        // Nothing is left to say: another sync of either sends nothing and changes nothing.
        string settled = JsonSerializer.Serialize(server);
        Assert.Equal(0, desk.Sync(ref server, Now.AddHours(4)));
        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(4)));
        Assert.Equal(settled, JsonSerializer.Serialize(server));
        Assert.Equal(JsonSerializer.Serialize(desk.Follower.Capture()), JsonSerializer.Serialize(laptop.Follower.Capture()));
    }

    [Fact]
    public void WhatWasTakenOver_IsNotNotedAsAChangeMadeHere()
    {
        var desk = new Device(s => s.Theme = "Solarized Dark");
        var laptop = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);
        laptop.TurnOn();
        laptop.Sync(ref server, Now.AddDays(1));

        Assert.False(laptop.Follower.NoteChanges(Now.AddDays(2)));

        // Nor was it changed on the desk, only brought along: its time lies before any at which it could have been.
        DateTime known = laptop.Settings.SyncedSettingTimes![nameof(AppSettings.Theme)];
        Assert.Equal(desk.Settings.SyncedSettingTimes![nameof(AppSettings.Theme)], known);
        Assert.True(known < Now.AddYears(-1000));
    }

    [Fact]
    public void WhoeverJoinedFirst_HasItsWay_EvenIfTheSharedSettingsWereMissingWhenAnotherJoined()
    {
        var desk = new Device(s => (s.Theme, s.LightInterface) = ("Dracula", true));
        var laptop = new Device(s => s.Theme = "Paper");
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);

        // A device with 0.3.0 passes the copy on without what it does not know, and the laptop joins while the desk is off.
        server.Settings = null;
        laptop.TurnOn();
        Assert.Equal(1, laptop.Sync(ref server, Now.AddDays(3)));
        laptop.Change(s => s.HideHiddenFiles = true, Now.AddDays(4));
        laptop.Sync(ref server, Now.AddDays(4));

        desk.Sync(ref server, Now.AddDays(5));
        laptop.Sync(ref server, Now.AddDays(5));

        // What was really changed since, on whichever device, counts all the same.
        foreach (Device device in new[] { desk, laptop })
            Assert.Equal(("Dracula", true, true), (device.Settings.Theme, device.Settings.LightInterface, device.Settings.HideHiddenFiles));
    }

    [Fact]
    public void ASettingThatDoesNotFollow_IsNoNews()
    {
        var desk = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);
        string before = JsonSerializer.Serialize(server);

        Assert.False(desk.Change(s => { s.FontSize = 20; s.McpRunCommands = true; s.Triggers = ["password: => hunter2"]; s.EditorCommand = "notepad"; }, Now.AddHours(1)));
        Assert.Equal(0, desk.Sync(ref server, Now.AddHours(1)));

        string after = JsonSerializer.Serialize(server);
        Assert.Equal(before, after);
        Assert.DoesNotContain("hunter2", after);
        Assert.DoesNotContain("notepad", after);
    }

    [Fact]
    public void AValueThisDeviceCannotUse_LeavesItsOwn_AndDoesNotSpoilTheOthers()
    {
        var desk = new Device();
        var laptop = new Device(s => s.Language = "tr");
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);
        laptop.TurnOn();
        laptop.Sync(ref server, Now);
        Assert.Null(laptop.Settings.Language);

        // A newer Elio on the desk knows a language this one has no file for.
        server.Settings![nameof(AppSettings.Language)] = new SyncedSetting { Value = "tlh", ChangedUtc = Now.AddHours(1) };
        server.Settings![nameof(AppSettings.Theme)] = new SyncedSetting { Value = "Paper", ChangedUtc = Now.AddHours(1) };

        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(2)));
        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(3)));

        Assert.Null(laptop.Settings.Language);
        Assert.Equal("Paper", laptop.Settings.Theme);
        Assert.Equal("tlh", server.Settings![nameof(AppSettings.Language)].Value);

        // Chosen here afterwards, the laptop's own language is the newest change and goes to the others.
        laptop.Change(s => s.Language = "de", Now.AddHours(4));
        Assert.Equal(1, laptop.Sync(ref server, Now.AddHours(4)));
        Assert.Equal("de", server.Settings![nameof(AppSettings.Language)].Value);
    }

    [Fact]
    public void AChangeMadeHere_Wins_EvenOverATimeStillToCome()
    {
        var desk = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);

        // Another device's clock runs a year ahead.
        DateTime ahead = Now.AddYears(1);
        server.Settings![nameof(AppSettings.Theme)] = new SyncedSetting { Value = "Paper", ChangedUtc = ahead };
        desk.Sync(ref server, Now.AddHours(1));
        Assert.Equal("Paper", desk.Settings.Theme);

        desk.Change(s => s.Theme = "Dracula", Now.AddHours(2));
        Assert.Equal(1, desk.Sync(ref server, Now.AddHours(2)));

        Assert.Equal("Dracula", desk.Settings.Theme);
        Assert.Equal("Dracula", server.Settings![nameof(AppSettings.Theme)].Value);
        Assert.True(server.Settings![nameof(AppSettings.Theme)].ChangedUtc > ahead);
    }

    [Fact]
    public void ASettingAnOlderElioDidNotShare_IsSentByTheNewerOne()
    {
        var desk = new Device(s => s.HideHiddenFiles = true);
        var server = new SyncDocument { Settings = new() { [nameof(AppSettings.Theme)] = new SyncedSetting { Value = "Paper", ChangedUtc = Now } } };

        desk.TurnOn();
        Assert.Equal(1, desk.Sync(ref server, Now.AddHours(1)));

        Assert.Equal("Paper", desk.Settings.Theme);
        Assert.Equal("true", server.Settings![nameof(AppSettings.HideHiddenFiles)].Value);
        Assert.Equal(0, desk.Sync(ref server, Now.AddHours(2)));
    }

    [Fact]
    public void ASettingOnlyANewerElioKnows_IsCarriedAlong_AndLeftAlone()
    {
        var desk = new Device();
        var server = new SyncDocument { Settings = new() { ["SomethingFromTheFuture"] = new SyncedSetting { Value = "42", ChangedUtc = Now } } };

        desk.TurnOn();
        desk.Sync(ref server, Now.AddHours(1));
        desk.Change(s => s.Theme = "Dracula", Now.AddHours(2));
        desk.Sync(ref server, Now.AddHours(2));

        Assert.Equal("42", server.Settings!["SomethingFromTheFuture"].Value);
        Assert.Equal(Now, server.Settings!["SomethingFromTheFuture"].ChangedUtc);
        Assert.DoesNotContain("SomethingFromTheFuture", JsonSerializer.Serialize(desk.Settings));
        Assert.Equal("Dracula", server.Settings![nameof(AppSettings.Theme)].Value);
    }

    [Fact]
    public void TurnedOffAndOnAgain_ADeviceTakesTheSharedSettingsOnceMore()
    {
        var desk = new Device();
        var laptop = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);
        laptop.TurnOn();
        laptop.Sync(ref server, Now);

        laptop.Follower.Leave();
        Assert.False(laptop.Change(s => s.Theme = "Dracula", Now.AddHours(1)));
        Assert.Null(laptop.Settings.SyncedSettingTimes);
        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(1)));
        Assert.Equal("Dracula", laptop.Settings.Theme);
        Assert.Equal("Elio", server.Settings![nameof(AppSettings.Theme)].Value);

        desk.Change(s => s.Theme = "Paper", Now.AddHours(2));
        desk.Sync(ref server, Now.AddHours(2));
        laptop.TurnOn();
        Assert.Equal(0, laptop.Sync(ref server, Now.AddHours(3)));

        Assert.Equal("Paper", laptop.Settings.Theme);
    }

    [Fact]
    public void AChangeMadeBeforeTheFirstSync_GivesWayToWhatIsShared()
    {
        var desk = new Device(s => s.Theme = "Solarized Dark");
        var laptop = new Device();
        var server = new SyncDocument();
        desk.TurnOn();
        desk.Sync(ref server, Now);

        laptop.TurnOn();
        Assert.False(laptop.Change(s => s.Theme = "Dracula", Now.AddHours(1)));
        laptop.Sync(ref server, Now.AddHours(2));

        Assert.Equal("Solarized Dark", laptop.Settings.Theme);
    }

    [Fact]
    public void Merging_TheNewerChangeWins_WhicheverSideItIsOn()
    {
        var older = new SyncDocument { Settings = new() { ["Theme"] = new SyncedSetting { Value = "Paper", ChangedUtc = Now } } };
        var newer = new SyncDocument { Settings = new() { ["Theme"] = new SyncedSetting { Value = "Dracula", ChangedUtc = Now.AddSeconds(1) } } };

        Assert.Equal("Dracula", SyncMerge.Merge(older, newer, Now).Settings!["Theme"].Value);
        Assert.Equal("Dracula", SyncMerge.Merge(newer, older, Now).Settings!["Theme"].Value);
    }

    [Fact]
    public void Merging_TwoChangesAtTheSameMoment_ComeOutTheSameOnEveryDevice()
    {
        var one = new SyncDocument { Settings = new() { ["Theme"] = new SyncedSetting { Value = "Paper", ChangedUtc = Now }, ["FontFamily"] = new SyncedSetting { Value = null, ChangedUtc = Now } } };
        var other = new SyncDocument { Settings = new() { ["FontFamily"] = new SyncedSetting { Value = "Cascadia Mono", ChangedUtc = Now }, ["Theme"] = new SyncedSetting { Value = "Dracula", ChangedUtc = Now } } };

        SyncDocument here = SyncMerge.Merge(one, other, Now);
        SyncDocument there = SyncMerge.Merge(other, one, Now);

        Assert.Equal(JsonSerializer.Serialize(here), JsonSerializer.Serialize(there));
        Assert.Equal("Paper", here.Settings!["Theme"].Value);
        Assert.Equal("Cascadia Mono", here.Settings["FontFamily"].Value);
        Assert.Equal(new[] { "FontFamily", "Theme" }, here.Settings.Keys);
    }

    [Fact]
    public void Merging_ASideThatSaysNothing_TakesNothingAway()
    {
        var with = new SyncDocument { Settings = new() { ["Theme"] = new SyncedSetting { Value = "Paper", ChangedUtc = Now } } };
        var without = new SyncDocument();

        Assert.Equal("Paper", SyncMerge.Merge(with, without, Now).Settings!["Theme"].Value);
        Assert.Equal("Paper", SyncMerge.Merge(without, with, Now).Settings!["Theme"].Value);
        Assert.Null(SyncMerge.Merge(without, new SyncDocument(), Now).Settings);

        // The merged copy is its own: changing it later must not change what it was made from.
        SyncDocument merged = SyncMerge.Merge(with, without, Now);
        merged.Settings!["Theme"].Value = "changed";
        Assert.Equal("Paper", with.Settings["Theme"].Value);
    }

    [Fact]
    public void ACopyWithoutSettings_IsWrittenAsItAlwaysWas()
    {
        var document = new SyncDocument { Hosts = [new HostEntry { Name = "web", Address = "web.example.invalid" }] };

        string written = System.Text.Encoding.UTF8.GetString(document.ToBytes());

        Assert.DoesNotContain("Settings", written);
        Assert.Null(document.Clone().Settings);
    }

    [Fact]
    public void ACopyWithSettings_ComesBackAsItWent_ThroughSealingToo()
    {
        var document = new SyncDocument
        {
            Settings = new()
            {
                ["Theme"] = new SyncedSetting { Value = "Paper", ChangedUtc = Now },
                ["FontFamily"] = new SyncedSetting { Value = null, ChangedUtc = default },
            },
        };
        byte[] key = SyncCrypto.NewDataKey();

        SyncDocument back = SyncCrypto.Open(key, SyncCrypto.Seal(key, document));

        Assert.Equal(JsonSerializer.Serialize(document), JsonSerializer.Serialize(back));
        Assert.Equal(Now, back.Settings!["Theme"].ChangedUtc);
        Assert.Null(back.Settings["FontFamily"].Value);
        Assert.Equal(default, back.Settings["FontFamily"].ChangedUtc);
    }

    // Feature: right-click-copy-or-paste, Property 6: The choice survives saving and syncing
    // Validates: Requirements 6.1, 6.2
    [Theory]
    [InlineData(RightClickAction.ShowMenu)]
    [InlineData(RightClickAction.Paste)]
    [InlineData(RightClickAction.CopyOrPaste)]
    public void TheRightClickChoice_SurvivesTheSettingsFile(RightClickAction action)
    {
        string folder = Path.Combine(Path.GetTempPath(), "elio-rightclick-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(folder, "settings.json");
            var settings = new AppSettings();
            RightClickRules.Set(settings, action);

            new JsonFileStore<AppSettings>(path, CoreJsonContext.Default.AppSettings).Save(settings);
            AppSettings back = new JsonFileStore<AppSettings>(path, CoreJsonContext.Default.AppSettings).Load();

            Assert.Equal(action, RightClickRules.Of(back));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    // Feature: right-click-copy-or-paste, Property 6: The choice survives saving and syncing
    // Validates: Requirements 6.1, 6.2
    [Theory]
    [InlineData(RightClickAction.ShowMenu)]
    [InlineData(RightClickAction.Paste)]
    [InlineData(RightClickAction.CopyOrPaste)]
    public void TheRightClickChoice_SurvivesSyncing(RightClickAction action)
    {
        var sent = new AppSettings();
        RightClickRules.Set(sent, action);
        var received = new AppSettings { RightClickPaste = action == RightClickAction.ShowMenu, RightClickCopiesSelection = action == RightClickAction.ShowMenu };

        foreach (var (name, value) in SyncedSettings.Read(sent)) Assert.True(SyncedSettings.Write(received, name, value), name);

        Assert.Equal(action, RightClickRules.Of(received));
    }

    // Feature: right-click-copy-or-paste, Property 6: The choice survives saving and syncing
    // Validates: Requirements 6.1, 6.2
    [Theory]
    [InlineData("""{ "SchemaVersion": 1, "RightClickPaste": true }""", RightClickAction.Paste)]
    [InlineData("""{ "SchemaVersion": 1, "RightClickPaste": false }""", RightClickAction.ShowMenu)]
    [InlineData("""{ "SchemaVersion": 1 }""", RightClickAction.ShowMenu)]
    public void ASettingsFileFromBeforeCopyOrPaste_KeepsItsChoice(string old, RightClickAction expected)
    {
        string folder = Path.Combine(Path.GetTempPath(), "elio-rightclick-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "settings.json");
            File.WriteAllText(path, old);

            AppSettings loaded = new JsonFileStore<AppSettings>(path, CoreJsonContext.Default.AppSettings).Load();

            Assert.Equal(expected, RightClickRules.Of(loaded));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
