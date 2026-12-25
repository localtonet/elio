using Avalonia.Controls;
using Avalonia.Input;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>The shells of this computer behind the button at the top of the server list, and those the user has added to them.</summary>
[Collection(WindowCollection.Name)]
public sealed class OwnShellTests(WindowFixture app)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    // Runs a test with these in the list, and takes them away again, with whatever the test added.
    private void With(HostEntry[] servers, Action<WindowDriver> test) => app.Run(window =>
    {
        HostLibrary library = AppServices.Library;
        HashSet<Guid> before = [.. library.Hosts.Select(h => h.Id)];
        library.Hosts.AddRange(servers);
        AppServices.SaveLibrary();
        window.Settle();
        try
        {
            test(window);
        }
        finally
        {
            library.Hosts.RemoveAll(h => !before.Contains(h.Id));
            AppServices.SaveLibrary();
        }
    });

    private static List<string> Shells(WindowDriver window)
    {
        ContextMenu menu = window.Find<Button>("local-shell").ContextMenu!;
        Assert.True(menu.IsOpen);
        return menu.Items.OfType<MenuItem>().Select(item => ((string)item.Header!).Replace("__", "_", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public void BesideTheShellsThatWereFound_AreThoseTheUserHasSaved()
    {
        if (AppServices.LocalShells.Count == 0) return;

        // Nothing is started: there is no such program.
        var own = new HostEntry { Name = "my_shell " + Unique(), Kind = HostKind.Local, Address = "elio-no-such-program" };
        var server = new HostEntry { Name = "not a shell", Kind = HostKind.Ssh, Address = "server-list.example.invalid", User = "nobody" };
        With([own, server], window =>
        {
            string[] expected = [.. AppServices.LocalShells.Select(s => s.Name), own.Name, L.T("Add a shell of your own")];

            // The arrow opens the menu, and so does the right button.
            window.Click(window.Find<Button>("other-shells"));
            window.Settle();
            Assert.Equal(expected, Shells(window));
            window.Press(PhysicalKey.Escape);
            window.Settle();
            window.Click(window.Find<Button>("local-shell"), MouseButton.Right);
            window.Settle();
            Assert.Equal(expected, Shells(window));

            window.Click(window.Find<Button>("local-shell").ContextMenu!.Items.OfType<MenuItem>().Single(item => ((string)item.Header!).StartsWith("my_", StringComparison.Ordinal)));
            window.Until(() => window.View.Workspace.Tabs.Count == 1, "the tab of the shell");
            Assert.Same(own, Assert.Single(window.View.Workspace.Tabs[0].AllPanes).Host);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShellOfTheUsersOwn_IsAddedFromThereAndFromThePalette(bool palette)
    {
        if (AppServices.LocalShells.Count == 0) return;

        string name = "4NT " + Unique();
        With([], window =>
        {
            if (palette) window.Run(L.T("Add a shell of your own"));
            else window.Choose(window.Find<Button>("local-shell"), L.T("Add a shell of your own"));
            window.Settle();

            // The form is that of a shell from the start, and asks for its command.
            Assert.Contains(L.T("Add a shell of your own"), WindowDriver.Texts(window.Dialogs));
            Assert.Equal((int)HostKind.Local, window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex);
            Assert.Empty(window.All<TextBox>("port", window.Dialogs));
            window.Type(window.Find<TextBox>("name", window.Dialogs), name);
            window.Type(window.Find<TextBox>("address", window.Dialogs), @"C:\JPSoft\TCC.exe");
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();

            HostEntry added = AppServices.Library.Hosts.Single(h => h.Name == name);
            Assert.Equal((HostKind.Local, @"C:\JPSoft\TCC.exe"), (added.Kind, added.Address));
            window.Click(window.Find<Button>("other-shells"));
            window.Settle();
            Assert.Contains(name, Shells(window));
        });
    }
}
