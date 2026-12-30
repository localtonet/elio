using System.Globalization;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>What a shell on a Mac is told of the language when Elio was told nothing of it.</summary>
public sealed class MacLocaleTests
{
    private static readonly HashSet<string> Known = ["de_DE.UTF-8", "en_GB.UTF-8", "en_US.UTF-8", "tr_TR.UTF-8", "zh_CN.UTF-8", "zh_TW.UTF-8"];

    [Theory]
    [InlineData("tr-TR", "LANG", "tr_TR.UTF-8")]
    [InlineData("en-GB", "LANG", "en_GB.UTF-8")]
    [InlineData("en-TR", "LANG", "en_US.UTF-8")]
    [InlineData("zh-Hant-TW", "LANG", "zh_TW.UTF-8")]
    [InlineData("xh-ZA", "LC_CTYPE", "UTF-8")]
    [InlineData("", "LC_CTYPE", "UTF-8")]
    public void OneIsFoundThatMacOSKnows(string culture, string name, string value) =>
        Assert.Equal((name, value), MacLocale.Missing(new Dictionary<string, string> { ["LANG"] = string.Empty }, new CultureInfo(culture), Known.Contains));

    [Theory]
    [InlineData("LANG", "C")]
    [InlineData("LC_ALL", "de_DE.UTF-8")]
    [InlineData("LC_CTYPE", "UTF-8")]
    public void WhatIsSaidAlready_Stays(string name, string value) =>
        Assert.Null(MacLocale.Missing(new Dictionary<string, string> { [name] = value }, new CultureInfo("tr-TR"), Known.Contains));

    [Fact]
    public async Task AProgramInATerminalOfElios_WritesUtf8()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;

        // As in an app that was opened from the Dock, or one served from a container.
        var nothing = new Dictionary<string, string> { ["LC_ALL"] = string.Empty, ["LC_CTYPE"] = string.Empty, ["LANG"] = string.Empty };
        string said = await ProgramStandIn.OutputOfAsync(LocalShellTransport.StartProgram("/usr/bin/locale", ["charmap"], 80, 25, environment: nothing));

        Assert.Contains("UTF-8", said, StringComparison.Ordinal);
    }
}
