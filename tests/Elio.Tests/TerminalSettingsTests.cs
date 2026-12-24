using System.Text.Json;
using Elio.Core;
using Elio.UI;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>
/// The settings added for the terminal and the window: what they are before anyone has touched them, also in a
/// settings file written before they existed, and the list of fonts a terminal can be shown in.
/// </summary>
public sealed class TerminalSettingsTests
{
    [Fact]
    public void NewSettings_UseTheBundledFont_KeepTenThousandLines_AndAskBeforeClosing()
    {
        var settings = new AppSettings();

        Assert.Null(settings.FontFamily);
        Assert.Equal(AppSettings.DefaultScrollbackLines, settings.ScrollbackLines);
        Assert.InRange(settings.ScrollbackLines, AppSettings.MinScrollbackLines, AppSettings.MaxScrollbackLines);
        Assert.True(settings.ConfirmClose);
        Assert.True(settings.KeepConnectionsInBackground);
    }

    [Fact]
    public void SettingsSavedBeforeTheseExisted_ReadAsTheirDefaults()
    {
        // A file written by an earlier version says nothing about them, and that must not read as zero lines or "off".
        AppSettings? old = JsonSerializer.Deserialize<AppSettings>("""{ "SchemaVersion": 1, "Theme": "Elio", "FontSize": 15 }""");

        Assert.NotNull(old);
        Assert.Null(old.FontFamily);
        Assert.Equal(AppSettings.DefaultScrollbackLines, old.ScrollbackLines);
        Assert.True(old.ConfirmClose);
        Assert.True(old.KeepConnectionsInBackground);
    }

    [Fact]
    public void WhatWasChosen_IsRemembered()
    {
        var settings = new AppSettings { FontFamily = "Cascadia Mono", ScrollbackLines = 50_000, ConfirmClose = false, KeepConnectionsInBackground = false };

        AppSettings? back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings));

        Assert.NotNull(back);
        Assert.Equal("Cascadia Mono", back.FontFamily);
        Assert.Equal(50_000, back.ScrollbackLines);
        Assert.False(back.ConfirmClose);
        Assert.False(back.KeepConnectionsInBackground);
    }

    [Fact]
    public async Task FixedPitchFamilies_AreNamedOnce_InOrder_AndWithoutTheSystemsHiddenOnes()
    {
        IReadOnlyList<string> families = await TerminalFonts.FixedPitchFamiliesAsync();

        // Which fonts a computer has is its own business, and one that builds this may have none of the kind.
        Assert.Equal(families.Distinct(StringComparer.OrdinalIgnoreCase).Count(), families.Count);
        Assert.Equal(families.OrderBy(name => name, StringComparer.OrdinalIgnoreCase), families);
        Assert.DoesNotContain(families, name => name.Length == 0 || name[0] is '.' or '@');
        Assert.Same(families, await TerminalFonts.FixedPitchFamiliesAsync());
    }

    [Fact]
    public void AFontThatIsNotInstalled_FallsBackToTheBundledOne()
    {
        // A settings file can arrive from another computer, through portable mode or a copied folder.
        TerminalFonts bundled = TerminalFonts.For(1, 14);
        TerminalFonts missing = TerminalFonts.For(1, 14, "A font nobody has installed 7f3a");

        Assert.Equal(bundled.CellWidth, missing.CellWidth);
        Assert.Equal(bundled.CellHeight, missing.CellHeight);
    }

    [Fact]
    public void Notes_AreSearchedLikeANameOrATag()
    {
        var server = new HostEntry { Name = "db1", Address = "10.0.0.5", Tags = ["prod"], Notes = "Ask Dana before restarting.\nİstanbul rack 4" };

        Assert.True(HostListView.Matches(server, "dana"));
        Assert.True(HostListView.Matches(server, "rack 4"));
        Assert.True(HostListView.Matches(server, "prod"));
        Assert.True(HostListView.Matches(server, "DB1"));
        Assert.False(HostListView.Matches(server, "staging"));
        Assert.False(HostListView.Matches(new HostEntry { Name = "db2", Address = "10.0.0.6" }, "dana"));
    }

    [Fact]
    public void Notes_ComeAlongInACopyOfTheServer()
    {
        var server = new HostEntry { Name = "db1", Address = "10.0.0.5", Notes = "Ask Dana before restarting." };

        Assert.Equal(server.Notes, HostCopy.Of(server).Notes);
    }
}
