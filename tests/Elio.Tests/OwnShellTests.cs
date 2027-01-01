using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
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

    // Picks a shell from "Edit" or "Delete" in that menu.
    private static void Pick(WindowDriver window, string entry, string shell)
    {
        Button button = window.Find<Button>("local-shell");
        window.Click(button, MouseButton.Right);
        MenuItem under = button.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, entry));
        window.Click(under);
        window.Settle();
        window.Click(under.Items.OfType<MenuItem>().Single(item => Equals(item.Header, shell)));
        window.Settle();
    }

    private static bool InTheList(WindowDriver window, HostEntry shell) => window.All<Border>(shell.Id, window.View.HostList).Count > 0;

    private static void Save(WindowDriver window)
    {
        window.Click(window.Find<Button>("primary", window.Dialogs));
        window.Settle();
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
            string[] expected = [.. AppServices.LocalShells.Select(s => s.Name), own.Name, L.T("Add a shell of your own"), L.T("Edit"), L.T("Delete")];

            // One from before there was a choice is in the list too, where it always was.
            Assert.True(InTheList(window, own));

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

    [Fact]
    public void AFolderOpensInTheDefaultShell_ForOneTabOnly()
    {
        var own = new HostEntry { Name = Unique(), Kind = HostKind.Local, Address = "elio-no-such-program", OnlyInMenu = true, Directory = AppContext.BaseDirectory };
        With([own], window =>
        {
            Guid? before = AppServices.Settings.DefaultShell;
            try
            {
                AppServices.Settings.DefaultShell = own.Id;
                string folder = Path.GetFullPath(Path.GetTempPath());
                AppServices.Launch(LaunchRequest.Parse(["--cwd", folder]));
                window.Until(() => window.View.Workspace.Tabs.Count == 1, "the folder");
                TerminalPane pane = Assert.IsType<TerminalPane>(Assert.Single(window.View.Workspace.Tabs[0].AllPanes));
                Assert.Same(own, pane.Host);
                Assert.Equal(folder, pane.StartDirectory);
                Assert.Equal(AppContext.BaseDirectory, own.Directory);

                window.View.OpenLocalShell();
                window.Until(() => window.View.Workspace.Tabs.Count == 2, "the usual shell");
                Assert.Null(Assert.IsType<TerminalPane>(Assert.Single(window.View.Workspace.Tabs[1].AllPanes)).StartDirectory);
            }
            finally
            {
                AppServices.Settings.DefaultShell = before;
            }
        });
    }

    [Fact]
    public void AFolderThatHasGone_OpensNoShell() => app.Run(window =>
    {
        AppServices.Launch(LaunchRequest.Parse(["--cwd", Path.Combine(Path.GetTempPath(), Unique())]));
        window.Until(() => window.Dialogs.IsVisible, "the missing folder");
        Assert.Empty(window.View.Workspace.Tabs);
    });

    private sealed class MenuEntry : ISystemRegistration
    {
        public bool IsRegistered { get; private set; }
        public void Register() => IsRegistered = true;
        public void Unregister() => IsRegistered = false;
    }

    [Fact]
    public void Settings_CanAddAndRemoveTheExplorerMenu() => app.Run(window =>
    {
        var menu = new MenuEntry();
        ISystemRegistration? before = AppServices.ExplorerMenu;
        try
        {
            AppServices.ExplorerMenu = menu;
            foreach (bool enable in new[] { true, false })
            {
                _ = window.View.ShowSettingsAsync();
                window.Settle();
                CheckBox item = window.Find<CheckBox>("open-here", window.Dialogs);
                Assert.Equal(!enable, item.IsChecked);
                item.IsChecked = enable;
                Assert.Equal(!enable, menu.IsRegistered);
                Save(window);
                Assert.Equal(enable, menu.IsRegistered);
            }
        }
        finally
        {
            AppServices.ExplorerMenu = before;
        }
    });

    [Fact]
    public void TheShellChosenInSettings_IsTheOneThatOpens()
    {
        if (AppServices.LocalShells.Count == 0) return;

        var own = new HostEntry { Name = "chosen " + Unique(), Kind = HostKind.Local, Address = "elio-no-such-program", OnlyInMenu = true };
        With([own], window =>
        {
            string first = AppServices.LocalShells[0].Name;
            HostListView list = window.View.HostList;
            try
            {
                Assert.Equal(first, list.DefaultShell!.Name);

                _ = window.View.ShowSettingsAsync();
                window.Settle();
                ComboBox choice = window.Find<ComboBox>("default-shell", window.Dialogs);
                Assert.Equal([.. AppServices.LocalShells.Select(s => s.Name), own.Name], choice.ItemsSource!.Cast<string>());
                Assert.Equal(0, choice.SelectedIndex);
                choice.SelectedIndex = choice.ItemCount - 1;
                Save(window);
                Assert.Equal(own.Id, AppServices.Settings.DefaultShell);

                Button button = window.Find<Button>("local-shell");
                Assert.Equal(L.T("Open local shell: {0}", own.Name), ToolTip.GetTip(button));
                window.Click(button);
                window.Until(() => window.View.Workspace.Tabs.Count == 1, "the tab of the shell");
                Assert.Same(own, Assert.Single(window.View.Workspace.Tabs[0].AllPanes).Host);
                window.View.OpenLocalShell();
                window.Until(() => window.View.Workspace.Tabs.Count == 2, "the second tab");
                Assert.Same(own, Assert.Single(window.View.Workspace.Tabs[1].AllPanes).Host);

                // One this computer does not have gives way to the first, and is not forgotten by saving the settings.
                Guid elsewhere = Guid.NewGuid();
                AppServices.Settings.DefaultShell = elsewhere;
                Assert.Equal(first, list.DefaultShell!.Name);
                _ = window.View.ShowSettingsAsync();
                window.Settle();
                Save(window);
                Assert.Equal(elsewhere, AppServices.Settings.DefaultShell);
            }
            finally
            {
                AppServices.Settings.DefaultShell = null;
                AppServices.SaveSettings();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShellOfTheUsersOwn_IsAddedFromThereAndFromThePalette_AndNotToTheServers(bool palette)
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
            Assert.False(window.Find<CheckBox>("shell-in-list", window.Dialogs).IsChecked);
            foreach (string place in new[] { "group", "tags", "notes" }) Assert.Empty(window.All<Control>(place, window.Dialogs));
            window.Type(window.Find<TextBox>("name", window.Dialogs), name);
            window.Type(window.Find<TextBox>("address", window.Dialogs), @"C:\JPSoft\TCC.exe");
            Save(window);

            HostEntry added = AppServices.Library.Hosts.Single(h => h.Name == name);
            Assert.Equal((HostKind.Local, @"C:\JPSoft\TCC.exe", true), (added.Kind, added.Address, added.OnlyInMenu));
            Assert.False(InTheList(window, added));
            window.Click(window.Find<Button>("other-shells"));
            window.Settle();
            Assert.Contains(name, Shells(window));
        });
    }

    [Fact]
    public void OneThatIsOnlyInTheMenu_IsChangedAndDeletedThere()
    {
        if (AppServices.LocalShells.Count == 0) return;

        var own = new HostEntry { Name = "tcc " + Unique(), Kind = HostKind.Local, Address = "elio-no-such-program", OnlyInMenu = true };
        With([own], window =>
        {
            // Not even a search finds it among the servers. The palette has everything that can be opened.
            TextBox search = window.View.HostList.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == L.T("Search servers"));
            Assert.False(InTheList(window, own));
            window.Type(search, own.Name);
            window.Settle();
            Assert.False(InTheList(window, own));
            search.Clear();
            Assert.True(window.Offers(own.Name));

            Pick(window, L.T("Edit"), own.Name);
            CheckBox listed = window.Find<CheckBox>("shell-in-list", window.Dialogs);
            Assert.False(listed.IsChecked);
            window.Click(listed);
            window.Settle();
            window.Find<ComboBox>("group", window.Dialogs);
            Save(window);
            Assert.True(InTheList(window, own));

            Pick(window, L.T("Delete"), own.Name);
            Assert.Contains(L.T("\"{0}\" will be deleted.", own.Name), WindowDriver.Texts(window.Dialogs));
            Save(window);
            Assert.DoesNotContain(AppServices.Library.Hosts, h => h.Id == own.Id);
            Assert.False(InTheList(window, own));
        });
    }

    /// <summary>Whoever goes by way of the servers wants it to be one of them.</summary>
    [Fact]
    public void OneThatIsAddedAsAServer_IsInTheListToo()
    {
        if (AppServices.LocalShells.Count == 0) return;

        string name = "bash " + Unique();
        With([], window =>
        {
            window.Run(L.T("Add server"));
            window.Settle();
            window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex = (int)HostKind.Local;
            window.Settle();
            Assert.True(window.Find<CheckBox>("shell-in-list", window.Dialogs).IsChecked);
            window.Find<ComboBox>("group", window.Dialogs);
            window.Type(window.Find<TextBox>("name", window.Dialogs), name);
            window.Type(window.Find<TextBox>("address", window.Dialogs), "elio-no-such-program");
            Save(window);

            HostEntry added = AppServices.Library.Hosts.Single(h => h.Name == name);
            Assert.False(added.OnlyInMenu);
            Assert.True(InTheList(window, added));
        });
    }
}
