using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// A VNC server is kept, synced, shared and backed up like any other, and stays out of sight of the versions of Elio that
/// do not know the kind: those from before Remote Desktop would run its address as a command.
/// </summary>
public class VncSharingTests
{
    private static readonly HostEntry Shell = new() { Name = "linux", Address = "10.0.0.1" };
    private static readonly HostEntry Desktop = new() { Name = "windows", Kind = HostKind.Rdp, Address = "10.0.0.2", Port = 3389 };
    private static readonly HostEntry Screen = new() { Name = "mac", Kind = HostKind.Vnc, Address = "10.0.0.3", Port = 5901, User = "ayşe" };

    private static List<string> Names(string json, string list)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(list, out JsonElement hosts) && hosts.ValueKind == JsonValueKind.Array
            ? hosts.EnumerateArray().Select(host => host.GetProperty("Name").GetString()!).ToList()
            : [];
    }

    [Fact]
    public void TheSyncServerIsSentThemApartAndTheyComeBack()
    {
        var document = new SyncDocument { Hosts = [Screen, Desktop, Shell] };
        SyncDocument merged = SyncMerge.Merge(document, document, DateTime.UtcNow);

        // The first list is read by every version, the second by those that know Remote Desktop.
        string sent = Encoding.UTF8.GetString(merged.ForTheServer().ToBytes());
        Assert.Equal(["linux"], Names(sent, "Hosts"));
        Assert.Equal(["windows"], Names(sent, "Desktops"));

        byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        SyncDocument back = SyncCrypto.Open(key, SyncCrypto.Seal(key, merged));
        Assert.Equal(merged.ToBytes(), back.ToBytes());
        Assert.Equal(["linux", "windows", "mac"], back.Hosts.Select(host => host.Name));

        // Merging what came back changes nothing, so two devices do not send it to and fro.
        Assert.Equal(back.ToBytes(), SyncMerge.Merge(back, merged, DateTime.UtcNow).ToBytes());
    }

    [Fact]
    public void ADocumentWithoutRemoteDesktopSaysNothingOfAListForIt()
    {
        string sent = Encoding.UTF8.GetString(new SyncDocument { Hosts = [Shell, Screen] }.ForTheServer().ToBytes());

        Assert.DoesNotContain("\"Desktops\"", sent);
        Assert.Equal(["mac"], Names(sent, "VncDesktops"));

        // And one with neither is written as it always was.
        Assert.DoesNotContain("Desktops", Encoding.UTF8.GetString(new SyncDocument { Hosts = [Shell] }.ForTheServer().ToBytes()));
    }

    [Fact]
    public void ADeviceKeepsThemWhenAnOlderOneWroteTheCopyWithout()
    {
        var mine = new SyncDocument { Hosts = [Shell, Screen] };
        var fromAnOlderOne = new SyncDocument { Hosts = [Shell] };

        SyncDocument merged = SyncMerge.Merge(mine, fromAnOlderOne, DateTime.UtcNow);

        Assert.Equal(["linux", "mac"], merged.Hosts.Select(host => host.Name));
    }

    [Fact]
    public void ASharedFileCarriesThemApart()
    {
        string text = LibraryFile.Write(new HostLibrary { Hosts = [Screen, Desktop, Shell] });

        Assert.Equal(["linux"], Names(text, "Hosts"));
        Assert.Equal(["windows"], Names(text, "Desktops"));

        HostEntry read = LibraryFile.Read(text)!.Hosts.Single(host => host.Kind == HostKind.Vnc);
        Assert.Equal(("mac", "10.0.0.3", 5901, "ayşe"), (read.Name, read.Address, read.Port, read.User));
        Assert.False(LibraryFile.ActsOnItsOwn(read));
    }

    [Fact]
    public void ALibraryAsksForTheElioThatKnowsWhatItHolds()
    {
        Assert.Equal(1, new HostLibrary { Hosts = [Shell] }.SchemaVersion);
        Assert.Equal(2, new HostLibrary { Hosts = [Shell, Desktop] }.SchemaVersion);
        Assert.Equal(3, new HostLibrary { Hosts = [Shell, Screen] }.SchemaVersion);
        Assert.Equal(3, new HostLibrary { Hosts = [Screen, Desktop] }.SchemaVersion);
        Assert.True(HostLibrary.CurrentVersion >= 3);
    }

    [Fact]
    public void ABackupBringsThemBack()
    {
        var document = new SyncDocument { Hosts = [Shell, Screen], Secrets = { [Screen.Id] = new VaultEntry { Secret = "of the screen", ModifiedUtc = DateTime.UtcNow } } };

        SyncDocument opened = BackupFile.Read(BackupFile.Write(document, "a password of my own"), "a password of my own");

        HostEntry back = opened.Hosts.Single(host => host.Kind == HostKind.Vnc);
        Assert.Equal(("mac", "10.0.0.3", 5901, "ayşe"), (back.Name, back.Address, back.Port, back.User));
        Assert.Equal("of the screen", opened.Secrets[Screen.Id].Secret);
        Assert.Null(opened.VncDesktops);
    }

    [Fact]
    public void ALoginThroughSshIsKeptApartFromThatOfRemoteDesktop()
    {
        var server = Guid.NewGuid();

        Assert.Equal(DesktopLogin.VncSecretId(server), DesktopLogin.VncSecretId(server));
        Assert.Equal(4, new[] { server, ProxySettings.SecretId(server), DesktopLogin.SecretId(server), DesktopLogin.VncSecretId(server) }.Distinct().Count());

        // Most VNC servers know a password and no user.
        var login = new DesktopLogin(string.Empty, "secret", DesktopLogin.UsualVncPort + 1);
        Assert.Equal(login, DesktopLogin.Read(login.Write()));
    }

    [Fact]
    public void ADesktopThroughSshComesBackAsOneFromASavedWorkspace()
    {
        var host = Guid.NewGuid();
        var tab = new TabLayout { Root = new PaneLayout { HostId = host, Vnc = true } };

        Assert.True(Assert.Single(WorkspaceLayouts.Capture([tab])).Root.Vnc);
        Assert.True(Assert.Single(WorkspaceLayouts.Resolve(new SavedWorkspace { Tabs = [tab] }, id => id == host, out int skipped)).Root.Vnc);
        Assert.Equal(0, skipped);

        // A layout saved before there was such a thing has none.
        Assert.False(JsonSerializer.Deserialize<PaneLayout>("{}")!.Vnc);
    }
}
