using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Elio.Sync;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// When a state is kept, when it is not, and what happens around going back and forgetting. The library is a document
/// that is changed by hand here, the clock is moved by hand, and the pause that lets changes come to rest is over when
/// the test says so. The vault and the folder are real ones, in a data folder of their own.
/// </summary>
public sealed class EarlierStateKeeperTests : TempDataDirectoryTest, IDisposable
{
    private const string Password = "correct horse battery";

    private readonly TestVaultKeys _keys = new(new TestKeyProtector(1));
    private readonly EarlierStateStore _store;
    private SyncDocument _library = new() { Hosts = [new HostEntry { Name = "web" }], Workspaces = [], WorkspacesDeleted = [] };
    private DateTime _clock = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    private bool _on = true;
    private int _copies;

    // Not where the field is: the test's own data folder is there only once the base class has made it.
    public EarlierStateKeeperTests() => _store = new EarlierStateStore(EarlierStateStore.DefaultFolder);

    public new void Dispose()
    {
        VaultPassword.CostOverride = null;
        WindowsHelloProtector.SignerOverride = null;
        WindowsHelloProtector.Lock();
        _keys.Dispose();
        base.Dispose();
    }

    // What happens "meanwhile" has happened by the time a copy is made, after it was decided to make one.
    private EarlierStateKeeper Keeper(Vault vault, Action? meanwhile = null) => new(_store, vault, () => _on, () =>
    {
        _copies++;
        meanwhile?.Invoke();
        return _library.Clone();
    }, () => _clock = _clock.AddSeconds(1));

    private string[] Files => Directory.Exists(EarlierStateStore.DefaultFolder) ? Directory.GetFiles(EarlierStateStore.DefaultFolder) : [];

    // The names of the servers in each kept state, the newest state first.
    private List<string> Kept(Vault vault)
    {
        byte[] key = EarlierStateStore.KeyFrom(vault, create: false)!;
        return [.. _store.All(key).Select(s => string.Join(" ", _store.Open(key, s)!.Hosts.Select(h => h.Name)))];
    }

    private void Add(string server) => _library.Hosts.Add(new HostEntry { Name = server, ModifiedUtc = _clock });

    // What the app does with a document that takes the library's place, a sync's as much as an earlier state.
    private void Put(EarlierStateKeeper keeper, SyncDocument document)
    {
        keeper.KeepWhatWaits();
        _library = document;
        keeper.Changed();
    }

    [Fact]
    public async Task ABurstOfChanges_IsOneState_OnceItHasComeToRest()
    {
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        foreach (string server in new[] { "db", "mail", "backup" })
        {
            Add(server);
            keeper.Changed();
        }

        Assert.True(keeper.IsWaiting);
        Assert.Empty(Files);
        Assert.Equal(0, _copies);

        keeper.Settled();
        await keeper.Finished;

        Assert.False(keeper.IsWaiting);
        Assert.Equal(["web db mail backup"], Kept(vault));

        // Nothing has changed since, so there is nothing to look at.
        keeper.Settled();
        keeper.KeepWhatWaits();
        Assert.Equal(1, _copies);
    }

    [Fact]
    public async Task WhileTheVaultIsShut_NothingIsKept_AndItIsCaughtUpWithAfterwards()
    {
        VaultPassword.CostOverride = (64, 1, 1);
        new Vault().SetPassword(Password);
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);

        keeper.Changed();
        keeper.Settled();
        await keeper.Finished;

        Assert.True(vault.IsLocked);
        Assert.Empty(Files);
        Assert.Equal(0, _copies);
        Assert.True(keeper.IsWaiting);
        Assert.False(await keeper.KeepNowAsync());
        Assert.Null(await keeper.ChoicesAsync());

        Assert.True(vault.UnlockWithPassword(Password));
        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(["web"], Kept(vault));
    }

    [WindowsFact]
    public async Task ACopyTheVaultWasShutDuring_IsNotKept()
    {
        // The computer is locked between the first look at the vault and the last. The copy may lack every password then,
        // and going back to it would take them all away.
        var hello = new FakeHello();
        WindowsHelloProtector.SignerOverride = hello;
        var vault = new Vault();
        vault.SetLocal("something", "saved");
        vault.EnableHello();
        EarlierStateKeeper keeper = Keeper(vault, meanwhile: WindowsHelloProtector.Lock);
        int asked = hello.Gestures;

        keeper.Changed();
        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(1, _copies);
        Assert.Empty(Files);
        Assert.True(keeper.IsWaiting);
        Assert.False(await keeper.KeepNowAsync());

        // And nobody was asked for a gesture because a state was due.
        Assert.Equal(asked, hello.Gestures);
    }

    private sealed class FakeHello : IHelloSigner
    {
        private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

        public int Gestures { get; private set; }

        public byte[] Sign(byte[] challenge, bool create)
        {
            Gestures++;
            return HMACSHA256.HashData(_secret, challenge);
        }
    }

    [Fact]
    public async Task AChangeThatIsStillWaiting_IsAStateOfItsOwn_WhenASyncComesOnTop()
    {
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        Assert.True(await keeper.KeepNowAsync());

        // Added here, and before that has come to rest a sync brings what went wrong on another device.
        Add("added here");
        keeper.Changed();
        Put(keeper, new SyncDocument { Hosts = [new HostEntry { Name = "the mistake" }], Workspaces = [], WorkspacesDeleted = [] });
        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(["the mistake", "web added here", "web"], Kept(vault));
    }

    [Fact]
    public async Task TurnedOff_NothingIsKept()
    {
        _on = false;
        EarlierStateKeeper keeper = Keeper(new Vault());

        keeper.Changed();
        keeper.Settled();
        keeper.KeepWhatWaits();

        Assert.False(await keeper.KeepNowAsync());
        Assert.False(keeper.IsWaiting);
        Assert.Equal(0, _copies);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task ForgettingAfterTurningOff_LeavesNothing_NotEvenWhatIsJustBeingWritten()
    {
        var vault = new Vault();
        await Keeper(vault).KeepNowAsync();

        using var go = new ManualResetEventSlim();
        var keeper = new EarlierStateKeeper(_store, vault, () => _on, () => new SyncDocument { Hosts = new HeldServers(go) { new HostEntry { Name = "db" } } }, () => _clock.AddHours(1));
        keeper.Changed();
        keeper.Settled();
        Task writing = keeper.Finished;

        // Copied and not on the disk yet. Removed right away, the files would be gone and this one would turn up after them.
        _on = false;
        Task forgetting = keeper.ForgetAsync();
        Assert.NotSame(forgetting, await Task.WhenAny(forgetting, Task.Delay(200)));
        Assert.Single(Files);

        go.Set();
        await writing;
        await forgetting;

        Assert.Empty(Files);
        Assert.Null(vault.GetLocal(EarlierStateStore.KeyName));
    }

    /// <summary>Servers that nobody can look at before the test lets go of them, which holds up whoever writes them down.</summary>
    private sealed class HeldServers(ManualResetEventSlim go) : List<HostEntry>, IEnumerable<HostEntry>
    {
        IEnumerator<HostEntry> IEnumerable<HostEntry>.GetEnumerator()
        {
            go.Wait();
            return GetEnumerator();
        }
    }

    [Fact]
    public async Task Forgetting_StartsAgain_FromWhatIsThereNow_WithAnotherKey()
    {
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        await keeper.KeepNowAsync();
        Add("db");
        await keeper.KeepNowAsync();
        byte[] before = EarlierStateStore.KeyFrom(vault, create: false)!;

        await keeper.ForgetAsync();
        Assert.Empty(Files);

        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(["web db"], Kept(vault));
        Assert.NotEqual(before, EarlierStateStore.KeyFrom(vault, create: false));
        Assert.Empty(_store.All(before));
    }

    [Fact]
    public async Task Choices_AreWhatDiffersFromNow_NewestFirst()
    {
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        Assert.Empty((await keeper.ChoicesAsync())!);

        await keeper.KeepNowAsync();
        Add("db");
        await keeper.KeepNowAsync();
        _library.Hosts.RemoveAt(0);
        await keeper.KeepNowAsync();

        IReadOnlyList<EarlierStateChoice> choices = (await keeper.ChoicesAsync())!;

        // The third is what is there now, and going back to it would do nothing.
        Assert.Equal(2, choices.Count);
        Assert.True(choices[0].State.KeptUtc > choices[1].State.KeptUtc);
        Assert.Equal(["web"], choices[0].Changes.ServersBack);
        Assert.Empty(choices[0].Changes.ServersGone);
        Assert.Equal(["web"], choices[1].Changes.ServersBack);
        Assert.Equal(["db"], choices[1].Changes.ServersGone);
    }

    [Fact]
    public async Task GoingBack_KeepsWhatIsThereNowFirst_SoThatItCanBeUndoneTheSameWay()
    {
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        Add("db");
        await keeper.KeepNowAsync();

        // The mistake, regretted before it had come to rest and been kept.
        _library.Hosts.Clear();
        keeper.Changed();
        EarlierStateChoice choice = Assert.Single((await keeper.ChoicesAsync())!);
        (SyncDocument earlier, GoingBackSummary changes) = (await keeper.OpenAsync(choice.State))!.Value;
        Assert.Equal(["web", "db"], changes.ServersBack);

        Assert.True(await keeper.GoBackAsync(earlier, document => Put(keeper, document)));
        Assert.Equal(["web", "db"], _library.Hosts.Select(h => h.Name));

        keeper.Settled();
        await keeper.Finished;
        Assert.Equal(["web db", "", "web db"], Kept(vault));

        EarlierStateChoice undo = Assert.Single((await keeper.ChoicesAsync())!);
        Assert.True(await keeper.GoBackAsync((await keeper.OpenAsync(undo.State))!.Value.Earlier, document => Put(keeper, document)));
        Assert.Empty(_library.Hosts);
        Assert.Equal(2, _library.Deleted.Count);
    }

    [Fact]
    public async Task GoingBack_KeepsWhatASyncBrought_WhileTheStateWasBeingWritten()
    {
        var vault = new Vault();
        EarlierStateKeeper? keeper = null;
        keeper = Keeper(vault, meanwhile: () =>
        {
            // The first copy is on its way to the disk when a sync adds a server, and the second one has it.
            if (_copies != 2) return;
            Add("from the phone");
            keeper!.Changed();
        });

        Assert.True(await keeper.GoBackAsync(new SyncDocument { Hosts = [new HostEntry { Name = "as it was" }] }, document => Put(keeper, document)));
        keeper.Settled();
        await keeper.Finished;

        // It goes, as it was not there then, but it goes with a removal the phone hears of, and there is a state that has it.
        Assert.Equal(["as it was"], _library.Hosts.Select(h => h.Name));
        Assert.Equal(2, _library.Deleted.Count);
        Assert.Equal(["as it was", "web from the phone", "web"], Kept(vault));
    }

    [Fact]
    public async Task GoingBack_DoesNothing_WhereWhatIsThereNowCannotBeKept()
    {
        // A file where the folder should be, as good as a full disk.
        await File.WriteAllTextAsync(EarlierStateStore.DefaultFolder, "in the way");
        EarlierStateKeeper keeper = Keeper(new Vault());
        bool put = false;

        await Assert.ThrowsAnyAsync<IOException>(() => keeper.GoBackAsync(new SyncDocument(), _ => put = true));

        Assert.False(put);
        Assert.True(keeper.IsWaiting);

        _on = false;
        Assert.False(await keeper.GoBackAsync(new SyncDocument(), _ => put = true));
        Assert.False(put);
    }

    [Fact]
    public async Task AKeyTheVaultCouldNotSave_SealsNothing()
    {
        // A folder where the vault's file belongs, as good as a full disk. A state sealed with a key that is only in
        // memory could never be opened after the next start.
        string inTheWay = Path.Combine(DataDirectory, "vault.dat");
        var vault = new Vault();
        Directory.CreateDirectory(inTheWay);
        EarlierStateKeeper keeper = Keeper(vault);

        keeper.Changed();
        keeper.Settled();
        await keeper.Finished;

        Assert.Empty(Files);
        Assert.True(keeper.IsWaiting);
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: false));

        Directory.Delete(inTheWay);
        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(["web"], Kept(new Vault()));
    }

    [Fact]
    public async Task AStateThatCannotBeWritten_IsTriedAgain_AndDisturbsNobody()
    {
        await File.WriteAllTextAsync(EarlierStateStore.DefaultFolder, "in the way");
        var vault = new Vault();
        EarlierStateKeeper keeper = Keeper(vault);
        keeper.Changed();
        keeper.Settled();
        await keeper.Finished.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        Assert.True(SpinWait.SpinUntil(() => keeper.IsWaiting, TimeSpan.FromSeconds(10)));

        // Nothing has changed since. It is still to be done, and is, when it is looked at the next time.
        File.Delete(EarlierStateStore.DefaultFolder);
        keeper.Settled();
        await keeper.Finished;

        Assert.Equal(["web"], Kept(vault));
    }

    [Fact]
    public void TheKey_IsNotInWhatIsSyncedOrBackedUp()
    {
        // The document both are made from, taken from the running app the way they take it.
        Vault vault = AppServices.Vault;
        if (EarlierStateStore.KeyFrom(vault, create: true) is not { } key) return;

        try
        {
            vault.Set(Guid.NewGuid(), "server-password");
            string sent = Encoding.UTF8.GetString(SyncCoordinator.Snapshot(withSecrets: true).ToBytes());

            Assert.Contains("server-password", sent, StringComparison.Ordinal);
            Assert.DoesNotContain(EarlierStateStore.KeyName, sent, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(key), sent.Replace("\\u002B", "+", StringComparison.Ordinal), StringComparison.Ordinal);
        }
        finally
        {
            EarlierStateStore.ForgetKey(vault);
            vault.Replace([], []);
        }
    }

    [Fact]
    public void WhatGoingBackWouldDo_IsToldInNumbers_AndOnlyWhatThereIs()
    {
        var changes = new GoingBackSummary { Servers = new ChangeCount(3, 1, 2), Workspaces = new ChangeCount(0, 1, 0), Secrets = new ChangeCount(4, 0, 0) };

        Assert.Equal("Servers: 3 back, 1 gone, 2 changed; Workspaces: 1 gone; Passwords and keys: 4 back", DialogHost.Describe(changes, "; "));
        Assert.Equal(string.Empty, DialogHost.Describe(new GoingBackSummary(), "; "));
    }
}
