using System.Text.Json;
using Elio.Core;
using Elio.Localtonet;

namespace Elio.Tests;

/// <summary>What the user chooses for a remote desktop, as it is kept and passed on.</summary>
public sealed class DesktopSettingsTests
{
    private static DesktopSettings Everything() => new()
    {
        Quality = DesktopQuality.Least,
        Width = 1920,
        Height = 1080,
        Scale = 150,
        Sound = DesktopSound.There,
        OwnClipboard = true,
        KeyboardLayout = 0x0000041F,
    };

    [Fact]
    public void AServerFromBeforeThisExisted_LeavesItToElio()
    {
        HostEntry? host = JsonSerializer.Deserialize("""{ "Name": "office", "Address": "office.example.com", "Port": 3389 }""", CoreJsonContext.Default.HostEntry);
        Assert.NotNull(host);
        Assert.Null(host.Desktop);
    }

    [Fact]
    public void WhatWasChosen_SurvivesBeingSavedAndCopied()
    {
        var host = new HostEntry { Name = "office", Address = "office.example.com", Kind = HostKind.Rdp, Desktop = Everything() };

        HostEntry? read = JsonSerializer.Deserialize(JsonSerializer.Serialize(host, CoreJsonContext.Default.HostEntry), CoreJsonContext.Default.HostEntry);
        HostEntry copy = HostCopy.Of(host);

        Assert.True(DesktopSettings.Same(Everything(), read?.Desktop));
        Assert.True(DesktopSettings.Same(Everything(), copy.Desktop));

        // A copy is changed without the first one hearing of it.
        copy.Desktop!.Scale = 200;
        Assert.Equal(150, host.Desktop.Scale);
    }

    [Fact]
    public void WhatLeavesItAllToElio_IsNotKept()
    {
        Assert.Null(DesktopSettings.Stored(null));
        Assert.Null(DesktopSettings.Stored(new DesktopSettings()));
        Assert.NotNull(DesktopSettings.Stored(new DesktopSettings { Sound = DesktopSound.Nowhere }));
        Assert.NotNull(DesktopSettings.Stored(new DesktopSettings { OwnClipboard = true }));
        Assert.True(DesktopSettings.Same(Everything(), DesktopSettings.Stored(Everything())));
    }

    [Fact]
    public void AFile_HoldsWhatWasChosen_AndNothingWorkedOutFromIt() =>
        Assert.DoesNotContain(nameof(DesktopSettings.FixedSize), DesktopSettings.TextOf(Everything()));

    [Fact]
    public void AFile_BringsOnlyWhatADesktopCanBeAskedFor()
    {
        static string Host(string name, string desktop) => $$"""{"Name": "{{name}}", "Kind": 5, "Address": "a.example.com", "Desktop": {{desktop}}}""";
        string text = $$"""
            {
              "Hosts": [
                {{Host("size", """{"Width": 1280, "Height": 1024, "Scale": 125}""")}},
                {{Host("huge", """{"Width": 1280, "Height": 900000, "Scale": 9000, "Quality": 77, "Sound": -3, "KeyboardLayout": 0}""")}},
                {{Host("half", """{"Width": 1280, "Sound": 2}""")}},
                {{Host("none", "null")}}
              ],
              "Groups": [],
              "Snippets": []
            }
            """;

        HostLibrary? read = LibraryFile.Read(text);

        Assert.NotNull(read);
        Assert.Equal(4, read.Hosts.Count);
        Assert.Equal((1280, 1024), read.Hosts[0].Desktop?.FixedSize);
        Assert.Equal(125, read.Hosts[0].Desktop?.Scale);
        Assert.Null(read.Hosts[1].Desktop);
        Assert.Equal((null, null, DesktopSound.Nowhere), (read.Hosts[2].Desktop!.Width, read.Hosts[2].Desktop!.FixedSize, read.Hosts[2].Desktop!.Sound));
        Assert.Null(read.Hosts[3].Desktop);
    }

    [Fact]
    public void WhenTheListOfDevicesIsAskedForAgain_WhatWasChosenStays()
    {
        var device = new LocaltonetDevice { Id = Guid.NewGuid(), Name = "office" };
        HostEntry before = Assert.Single(DeviceEntries.Build([device], "acct", new Dictionary<Guid, HostEntry>(), _ => false));
        before.Desktop = Everything();

        HostEntry after = Assert.Single(DeviceEntries.Build([device], "acct", new Dictionary<Guid, HostEntry> { [device.Id] = before }, _ => false));

        Assert.True(DesktopSettings.Same(Everything(), after.Desktop));
    }

    [Fact]
    public void KeyboardLayouts_AreEachThereOnce_AndAreCalledByTheirNumberWhereTheyAreNot()
    {
        Assert.Equal(KeyboardLayouts.All.Count, KeyboardLayouts.All.Select(l => l.Number).Distinct().Count());
        Assert.Equal(KeyboardLayouts.All.Count, KeyboardLayouts.All.Select(l => l.Name).Distinct().Count());
        foreach ((string name, uint number) in KeyboardLayouts.All) Assert.Equal(name, KeyboardLayouts.NameOf(number));
        Assert.Equal("0000048E", KeyboardLayouts.NameOf(0x48E));
    }
}
