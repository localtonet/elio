using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// An FTP server is kept, synced, shared and backed up like any other, and stays out of sight of the versions of Elio that
/// do not know the kind: they would open a terminal for it, and those from before Remote Desktop would run its address.
/// </summary>
public class FtpSharingTests
{
    private static readonly HostEntry Shell = new() { Name = "linux", Address = "10.0.0.1" };
    private static readonly HostEntry Desktop = new() { Name = "windows", Kind = HostKind.Rdp, Address = "10.0.0.2", Port = 3389 };
    private static readonly HostEntry Screen = new() { Name = "mac", Kind = HostKind.Vnc, Address = "10.0.0.3", Port = 5900 };

    private static readonly HostEntry Files = new()
    {
        Name = "mirror",
        Kind = HostKind.Ftp,
        Address = "10.0.0.4",
        Port = 990,
        User = "ayşe",
        Directory = "/srv/web",
        Charset = "Windows-1254",
        Ftp = new FtpSettings { Encryption = FtpEncryption.FromTheStart },
        AutoReconnect = false,
    };

    private static List<string> Names(string json, string list)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(list, out JsonElement hosts) && hosts.ValueKind == JsonValueKind.Array
            ? hosts.EnumerateArray().Select(host => host.GetProperty("Name").GetString()!).ToList()
            : [];
    }

    private static void AssertIsWhole(HostEntry read) =>
        Assert.Equal(
            ("mirror", HostKind.Ftp, "10.0.0.4", 990, "ayşe", "/srv/web", "Windows-1254", FtpEncryption.FromTheStart),
            (read.Name, read.Kind, read.Address, read.Port, read.User, read.Directory, read.Charset, read.Ftp?.Encryption));

    [Fact]
    public void TheSyncServerIsSentThemApartAndTheyComeBack()
    {
        var document = new SyncDocument { Hosts = [Files, Screen, Desktop, Shell] };
        SyncDocument merged = SyncMerge.Merge(document, document, DateTime.UtcNow);

        // Each list is read by the versions that know what is in it, and passed on unread by the others.
        string sent = Encoding.UTF8.GetString(merged.ForTheServer().ToBytes());
        Assert.Equal(["linux"], Names(sent, "Hosts"));
        Assert.Equal(["windows"], Names(sent, "Desktops"));
        Assert.Equal(["mac"], Names(sent, "VncDesktops"));
        Assert.Equal(["mirror"], Names(sent, "FtpServers"));

        byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        SyncDocument back = SyncCrypto.Open(key, SyncCrypto.Seal(key, merged));
        Assert.Equal(merged.ToBytes(), back.ToBytes());
        Assert.Equal(["linux", "windows", "mac", "mirror"], back.Hosts.Select(host => host.Name));
        AssertIsWhole(back.Hosts[^1]);

        // Merging what came back changes nothing, so two devices do not send it to and fro.
        Assert.Equal(back.ToBytes(), SyncMerge.Merge(back, merged, DateTime.UtcNow).ToBytes());
    }

    [Fact]
    public void ADocumentWithoutThemSaysNothingOfAListForThem()
    {
        Assert.DoesNotContain("FtpServers", Encoding.UTF8.GetString(new SyncDocument { Hosts = [Shell, Desktop, Screen] }.ForTheServer().ToBytes()));
        Assert.DoesNotContain("FtpServers", LibraryFile.Write(new HostLibrary { Hosts = [Shell, Desktop, Screen] }));

        string only = Encoding.UTF8.GetString(new SyncDocument { Hosts = [Files] }.ForTheServer().ToBytes());
        Assert.Equal(["mirror"], Names(only, "FtpServers"));
        Assert.DoesNotContain("Desktops", only);
    }

    [Fact]
    public void ADeviceKeepsThemWhenAnOlderOneWroteTheCopyWithout()
    {
        SyncDocument merged = SyncMerge.Merge(new SyncDocument { Hosts = [Shell, Files] }, new SyncDocument { Hosts = [Shell] }, DateTime.UtcNow);

        Assert.Equal(["linux", "mirror"], merged.Hosts.Select(host => host.Name));
    }

    [Fact]
    public void ASharedFileCarriesThemApart()
    {
        string text = LibraryFile.Write(new HostLibrary { Hosts = [Files, Screen, Desktop, Shell] });

        Assert.Equal(["linux"], Names(text, "Hosts"));
        Assert.Equal(["mirror"], Names(text, "FtpServers"));

        HostEntry read = LibraryFile.Read(text)!.Hosts.Single(host => host.Kind == HostKind.Ftp);
        AssertIsWhole(read);

        // The folder it opens in is on the server, where that of a Remote Desktop is one of this computer.
        Assert.False(LibraryFile.ActsOnItsOwn(read));
    }

    [Fact]
    public void AFileFromElsewhereMaySayAnythingAboutThem()
    {
        HostLibrary library = LibraryFile.Read("""
            { "Hosts": [], "Groups": [], "Snippets": [], "FtpServers": [
              { "Name": "later", "Kind": 6, "Address": "a", "Ftp": { "Encryption": 77, "Later": "something" } },
              { "Name": "required", "Kind": 6, "Address": "b", "Charset": "no such set", "Ftp": { "Encryption": 1, "Later": "something" } },
              { "Name": "nothing said", "Kind": 6, "Address": "c", "Ftp": {} },
              null
            ] }
            """)!;

        Assert.Equal(["later", "required", "nothing said"], library.Hosts.Select(host => host.Name));
        Assert.All(library.Hosts, host => Assert.Null(host.Charset));

        // What is not known is let go, and never turns into less than what was asked for: the user is asked before
        // anything goes out without encryption.
        Assert.Equal([null, FtpEncryption.Required, null], library.Hosts.Select(host => host.Ftp?.Encryption));
        Assert.All(library.Hosts, host => Assert.Null(host.Ftp?.Unknown));
    }

    [Fact]
    public void ALibraryAsksForTheElioThatKnowsWhatItHolds()
    {
        Assert.Equal(1, new HostLibrary { Hosts = [Shell] }.SchemaVersion);
        Assert.Equal(3, new HostLibrary { Hosts = [Shell, Screen] }.SchemaVersion);
        Assert.Equal(4, new HostLibrary { Hosts = [Shell, Files] }.SchemaVersion);
        Assert.Equal(4, new HostLibrary { Hosts = [Files, Screen, Desktop] }.SchemaVersion);
        Assert.True(HostLibrary.CurrentVersion >= 4);
    }

    [Fact]
    public void ABackupBringsThemBack()
    {
        Guid id = ServerSecrets.PasswordId(Files);
        var document = new SyncDocument { Hosts = [Shell, Files], Secrets = { [id] = new VaultEntry { Secret = "of the mirror", ModifiedUtc = DateTime.UtcNow } } };

        SyncDocument opened = BackupFile.Read(BackupFile.Write(document, "a password of my own"), "a password of my own");

        AssertIsWhole(opened.Hosts.Single(host => host.Kind == HostKind.Ftp));
        Assert.Equal("of the mirror", opened.Secrets[id].Secret);
        Assert.Null(opened.FtpServers);
    }

    [Fact]
    public void ACopyOfOneIsWhole_AndItsOwn()
    {
        HostEntry copy = HostCopy.Of(Files);

        AssertIsWhole(copy);
        copy.Ftp!.Encryption = FtpEncryption.None;
        Assert.Equal(FtpEncryption.FromTheStart, Files.Ftp!.Encryption);
    }

    // The password of an FTP server may go out as it is, so one that was saved for SSH must not be what is sent when a server
    // is changed to FTP, here or by another device. That id never changes: it is worked out here a second time, outside Elio.
    [Fact]
    public void ThePasswordIsKeptApartFromThatOfTheOtherKinds()
    {
        var id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        Guid ftp = ServerSecrets.PasswordId(new HostEntry { Id = id, Kind = HostKind.Ftp });

        Assert.Equal(new Guid("21dc0f34-0fe5-5050-d842-92dd2717fd24"), ftp);
        Assert.Equal(new Guid("b012ff02-7029-d74b-3a91-234e23bdf166"), ServerSecrets.PasswordId(new HostEntry { Id = id, Kind = HostKind.Vnc }));
        Assert.Equal(id, ServerSecrets.PasswordId(new HostEntry { Id = id }));
        Assert.Contains(ftp, ServerSecrets.IdsOf(id));
    }

    [Fact]
    public void WhatIsLeftToElioIsNotKept()
    {
        Assert.Null(FtpSettings.Stored(null));
        Assert.Null(FtpSettings.Stored(new FtpSettings()));
        Assert.Null(FtpSettings.Stored(new FtpSettings { Encryption = (FtpEncryption)99 }));
        Assert.Equal(FtpEncryption.None, FtpSettings.Stored(new FtpSettings { Encryption = FtpEncryption.None })!.Encryption);

        // What a newer Elio says about the server is passed on.
        var later = new FtpSettings { Unknown = new Dictionary<string, JsonElement> { ["Later"] = JsonDocument.Parse("1").RootElement } };
        Assert.Equal(["Later"], FtpSettings.Stored(later)!.Unknown!.Keys);
        Assert.NotEqual(FtpSettings.TextOf(new FtpSettings()), FtpSettings.TextOf(later));

        Assert.Equal((21, 990, 21, 21), (FtpSettings.PortFor(FtpEncryption.WhenOffered), FtpSettings.PortFor(FtpEncryption.FromTheStart), FtpSettings.PortFor(FtpEncryption.Required), FtpSettings.PortFor(FtpEncryption.None)));
    }
}
