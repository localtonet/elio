using System.Text.Json;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>A Remote Desktop server must never reach a version of Elio that would run its address as a command.</summary>
public class RdpSharingTests
{
    private static readonly HostEntry Shell = new() { Name = "linux", Address = "10.0.0.1" };
    private static readonly HostEntry Desktop = new() { Name = "windows", Kind = HostKind.Rdp, Address = "10.0.0.2", Port = 3389 };

    // What a version from before reads: the lists it knows, and nothing else.
    private static List<string> OldReaderSees(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("Hosts").EnumerateArray().Select(host => host.GetProperty("Name").GetString()!).ToList();
    }

    [Fact]
    public void TheSyncServerIsSentThemApartAndTheyComeBack()
    {
        var document = new SyncDocument { Hosts = [Desktop, Shell] };
        SyncDocument merged = SyncMerge.Merge(document, document, DateTime.UtcNow);

        string sent = System.Text.Encoding.UTF8.GetString(merged.ForTheServer().ToBytes());
        Assert.Equal(["linux"], OldReaderSees(sent));

        byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        SyncDocument back = SyncCrypto.Open(key, SyncCrypto.Seal(key, merged));
        Assert.Equal(merged.ToBytes(), back.ToBytes());

        // Sealing left what was sealed as it was.
        Assert.Equal(2, merged.Hosts.Count);
    }

    [Fact]
    public void ADeviceKeepsThemWhenAnOlderOneWroteTheCopyWithout()
    {
        var mine = new SyncDocument { Hosts = [Shell, Desktop] };
        var fromAnOlderOne = new SyncDocument { Hosts = [Shell] };

        SyncDocument merged = SyncMerge.Merge(mine, fromAnOlderOne, DateTime.UtcNow);

        Assert.Equal(["linux", "windows"], merged.Hosts.Select(host => host.Name));
    }

    [Fact]
    public void ASharedFileCarriesThemApart()
    {
        string text = LibraryFile.Write(new HostLibrary { Hosts = [Desktop, Shell] });

        Assert.Equal(["linux"], OldReaderSees(text));
        Assert.Equal(["linux", "windows"], LibraryFile.Read(text)!.Hosts.Select(host => host.Name));
    }

    [Fact]
    public void ALibraryAsksForANewerElioOnlyWhenItHoldsOne()
    {
        Assert.Equal(1, new HostLibrary { Hosts = [Shell] }.SchemaVersion);
        Assert.Equal(2, new HostLibrary { Hosts = [Shell, Desktop] }.SchemaVersion);
        Assert.Equal(7, new HostLibrary { SchemaVersion = 7 }.SchemaVersion);
    }

    [Fact]
    public void AFolderShownToAServerIsAskedAboutAndCanBeLeftOut()
    {
        var sharing = new HostEntry { Name = "windows", Kind = HostKind.Rdp, Address = "10.0.0.2", Directory = "C:\\Users" };
        Assert.True(LibraryFile.ActsOnItsOwn(sharing));
        Assert.False(LibraryFile.ActsOnItsOwn(Desktop));

        var library = new HostLibrary { Hosts = [sharing] };
        LibraryFile.MakePlain(library);
        Assert.Null(library.Hosts.Single().Directory);
    }
}
