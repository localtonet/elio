using Elio.Connections;
using System.Net.Sockets;
using System.Net;
using Elio.Core;

namespace Elio.Tests;

public class DesktopTests
{
    [Fact]
    public void TheDesktopsLoginIsKeptApartFromTheServersAndReadBack()
    {
        var server = Guid.NewGuid();
        Guid id = DesktopLogin.SecretId(server);

        Assert.NotEqual(server, id);
        Assert.NotEqual(ProxySettings.SecretId(server), id);
        Assert.Equal(id, DesktopLogin.SecretId(server));

        var login = new DesktopLogin("DOMAIN\\ayşe", "p a\nss", 3390);
        Assert.Equal(login, DesktopLogin.Read(login.Write()));
        Assert.Null(DesktopLogin.Read(null));
        Assert.Null(DesktopLogin.Read("only one line"));
        Assert.Null(DesktopLogin.Read("no port\nuser\npassword"));
        Assert.Equal(3389, new DesktopLogin("a", "b").Port);
        Assert.Null(DesktopLogin.PortFrom("0"));
        Assert.Null(DesktopLogin.PortFrom("65536"));
        Assert.Null(DesktopLogin.PortFrom("-1"));
        Assert.Null(DesktopLogin.PortFrom("33 90"));
        Assert.DoesNotContain("p a", login.ToString());
    }

    [Theory]
    [InlineData(936, 711, 64, 896, 704)]
    [InlineData(1280, 768, 64, 1280, 768)]
    [InlineData(150, 250, 64, 256, 256)]
    [InlineData(937, 711, 1, 936, 711)]
    [InlineData(9000, 100, 1, 8192, 200)]
    public void TheDesktopSizeAskedForFitsWhatTheServerCanShow(int width, int height, int step, int fitWidth, int fitHeight) =>
        Assert.Equal((fitWidth, fitHeight), RdpSizes.Fit(width, height, step));

    [Fact]
    public void EachServerHasALoopbackAddressOfItsOwnThatWindowsRemoteDesktopTakes()
    {
        var id = Guid.Parse("3f6b2c1a-9d4e-4b7a-8c55-1e2f3a4b5c6d");
        string address = SshTunnel.LoopbackFor(id);

        Assert.Equal(address, SshTunnel.LoopbackFor(id));
        Assert.NotEqual(address, SshTunnel.LoopbackFor(Guid.Parse("00000000-0000-0000-0000-000000000000")));
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(address)));
        Assert.NotEqual("127.0.0.1", SshTunnel.LoopbackFor(Guid.Empty));

        // Windows answers on all of 127, so it can be listened on as it is.
        if (!OperatingSystem.IsWindows()) return;
        var listener = new TcpListener(IPAddress.Parse(address), 0);
        listener.Start();
        listener.Stop();
    }

    [Fact]
    public void ADesktopPaneComesBackAsOneFromASavedWorkspace()
    {
        var host = Guid.NewGuid();
        var tab = new TabLayout { Root = new PaneLayout { HostId = host, Desktop = true } };

        TabLayout kept = Assert.Single(WorkspaceLayouts.Capture([tab]));
        Assert.True(kept.Root!.Desktop);
        Assert.True(Assert.Single(WorkspaceLayouts.Resolve(new SavedWorkspace { Tabs = [tab] }, id => id == host, out int skipped)).Root!.Desktop);
        Assert.Equal(0, skipped);
    }
}
