using System.Diagnostics;
using System.Runtime.InteropServices;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// Whether a path is Elio's own data folder, however it is written: an AI tool that may move files names paths itself, and
/// what it is allowed is written down in that folder.
/// </summary>
public sealed class OwnFilesTests : TempDataDirectoryTest
{
    [Theory]
    [InlineData("")]
    [InlineData("settings.json")]
    [InlineData("vault.dat")]
    [InlineData("plugins/some/plugin.json")]
    [InlineData("not/there/yet.txt")]
    [InlineData("downloads/../settings.json")]
    [InlineData("downloads-of-mine/a.txt")]
    public void Contains_WhatIsInTheDataFolder(string inside) => Assert.True(OwnFiles.Contains(Path.Combine(DataDirectory, inside)));

    [Theory]
    [InlineData("downloads/a.txt")]
    [InlineData("logs/web.log")]
    [InlineData("ai/notes.md")]
    public void Contains_LeavesOutWhatTheUserFindsThereWhenTheDataFolderIsBesideTheProgram(string inside) =>
        Assert.False(OwnFiles.Contains(Path.Combine(DataDirectory, inside)));

    [Fact]
    public void Contains_LeavesOutWhatIsBesideTheDataFolder()
    {
        Assert.False(OwnFiles.Contains(Path.GetDirectoryName(DataDirectory)!));
        Assert.False(OwnFiles.Contains(DataDirectory + "-of-somebody-else"));
        Assert.False(OwnFiles.Contains(Path.Combine(Path.GetTempPath(), "a.txt")));
        Assert.False(OwnFiles.Contains(Path.GetPathRoot(DataDirectory)!));
    }

    [Fact]
    public void Contains_FollowsALinkToTheDataFolder()
    {
        string beside = Path.Combine(TestData.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(beside);
        try
        {
            string link = Path.Combine(beside, "link");
            Link(link, DataDirectory);

            Assert.True(OwnFiles.Contains(link));
            Assert.True(OwnFiles.Contains(Path.Combine(link, "settings.json")));
            Assert.True(OwnFiles.Contains(Path.Combine(link, "not", "there", "yet.txt")));
            Assert.False(OwnFiles.Contains(Path.Combine(link, "downloads", "a.txt")));
            Assert.False(OwnFiles.Contains(Path.Combine(beside, "settings.json")));
            Directory.Delete(link);
        }
        finally
        {
            Directory.Delete(beside, recursive: true);
        }
    }

    // The data folder itself may be a link, to another disk for example, and then what is really there is Elio's own as well.
    [Fact]
    public void Contains_FollowsTheDataFolderWhenThatIsALink()
    {
        string real = Path.Combine(TestData.Root, Guid.NewGuid().ToString("N"));
        string link = Path.Combine(DataDirectory, "moved");
        Directory.CreateDirectory(real);
        try
        {
            Link(link, real);
            Environment.SetEnvironmentVariable("ELIO_DATA_DIR", link);

            Assert.True(OwnFiles.Contains(Path.Combine(real, "settings.json")));
            Assert.True(OwnFiles.Contains(Path.Combine(link, "settings.json")));
            Assert.False(OwnFiles.Contains(Path.Combine(DataDirectory, "settings.json")));
            Directory.Delete(link);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ELIO_DATA_DIR", DataDirectory);
            Directory.Delete(real, recursive: true);
        }
    }

    [Fact]
    public void Contains_OnWindows_KnowsTheFolderInOtherLettersAndByItsShortName()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.True(OwnFiles.Contains(Path.Combine(DataDirectory.ToUpperInvariant(), "SETTINGS.JSON")));
        Assert.True(OwnFiles.Contains(DataDirectory.Replace('\\', '/') + "/settings.json"));

        // Not every disk keeps short names. Without one this is the long name again.
        var shorter = new char[1024];
        uint length = GetShortPathNameW(DataDirectory, shorter, (uint)shorter.Length);
        Assert.InRange(length, 1u, (uint)shorter.Length);
        Assert.True(OwnFiles.Contains(Path.Combine(new string(shorter, 0, (int)length), "settings.json")));

        // The name of the stream that makes a folder of it is one more way to write a folder on a Windows disk.
        Assert.True(OwnFiles.Contains(DataDirectory + @"::$INDEX_ALLOCATION\not-there-yet.json"));
    }

    // A drive letter can stand for a folder this computer shares, and leads here then.
    [Fact]
    public void Contains_OnWindows_KnowsTheFolderThroughAShareOfThisComputer()
    {
        if (!OperatingSystem.IsWindows()) return;

        string share = $@"\\localhost\{DataDirectory[0]}${DataDirectory[2..]}";
        if (!Directory.Exists(share)) return;

        Directory.CreateDirectory(Path.Combine(DataDirectory, "downloads"));
        Assert.True(OwnFiles.Contains(share));
        Assert.True(OwnFiles.Contains(Path.Combine(share, "settings.json")));
        Assert.True(OwnFiles.Contains(Path.Combine(share, "not", "there", "yet.txt")));
        Assert.False(OwnFiles.Contains(Path.Combine(share, "downloads", "a.txt")));
        Assert.False(OwnFiles.Contains(Path.Combine(Path.GetDirectoryName(share)!, "settings.json")));
    }

    // Both of these are the same folder without a link between them, and a Mac tells neither small letters from capital
    // ones nor an old "s" from today's.
    [Fact]
    public void Contains_OnAMac_KnowsTheFolderByItsOtherNames()
    {
        if (!OperatingSystem.IsMacOS()) return;

        string real = OwnFiles.RealPath(DataDirectory);
        string settings = Path.Combine(real, "settings.json");
        File.WriteAllText(settings, "{}");

        Assert.True(OwnFiles.Contains("/System/Volumes/Data" + settings));
        Assert.True(OwnFiles.Contains("/System/Volumes/Data" + Path.Combine(real, "not-there-yet.json")));
        Assert.False(OwnFiles.Contains("/System/Volumes/Data" + Path.GetDirectoryName(real)));
        Assert.True(OwnFiles.Contains(settings.ToUpperInvariant()));
        Assert.True(OwnFiles.Contains(settings.Replace("s", "ſ", StringComparison.Ordinal)));
        Assert.True(OwnFiles.Contains("/.nofollow" + settings));
        Assert.True(OwnFiles.Contains("/.vol/16777220/2/settings.json"));
    }

    // Made by a tool, either of these would be where Elio takes its settings from at the next start.
    [Fact]
    public void Contains_TheFoldersElioWouldUseAtAnotherStart()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, "data");
        Assert.False(Directory.Exists(beside));

        Assert.True(OwnFiles.Contains(beside));
        Assert.True(OwnFiles.Contains(Path.Combine(beside, "settings.json")));
        Assert.True(OwnFiles.Contains(Path.Combine(beside, "downloads", "a.txt")));
        Assert.False(OwnFiles.Contains(Path.Combine(AppContext.BaseDirectory, "notes.txt")));

        string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Elio");
        Assert.NotEqual(usual, ElioPaths.DataDirectory);
        Assert.True(OwnFiles.Contains(Path.Combine(usual, "settings.json")));
    }

    [Fact]
    public void RealPath_OnUnix_EndsOnLinksThatLeadRoundInACircle()
    {
        if (OperatingSystem.IsWindows()) return;

        string first = Path.Combine(LocalFiles, "first");
        string second = Path.Combine(LocalFiles, "second");
        File.CreateSymbolicLink(first, "second/../second");
        File.CreateSymbolicLink(second, first);

        Assert.NotEmpty(OwnFiles.RealPath(Path.Combine(first, "a.txt")));
    }

    // On Windows a link takes a right most users do not have, but a junction, which leads on in the same way, does not.
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using Process made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(string path, [Out] char[] shorter, uint size);
}
