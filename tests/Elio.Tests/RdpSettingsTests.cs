using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>Where the user chooses how a remote desktop is shown and what it shares with this computer, and that this is what is asked for.</summary>
[Collection(WindowCollection.Name)]
public sealed class RdpSettingsTests(WindowFixture app)
{
    private static HostEntry Office(HostKind kind = HostKind.Rdp) =>
        new() { Name = "office-" + Guid.NewGuid().ToString("N")[..6], Kind = kind, Address = "127.0.0.1", Port = kind == HostKind.Ssh ? 22 : 3389, User = "bob" };

    // Runs a test with this server in the list and its password in the vault, and with a computer that lets it in.
    private void With(HostEntry host, RdpStandIn computer, Action<WindowDriver> test) => app.Run(window =>
    {
        IRdpConnector? before = RdpSupport.Connector;
        RdpSupport.Connector = computer;
        AppServices.Library.Hosts.Add(host);
        AppServices.Vault.Set(host.Id, "of bob");
        AppServices.SaveLibrary();
        window.Settle();
        try
        {
            test(window);
        }
        finally
        {
            RdpSupport.Connector = before;
            AppServices.Library.Hosts.RemoveAll(h => h.Id == host.Id);
            AppServices.SaveLibrary();
            AppServices.Vault.Remove(host.Id);
            while (window.View.Workspace.Tabs.Count > 0)
            {
                _ = window.View.Workspace.CloseActivePaneAsync();
                window.Settle();
            }
        }
    });

    private static HostEntry Saved(HostEntry host) => AppServices.Library.Hosts.Single(h => h.Id == host.Id);

    private static ComboBox Box(WindowDriver window, string tag) => window.Find<ComboBox>(tag, window.Dialogs);

    // Picks what the list has under this name.
    private static void Pick(WindowDriver window, string tag, string name)
    {
        ComboBox box = Box(window, tag);
        List<string> names = [.. box.Items.Cast<string>()];
        Assert.Contains(name, names);
        box.SelectedIndex = names.IndexOf(name);
    }

    private static string Picked(WindowDriver window, string tag) => (string)Box(window, tag).SelectedItem!;

    private static RdpPane Open(WindowDriver window, HostEntry host)
    {
        _ = window.View.Workspace.OpenAsync(host);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the desktop");
        window.Settle();
        return (RdpPane)window.View.Workspace.CurrentTab!.Active;
    }

    private static Border Tab(WindowDriver window) =>
        window.View.Workspace.GetVisualDescendants().OfType<Border>().Single(b => b.ContextMenu?.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "tab-desktop")) == true);

    [Fact]
    public void WhatIsChosenInTheServersForm_IsKept_AndIsWhatIsAskedFor()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn();
        With(host, computer, window =>
        {
            window.Choose(window.Find<Border>(host.Id, window.View.HostList), L.T("Edit"));
            window.Settle();

            // It is a form about a server first of all, and none of this is needed to connect.
            Assert.Empty(window.All<ComboBox>("desktop-quality", window.Dialogs));
            window.Click(window.Find<Button>("desktop-more", window.Dialogs));
            window.Settle();
            Pick(window, "desktop-quality", L.T("As little as possible, for a slow connection"));
            Pick(window, "desktop-size", "1280 × 1024");
            Pick(window, "desktop-sound", L.T("Play it on that computer"));
            Pick(window, "desktop-keyboard", "Türkçe (Q)");
            window.Find<CheckBox>("desktop-clipboard", window.Dialogs).IsChecked = false;
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();

            DesktopSettings kept = Assert.IsType<DesktopSettings>(Saved(host).Desktop);
            Assert.Equal((DesktopQuality.Least, 1280, 1024, null), (kept.Quality, kept.Width, kept.Height, kept.Scale));
            Assert.Equal((DesktopSound.There, true, 0x0000041Fu), (kept.Sound, kept.OwnClipboard, kept.KeyboardLayout));

            Open(window, Saved(host));
            RdpTarget asked = computer.Asked!;
            Assert.Equal((1280, 1024), (asked.Width, asked.Height));
            Assert.Equal((DesktopQuality.Least, DesktopSound.There, false, 0x0000041Fu), (asked.Quality, asked.Sound, asked.Clipboard, asked.KeyboardLayout));

            // The form shows it all again, without being asked to, and nothing is lost when it is only saved.
            window.Choose(window.Find<Border>(host.Id, window.View.HostList), L.T("Edit"));
            window.Settle();
            Assert.Equal("1280 × 1024", Picked(window, "desktop-size"));
            Assert.Equal("Türkçe (Q)", Picked(window, "desktop-keyboard"));
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.True(DesktopSettings.Same(kept, Saved(host).Desktop));
        });
    }

    [Fact]
    public void WithoutAChoice_TheDesktopHasSoundAndSharesTheClipboard()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn();
        With(host, computer, window =>
        {
            Open(window, host);
            RdpTarget asked = computer.Asked!;
            Assert.Equal((DesktopQuality.Automatic, DesktopSound.Here, true, null), (asked.Quality, asked.Sound, asked.Clipboard, asked.KeyboardLayout));
        });
    }

    [Fact]
    public void WhatIsNotOnTheLists_IsShownAsItIs_AndStays()
    {
        HostEntry host = Office();
        host.Desktop = new DesktopSettings { Width = 1111, Height = 777, Scale = 115, KeyboardLayout = 0x48E };
        With(host, new RdpStandIn(), window =>
        {
            window.Choose(window.Find<Border>(host.Id, window.View.HostList), L.T("Edit"));
            window.Settle();
            Assert.Equal(("1111 × 777", "115%", "0000048E"), (Picked(window, "desktop-size"), Picked(window, "desktop-scale"), Picked(window, "desktop-keyboard")));
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.True(DesktopSettings.Same(host.Desktop, Saved(host).Desktop));
        });
    }

    [Fact]
    public void AServersForm_SaysNothingOfADesktop_AndLeavesWhatWasChosenForIt()
    {
        HostEntry host = Office(HostKind.Ssh);
        host.Desktop = new DesktopSettings { Quality = DesktopQuality.Everything };
        With(host, new RdpStandIn(), window =>
        {
            window.Choose(window.Find<Border>(host.Id, window.View.HostList), L.T("Edit"));
            window.Settle();
            Assert.Empty(window.All<Button>("desktop-more", window.Dialogs));
            window.Type(window.Find<TextBox>("name", window.Dialogs), "renamed");
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();

            Assert.Equal("renamed", Saved(host).Name);
            Assert.Equal(DesktopQuality.Everything, Saved(host).Desktop?.Quality);
        });
    }

    [Fact]
    public void ADesktopThatIsOpen_TakesUpItsSizeAtOnce_AndTheRestWhenItIsConnectedAgain()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn { Scales = true };
        With(host, computer, window =>
        {
            RdpPane pane = Open(window, host);
            pane.View.AskForDesktop();
            RdpStandIn.Desktop first = computer.Open!;

            window.Choose(Tab(window), L.T("Picture, sound and keyboard"));
            window.Settle();
            Assert.Contains(host.Name, WindowDriver.Texts(window.Dialogs));
            Pick(window, "desktop-size", "1920 × 1080");
            Pick(window, "desktop-scale", "125%");
            window.Click(window.Dialogs.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, L.T("Save"))));
            window.Settle();
            pane.View.AskForDesktop();

            Assert.Equal((1920, 1080, 125), first.Sizes[^1]);
            Assert.Same(first, computer.Open);
            Assert.Equal((1920, 125), (Saved(host).Desktop?.Width, Saved(host).Desktop?.Scale));

            window.Choose(Tab(window), L.T("Picture, sound and keyboard"));
            window.Settle();
            Assert.Equal("125%", Picked(window, "desktop-scale"));
            Pick(window, "desktop-quality", L.T("Everything, as on the computer itself"));
            window.Click(window.Find<Button>("save-reconnect", window.Dialogs));
            window.Until(() => computer.Open != first && window.View.Workspace.LiveConnections == 1, "the desktop to be connected again");

            Assert.True(first.Completion.IsCompleted);
            Assert.Equal(DesktopQuality.Everything, computer.Asked!.Quality);
            Assert.Equal((1920, 1080, 125), computer.Asked.Scaled);
            Assert.Same(pane, window.View.Workspace.CurrentTab!.Active);
        });
    }

    [Fact]
    public void ADesktopThatWasClosed_IsOfferedNoConnectionInTheForm()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn();
        With(host, computer, window =>
        {
            RdpPane pane = Open(window, host);
            computer.Open!.End();
            window.Until(() => pane.StatusMessage == L.T("Connection closed."), "the pane to say that it is over");

            window.Choose(Tab(window), L.T("Picture, sound and keyboard"));
            window.Settle();
            Assert.Empty(window.All<Button>("save-reconnect", window.Dialogs));
            Pick(window, "desktop-quality", L.T("Without the wallpaper and animations"));
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.Equal(DesktopQuality.Plain, Saved(host).Desktop?.Quality);

            // What was chosen counts for the connection that is made from the pane after that.
            window.Click(window.Find<Button>("pane-action"));
            window.Until(() => window.View.Workspace.LiveConnections == 1, "the desktop to be connected again");
            Assert.Equal(DesktopQuality.Plain, computer.Asked!.Quality);
        });
    }

    [Fact]
    public void WhatIsChosenAndThenCancelled_ChangesNothing()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn();
        With(host, computer, window =>
        {
            Open(window, host);
            window.Choose(Tab(window), L.T("Picture, sound and keyboard"));
            window.Settle();
            Pick(window, "desktop-quality", L.T("Everything, as on the computer itself"));
            window.Click(window.Dialogs.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, L.T("Cancel"))));
            window.Settle();

            Assert.Null(Saved(host).Desktop);
            Assert.Single(computer.Tried);
        });
    }

    [Fact]
    public void CtrlAltDel_IsSentFromTheTabsMenu_AndForCtrlAltEnd()
    {
        HostEntry host = Office();
        var computer = new RdpStandIn();
        With(host, computer, window =>
        {
            RdpPane pane = Open(window, host);
            window.Choose(Tab(window), L.T("Send Ctrl+Alt+Del"));
            window.Settle();
            Assert.Equal(["key 1D", "key 38", "key E053"], computer.Open!.Typed);

            computer.Open.Typed.Clear();
            pane.View.Focus();
            window.Press(PhysicalKey.End, RawInputModifiers.Control | RawInputModifiers.Alt);
            window.Press(PhysicalKey.End);
            Assert.Equal(["key E053", "key E04F"], computer.Open.Typed);
        });
    }

    [EngineFact]
    public void ATerminalsTab_OffersNoneOfThis() => app.Run(window =>
    {
        using var server = new GreetingServer();
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the connection");
        window.Settle();

        Border tab = Tab(window);
        window.Click(tab, MouseButton.Right);
        Assert.True(tab.ContextMenu!.IsOpen);
        foreach (string of in new[] { "tab-desktop", "tab-attention" })
            Assert.False(tab.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, of)).IsVisible);
        tab.ContextMenu.Close();
        _ = window.View.Workspace.CloseActivePaneAsync();
        window.Settle();
    });
}
