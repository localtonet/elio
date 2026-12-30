using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    // Windows takes a key with nothing after it for a tap on that key, and opens its Start menu or a program's menu.
    [Theory]
    [InlineData(PhysicalKey.AltLeft, RawInputModifiers.Alt, "38")]
    [InlineData(PhysicalKey.MetaLeft, RawInputModifiers.Meta, "E05B")]
    public void AShortcutThatIsNotForTheDesktop_IsNoTapOnTheKeyItBeginsWith(PhysicalKey key, RawInputModifiers held, string code) => app.Run(window =>
    {
        var desktop = new RdpStandIn.Desktop();
        // Not as with a Mac's keyboard, also where the tests run on a Mac: there a key pressed with Command is let go at once.
        var view = new RdpView { MacKeyboard = false };
        var beside = new Button();
        var other = new Window { Content = new StackPanel { Children = { beside, view } }, Width = 400, Height = 300 };
        other.AddHandler(InputElement.KeyDownEvent, (_, e) => e.Handled = e.PhysicalKey == PhysicalKey.T, RoutingStrategies.Tunnel);
        other.Show(window.Window);
        try
        {
            view.Attach(desktop);
            List<string> After(Action act)
            {
                view.Focus();
                desktop.Keys.Clear();
                act();
                return desktop.Keys;
            }

            // This computer has taken the other key and shows another window, as with Alt+Tab.
            Assert.Equal([$"+{code}", "+1D", "-1D", "up"], After(() =>
            {
                other.KeyPressQwerty(key, held);
                beside.Focus();
            }));

            // Elio has taken it.
            Assert.Equal([$"+{code}", "+1D", "-1D", $"-{code}"], After(() =>
            {
                other.KeyPressQwerty(key, held);
                other.KeyPressQwerty(PhysicalKey.T, held);
                other.KeyReleaseQwerty(key, RawInputModifiers.None);
            }));

            // These are for the desktop.
            Assert.Equal([$"+{code}", $"-{code}"], After(() =>
            {
                other.KeyPressQwerty(key, held);
                other.KeyReleaseQwerty(key, RawInputModifiers.None);
            }));
            Assert.Equal([$"+{code}", "+12", "up"], After(() =>
            {
                other.KeyPressQwerty(key, held);
                other.KeyPressQwerty(PhysicalKey.E, held);
                beside.Focus();
            }));
        }
        finally
        {
            view.Detach();
            other.Close();
        }
    });

    [Fact]
    public void ANoteInACornerOfADesktop_IsClosedOrAnswered_AndLeavesTheKeysWithTheDesktop() => app.Run(window =>
    {
        var pane = new RdpPane(new HostEntry { Name = "desktop" });
        var other = new Window { Content = pane.Frame, Width = 600, Height = 400 };
        other.Show(window.Window);
        var happened = new List<string>();
        object owner = new(), somebody = new();
        void Press(string tag)
        {
            window.Settle();
            window.Click(window.Find<Button>(tag, pane.Frame));
            window.Settle();
        }

        try
        {
            pane.View.Focus();
            Assert.Null(pane.NoteMessage);

            // One that only says something goes by itself, and can be closed before.
            pane.ShowNote(owner, "first", TimeSpan.FromMinutes(1), onClose: () => happened.Add("first closed"));
            Assert.Equal("first", pane.NoteMessage);
            window.Settle();
            Assert.Empty(window.All<Button>("note-action", pane.Frame));
            Press("note-close");
            Assert.Equal((null, "first closed"), (pane.NoteMessage, string.Join(", ", happened)));
            Assert.True(pane.View.IsFocused);

            // Its button does one thing, and that is not to close it.
            pane.ShowNote(owner, "second", TimeSpan.FromMinutes(1), "Do it", () => happened.Add("second done"), () => happened.Add("second closed"));
            Press("note-action");
            Assert.Equal((null, "first closed, second done"), (pane.NoteMessage, string.Join(", ", happened)));
            Assert.True(pane.View.IsFocused);

            // One without an end is there until its owner takes it away. Nobody else does.
            pane.ShowNote(owner, "third", null, "Cancel", () => { }, () => happened.Add("third closed"));
            window.Settle();
            Assert.Empty(window.All<Button>("note-close", pane.Frame));
            pane.HideNote(somebody);
            pane.HideNote(null);
            Assert.Equal("third", pane.NoteMessage);

            // The next one takes its place, and may be shown again from what it calls.
            pane.ShowNote(somebody, "fourth", null, onClose: () => pane.ShowNote(owner, "fifth", null));
            Assert.Equal("first closed, second done, third closed", string.Join(", ", happened));
            pane.HideNote(owner);
            Assert.Equal("fourth", pane.NoteMessage);
            pane.HideNote(somebody);
            Assert.Equal("fifth", pane.NoteMessage);
            pane.HideNote(owner);
            Assert.Null(pane.NoteMessage);
        }
        finally
        {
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
