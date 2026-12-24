using Avalonia.Controls;
using Avalonia.Headless;
using Elio.Core;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>A remote desktop in its tab: what is typed into it, and what happens when it ends.</summary>
[Collection(WindowCollection.Name)]
public sealed class RdpPaneTests(WindowFixture app)
{
    // A tunnel that is not down before it is allowed to be, as one that waits for the network.
    private sealed class SlowTunnel(ManualResetEventSlim allowed) : IDisposable
    {
        private volatile bool _down;

        public bool IsDown => _down;

        public void Dispose()
        {
            allowed.Wait(TimeSpan.FromSeconds(30));
            _down = true;
        }
    }

    [Fact]
    public void TextOfSeveralLines_ReachesTheDesktopInWholeCharacters() => app.Run(window =>
    {
        var desktop = new RdpStandIn.Desktop();
        var view = new RdpView();
        var other = new Window { Content = view, Width = 400, Height = 300 };
        other.Show(window.Window);
        try
        {
            view.Attach(desktop);
            view.Focus();
            other.KeyTextInput("a\U0001F600\n\tb\U0001F600c\b");

            Assert.Equal(["a\U0001F600", "key 1C", "key 0F", "b\U0001F600c", "key 0E"], desktop.Typed);
        }
        finally
        {
            view.Detach();
            other.Close();
        }
    });

    [Fact]
    public void ClosingADesktop_DoesNotHoldTheWindowUp_UntilItsTunnelIsDown() => app.Run(window =>
    {
        using var allowed = new ManualResetEventSlim();
        var pane = new RdpPane(new HostEntry { Name = "desktop" }) { Tunnel = new SlowTunnel(allowed) };

        Task ending = pane.EndSessionAsync();

        Assert.False(ending.IsCompleted);
        allowed.Set();
        window.Until(() => ending.IsCompleted, "the tunnel to be down");
    });

    [Fact]
    public void ADesktopThatEnds_SaysSo_WhileItsTunnelIsStillThere() => app.Run(window =>
    {
        using var allowed = new ManualResetEventSlim();
        var computer = new RdpStandIn();
        var host = new HostEntry { Name = "desktop", Kind = HostKind.Rdp, Address = "127.0.0.1", Port = 3389, User = "bob" };
        IRdpConnector? before = RdpSupport.Connector;
        RdpSupport.Connector = computer;
        AppServices.Library.Hosts.Add(host);
        AppServices.Vault.Set(host.Id, "of bob");
        try
        {
            _ = window.View.Workspace.OpenAsync(host);
            window.Until(() => window.View.Workspace.LiveConnections == 1, "the desktop");
            var pane = (RdpPane)window.View.Workspace.CurrentTab!.Active;
            var tunnel = new SlowTunnel(allowed);
            pane.Tunnel = tunnel;

            computer.Open!.End();

            window.Until(() => pane.StatusMessage == L.T("Connection closed."), "the pane to say that it is over");
            Assert.False(tunnel.IsDown);
            Assert.Equal(0, window.View.Workspace.LiveConnections);
            allowed.Set();
            window.Until(() => tunnel.IsDown, "the tunnel to be down");
        }
        finally
        {
            allowed.Set();
            RdpSupport.Connector = before;
            AppServices.Library.Hosts.Remove(host);
            AppServices.Vault.Remove(host.Id);
            _ = window.View.Workspace.CloseActivePaneAsync();
            window.Settle();
        }
    });
}
