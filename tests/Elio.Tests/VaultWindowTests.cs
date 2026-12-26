using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Elio.Core;
using Elio.Sync;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The vault's own password as the user meets it: set, changed and taken away from the palette, and asked for when
/// Elio starts. What the vault itself does with it is tested in <see cref="VaultPasswordTests"/>.
/// </summary>
/// <remarks>
/// The app has one vault for as long as it runs, and other tests may use it too, so each test leaves it without a
/// password. Which system keeps its key depends on where the tests run and on which test asked for the vault first:
/// on a Linux without a keyring none does, and there the vault keeps the password it was given.
/// </remarks>
[Collection(WindowCollection.Name)]
public sealed class VaultWindowTests : IDisposable
{
    private const string First = "correct horse battery";
    private const string Second = "a different long one";

    private readonly WindowFixture _app;
    private readonly bool _systemKeepsTheKey = AppServices.Vault.IsAvailable;
    private readonly Guid _server = Guid.NewGuid();

    public VaultWindowTests(WindowFixture app)
    {
        _app = app;
        VaultPassword.CostOverride = (64, 1, 1);
        Assert.False(AppServices.Vault.PasswordEnabled);
        AppServices.Vault.Set(_server, "the server's own password");
    }

    public void Dispose()
    {
        // An empty vault in place of one that still has a password: nothing but these tests has put anything in it.
        if (AppServices.Vault.PasswordEnabled) AppServices.Vault.Reset();
        else AppServices.Vault.Remove(_server);
        VaultPassword.CostOverride = null;
    }

    // Fills in the form that is up, one box after the other, and confirms it.
    private static void Answer(WindowDriver window, params string[] values)
    {
        for (int i = 0; i < values.Length; i++) window.Type(window.Find<TextBox>("credential-" + i, window.Dialogs), values[i]);
        Assert.Empty(window.All<TextBox>("credential-" + values.Length, window.Dialogs));
        window.Click(window.Find<Button>("primary", window.Dialogs));
    }

    // Waits for a message, which is what each of these windows ends with, and puts it away.
    private static void ReadMessage(WindowDriver window, string text)
    {
        window.Until(() => WindowDriver.Texts(window.Dialogs).Any(shown => shown.Contains(text, StringComparison.Ordinal)), $"the message \"{text}\"");
        window.Click(window.Find<Button>("primary", window.Dialogs));
        Assert.False(window.Dialogs.IsVisible);
    }

    private static void SetPassword(WindowDriver window, string password)
    {
        window.Run(L.T("Set a password for the vault"));
        Answer(window, password, password);
        ReadMessage(window, L.T("The vault has a password now. Elio asks for it each time it starts."));
        Assert.True(AppServices.Vault.PasswordEnabled);
    }

    [Fact]
    public void ThePassword_IsSetChangedAndTakenAwayFromThePalette() => _app.Run(window =>
    {
        Vault vault = AppServices.Vault;
        string set = L.T("Set a password for the vault"), change = L.T("Change the vault's password"), remove = L.T("Remove the vault's password");
        Assert.False(window.Offers(change));
        Assert.False(window.Offers(remove));

        // Too short, or typed differently the second time, it is not taken, and the vault stays as it was.
        foreach ((string typed, string again) in ((string, string)[])[("short", "short"), (First, Second)])
        {
            window.Run(set);
            Answer(window, typed, again);
            ReadMessage(window, L.T("The two passwords must match and be at least {0} characters.", Vault.MinPasswordLength));
            Assert.False(vault.PasswordEnabled);
        }

        // Set, it is the vault's password, what was saved is still there, and the palette offers what can be done now.
        SetPassword(window, First);
        Assert.True(vault.IsPassword(First));
        Assert.Equal("the server's own password", vault.Get(_server));
        Assert.False(window.Offers(set));

        // An unlocked Elio left alone is not enough to change it or to take it away: both ask for the one it has.
        window.Run(change);
        Answer(window, "not the password", Second, Second);
        ReadMessage(window, L.T("That is not the vault's password."));
        Assert.True(vault.IsPassword(First));

        window.Run(change);
        Answer(window, First, Second, Second);
        ReadMessage(window, L.T("The vault's password was changed."));
        Assert.True(vault.IsPassword(Second));
        Assert.False(vault.IsPassword(First));

        window.Run(remove);
        Answer(window, First);
        ReadMessage(window, L.T("That is not the vault's password."));
        Assert.True(vault.PasswordEnabled);

        window.Run(remove);
        Answer(window, Second);
        ReadMessage(window, _systemKeepsTheKey ? L.T("The vault's password was removed.") : L.T("This system has nowhere else to keep the vault's key, so the password stays."));
        Assert.Equal(!_systemKeepsTheKey, vault.PasswordEnabled);
        Assert.Equal("the server's own password", vault.Get(_server));
    });

    /// <summary>
    /// The tabs of last time come back once the vault is open. Closed before that, Elio saved that it had none.
    /// </summary>
    [EngineFact]
    public void ClosedAtTheQuestionForThePassword_ElioKeepsTheTabsOfLastTime() => _app.Run(window =>
    {
        List<TabLayout> Tabs() => WindowDriver.Saved<SessionLayout>("LayoutStore").Tabs;

        using var server = new GreetingServer();
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the connection");
        SetPassword(window, First);
        AppServices.SaveLayout();
        Assert.Equal(server.Entry.Id, Assert.Single(Tabs()).Root.HostId);
        window.Window.CloseWithoutAsking();
        window.Settle();

        // The next start, which is given up.
        WindowDriver.ShutTheVault();
        var next = new MainWindow();
        next.Show();
        var again = new WindowDriver(next);
        _ = next.View.OpenVaultThenRestoreAsync();
        again.Settle();
        Assert.Contains(L.T("Unlock the vault"), WindowDriver.Texts(again.Dialogs));
        Assert.True(again.CloseFromOutside());
        Assert.Equal(server.Entry.Id, Assert.Single(Tabs()).Root.HostId);

        // Once the question is answered, what is open counts again.
        var last = new MainWindow();
        last.Show();
        var driver = new WindowDriver(last);
        Task start = last.View.OpenVaultThenRestoreAsync();
        driver.Settle();
        Answer(driver, First);
        driver.Until(() => start.IsCompleted, "the vault to open");
        AppServices.SaveLayout();
        Assert.Empty(Tabs());
    });

    [Fact]
    public void AtTheStart_ThePasswordIsAskedForUntilItIsRight() => _app.Run(window =>
    {
        Vault vault = AppServices.Vault;
        SetPassword(window, First);
        WindowDriver.ShutTheVault();
        Assert.True(vault.IsLocked);

        Task start = window.View.OpenVaultThenRestoreAsync();
        window.Settle();
        Assert.Contains(L.T("Unlock the vault"), WindowDriver.Texts(window.Dialogs));

        // A wrong one is said to be wrong, and asked for again.
        Answer(window, "not the password");
        window.Until(() => WindowDriver.Texts(window.Dialogs).Any(text => text.Contains(L.T("That is not the vault's password."), StringComparison.Ordinal)), "the question to come back");
        Assert.True(vault.IsLocked);
        Assert.False(start.IsCompleted);

        // Enter is as good as the button.
        window.Type(window.Find<TextBox>("credential-0", window.Dialogs), First);
        window.Press(PhysicalKey.Enter);
        window.Until(() => start.IsCompleted, "the vault to open");
        Assert.True(start.IsCompletedSuccessfully);
        Assert.False(window.Dialogs.IsVisible);
        Assert.False(vault.IsLocked);
        Assert.Equal("the server's own password", vault.Get(_server));
    });

    /// <summary>
    /// A phone can need ten seconds to make the key from the password. With the form gone meanwhile it looked as if the
    /// vault were open, and a server opened then asked for the password that was saved for it.
    /// </summary>
    [Fact]
    public void WhileThePasswordIsTried_TheFormStaysUp() => _app.Run(window =>
    {
        var tries = new List<(string Typed, TaskCompletionSource<string?> Verdict)>();
        Task<CredentialAnswer?> Ask() => window.Dialogs.AskCredentialsAsync("Title", "Note", [new CredentialField("Password", Secret: true)], false, false, "Go", check: typed =>
        {
            tries.Add((typed[0], new TaskCompletionSource<string?>()));
            return tries[^1].Verdict.Task;
        });
        Button Go() => window.Find<Button>("primary", window.Dialogs);

        Task<CredentialAnswer?> answer = Ask();
        window.Settle();
        Answer(window, "one");
        Assert.False(Go().IsEnabled);
        window.Find<TextBox>("credential-0", window.Dialogs).Focus();
        window.Press(PhysicalKey.Enter);
        Assert.Equal("one", Assert.Single(tries).Typed);
        Assert.False(answer.IsCompleted);

        // Wrong: it says so, and what is typed next takes the place of what was typed before.
        tries[0].Verdict.SetResult("That was wrong.");
        window.Settle();
        Assert.Contains("That was wrong.", WindowDriver.Texts(window.Dialogs));
        Assert.DoesNotContain("Note", WindowDriver.Texts(window.Dialogs));
        TextBox box = window.Find<TextBox>("credential-0", window.Dialogs);
        Assert.True(Go().IsEnabled && box.IsFocused);
        Assert.Equal("one", box.SelectedText);

        Answer(window, "two");
        tries[1].Verdict.SetResult(null);
        window.Until(() => answer.IsCompleted, "the answer");
        Assert.Equal("two", Assert.Single(answer.Result!.Values));
        Assert.False(window.Dialogs.IsVisible);

        // Nobody has to wait for it.
        answer = Ask();
        window.Settle();
        Answer(window, "three");
        window.Press(PhysicalKey.Escape);
        window.Until(() => answer.IsCompleted, "the form to go");
        Assert.Null(answer.Result);
        tries[2].Verdict.SetResult(null);
        window.Settle();
        Assert.False(window.Dialogs.IsVisible);
    });

    /// <summary>
    /// The settings name the folder, and lead to a password that opens the vault wherever that folder is taken. Only
    /// Windows binds a key that has a password to the computer as well, so only there is something to choose.
    /// </summary>
    [WindowsFact]
    public void TheSettings_SayWhereEverythingIs_AndLeadToAPasswordThatOpensItElsewhere() => _app.Run(window =>
    {
        Vault vault = AppServices.Vault;
        string onlyHere = L.T("The saved passwords in it open only for you on this computer. With a password of its own, the vault can open on other computers too.");
        string everywhere = L.T("The saved passwords in it open on any computer, with the vault's password.");
        window.Run(L.T("Settings"));
        Assert.Equal(ElioPaths.DataDirectory, window.Find<TextBox>("data-folder", window.Dialogs).Text);
        Assert.Contains(onlyHere, WindowDriver.Texts(window.Dialogs));

        Button set = window.Find<Button>("vault-password", window.Dialogs);
        Assert.Equal(L.T("Save and set a password for the vault…"), set.Content);
        window.Click(set);
        window.Settle();
        Assert.Contains(L.T("Set a password for the vault"), WindowDriver.Texts(window.Dialogs));

        CheckBox elsewhere = window.Find<CheckBox>("vault-elsewhere", window.Dialogs);
        Assert.False(elsewhere.IsChecked);
        window.Click(elsewhere);
        Answer(window, First, First);
        ReadMessage(window, L.T("The vault has a password now. Elio asks for it each time it starts."));
        Assert.True(vault.OpensElsewhere);
        Assert.Equal("the server's own password", vault.Get(_server));

        window.Run(L.T("Settings"));
        Assert.Contains(everywhere, WindowDriver.Texts(window.Dialogs));
        Assert.DoesNotContain(onlyHere, WindowDriver.Texts(window.Dialogs));
        Assert.Empty(window.All<Button>("vault-password", window.Dialogs));
        window.Press(PhysicalKey.Escape);

        // Changed, it opens where it did before, unless that is changed with it.
        window.Run(L.T("Change the vault's password"));
        elsewhere = window.Find<CheckBox>("vault-elsewhere", window.Dialogs);
        Assert.True(elsewhere.IsChecked);
        window.Click(elsewhere);
        Answer(window, First, Second, Second);
        ReadMessage(window, L.T("The vault's password was changed."));
        Assert.False(vault.OpensElsewhere);
        Assert.True(vault.IsPassword(Second));
        Assert.True(window.Offers(L.T("Open Elio's data folder")));
    });

    [Fact]
    public void AtTheStart_SayingNoLeavesTheVaultShut_AndAnEmptyOneCanTakeItsPlace() => _app.Run(window =>
    {
        Vault vault = AppServices.Vault;
        string unlock = L.T("Unlock the vault"), empty = L.T("Start an empty vault");
        SetPassword(window, First);
        Assert.False(window.Offers(unlock));
        Assert.False(window.Offers(empty));
        WindowDriver.ShutTheVault();

        // Elio starts all the same, and the servers find nothing saved.
        Task start = window.View.OpenVaultThenRestoreAsync();
        window.Settle();
        window.Press(PhysicalKey.Escape);
        window.Until(() => start.IsCompleted, "the start to go on");
        Assert.True(start.IsCompletedSuccessfully);
        Assert.False(window.Dialogs.IsVisible);
        Assert.True(vault.IsLocked);
        Assert.Null(vault.Get(_server));

        // It can be opened later, from the palette.
        window.Run(unlock);
        Answer(window, First);
        window.Until(() => !vault.IsLocked, "the vault to open");
        Assert.Equal("the server's own password", vault.Get(_server));

        // With the password lost, an empty vault asks before it takes the old one's place, and keeps its files.
        WindowDriver.ShutTheVault();
        window.Run(empty);
        window.Click(window.Find<Button>("secondary", window.Dialogs));
        Assert.True(vault.PasswordEnabled);
        window.Run(empty);
        window.Click(window.Find<Button>("primary", window.Dialogs));
        Assert.False(window.Dialogs.IsVisible);
        Assert.False(vault.PasswordEnabled);
        Assert.False(vault.IsLocked);
        Assert.Null(vault.Get(_server));
    });

    // The password is typed into the window, as at a start.
    private static void Open(WindowDriver window, string password)
    {
        Task<bool> open = window.View.OpenVaultAsync();
        window.Settle();
        Answer(window, password);
        window.Until(() => open.IsCompleted, "the vault to open");
        Assert.True(open.GetAwaiter().GetResult());
    }

    [Fact]
    public void AServerDeletedWhileTheVaultIsShut_LeavesNothingInItOnceItIsOpened() => _app.Run(window =>
    {
        HostLibrary library = AppServices.Library;
        Vault vault = AppServices.Vault;
        var host = new HostEntry { Name = "to-be-deleted", Address = "gone.example.invalid", User = "root" };
        try
        {
            library.Hosts.Add(host);
            AppServices.SaveLibrary();
            foreach (Guid id in ServerSecrets.IdsOf(host.Id)) vault.Set(id, "a secret of its own");
            SetPassword(window, First);
            WindowDriver.ShutTheVault();
            window.Settle();

            // Nobody has to open the vault to delete something.
            window.Choose(window.Find<Border>(host.Id, window.View.HostList), L.T("Delete"));
            window.Click(window.Find<Button>("primary", window.Dialogs));
            Assert.False(window.Dialogs.IsVisible);
            Assert.True(vault.IsLocked);
            Assert.DoesNotContain(library.Hosts, h => h.Id == host.Id);

            Open(window, First);

            Assert.All(ServerSecrets.IdsOf(host.Id), id => Assert.Null(vault.Get(id)));
            Assert.Equal("the server's own password", vault.Get(_server));
        }
        finally
        {
            library.Hosts.RemoveAll(h => h.Id == host.Id);
            library.Deleted.Remove(host.Id);
            AppServices.SaveLibrary();
        }
    });

    [Fact]
    public void AServerDeletedOnAnotherDevice_TakesItsPasswordWithIt_AlsoWherePasswordsAreNotSynced() => _app.Run(window =>
    {
        HostLibrary library = AppServices.Library;
        var host = new HostEntry { Name = "to-be-deleted", Address = "gone.example.invalid", User = "root", ModifiedUtc = DateTime.UtcNow.AddDays(-1) };
        try
        {
            library.Hosts.Add(host);
            AppServices.SaveLibrary();
            foreach (Guid id in ServerSecrets.IdsOf(host.Id)) AppServices.Vault.Set(id, "a secret of its own");
            SyncDocument there = SyncCoordinator.Snapshot(withSecrets: false);
            there.Hosts.RemoveAll(h => h.Id == host.Id);
            there.Deleted[host.Id] = DateTime.UtcNow;

            AppServices.Sync.Put(SyncMerge.Merge(SyncCoordinator.Snapshot(withSecrets: false), there, DateTime.UtcNow), withSecrets: false);

            Assert.DoesNotContain(library.Hosts, h => h.Id == host.Id);
            Assert.All(ServerSecrets.IdsOf(host.Id), id => Assert.Null(AppServices.Vault.Get(id)));
            Assert.Equal("the server's own password", AppServices.Vault.Get(_server));
        }
        finally
        {
            library.Hosts.RemoveAll(h => h.Id == host.Id);
            library.Deleted.Remove(host.Id);
            AppServices.SaveLibrary();
        }
    });

    [Fact]
    public void LocaltonetDevices_StayWhileThereIsNoKeyToAskForThemWith() => _app.Run(window =>
    {
        // What the user decided about them, their names and what AI tools may do there, is in this list and nowhere else.
        JsonFileStore<LocaltonetCache> store = Stores.Localtonet();
        store.Save(new LocaltonetCache { Devices = [new HostEntry { Name = "Mum's laptop", Address = "DESKTOP-1A2B", Localtonet = true, LocaltonetAccountId = string.Empty, AllowMcpCommands = true }] });
        AppServices.Settings.LocaltonetAccounts.Add(new LocaltonetLogin { Email = "me@example.invalid" });
        try
        {
            // At a start the list is asked for before the password has been typed.
            SetPassword(window, First);
            WindowDriver.ShutTheVault();
            var account = new LocaltonetAccount();
            account.RefreshAsync().GetAwaiter().GetResult();
            Assert.Equal("Mum's laptop", Assert.Single(account.Devices).Name);

            // The vault is open and has no key: it was started empty, and the user has yet to sign in again.
            Open(window, First);
            account.RefreshAsync().GetAwaiter().GetResult();
            Assert.Equal("Mum's laptop", Assert.Single(account.Devices).Name);
            Assert.True(Assert.Single(store.Load().Devices).AllowMcpCommands);
        }
        finally
        {
            AppServices.Settings.LocaltonetAccounts.Clear();
            AppServices.SaveSettings();
            store.Save(new LocaltonetCache());
        }
    });

    [Fact]
    public void AiToolsOverHttp_GetInWithTheirSecret_OnceTheVaultIsOpen() => _app.Run(window =>
    {
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((IPEndPoint)free.LocalEndpoint).Port;
        }

        // The secret the tool was set up with at some earlier time.
        const string Kept = "mcp-http-secret";
        string secret = McpHttpHost.NewSecret();
        string? before = AppServices.Vault.GetLocal(Kept);
        (int portBefore, bool enabledBefore) = (AppServices.Settings.McpHttpPort, AppServices.Settings.McpHttpEnabled);
        try
        {
            AppServices.Vault.SetLocal(Kept, secret);
            SetPassword(window, First);
            (AppServices.Settings.McpHttpPort, AppServices.Settings.McpHttpEnabled) = (port, true);

            // The server is started at once, with the vault still shut.
            WindowDriver.ShutTheVault();
            McpHttpHost.Apply();
            Assert.Equal(HttpStatusCode.Unauthorized, Ask());

            Open(window, First);

            Assert.Equal(HttpStatusCode.OK, Ask());
        }
        finally
        {
            (AppServices.Settings.McpHttpPort, AppServices.Settings.McpHttpEnabled) = (portBefore, enabledBefore);
            AppServices.Vault.SetLocal(Kept, before);
            McpHttpHost.Apply();
        }

        HttpStatusCode Ask()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp") { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            return Task.Run(() => client.SendAsync(request)).GetAwaiter().GetResult().StatusCode;
        }
    });

    [Fact]
    public void APluginFoundWhileTheVaultIsShut_IsAskedAboutOnceItIsOpen() => _app.Run(window =>
    {
        string folder = Path.Combine(ElioPaths.DataDirectory, "plugins", "waits-for-the-vault");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), """{ "name": "Waits for the vault", "command": "elio-no-such-program" }""");
        try
        {
            SetPassword(window, First);
            WindowDriver.ShutTheVault();
            window.View.StartPlugins();

            Open(window, First);

            window.Until(() => WindowDriver.Texts(window.Dialogs).Contains(L.T("Allow this plugin?")), "the question about the plugin");
            window.Click(window.Find<Button>("secondary", window.Dialogs));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    });
}

/// <summary>The check box in the Sync window that lets the looks of Elio follow the user.</summary>
/// <remarks>Sync is switched on by hand here, with a server that nothing answers for, and off again before the window closes. Its timer does not run without a screen, so nothing is sent.</remarks>
[Collection(WindowCollection.Name)]
public sealed class SyncWindowTests(WindowFixture app)
{
    [Fact]
    public void TheLooks_FollowTheUserOnlyWhileTheBoxIsTicked() => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        Assert.False(settings.SyncSettings);
        settings.SyncServer = "http://127.0.0.1:9";
        AppServices.Sync.SetAccountKey(SyncCoordinator.NewAccountKey());
        AppServices.Sync.SetDataKey(new byte[32]);
        try
        {
            Assert.True(AppServices.Sync.IsOn);
            window.Click(window.Find<Button>("footer-sync"));
            CheckBox looks = window.Find<CheckBox>("sync-settings", window.Dialogs);
            Assert.False(looks.IsChecked);

            // Ticked, it is saved at once. When this device joined is left to the first round of sync, which has not been.
            window.Click(looks, fromLeft: 10);
            Assert.True(settings.SyncSettings);
            Assert.Null(settings.SyncedSettingTimes);
            Assert.True(WindowDriver.Saved<AppSettings>("SettingsStore").SyncSettings);

            // The window shows it the next time. Taking the tick away forgets when each setting was changed, so that
            // ticking it again later is joining anew, not sending what is old by then.
            window.Press(PhysicalKey.Escape);
            settings.SyncedSettingTimes = new() { [nameof(AppSettings.Theme)] = DateTime.UtcNow };
            window.Click(window.Find<Button>("footer-sync"));
            looks = window.Find<CheckBox>("sync-settings", window.Dialogs);
            Assert.True(looks.IsChecked);
            window.Click(looks, fromLeft: 10);
            Assert.False(settings.SyncSettings);
            Assert.Null(settings.SyncedSettingTimes);
            Assert.False(WindowDriver.Saved<AppSettings>("SettingsStore").SyncSettings);
            window.Press(PhysicalKey.Escape);
        }
        finally
        {
            (settings.SyncSettings, settings.SyncedSettingTimes) = (false, null);
            AppServices.Sync.TurnOff();
            AppServices.Sync.SetAccountKey(null);
        }

        Assert.False(AppServices.Sync.IsOn);
    });
}
