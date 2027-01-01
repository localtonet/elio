using System.Text.Json;
using Elio.Core;
using Elio.Sync;
using Elio.UI;

namespace Elio.Tests;

public sealed class RawTcpLibraryTests : TempDataDirectoryTest
{
    private static HostEntry Line(int port) => new()
    {
        Name = $"console-{port}", Kind = HostKind.RawTcp, Address = "127.0.0.1", Port = port, Charset = "GBK",
    };

    [Fact]
    public void SavingMappedPortsPreservesExistingServersAndTheSshVault()
    {
        using var keys = new TestVaultKeys();
        var ssh = new HostEntry { Name = "linux", Address = "127.0.0.1", User = "operator", Port = 2222 };
        var serial = new HostEntry { Name = "board", Kind = HostKind.Serial, Address = "COM3", Serial = new SerialSettings { BaudRate = 9600 } };
        var group = new HostGroup { Name = "lab", User = "default", Port = 2222, UseAgent = true };
        Stores.Hosts().Save(new HostLibrary { Hosts = [ssh, serial], Groups = [group] });
        new Vault().Set(ssh.Id, "only for ssh");
        HostLibrary library = Stores.Hosts().Load();
        Assert.Equal(1, library.SchemaVersion);
        HostEntry first = Line(4001);
        first.GroupId = group.Id;
        library.Hosts.AddRange([first, Line(4002)]);
        Stores.Hosts().Save(library);

        HostLibrary opened = Stores.Hosts().Load();
        Assert.Equal(5, opened.SchemaVersion);
        Assert.Equal([HostKind.Ssh, HostKind.Serial, HostKind.RawTcp, HostKind.RawTcp], opened.Hosts.Select(h => h.Kind));
        Assert.Equal([4001, 4002], opened.Hosts.Skip(2).Select(h => h.Port));
        Assert.Equal(("COM3", 9600), (opened.Hosts[1].Address, opened.Hosts[1].Serial!.BaudRate));
        Assert.True(WorkspaceView.HasFiles(opened.Hosts[0]));
        var vault = new Vault();
        ResolvedHost login = ConnectionResolver.Resolve(opened.Hosts[0], opened);
        Assert.Equal(("operator", 2222, "only for ssh"), (login.User, login.Port, ConnectionResolver.Login(login, vault.Get).Password));
        ResolvedHost console = ConnectionResolver.Resolve(opened.Hosts[2], opened);
        Assert.Equal(("", 4001, false), (console.User, console.Port, console.UseAgent));
        Assert.False(WorkspaceView.HasFiles(console.Host));
        Assert.Null(vault.Get(console.Host.Id));
        opened.Hosts.RemoveAll(h => h.Kind == HostKind.RawTcp);
        Stores.Hosts().Save(opened);
        Assert.Equal(1, Stores.Hosts().Load().SchemaVersion);
    }

    [Fact]
    public void TheAddressAndMappedPortStayDistinctForIpv6()
    {
        Assert.Equal("[::1]:4001", RawTcpEndpoint.Display("::1", 4001));
        Assert.Equal("[::1]:4002", RawTcpEndpoint.Display("[::1]", 4002));
    }

    [Fact]
    public void ImportStillRecognizesAnExistingNonRawEndpoint()
    {
        var saved = new HostEntry { Name = "lab", Address = "127.0.0.1", Port = 4001, Kind = HostKind.Telnet };
        var other = new HostEntry { Name = "lab", Address = "127.0.0.1", Port = 4001, Kind = HostKind.Ssh };
        var library = new HostLibrary { Hosts = [saved] };
        Assert.Equal(0, LibraryMerge.Merge(library, [other]));
        Assert.Same(saved, Assert.Single(library.Hosts));
    }

    [Fact]
    public void ImportDoesNotConfuseTelnetWithARawPortAtTheSameAddress()
    {
        HostEntry telnet = Line(4001);
        telnet.Kind = HostKind.Telnet;
        var library = new HostLibrary { Hosts = [telnet] };
        Assert.Equal(1, LibraryMerge.Merge(library, [Line(4001)]));
        Assert.Equal(0, LibraryMerge.Merge(library, [Line(4001)]));
        Assert.Equal([HostKind.Telnet, HostKind.RawTcp], library.Hosts.Select(h => h.Kind));
    }

    [Fact]
    public void ExportSyncAndBackupKeepMappedPortsOutOfOlderClientsHostLists()
    {
        var shell = new HostEntry { Name = "linux", Address = "127.0.0.1" };
        var ftp = new HostEntry { Name = "files", Kind = HostKind.Ftp, Address = "127.0.0.1", Port = 21 };
        var library = new HostLibrary { Hosts = [shell, ftp] };
        Assert.DoesNotContain("RawTcpServers", LibraryFile.Write(library));
        HostEntry line = Line(4001);
        library.Hosts.Insert(0, line);
        string exported = LibraryFile.Write(library);
        using JsonDocument file = JsonDocument.Parse(exported);
        AssertSeparate(file.RootElement);
        AssertLine(LibraryFile.Read(exported)!.Hosts);

        var document = new SyncDocument { Hosts = library.Hosts };
        SyncDocument merged = SyncMerge.Merge(document, new SyncDocument { Hosts = [shell] }, DateTime.UtcNow);
        using JsonDocument wire = JsonDocument.Parse(merged.ForTheServer().ToBytes());
        AssertSeparate(wire.RootElement);
        const string password = "local test backup";
        SyncDocument restored = BackupFile.Read(BackupFile.Write(merged, password), password);
        Assert.Null(restored.RawTcpServers);
        AssertLine(restored.Hosts);
        Assert.Equal(merged.ToBytes(), restored.ToBytes());

        static void AssertSeparate(JsonElement root)
        {
            Assert.Equal("linux", Assert.Single(root.GetProperty("Hosts").EnumerateArray()).GetProperty("Name").GetString());
            Assert.Equal("files", Assert.Single(root.GetProperty("FtpServers").EnumerateArray()).GetProperty("Name").GetString());
            Assert.Equal(4001, Assert.Single(root.GetProperty("RawTcpServers").EnumerateArray()).GetProperty("Port").GetInt32());
        }

        void AssertLine(List<HostEntry> hosts)
        {
            HostEntry read = Assert.Single(hosts, h => h.Kind == HostKind.RawTcp);
            Assert.Equal((line.Id, "127.0.0.1", 4001, "GBK"), (read.Id, read.Address, read.Port, read.Charset));
        }
    }
}
