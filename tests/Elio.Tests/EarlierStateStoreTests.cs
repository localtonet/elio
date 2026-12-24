using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// The kept states on the disk: sealed with a key that only this device's vault has, one for each change that changed
/// something, thinned out as they grow old, and nothing offered that this device did not write exactly so.
/// </summary>
public sealed class EarlierStateStoreTests : TempDataDirectoryTest, IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Password = "a-password-nobody-may-read";

    private readonly TestVaultKeys _keys = new(new TestKeyProtector(1));
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public new void Dispose()
    {
        VaultPassword.CostOverride = null;
        WindowsHelloProtector.SignerOverride = null;
        WindowsHelloProtector.Lock();
        _keys.Dispose();
        base.Dispose();
    }

    /// <summary>Stands in for Windows Hello, and counts how often it was asked for a gesture.</summary>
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

    private string Folder => EarlierStateStore.DefaultFolder;

    private EarlierStateStore Store() => new(Folder);

    private string[] Files => Directory.Exists(Folder) ? Directory.GetFiles(Folder) : [];

    // Nothing can be told from a file that does not open but when it was written, so that decides how long it stays.
    private static void WrittenLongAgo(string file) => File.SetLastWriteTimeUtc(file, Now - EarlierStateStore.OldestDay);

    // A state that differs from every other one by its number.
    private static SyncDocument State(int number) => new()
    {
        Hosts = [new HostEntry { Id = new Guid(1, 0, 0, new byte[8]), Name = "server-" + number, Address = "web.example.invalid", ModifiedUtc = Now }],
        Secrets = { [new Guid(1, 0, 0, new byte[8])] = new VaultEntry { Secret = Password, ModifiedUtc = Now } },
        Workspaces = [],
    };

    private static string NameIn(SyncDocument? state) => Assert.Single(state!.Hosts).Name;

    [Fact]
    public void AKeptState_ComesBackWhole_AfterARestart()
    {
        SyncDocument state = State(1);
        Assert.True(Store().Keep(_key, state, Now));

        EarlierStateStore next = Store();
        KeptState kept = Assert.Single(next.All(_key));

        Assert.Equal(Now, kept.KeptUtc);
        Assert.Equal(DateTimeKind.Utc, kept.KeptUtc.Kind);
        Assert.Equal(state.ToBytes(), next.Open(_key, kept)!.ToBytes());
    }

    [Fact]
    public void States_AreListedNewestFirst()
    {
        EarlierStateStore store = Store();
        for (int i = 1; i <= 3; i++) store.Keep(_key, State(i), Now.AddMinutes(i));

        Assert.Equal(["server-3", "server-2", "server-1"], store.All(_key).Select(s => NameIn(store.Open(_key, s))));
    }

    [Fact]
    public void AStateThatHoldsTheSame_IsNotKeptTwice_NorAfterARestart()
    {
        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);

        // The same again, with other times and another removal remembered: nothing there is to go back to.
        SyncDocument same = State(1);
        same.Hosts[0].ModifiedUtc = Now.AddMinutes(5);
        same.Deleted[Guid.NewGuid()] = Now;
        Assert.True(store.Keep(_key, same, Now.AddMinutes(5)));
        Assert.True(Store().Keep(_key, same, Now.AddMinutes(6)));

        Assert.Equal(Now, Assert.Single(store.All(_key)).KeptUtc);
    }

    [Fact]
    public void GoingThereAndBack_IsKeptEachTime()
    {
        // Only the newest state counts: one that was there before is a change again after another.
        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);
        store.Keep(_key, State(2), Now.AddMinutes(1));
        store.Keep(_key, State(1), Now.AddMinutes(2));

        Assert.Equal(3, store.All(_key).Count);
    }

    [Fact]
    public void NothingReadable_IsOnTheDisk()
    {
        SyncDocument state = State(1);
        state.Snippets = [new Snippet { Name = "backup", Command = "pg_dump --all", ModifiedUtc = Now }];
        state.Identities = [new Identity { Name = "deploy-identity", ModifiedUtc = Now }];
        Store().Keep(_key, state, Now);

        byte[] file = File.ReadAllBytes(Assert.Single(Files));
        foreach (string text in new[] { Password, "server-1", "web.example.invalid", "pg_dump", "deploy-identity", "Hosts", "Secrets" })
        {
            Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)));
            Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)));
        }

        Assert.Equal(-1, file.AsSpan().IndexOf(_key));
        Assert.Equal(-1, file.AsSpan().IndexOf(EarlierState.Fingerprint(state)));

        // And no two files are sealed alike, even with the same content: each has a nonce of its own.
        Directory.Delete(Folder, recursive: true);
        Store().Keep(_key, state, Now);
        byte[] again = File.ReadAllBytes(Assert.Single(Files));
        Assert.Equal(file.Length, again.Length);
        Assert.NotEqual(file[^32..], again[^32..]);
    }

    [Fact]
    public void AFileSealedWithAnotherKey_IsNotOffered_AndGoesWhenItsTimeHasCome()
    {
        byte[] other = RandomNumberGenerator.GetBytes(32);
        Store().Keep(other, State(1), Now);
        string foreign = Assert.Single(Files);
        EarlierStateStore store = Store();

        Assert.Empty(store.All(_key));
        Assert.Null(store.Open(_key, new KeptState(Now, foreign)));
        Assert.True(File.Exists(foreign));

        // Its key may be back tomorrow, with the vault it is in.
        store.Keep(_key, State(2), Now.AddMinutes(1));
        Assert.Equal("server-1", NameIn(store.Open(other, Assert.Single(store.All(other)))));
        Assert.Equal("server-2", NameIn(store.Open(_key, Assert.Single(store.All(_key)))));

        WrittenLongAgo(foreign);
        store.Keep(_key, State(3), Now.AddMinutes(2));

        Assert.False(File.Exists(foreign));
        Assert.Equal(2, store.All(_key).Count);
    }

    [Fact]
    public void OneChangedByteAnywhere_AndTheStateIsNotOffered()
    {
        Store().Keep(_key, State(1), Now);
        string path = Assert.Single(Files);
        byte[] good = File.ReadAllBytes(path);

        // What it is, its version, the time, the nonce, the tag, and the content: none of it can be altered.
        for (int at = 0; at < good.Length; at++)
        {
            byte[] bad = [.. good];
            bad[at] ^= 1;
            File.WriteAllBytes(path, bad);
            Assert.Empty(Store().All(_key));
        }

        File.WriteAllBytes(path, good);
        Assert.Single(Store().All(_key));
    }

    [Fact]
    public void AFileCutShort_AsAfterACrash_IsNotOffered_AndGoes()
    {
        Store().Keep(_key, State(1), Now);
        string path = Assert.Single(Files);
        byte[] good = File.ReadAllBytes(path);

        foreach (int length in new[] { 0, 1, 10, 40, good.Length / 2, good.Length - 1 })
        {
            File.WriteAllBytes(path, good[..length]);
            Assert.Empty(Store().All(_key));
        }

        Store().Keep(_key, State(2), Now.AddMinutes(1));
        Assert.True(File.Exists(path));

        WrittenLongAgo(path);
        Store().Keep(_key, State(3), Now.AddMinutes(2));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnUnfinishedFile_IsNeverOffered_AndGoes()
    {
        // Elio was stopped while it wrote: half a file, or a whole one that had not been given its name yet.
        Store().Keep(_key, State(1), Now);
        byte[] whole = File.ReadAllBytes(Assert.Single(Files));
        string half = Path.Combine(Folder, "half.state.tmp"), unnamed = Path.Combine(Folder, "unnamed.state.tmp");
        File.WriteAllBytes(half, whole[..(whole.Length / 2)]);
        File.WriteAllBytes(unnamed, whole);

        EarlierStateStore store = Store();
        Assert.Single(store.All(_key));

        // At the first look of the next run already, with nothing new to keep.
        store.Keep(_key, State(1), Now.AddMinutes(1));
        Assert.Single(Files);
    }

    [Fact]
    public void AFileFarTooLarge_IsNotRead_AndGoes()
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, "huge.state");
        using (var stream = new FileStream(path, FileMode.CreateNew)) stream.SetLength(EarlierStateStore.LargestFile + 1L);
        long before = GC.GetAllocatedBytesForCurrentThread();

        EarlierStateStore store = Store();
        Assert.Empty(store.All(_key));
        Assert.Null(store.Open(_key, new KeptState(Now, path)));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < EarlierStateStore.LargestFile, "the file was read into memory");

        WrittenLongAgo(path);
        store.Keep(_key, State(1), Now);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AStateTooLargeToBeReadBack_IsNotKept()
    {
        // Random letters, which hardly get any smaller when they are packed.
        SyncDocument state = State(1);
        state.Hosts[0].Notes = Convert.ToBase64String(RandomNumberGenerator.GetBytes(EarlierStateStore.LargestFile + 1024 * 1024));

        Assert.False(Store().Keep(_key, state, Now));
        Assert.Empty(Files);
    }

    [Fact]
    public void AnotherStatePutInItsPlace_IsNotOpenedAsTheOneThatWasPicked()
    {
        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);
        store.Keep(_key, State(2), Now.AddMinutes(1));
        IReadOnlyList<KeptState> states = store.All(_key);

        // Whoever can write into the folder swaps two of the user's own states while the list is open.
        File.Copy(states[1].File, states[0].File, overwrite: true);

        Assert.Null(store.Open(_key, states[0]));
        Assert.Equal("server-1", NameIn(store.Open(_key, states[1])));
    }

    [Fact]
    public void OtherFilesInTheFolder_AreLeftAlone()
    {
        Directory.CreateDirectory(Folder);
        string other = Path.Combine(Folder, "notes.txt");
        File.WriteAllText(other, "mine");
        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);
        store.Forget();

        Assert.Equal([other], Files);
    }

    [Fact]
    public void Forget_RemovesEveryState_AndWhatWasLeftUnfinished()
    {
        EarlierStateStore store = Store();
        for (int i = 0; i < 5; i++) store.Keep(_key, State(i), Now.AddMinutes(i));
        Store().Keep(RandomNumberGenerator.GetBytes(32), State(9), Now);
        File.WriteAllText(Path.Combine(Folder, "x.state.tmp"), "half");

        store.Forget();

        Assert.Empty(Files);
        Assert.Empty(store.All(_key));

        // What is there now can be kept again at once, although it is what was kept last.
        store.Keep(_key, State(4), Now.AddMinutes(9));
        Assert.Single(store.All(_key));
        Store().Forget();
        Store().Forget();
    }

    [Fact]
    public void Forget_SaysSo_WhenAFileCannotBeRemoved()
    {
        // Only Windows keeps a file that somebody has open. Elsewhere it is gone from the folder all the same.
        if (!OperatingSystem.IsWindows()) return;

        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);
        store.Keep(_key, State(2), Now.AddMinutes(1));
        string held = Files[0];
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(store.Forget);
            Assert.Equal([held], Files);
        }

        store.Forget();
        Assert.Empty(Files);
    }

    [Fact]
    public void FilesRemovedByHand_DoNotStopTheNextStateFromBeingKept()
    {
        EarlierStateStore store = Store();
        store.Keep(_key, State(1), Now);
        Directory.Delete(Folder, recursive: true);

        store.Keep(_key, State(1), Now.AddMinutes(1));

        Assert.Single(store.All(_key));
    }

    // When states were kept, against a clock at noon of the first of November, in a place where days begin at midnight UTC.
    private static List<DateTime> Staying(IEnumerable<DateTime> kept, DateTime? now = null)
    {
        List<KeptState> states = [.. kept.Select(t => new KeptState(t, t.Ticks.ToString()))];
        List<KeptState> over = EarlierStateStore.HadTheirTime(states, now ?? Now, TimeZoneInfo.Utc);
        return [.. states.Except(over).Select(s => s.KeptUtc).OrderDescending()];
    }

    [Fact]
    public void ThinningOut_KeepsAllOfTheLastDay_UpToTheCap()
    {
        Assert.Equal(20, Staying(Enumerable.Range(0, 20).Select(i => Now.AddMinutes(-i))).Count);

        // One a minute for an hour: the newest ones are kept, and the rest of them is one day's worth of changes.
        List<DateTime> staying = Staying(Enumerable.Range(0, 60).Select(i => Now.AddMinutes(-i)));
        Assert.Equal(Enumerable.Range(0, EarlierStateStore.MostOfTheLastDay).Select(i => Now.AddMinutes(-i)), staying);
    }

    [Fact]
    public void ManyChangesInARow_DoNotPushOutTheStateBeforeThem()
    {
        // Set up in the morning in two steps, and in the afternoon forty servers deleted one after another.
        DateTime[] morning = [Now.AddHours(-6), Now.AddHours(-5)];
        DateTime[] deleting = [.. Enumerable.Range(1, 40).Select(i => Now.AddMinutes(-10).AddSeconds(7 * i))];

        // As the app does it, thinning out after each one, and all at once.
        var states = new List<DateTime>();
        foreach (DateTime kept in morning.Concat(deleting))
        {
            states.Add(kept);
            states = Staying(states, kept);
        }

        foreach (List<DateTime> staying in new[] { states, Staying(morning.Concat(deleting)) })
        {
            Assert.Equal(EarlierStateStore.MostOfTheLastDay, staying.Count);
            Assert.Contains(morning[0], staying);
            Assert.Contains(morning[1], staying);
            Assert.Equal([deleting[^1], deleting[^2]], staying.Take(2));
        }
    }

    [Fact]
    public void WhatTheCapTakesAway_IsNotTheLastStateOfItsDay()
    {
        // Yesterday's last one was followed by the next within seconds and is one too many. The one before it, more than
        // a day old by now, is then the last there is of yesterday.
        DateTime midnight = Now.Date, yesterday = midnight.AddDays(-1).AddHours(10), brief = midnight.AddSeconds(-5);

        List<DateTime> staying = Staying([yesterday, brief, .. Enumerable.Range(0, 35).Select(i => midnight.AddMinutes(i))]);

        Assert.DoesNotContain(brief, staying);
        Assert.Contains(yesterday, staying);
    }

    [Fact]
    public void ThinningOut_KeepsTheLastStateOfEachOlderDay_ForAMonth()
    {
        // Every third hour for forty days.
        List<DateTime> staying = Staying(Enumerable.Range(0, 40 * 8).Select(i => Now.AddHours(-3 * i)));

        List<DateTime> lastDay = [.. staying.Where(t => Now - t <= TimeSpan.FromDays(1))];
        List<DateTime> older = [.. staying.Where(t => Now - t > TimeSpan.FromDays(1))];
        Assert.Equal(9, lastDay.Count);
        Assert.All(older, t => Assert.Equal(21, t.Hour));
        Assert.Equal(older.Count, older.Select(t => t.Date).Distinct().Count());
        Assert.Equal(Now.AddDays(-30).Date, older[^1].Date);

        // The days follow one another without a gap, from the day before yesterday back to the thirtieth.
        Assert.Equal(Enumerable.Range(2, 29).Select(i => Now.Date.AddDays(-i)), older.Select(t => t.Date));
    }

    [Fact]
    public void ThinningOut_ByTheUsersOwnDay()
    {
        // Half past eleven in the evening and half past midnight are one day in London and two in Berlin.
        DateTime evening = new(2026, 10, 20, 21, 30, 0, DateTimeKind.Utc), night = evening.AddHours(1);
        KeptState[] states = [new(evening, "evening"), new(night, "night"), new(Now, "now"), new(Now.AddMinutes(-1), "before")];
        TimeZoneInfo berlin = TimeZoneInfo.CreateCustomTimeZone("berlin", TimeSpan.FromHours(2), null, null);

        Assert.Equal(["evening"], EarlierStateStore.HadTheirTime(states, Now, TimeZoneInfo.Utc).Select(s => s.File));
        Assert.Empty(EarlierStateStore.HadTheirTime(states, Now, berlin));
    }

    [Fact]
    public void ThinningOut_NeverTakesTheNewestTwo()
    {
        DateTime[] old = [Now.AddDays(-200), Now.AddDays(-201), Now.AddDays(-202)];

        Assert.Equal([old[0], old[1]], Staying(old));
        Assert.Equal([old[0]], Staying([old[0]]));

        // Nor to make room within a day: the one before the newest may have lasted a second, and is still the way back.
        List<DateTime> staying = Staying([Now, Now.AddSeconds(-1), .. Enumerable.Range(1, 40).Select(i => Now.AddMinutes(-i))]);
        Assert.Equal([Now, Now.AddSeconds(-1)], staying.Take(2));
    }

    [Fact]
    public void ThinningOut_LosesNothingToAClockThatIsWrong()
    {
        // Started with an empty battery, the device takes today for a day long gone, and every state for one to come.
        DateTime[] kept = [.. Enumerable.Range(0, 40).Select(i => Now.AddMinutes(-i))];
        Assert.Equal(40, Staying(kept, now: new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Count);

        // Kept while the clock was a year fast, forty states do not crowd out the three of today.
        List<DateTime> staying = Staying([.. kept.Select(t => t.AddYears(1)), Now, Now.AddMinutes(-1), Now.AddMinutes(-2)]);
        Assert.Equal([Now, Now.AddMinutes(-1), Now.AddMinutes(-2)], staying.Where(t => t <= Now));
    }

    [Fact]
    public void AStateKeptWhileTheClockWasFast_IsNotTakenForTheNewest()
    {
        Store().Keep(_key, State(1), Now.AddYears(1));
        Store().Keep(_key, State(2), Now);

        // The same again after a restart, as at every start.
        Store().Keep(_key, State(2), Now.AddMinutes(1));

        Assert.Equal([Now.AddYears(1), Now], Store().All(_key).Select(s => s.KeptUtc));
    }

    [Fact]
    public void ThinningOut_DoneStateByState_LeavesTheSameAsDoneAtOnce()
    {
        // Every two hours for sixty days, thinned out after each one, as the app does it.
        var states = new List<DateTime>();
        DateTime last = default;
        for (int i = 0; i < 60 * 12; i++)
        {
            last = Now.AddHours(2 * i);
            states.Add(last);
            states = Staying(states, last);
        }

        Assert.Equal(Staying(Enumerable.Range(0, 60 * 12).Select(i => Now.AddHours(2 * i)), last), states);
        Assert.InRange(states.Count, 40, 60);
    }

    [Fact]
    public void Keep_ThinsOutOnTheDisk()
    {
        EarlierStateStore store = Store();
        for (int i = 0; i < 40; i++) store.Keep(_key, State(i), Now.AddDays(-100).AddMinutes(i));
        Assert.Equal(EarlierStateStore.MostOfTheLastDay, Files.Length);

        store.Keep(_key, State(100), Now);

        // The new one, the one before it, and none of the others, which are far too old.
        Assert.Equal(["server-100", "server-39"], store.All(_key).Select(s => NameIn(store.Open(_key, s))));
    }

    [Fact]
    public void WhatIsTooOld_GoesAlsoWhenNothingChanges()
    {
        EarlierStateStore store = Store();
        for (int i = 0; i < 5; i++) store.Keep(_key, State(i), Now.AddMinutes(i));
        Assert.Equal(5, Files.Length);

        store.Keep(_key, State(4), Now.AddDays(40));

        Assert.Equal(["server-4", "server-3"], store.All(_key).Select(s => NameIn(store.Open(_key, s))));
    }

    [Fact]
    public void TheKey_IsMadeOnce_AndStaysInThisDevicesVault()
    {
        var vault = new Vault();
        vault.Set(Guid.NewGuid(), "server-password");
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: false));

        byte[] key = EarlierStateStore.KeyFrom(vault, create: true)!;

        Assert.Equal(32, key.Length);
        Assert.Equal(key, EarlierStateStore.KeyFrom(vault, create: true));
        Assert.Equal(key, EarlierStateStore.KeyFrom(new Vault(), create: false));

        // What sync sends, a backup holds and an export reads is made of these two. The key is in neither.
        string text = Convert.ToBase64String(key);
        Assert.Equal(text, vault.GetLocal(EarlierStateStore.KeyName));
        Assert.DoesNotContain(vault.Entries.Values, e => e.Secret.Contains(text, StringComparison.Ordinal));
        Assert.Single(vault.Entries);
        Assert.Empty(vault.Deleted);

        // On the disk it is nowhere but inside the locked vault.
        foreach (string file in Directory.GetFiles(DataDirectory, "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(key));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)));
        }
    }

    [Fact]
    public void AVaultThatIsShut_GivesNoKey_AndTheSameOneOnceItIsOpen()
    {
        VaultPassword.CostOverride = (64, 1, 1);
        var vault = new Vault();
        byte[] key = EarlierStateStore.KeyFrom(vault, create: true)!;

        // The key follows the vault through its password: set, changed, and taken away again.
        vault.SetPassword("correct horse battery");
        Assert.Equal(key, EarlierStateStore.KeyFrom(vault, create: false));

        var next = new Vault();
        Assert.True(next.IsLocked);
        Assert.Null(EarlierStateStore.KeyFrom(next, create: true));
        EarlierStateStore.ForgetKey(next);
        Assert.True(next.UnlockWithPassword("correct horse battery"));
        Assert.Equal(key, EarlierStateStore.KeyFrom(next, create: true));

        next.SetPassword("another horse battery");
        next.RemovePassword();
        Assert.Equal(key, EarlierStateStore.KeyFrom(new Vault(), create: false));
    }

    [WindowsFact]
    public void AVaultBehindWindowsHello_IsNotAskedToOpen_ForTheKey()
    {
        var hello = new FakeHello();
        WindowsHelloProtector.SignerOverride = hello;
        var vault = new Vault();
        byte[] key = EarlierStateStore.KeyFrom(vault, create: true)!;
        vault.EnableHello();
        int asked = hello.Gestures;

        // A state is kept because something changed, not because the user is there to answer a prompt.
        WindowsHelloProtector.Lock();
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: true));
        EarlierStateStore.ForgetKey(vault);
        Assert.Equal(asked, hello.Gestures);

        vault.Unlock();
        Assert.Equal(key, EarlierStateStore.KeyFrom(vault, create: false));
    }

    [Fact]
    public void WhereNothingCanBeKeptSafely_ThereIsNoKey()
    {
        // A Linux desktop without a keyring: what the vault is given lasts as long as the app, and so would the key.
        VaultKeys.Platform = new NoProtector();
        var vault = new Vault();

        Assert.False(vault.IsAvailable);
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: true));
        Assert.Null(vault.GetLocal(EarlierStateStore.KeyName));
    }

    private sealed class NoProtector : IKeyProtector
    {
        public byte[]? Protect(byte[] key) => null;

        public byte[]? Unprotect(byte[] stored) => null;
    }

    [Fact]
    public void AVaultStartedEmpty_LeavesTheOldStatesBehind_AndBeginsAgain()
    {
        var vault = new Vault();
        EarlierStateStore store = Store();
        store.Keep(EarlierStateStore.KeyFrom(vault, create: true)!, State(1), Now);

        vault.Reset();
        byte[] key = EarlierStateStore.KeyFrom(vault, create: true)!;
        Assert.Empty(store.All(key));

        // Kept although it is what the old one held: that one cannot be opened with the key there is now.
        store.Keep(key, State(1), Now.AddMinutes(1));
        Assert.Equal(Now.AddMinutes(1), Assert.Single(store.All(key)).KeptUtc);
    }

    [Fact]
    public void AVaultThatWasGoneForAWhile_StillOpensItsStatesWhenItIsBack()
    {
        string dataFile = Path.Combine(DataDirectory, "vault.dat"), keyFile = Path.Combine(DataDirectory, "vault.key");
        byte[] key = EarlierStateStore.KeyFrom(new Vault(), create: true)!;
        Store().Keep(key, State(1), Now);
        (byte[] data, byte[] vaultKey) = (File.ReadAllBytes(dataFile), File.ReadAllBytes(keyFile));

        // Another vault stands in its place, and Elio works with that for a while.
        File.Delete(dataFile);
        File.Delete(keyFile);
        byte[] meanwhile = EarlierStateStore.KeyFrom(new Vault(), create: true)!;
        Store().Keep(meanwhile, State(2), Now.AddDays(2));
        Store().Keep(meanwhile, State(3), Now.AddDays(4));

        File.WriteAllBytes(dataFile, data);
        File.WriteAllBytes(keyFile, vaultKey);
        byte[] again = EarlierStateStore.KeyFrom(new Vault(), create: false)!;

        Assert.Equal(key, again);
        Assert.Equal("server-1", NameIn(Store().Open(again, Assert.Single(Store().All(again)))));
    }

    [Fact]
    public void ForgettingTheKey_TakesItOutOfTheVault_AndClosesWhatWasSealedWithIt()
    {
        var vault = new Vault();
        byte[] key = EarlierStateStore.KeyFrom(vault, create: true)!;
        Store().Keep(key, State(1), Now);

        EarlierStateStore.ForgetKey(vault);

        Assert.Null(new Vault().GetLocal(EarlierStateStore.KeyName));
        byte[] next = EarlierStateStore.KeyFrom(vault, create: true)!;
        Assert.NotEqual(key, next);
        Assert.Empty(Store().All(next));
    }

    [Fact]
    public void ADamagedKeyInTheVault_IsReplaced()
    {
        var vault = new Vault();
        vault.SetLocal(EarlierStateStore.KeyName, "not a key");
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: false));
        Assert.Equal(32, EarlierStateStore.KeyFrom(vault, create: true)!.Length);

        vault.SetLocal(EarlierStateStore.KeyName, Convert.ToBase64String(new byte[16]));
        Assert.Null(EarlierStateStore.KeyFrom(vault, create: false));
    }
}
