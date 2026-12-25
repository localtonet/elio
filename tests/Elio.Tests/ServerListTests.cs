using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>The list of servers beside the terminals, hidden and brought back.</summary>
[Collection(WindowCollection.Name)]
public sealed class ServerListTests(WindowFixture app)
{
    private static Rect Place(WindowDriver window, Control control) => new(control.TranslatePoint(default, window.Window)!.Value, control.Bounds.Size);

    private static void PressTheShortcut(WindowDriver window)
    {
        if (OperatingSystem.IsMacOS()) window.Press(PhysicalKey.S, RawInputModifiers.Control | RawInputModifiers.Meta);
        else window.Press(PhysicalKey.J, RawInputModifiers.Control | RawInputModifiers.Shift);
        window.Settle();
    }

    [Fact]
    public void TheList_IsHiddenToGiveTheTerminalsItsRoom_AndBroughtBack() => app.Run(window =>
    {
        HostListView list = window.View.HostList;
        WorkspaceView workspace = window.View.Workspace;
        string hint = L.T("Double-click a server on the left to connect.");
        Rect beside = Place(window, workspace);

        void IsShown(bool shown)
        {
            window.Settle();
            Assert.Equal(shown, list.IsVisible);
            Assert.Equal(shown, !workspace.ServersHidden);
            Assert.Equal(shown ? beside : new Rect(window.Window.ClientSize), Place(window, workspace));
            Assert.Equal(shown ? 0 : 1, window.All<Button>("show-servers").Count);

            // It speaks of the list, so it is only there with it.
            Assert.Equal(shown, WindowDriver.Texts(workspace).Contains(hint));
        }

        IsShown(true);
        window.Click(window.Find<Button>("hide-servers"));
        IsShown(false);
        window.Click(window.Find<Button>("show-servers"));
        IsShown(true);

        PressTheShortcut(window);
        IsShown(false);
        PressTheShortcut(window);
        IsShown(true);

        window.Run(L.T("Server list on / off"));
        IsShown(false);
    });

    [EngineFact]
    public void WhoeverTypedIntoTheList_TypesIntoTheTerminalOnceItIsHidden() => app.Run(window =>
    {
        using var server = new GreetingServer();
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the connection");
        var pane = (TerminalPane)Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes);

        TextBox search = window.View.HostList.GetVisualDescendants().OfType<TextBox>().First();
        window.Click(search);
        Assert.True(search.IsFocused);
        PressTheShortcut(window);
        Assert.True(pane.View.IsFocused);

        // And goes on typing there when it comes back.
        PressTheShortcut(window);
        Assert.True(window.View.HostList.IsVisible);
        Assert.True(pane.View.IsFocused);
    });

    /// <summary>What the next start will find.</summary>
    private static bool SavedAsHidden()
    {
        AppServices.SaveLayout();
        return WindowDriver.Saved<SessionLayout>("LayoutStore").ServersHidden;
    }

    [Fact]
    public void WhereItIsHidden_ItIsSoInANewWindow_AndAtTheNextStart() => app.Run(first =>
    {
        Assert.False(SavedAsHidden());
        first.View.ShowServers(false);
        first.Settle();
        Assert.True(SavedAsHidden());

        // A window that is opened from this one shows what this one shows. The one worked in last is the one that counts.
        WindowDriver second = first.OpenAnother();
        Assert.False(second.View.HostList.IsVisible);
        second.View.ShowServers(true);
        Assert.False(SavedAsHidden());
        first.Window.Activate();
        first.Settle();
        Assert.True(SavedAsHidden());

        // Closed, the last of them leaves behind what it was like.
        Assert.True(second.CloseFromOutside());
        Assert.True(first.CloseFromOutside());
        Assert.True(WindowDriver.Saved<SessionLayout>("LayoutStore").ServersHidden);
    });
}
