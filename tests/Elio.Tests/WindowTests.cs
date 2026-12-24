using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Starts the window as the app does and uses it the way a person would: clicks what is on it, types into its boxes
/// and reads what it shows. Controls are found by the tags the app gives them, and the texts looked for are asked of
/// <see cref="L"/>, so nothing here names a place on the screen or a language.
/// </summary>
/// <remarks>
/// No test here connects to anything. A server that is added is never opened, its address is one that names no
/// computer, and the commands of the palette that reach outside (among them the check for a new version) are only
/// ever looked at. The app's state may already hold what another test left in it, servers among them, so each test
/// looks only for what it made itself and takes that away again.
/// </remarks>
[Collection(WindowCollection.Name)]
public sealed class WindowTests(WindowFixture app)
{
    // Short and of this run only, for names that have to be found again among whatever else is there.
    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void TheWindow_IsBuiltAndShown() => app.Run(window =>
    {
        Assert.True(window.Window.IsVisible);
        Assert.Same(window.Window, TopLevel.GetTopLevel(window.View));

        // The server list and the workspace have been laid out, each with room of its own in the window.
        foreach (Control part in (Control[])[window.View.HostList, window.View.Workspace])
        {
            Assert.True(part.IsEffectivelyVisible);
            Assert.True(part.Bounds.Width > 0 && part.Bounds.Height > 0);
        }

        // Nothing lies over them: no dialog is open, and the lock screen is there but put away.
        Assert.False(window.Dialogs.IsVisible);
        Assert.Null(window.Dialogs.CurrentDialog);
        Assert.False(Assert.Single(window.Tagged<Border>("lock-screen")).IsVisible);

        // The ways in to everything else are there, and the empty workspace offers what to do first.
        foreach (string action in (string[])["settings", "sync", "workspaces", "keychain", "shortcuts", "palette"]) window.Find<Button>("footer-" + action);
        window.Find<Border>("welcome-add-server");
        window.Find<Border>("welcome-palette");
        Assert.Empty(window.View.Workspace.Tabs);
    });

    [Fact]
    public void ThePalette_OpensAndShowsOnlyWhatMatches()
    {
        var server = new HostEntry { Name = "palette-test-" + Unique(), Kind = HostKind.Ssh, Address = "palette-test.invalid", User = "nobody" };
        string shortcuts = L.T("Keyboard shortcuts");

        app.Run(window =>
        {
            AppServices.Library.Hosts.Add(server);
            try
            {
                window.Click(window.Find<Button>("footer-palette"));
                TextBox search = window.Find<TextBox>("search", window.Dialogs);
                Assert.True(search.IsFocused);

                // With nothing typed it lists commands, and what is typed leaves only what has it: a saved server by its name,
                Assert.True(window.PaletteRows().Count > 1);
                window.Type(search, server.Name);
                List<string> found = Assert.Single(window.PaletteRows());
                Assert.Contains(server.Name, found);

                // and a command by its own, with nothing listed that lacks what was typed.
                window.Type(search, shortcuts);
                List<List<string>> matches = window.PaletteRows();
                Assert.Contains(matches, row => row.Contains(shortcuts));
                Assert.All(matches, row => Assert.Contains(row, text => text.Contains(shortcuts, StringComparison.OrdinalIgnoreCase)));

                window.Type(search, "nothing-is-called-" + Unique());
                Assert.Empty(window.PaletteRows());

                // Escape puts it away, and nothing was run.
                window.Press(PhysicalKey.Escape);
                Assert.False(window.Dialogs.IsVisible);
                Assert.Null(window.Dialogs.CurrentDialog);
                Assert.Empty(window.View.Workspace.Tabs);
            }
            finally
            {
                AppServices.Library.Hosts.Remove(server);
            }
        });
    }

    [Fact]
    public void ThePalette_RunsTheCommandThatIsChosen() => app.Run(window =>
    {
        window.Run(L.T("Keyboard shortcuts"));

        // The palette is gone and the dialog the command opens is there in its place.
        Assert.Empty(window.All<TextBox>("search"));
        window.Find<Button>("shortcuts-reset", window.Dialogs);

        window.Press(PhysicalKey.Escape);
        Assert.False(window.Dialogs.IsVisible);
    });

    [Fact]
    public void AShortcut_WorksWithNoTabOpenAndFromTheSearchOverTheServers() => app.Run(window =>
    {
        RawInputModifiers primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        void PaletteComesUp()
        {
            window.Press(PhysicalKey.P, primary | RawInputModifiers.Shift);
            Assert.True(window.Find<TextBox>("search", window.Dialogs).IsFocused);
            window.Press(PhysicalKey.Escape);
            Assert.False(window.Dialogs.IsVisible);
        }

        // Nothing has the keyboard, as when Elio has just been started.
        Assert.Empty(window.View.Workspace.Tabs);
        window.Window.FocusManager?.Focus(null);
        PaletteComesUp();

        // The box over the server list has it, which is not in the workspace.
        TextBox servers = window.View.HostList.GetVisualDescendants().OfType<TextBox>().First();
        window.Click(servers);
        Assert.True(servers.IsFocused);
        PaletteComesUp();

        // What is typed there still goes into it, and is no shortcut.
        window.Type(servers, "p");
        Assert.Equal("p", servers.Text);
        Assert.False(window.Dialogs.IsVisible);
        servers.Text = string.Empty;
    });

    private static string Written(AppSettings settings) => JsonSerializer.Serialize(settings, CoreJsonContext.Default.AppSettings);

    [Fact]
    public void ASetting_IsChangedSavedAndThereWhenReadBack() => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        string before = Written(settings);
        (bool updates, string editor) = (settings.CheckForUpdates, settings.EditorCommand);
        string program = "editor-" + Unique();
        int saves = 0;
        void Count() => saves++;
        AppServices.SettingsChanged += Count;
        try
        {
            // Changed and then cancelled, nothing is kept.
            window.Click(window.Find<Button>("footer-settings"));
            CheckBox box = window.Find<CheckBox>("updates", window.Dialogs);
            Assert.Equal(updates, box.IsChecked);
            window.Click(box, fromLeft: 10);
            Assert.Equal(!updates, box.IsChecked);
            window.Click(window.All<Button>("secondary", window.Dialogs).Single(b => Equals(b.Content, L.T("Cancel"))));
            Assert.False(window.Dialogs.IsVisible);
            Assert.Equal(0, saves);
            Assert.Equal(before, Written(settings));

            // Changed and saved, it is in the settings the app uses and in the file.
            window.Click(window.Find<Button>("footer-settings"));
            window.Click(window.Find<CheckBox>("updates", window.Dialogs), fromLeft: 10);
            window.Type(window.Find<TextBox>("editor", window.Dialogs), program);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);
            Assert.Equal(1, saves);
            Assert.Equal(!updates, settings.CheckForUpdates);
            Assert.Equal(program, settings.EditorCommand);

            AppSettings onDisk = WindowDriver.Saved<AppSettings>("SettingsStore");
            Assert.NotSame(settings, onDisk);
            Assert.Equal(!updates, onDisk.CheckForUpdates);
            Assert.Equal(program, onDisk.EditorCommand);
            Assert.Equal(Written(settings), Written(onDisk));

            // The dialog shows it the next time it is opened.
            window.Click(window.Find<Button>("footer-settings"));
            Assert.Equal(!updates, window.Find<CheckBox>("updates", window.Dialogs).IsChecked);
            Assert.Equal(program, window.Find<TextBox>("editor", window.Dialogs).Text);
            window.Press(PhysicalKey.Escape);
            Assert.False(window.Dialogs.IsVisible);

            // And saving changed nothing that was not touched: with the two put back, the settings are what they were.
            (settings.CheckForUpdates, settings.EditorCommand) = (updates, editor);
            Assert.Equal(before, Written(settings));
        }
        finally
        {
            AppServices.SettingsChanged -= Count;
            (settings.CheckForUpdates, settings.EditorCommand) = (updates, editor);
            AppServices.SaveSettings();
        }
    });

    [Fact]
    public void TheSettings_DoNotWaitForTheFontsOfTheComputer_WhichAreAddedWhenTheyAreFound() => WithFonts((window, found, settings) =>
    {
        // Saved before they are found, the font stays the one that was chosen.
        window.Click(window.Find<Button>("footer-settings"));
        Assert.Equal("Consolas", window.Find<ComboBox>("font", window.Dialogs).SelectedItem);
        window.Click(window.Find<Button>("primary", window.Dialogs));
        Assert.False(window.Dialogs.IsVisible);
        Assert.Equal("Consolas", settings.FontFamily);

        window.Click(window.Find<Button>("footer-settings"));
        ComboBox font = window.Find<ComboBox>("font", window.Dialogs);
        found.SetResult(["Cascadia Mono", "Consolas", "Iosevka"]);
        window.Until(() => font.ItemCount == 4, "the fonts in the list");
        Assert.Equal("Consolas", font.SelectedItem);
    });

    [Fact]
    public void TheListOfFonts_OpenedBeforeTheyAreFound_HasAllOfThem() => WithFonts((window, found, settings) =>
    {
        window.Click(window.Find<Button>("footer-settings"));
        ComboBox font = window.Find<ComboBox>("font", window.Dialogs);

        // They are found only after the click has reached the list, which has them all from the moment it is open.
        font.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) => Task.Delay(100).ContinueWith(_ => found.SetResult(["Cascadia Mono", "Consolas", "Iosevka"]), TaskScheduler.Default),
            RoutingStrategies.Tunnel);
        int whenOpened = 0;
        font.DropDownOpened += (_, _) => whenOpened = font.ItemCount;
        window.Click(font);
        Assert.True(font.IsDropDownOpen);
        Assert.Equal(4, whenOpened);
        window.Settle();
        Assert.Equal([L.T("{0} (comes with Elio)", "JetBrains Mono"), "Cascadia Mono", "Consolas", "Iosevka"], font.GetRealizedContainers().Select(c => ((ComboBoxItem)c).Content));
        Assert.Equal("Consolas", font.SelectedItem);

        window.Click(font.ContainerFromIndex(3)!);
        Assert.False(font.IsDropDownOpen);
        window.Click(window.Find<Button>("primary", window.Dialogs));
        Assert.Equal("Iosevka", settings.FontFamily);
    });

    // A window whose computer takes as long to find its fonts as the test wants, with one of them in use.
    private void WithFonts(Action<WindowDriver, TaskCompletionSource<IReadOnlyList<string>>, AppSettings> test) => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        string? before = settings.FontFamily;
        try
        {
            settings.FontFamily = "Consolas";
            var found = new TaskCompletionSource<IReadOnlyList<string>>();
            window.Dialogs.InstalledFonts = () => found.Task;
            test(window, found, settings);
        }
        finally
        {
            settings.FontFamily = before;
            AppServices.SaveSettings();
        }
    });

    [Fact]
    public void AServer_IsAddedEditedAndRemoved() => app.Run(window =>
    {
        string name = "window-test-" + Unique();
        string renamed = name + "-renamed";
        HostLibrary library = AppServices.Library;
        Guid? made = null;
        try
        {
            // Without an address the dialog saves nothing, says what is missing, and stays.
            window.Click(window.Find<Border>("welcome-add-server"));
            window.Type(window.Find<TextBox>("name", window.Dialogs), name);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.True(window.Dialogs.IsVisible);
            Assert.Contains(L.T("An address, a user name and a valid port are required."), WindowDriver.Texts(window.Dialogs));
            Assert.DoesNotContain(library.Hosts, h => h.Name == name);

            // Filled in and saved, the server is in the library, in the list and in the file.
            window.Type(window.Find<TextBox>("address", window.Dialogs), "window-test.invalid");
            window.Type(window.Find<TextBox>("user", window.Dialogs), "tester");
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);

            HostEntry added = Assert.Single(library.Hosts, h => h.Name == name);
            made = added.Id;
            Assert.Equal(HostKind.Ssh, added.Kind);
            Assert.Equal("window-test.invalid", added.Address);
            Assert.Equal("tester", added.User);
            Assert.Contains(name, WindowDriver.Texts(window.Find<Border>(added.Id, window.View.HostList)));
            Assert.Contains(WindowDriver.Saved<HostLibrary>("HostStore").Hosts, h => h.Id == added.Id && h.Name == name);

            // Edited from its menu, it is the same server under its new name.
            window.Choose(window.Find<Border>(added.Id, window.View.HostList), L.T("Edit"));
            TextBox box = window.Find<TextBox>("name", window.Dialogs);
            Assert.Equal(name, box.Text);
            Assert.Equal("window-test.invalid", window.Find<TextBox>("address", window.Dialogs).Text);
            window.Type(box, renamed);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);

            HostEntry edited = Assert.Single(library.Hosts, h => h.Id == added.Id);
            Assert.Equal(renamed, edited.Name);
            Assert.Equal("window-test.invalid", edited.Address);
            Assert.Equal("tester", edited.User);
            Assert.Contains(renamed, WindowDriver.Texts(window.Find<Border>(added.Id, window.View.HostList)));
            Assert.Contains(WindowDriver.Saved<HostLibrary>("HostStore").Hosts, h => h.Id == added.Id && h.Name == renamed);

            // Removing it from its menu asks first, and answered with no it stays.
            window.Choose(window.Find<Border>(added.Id, window.View.HostList), L.T("Delete"));
            Assert.True(window.Dialogs.IsVisible);
            window.Click(window.Find<Button>("secondary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);
            Assert.Contains(library.Hosts, h => h.Id == added.Id);
            window.Find<Border>(added.Id, window.View.HostList);

            // Answered with yes it is gone from the library, from the list and from the file.
            window.Choose(window.Find<Border>(added.Id, window.View.HostList), L.T("Delete"));
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);

            Assert.DoesNotContain(library.Hosts, h => h.Id == added.Id);
            Assert.Empty(window.Tagged<Border>(added.Id, window.View.HostList));
            Assert.DoesNotContain(WindowDriver.Saved<HostLibrary>("HostStore").Hosts, h => h.Id == added.Id);
        }
        finally
        {
            // Whatever a failure left behind goes, and so does the note the library keeps of a server that was deleted.
            library.Hosts.RemoveAll(h => h.Name.StartsWith(name, StringComparison.Ordinal));
            if (made is Guid id) library.Deleted.Remove(id);
            AppServices.SaveLibrary();
        }
    });

    [Theory]
    [InlineData("Escape")]
    [InlineData("the close button")]
    [InlineData("the Cancel button")]
    [InlineData("the back button of a phone")]
    public void ADialog_ClosesWhenItIsCancelled(string with) => app.Run(window =>
    {
        // With no dialog open there is nothing to cancel, and going back is left to whoever asked.
        Assert.False(window.Dialogs.Cancel());

        Task<bool> answer = window.Dialogs.ConfirmAsync("A question", "Asked by a test.", "Yes");
        Assert.True(window.Dialogs.IsVisible);
        Assert.NotNull(window.Dialogs.CurrentDialog);
        Assert.False(answer.IsCompleted);

        switch (with)
        {
            case "Escape": window.Press(PhysicalKey.Escape); break;
            case "the close button": window.Click(window.Find<Button>("dialog-close", window.Dialogs)); break;
            case "the Cancel button": window.Click(window.Find<Button>("secondary", window.Dialogs)); break;
            default: Assert.True(window.Dialogs.Cancel()); break;
        }

        Assert.False(WindowDriver.Answer(answer));
        Assert.False(window.Dialogs.IsVisible);
        Assert.Null(window.Dialogs.CurrentDialog);
        Assert.Empty(window.Dialogs.Children);
    });

    [Fact]
    public void DialogsAskedForTogether_AreShownOneAfterTheOther() => app.Run(window =>
    {
        Task<bool> first = window.Dialogs.ConfirmAsync("The first question", "Asked by a test.", "Yes");
        Task<string?> second = window.Dialogs.AskTextAsync("The second question", "A name", null, "Go on");

        // Only the first is on show. The second waits for it to be answered.
        Assert.Contains("The first question", WindowDriver.Texts(window.Dialogs));
        Assert.DoesNotContain("The second question", WindowDriver.Texts(window.Dialogs));
        Assert.Empty(window.All<TextBox>("text"));

        window.Click(window.Find<Button>("primary", window.Dialogs));
        Assert.True(WindowDriver.Answer(first));
        Assert.False(second.IsCompleted);
        Assert.Contains("The second question", WindowDriver.Texts(window.Dialogs));
        Assert.DoesNotContain("The first question", WindowDriver.Texts(window.Dialogs));

        // Cancelled, the second gives nothing back, and with nothing left to show the dialogs are put away.
        window.Find<TextBox>("text", window.Dialogs);
        window.Press(PhysicalKey.Escape);
        Assert.Null(WindowDriver.Answer(second));
        Assert.False(window.Dialogs.IsVisible);
        Assert.Null(window.Dialogs.CurrentDialog);
    });
}
