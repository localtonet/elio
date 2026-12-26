using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>
/// FTP servers in the window: how one is added, what is asked before anything goes to it, how its files are opened, and that
/// nothing is offered there that needs a shell.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class FtpWindowTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-ftp-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    private static HostEntry Entry(FtpServer server, string user = FtpServer.User, FtpEncryption encryption = FtpEncryption.WhenOffered, string? folder = null) => new()
    {
        Name = "files-" + Unique(),
        Kind = HostKind.Ftp,
        Address = "127.0.0.1",
        Port = server.Port,
        User = user,
        Directory = folder,
        Ftp = FtpSettings.Stored(new FtpSettings { Encryption = encryption }),
        AutoReconnect = false,
    };

    // Has these servers in the list, with one password saved for all of them, for as long as the test takes.
    private void With(HostEntry[] hosts, string? saved, Action<WindowDriver, WorkspaceView> test) => app.Run(window =>
    {
        // Where the system keeps no key, as on a Linux without a keyring, the vault saves nothing that is typed in a
        // window until it has a password of its own.
        bool needsPassword = !AppServices.Vault.IsAvailable;
        if (needsPassword)
        {
            VaultPassword.CostOverride = (64, 1, 1);
            AppServices.Vault.SetPassword("only for these tests");
        }

        HostLibrary library = AppServices.Library;
        HashSet<Guid> before = [.. library.Hosts.Select(h => h.Id)];
        library.Hosts.AddRange(hosts);
        AppServices.SaveLibrary();
        if (saved is not null)
            foreach (HostEntry host in hosts) AppServices.Vault.Set(ServerSecrets.PasswordId(host), saved);
        WorkspaceView workspace = window.View.Workspace;
        window.Settle();
        try
        {
            test(window, workspace);
        }
        finally
        {
            // A test that failed may have left a question open.
            for (int left = 20; left > 0 && workspace.Tabs.Count > 0; left--)
            {
                while (window.Dialogs.Cancel()) window.Settle();
                _ = workspace.CloseActivePaneAsync();
                window.Settle();
            }

            foreach (HostEntry added in library.Hosts.Where(h => !before.Contains(h.Id)).ToList())
            {
                library.Hosts.Remove(added);
                foreach (Guid id in ServerSecrets.IdsOf(added.Id)) AppServices.Vault.Remove(id);
            }

            AppServices.SaveLibrary();
            if (needsPassword)
            {
                AppServices.Vault.Reset();
                VaultPassword.CostOverride = null;
            }
        }
    });

    // As it is after somebody has agreed to go without encryption.
    private static void Agreed(params FtpServer[] servers)
    {
        foreach (FtpServer server in servers) AppServices.KnownHosts.Trust("127.0.0.1", server.Port, "ftp", "no encryption");
    }

    private static Border Row(WindowDriver window, HostEntry server) => window.Find<Border>(server.Id, window.View.HostList);

    private static void UntilAsked(WindowDriver window, string title) =>
        window.Until(() => window.Dialogs.IsVisible && WindowDriver.Texts(window.Dialogs).Contains(title), $"the question \"{title}\"");

    private static bool Says(WindowDriver window, string part) => WindowDriver.Texts(window.Dialogs).Any(text => text.Contains(part, StringComparison.Ordinal));

    private static void Accept(WindowDriver window) => window.Click(window.Find<Button>("primary", window.Dialogs));

    // The file pane in front, once it lists these names in this folder of its server.
    private static FilesPane UntilListed(WindowDriver window, string folder, params string[] names)
    {
        FilesPane? Pane() => window.View.Workspace.CurrentTab?.Active as FilesPane;
        window.Until(
            () => Pane()?.View.Remote is { } panel && panel.CurrentPath == folder && names.SequenceEqual(panel.Rows.Select(r => r.Name).Order(StringComparer.Ordinal)),
            $"the files in {folder}. The panel says: {Pane()?.View.Remote.StatusText}");
        return Pane()!;
    }

    // ---- The form -------------------------------------------------------------------------------

    [Fact]
    public void OneIsAdded_WithWhatThereIsToSayAboutIt()
    {
        string name = "mirror-" + Unique();
        With([], null, (window, _) =>
        {
            window.Click(window.Find<Border>("welcome-add-server"));
            window.Settle();
            ComboBox kind = window.Find<ComboBox>("kind", window.Dialogs);
            Assert.Empty(window.All<ComboBox>("ftp-encryption", window.Dialogs));
            Assert.Equal("FTP", kind.Items[(int)HostKind.Ftp]);
            kind.SelectedIndex = (int)HostKind.Ftp;
            window.Settle();

            // No key opens it, no identity stands for it, and there is no terminal to say anything about.
            foreach (string gone in new[] { "key", "identity", "advanced", "jumps", "baud", "shared-folder" }) Assert.Empty(window.All<Control>(gone, window.Dialogs));
            TextBox port = window.Find<TextBox>("port", window.Dialogs), user = window.Find<TextBox>("user", window.Dialogs);
            Assert.Equal(("21", "anonymous"), (port.PlaceholderText, user.PlaceholderText));

            // The usual port follows the encryption, and one that somebody typed stays.
            ComboBox encryption = window.Find<ComboBox>("ftp-encryption", window.Dialogs);
            string open = L.T("Everyone on the way to the server can read the password and the files.");
            Assert.Equal(0, encryption.SelectedIndex);
            Assert.DoesNotContain(open, WindowDriver.Texts(window.Dialogs));
            encryption.SelectedIndex = 2;
            window.Settle();
            Assert.Equal("990", port.PlaceholderText);
            window.Type(port, "990");
            encryption.SelectedIndex = 3;
            window.Settle();
            Assert.Equal("21", port.Text);
            Assert.Contains(open, WindowDriver.Texts(window.Dialogs));
            window.Type(port, "2121");
            encryption.SelectedIndex = 1;
            window.Settle();
            Assert.Equal("2121", port.Text);
            Assert.DoesNotContain(open, WindowDriver.Texts(window.Dialogs));

            window.Type(window.Find<TextBox>("name", window.Dialogs), name);
            window.Type(window.Find<TextBox>("address", window.Dialogs), "ftp.example.invalid");
            window.Type(user, "ayşe");
            window.Type(window.Find<TextBox>("ftp-folder", window.Dialogs), " /srv/web ");
            ComboBox charset = window.Find<ComboBox>("ftp-charset", window.Dialogs);
            Assert.Equal((0, L.T("Automatic")), (charset.SelectedIndex, charset.Items[0]));
            charset.SelectedItem = "Windows-1254";
            Accept(window);
            window.Settle();

            HostEntry added = AppServices.Library.Hosts.Single(h => h.Name == name);
            Assert.Equal(
                (HostKind.Ftp, "ftp.example.invalid", 2121, "ayşe", "/srv/web", "Windows-1254", FtpEncryption.Required, false),
                (added.Kind, added.Address, added.Port, added.User, added.Directory, added.Charset, added.Ftp!.Encryption, added.AutoReconnect));
            Assert.Contains("FTPS · ayşe@ftp.example.invalid:2121", WindowDriver.Texts(Row(window, added)));

            // The form shows all of it again. With everything left to Elio, nothing is kept about it.
            window.Choose(Row(window, added), L.T("Edit"));
            window.Settle();
            encryption = window.Find<ComboBox>("ftp-encryption", window.Dialogs);
            charset = window.Find<ComboBox>("ftp-charset", window.Dialogs);
            Assert.Equal((1, "Windows-1254", "/srv/web"), (encryption.SelectedIndex, charset.SelectedItem, window.Find<TextBox>("ftp-folder", window.Dialogs).Text));
            encryption.SelectedIndex = 0;
            charset.SelectedIndex = 0;
            window.Type(window.Find<TextBox>("ftp-folder", window.Dialogs), " ");
            window.Type(window.Find<TextBox>("user", window.Dialogs), "Anonymous");
            window.Type(window.Find<TextBox>("port", window.Dialogs), "21");
            Accept(window);
            window.Settle();

            added = AppServices.Library.Hosts.Single(h => h.Name == name);
            Assert.Equal((HostKind.Ftp, 21, string.Empty, null, null, null), (added.Kind, added.Port, added.User, added.Directory, added.Charset, added.Ftp));
            Assert.Contains("FTP · ftp.example.invalid", WindowDriver.Texts(Row(window, added)));
        });
    }

    /// <summary>A path begins with a slash in every language. In a box that is turned around, that slash would be at its end.</summary>
    [Fact]
    public void ItsFolder_ReadsFromTheLeft() => app.Run(window =>
    {
        window.View.FlowDirection = FlowDirection.RightToLeft;
        _ = window.Dialogs.EditHostAsync(new HostEntry { Name = "files", Kind = HostKind.Ftp, Address = "ftp.example.invalid", Directory = "/srv/web" }, [], []);
        window.Settle();

        TextBox folder = window.Find<TextBox>("ftp-folder", window.Dialogs);
        Assert.Equal(("/srv/web", FlowDirection.LeftToRight), (folder.Text, folder.FlowDirection));
        Assert.Equal(FlowDirection.RightToLeft, window.Find<TextBox>("name", window.Dialogs).FlowDirection);
    });

    [Fact]
    public void AServerThatBecomesOne_BringsNeitherItsPasswordNorItsFolderAlong()
    {
        var host = new HostEntry { Name = "was-ssh-" + Unique(), Address = "files.example.invalid", User = "deploy", Charset = "Windows-1254" };
        With([host], "of the shell", (window, _) =>
        {
            window.Choose(Row(window, host), L.T("Edit"));
            window.Settle();
            window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex = (int)HostKind.Ftp;
            window.Settle();
            Assert.Equal("21", window.Find<TextBox>("port", window.Dialogs).Text);
            Assert.Equal(0, window.Find<ComboBox>("ftp-charset", window.Dialogs).SelectedIndex);
            Accept(window);
            window.Settle();

            HostEntry now = AppServices.Library.Hosts.Single(h => h.Id == host.Id);
            Assert.Equal((HostKind.Ftp, 21, "deploy", null), (now.Kind, now.Port, now.User, now.Charset));
            Assert.Null(AppServices.Vault.Get(ServerSecrets.PasswordId(now)));
            Assert.Equal("of the shell", AppServices.Vault.Get(now.Id));
        });
    }

    [Fact]
    public void ItsMenu_OffersFiles_AndNothingThatNeedsAShell()
    {
        using var server = new FtpServer();
        HostEntry host = Entry(server);
        With([host], null, (window, _) =>
        {
            Border row = Row(window, host);
            window.Click(row, MouseButton.Right);
            string[] entries = [.. row.ContextMenu!.Items.OfType<MenuItem>().Select(item => (string)item.Header!)];
            window.Press(PhysicalKey.Escape);

            // Whatever opens a server comes before Edit. What follows is the same for every kind.
            Assert.Equal(
                [L.T("Open files"), L.T("Open files with another server…"), L.T("Open selected side by side"), L.T("Edit")],
                entries[..(Array.IndexOf(entries, L.T("Edit")) + 1)]);
        });
    }

    [Fact]
    public void AMenuOnItsFiles_HasALineOnlyBetweenTwoEntries()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "x");
        HostEntry host = Entry(server);
        Agreed(server);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            FilesPane pane = UntilListed(window, "/", "a.txt");

            // Nothing can be packed or unpacked there, since both take a command on the server.
            foreach (FilePanel panel in new[] { pane.View.Local, pane.View.Remote })
            {
                ListBox list = window.Find<ListBox>("panel-list", panel);
                window.Click(list, MouseButton.Right);
                Control[] shown = [.. list.ContextMenu!.Items.OfType<Control>().Where(item => item.IsVisible)];
                window.Press(PhysicalKey.Escape);

                Assert.Equal(panel == pane.View.Local, shown.OfType<MenuItem>().Any(item => Equals(item.Header, L.T("Compress..."))));
                Assert.IsNotType<Separator>(shown[0]);
                Assert.IsNotType<Separator>(shown[^1]);
                Assert.DoesNotContain(shown.Zip(shown.Skip(1)), pair => pair is { First: Separator, Second: Separator });
            }
        });
    }

    // ---- What is asked --------------------------------------------------------------------------

    [Fact]
    public void WithoutEncryption_ItIsAskedAboutOnce_AndHearsNoNameBefore()
    {
        using var server = new FtpServer();
        server.Put("/srv/a.txt", "a");
        HostEntry host = Entry(server);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            UntilAsked(window, L.T("Connecting without encryption"));
            Assert.True(Says(window, host.Name));
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("USER", StringComparison.Ordinal) || c.StartsWith("PASS", StringComparison.Ordinal));

            // Turned down, the pane says why there is nothing in it.
            window.Press(PhysicalKey.Escape);
            var pane = (FilesPane)workspace.CurrentTab!.Active;
            window.Until(() => pane.View.Remote.StatusText == L.T("This server offers no encryption."), "the reason in the pane");
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("USER", StringComparison.Ordinal));

            window.Click(window.Find<Button>("panel-refresh", pane.View.Remote));
            UntilAsked(window, L.T("Connecting without encryption"));
            Accept(window);
            UntilListed(window, "/", "srv");

            // And not again in the next one.
            _ = workspace.OpenAsync(host);
            window.Until(() => workspace.Tabs.Count == 2, "the second tab");
            UntilListed(window, "/", "srv");
            Assert.False(window.Dialogs.IsVisible);
        });
    }

    [Fact]
    public void ACertificateNobodyVouchesFor_IsAskedAboutOnce_AndStandsOutWhenItChanges()
    {
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate };
        server.Put("/srv/a.txt", "a");
        HostEntry host = Entry(server);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            UntilAsked(window, L.T("Connecting for the first time"));
            Assert.True(Says(window, L.T("This device does not know who issued its certificate.")));
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("USER", StringComparison.Ordinal));
            Accept(window);
            UntilListed(window, "/", "srv");
            string shown = AppServices.KnownHosts.Fingerprint("127.0.0.1", server.Port)!;
            Assert.StartsWith("SHA256:", shown);

            // The connection for the transfers is the same server's, and needs no word from anybody.
            string here = Path.Combine(_folder, "b.txt");
            File.WriteAllText(here, "b");
            TransferJob job = ((FilesPane)workspace.CurrentTab!.Active).View.Queue.Upload([here], "/srv");
            window.Until(() => job.IsFinished, "the file to arrive");
            Assert.Equal((TransferState.Completed, "b"), (job.State, server.TextOf("/srv/b.txt")));
            Assert.False(window.Dialogs.IsVisible);

            AppServices.KnownHosts.Trust("127.0.0.1", server.Port, "rsa", "SHA256:another");
            _ = workspace.OpenAsync(host);
            UntilAsked(window, L.T("Host key changed"));
            Assert.True(Says(window, "SHA256:another"));
            window.Press(PhysicalKey.Escape);
            window.Until(() => workspace.CurrentTab!.Active is FilesPane pane && pane.View.Remote.StatusText == L.T("The server's certificate was not accepted."), "the reason in the pane");
        });
    }

    [Fact]
    public void AServerThatStopsEncrypting_IsAskedAboutAsADanger_AndOneThatBegins_AsANewOne()
    {
        using FtpServer plain = new(), encrypted = new() { Certificate = FtpServer.OwnCertificate };
        plain.Put("/a.txt", "a");
        encrypted.Put("/b.txt", "b");
        HostEntry stops = Entry(plain), begins = Entry(encrypted);
        With([stops, begins], FtpServer.Password, (window, workspace) =>
        {
            AppServices.KnownHosts.Trust("127.0.0.1", plain.Port, "rsa", "SHA256:of before");
            _ = workspace.OpenAsync(stops);
            UntilAsked(window, L.T("Encryption no longer offered"));
            Assert.DoesNotContain(plain.Commands, c => c.StartsWith("USER", StringComparison.Ordinal));
            window.Press(PhysicalKey.Escape);

            Agreed(encrypted);
            _ = workspace.OpenAsync(begins);
            UntilAsked(window, L.T("Connecting for the first time"));
            Accept(window);
            UntilListed(window, "/", "b.txt");
        });
    }

    // Where TLS was asked for there is nothing to agree to.
    [Fact]
    public void AServerThatHasToEncrypt_IsNotConnectedToWithout()
    {
        using var server = new FtpServer();
        HostEntry host = Entry(server, encryption: FtpEncryption.Required);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            Agreed(server);
            _ = workspace.OpenAsync(host);
            window.Until(() => workspace.CurrentTab?.Active is FilesPane pane && pane.View.Remote.StatusText == L.T("This server offers no encryption."), "the reason in the pane");
            Assert.False(window.Dialogs.IsVisible);
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("USER", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void APasswordThatIsRefused_IsAskedForAgain_AndTheOneThatWorksIsKept()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");
        HostEntry host = Entry(server);
        Agreed(server);
        With([host], "of last year", (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            window.Until(() => window.All<TextBox>("secret", window.Dialogs).Count == 1, "the question for the password");
            Assert.True(Says(window, "530"));
            Assert.True(Says(window, $"{FtpServer.User}@127.0.0.1"));
            Assert.Equal("of last year", AppServices.Vault.Get(ServerSecrets.PasswordId(host)));

            window.Type(window.Find<TextBox>("secret", window.Dialogs), FtpServer.Password);
            Accept(window);
            UntilListed(window, "/", "a.txt");
            Assert.Equal(FtpServer.Password, AppServices.Vault.Get(ServerSecrets.PasswordId(host)));
        });
    }

    [Fact]
    public void WithNothingSaved_ThePasswordIsAskedForFirst_AndWhereAnyoneIsLetInNobodyIsAsked()
    {
        using FtpServer server = new(), open = new();
        server.Put("/a.txt", "a");
        open.Put("/pub/b.txt", "b");
        HostEntry host = Entry(server), anyone = Entry(open, user: string.Empty);
        Agreed(server, open);
        With([host, anyone], null, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            window.Until(() => window.All<TextBox>("secret", window.Dialogs).Count == 1, "the question for the password");
            Assert.Empty(server.Commands);
            window.Press(PhysicalKey.Escape);
            window.Settle();
            Assert.Empty(workspace.Tabs);

            _ = workspace.OpenAsync(anyone);
            UntilListed(window, "/", "pub");
            Assert.Contains("USER anonymous", open.Commands);
            Assert.False(window.Dialogs.IsVisible);
        });
    }

    // ---- Its files ------------------------------------------------------------------------------

    [Fact]
    public void ItOpensInTheFolderThatWasAskedFor_OrInItsOwnWithTheReason()
    {
        using var server = new FtpServer();
        server.Put("/srv/web/index.html", "x");
        HostEntry there = Entry(server, folder: "/srv/web"), relative = Entry(server, folder: "srv"), gone = Entry(server, folder: "/srv/gone");
        Agreed(server);
        With([there, relative, gone], FtpServer.Password, (window, workspace) =>
        {
            window.Choose(Row(window, there), L.T("Open files"));
            UntilListed(window, "/srv/web", "index.html");

            _ = workspace.OpenFilesAsync(relative);
            window.Until(() => workspace.Tabs.Count == 2, "the second tab");
            UntilListed(window, "/srv", "web");

            _ = workspace.OpenAsync(gone);
            window.Until(() => workspace.Tabs.Count == 3, "the third tab");
            FilesPane pane = UntilListed(window, "/", "srv");
            window.Until(() => pane.View.Remote.StatusText.StartsWith("/srv/gone: ", StringComparison.Ordinal), "the reason");
        });
    }

    [Fact]
    public void ItIsSplit_ClosedAndBroughtBack_AsFiles()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");
        HostEntry host = Entry(server);
        Agreed(server);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            UntilListed(window, "/", "a.txt");

            window.Run(L.T("Split right"));
            Assert.Equal(2, workspace.CurrentTab!.AllPanes.Count());
            UntilListed(window, "/", "a.txt");
            Assert.All(workspace.CurrentTab.AllPanes, pane => Assert.IsType<FilesPane>(pane));

            foreach (int left in new[] { 1, 0 })
            {
                _ = workspace.CloseActivePaneAsync();
                window.Until(() => (workspace.CurrentTab?.AllPanes.Count() ?? 0) == left, "the pane to close");
            }

            window.Run(L.T("Reopen closed tab"));
            window.Until(() => workspace.Tabs.Count == 1, "the tab to come back");
            Assert.IsType<FilesPane>(Assert.Single(workspace.CurrentTab!.AllPanes));
            UntilListed(window, "/", "a.txt");
            Assert.False(window.Dialogs.IsVisible);
        });
    }

    [Fact]
    public void TwoOfThem_AreOpenedSideBySide_AndAFileGoesAcross()
    {
        using FtpServer first = new() { MostLogins = 1 }, second = new() { MostLogins = 1 };
        first.Put("/one.txt", "of the first");
        second.Put("/in/two.txt", "of the second");
        HostEntry one = Entry(first), two = Entry(second, folder: "/in");
        Agreed(first, second);
        With([one, two], FtpServer.Password, (window, _) =>
        {
            window.Choose(Row(window, one), L.T("Open files with another server…"));
            window.Type(window.Find<TextBox>("search", window.Dialogs), two.Name);
            Assert.Contains(two.Name, Assert.Single(window.PaletteRows()));
            window.Press(PhysicalKey.Enter);

            FilesPane pane = UntilListed(window, "/", "one.txt");
            Assert.Same(two, pane.Other);
            window.Until(() => pane.View.Local.CurrentPath == "/in" && pane.View.Local.Rows.Count == 1, "the files of the other one");

            // Each lets one user in only once, and looking around goes on meanwhile.
            TransferJob job = pane.View.Queue.Copy([pane.View.Remote.Rows[0].Remote!], "/in");
            window.Until(() => job.IsFinished, "the file to arrive");
            Assert.Equal((TransferState.Completed, "of the first"), (job.State, second.TextOf("/in/one.txt")));
            window.Until(() => pane.View.Local.Rows.Count == 2, "the file in the list");
            Assert.Equal((1, 1), (first.LoginCount, second.LoginCount));
        });
    }

    [Fact]
    public void ThePaneThatIsClosed_TakesItsLoginsWithIt()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");
        HostEntry host = Entry(server);
        Agreed(server);
        With([host], FtpServer.Password, (window, workspace) =>
        {
            _ = workspace.OpenAsync(host);
            UntilListed(window, "/", "a.txt");
            Assert.Equal(1, server.LoginCount);

            _ = workspace.CloseActivePaneAsync();
            window.Until(() => server.LoginCount == 0, "the login to end");
            Assert.Equal("QUIT", server.Commands[^1]);
        });
    }

    // What needs a terminal is not begun for it, and what asks for files takes it.
    [Fact]
    public void AServerOfAnotherKind_IsToldThatItHasNoFilesHere()
    {
        var telnet = new HostEntry { Name = "switch-" + Unique(), Kind = HostKind.Telnet, Address = "switch.example.invalid", Port = 23 };
        With([telnet], null, (window, workspace) =>
        {
            _ = workspace.OpenFilesAsync(telnet);
            UntilAsked(window, L.T("The file panel only opens for SSH and FTP servers."));
            Accept(window);
            Assert.Empty(workspace.Tabs);
        });
    }
}
