using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// The vault behind a password of the user's own: shut at every start until the password is given, never replaced by
/// a new key while it is shut, and the only way to keep anything on a system with no keyring. The device's key store,
/// the system's keychain and Windows Hello are stood in for here, and the password is stretched far less than in the
/// app so that the tests do not spend their time on it.
/// </summary>
public sealed class VaultPasswordTests : TempDataDirectoryTest, IDisposable
{
    private const string Password = "correct horse battery";

    private readonly TestVaultKeys _keys = new(new TestKeyProtector(1));
    private readonly IKeyStore? _keychainBefore = SystemKeyStore.Override;

    public VaultPasswordTests() => VaultPassword.CostOverride = (64, 1, 1);

    public new void Dispose()
    {
        VaultPassword.CostOverride = null;
        SystemKeyStore.Override = _keychainBefore;
        WindowsHelloProtector.SignerOverride = null;
        WindowsHelloProtector.Lock();
        _keys.Dispose();
        base.Dispose();
    }

    /// <summary>Stands in for the keychain of a Mac or a Linux desktop: one key for each data folder.</summary>
    private sealed class FakeKeychain : IKeyStore
    {
        private readonly Dictionary<string, byte[]> _kept = [];

        /// <summary>A keyring that is not running: it keeps nothing and gives nothing back.</summary>
        public bool Dead { get; set; }

        /// <summary>A keychain that will not let go of what it has.</summary>
        public bool KeepsEverything { get; set; }

        /// <summary>A keychain that says it took a key and has not kept it.</summary>
        public bool Forgetful { get; set; }

        /// <summary>What another copy of Elio does while this one asks. The real keychain starts a program for each question, which takes its time.</summary>
        public Action? WhileAsked { get; set; }

        public int Count => _kept.Count;

        public byte[]? Read(string dataDirectory)
        {
            Action? meanwhile = WhileAsked;
            WhileAsked = null;
            meanwhile?.Invoke();
            return !Dead && _kept.TryGetValue(dataDirectory, out byte[]? key) ? key : null;
        }

        public bool Write(string dataDirectory, byte[] key)
        {
            if (Dead) return false;

            if (!Forgetful) _kept[dataDirectory] = key;
            return true;
        }

        // As the real one: a keyring that is not running removes nothing, and cannot be told from one that holds nothing.
        public bool Remove(string dataDirectory)
        {
            if (!Dead && !KeepsEverything) _kept.Remove(dataDirectory);
            return Read(dataDirectory) is null;
        }
    }

    /// <summary>Stands in for Windows Hello: the same signature for the same challenge.</summary>
    private sealed class FakeHello : IHelloSigner
    {
        private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

        public byte[] Sign(byte[] challenge, bool create) => HMACSHA256.HashData(_secret, challenge);
    }

    // The way a Mac or a Linux desktop keeps the key, whatever the tests run on: no protector for a key file, and a
    // keychain in its place.
    private FakeKeychain UseKeychain(bool dead = false)
    {
        var keychain = new FakeKeychain { Dead = dead };
        VaultKeys.Platform = null;
        SystemKeyStore.Override = keychain;
        return keychain;
    }

    private string DataFile => Path.Combine(DataDirectory, "vault.dat");

    private string KeyFile => Path.Combine(DataDirectory, "vault.key");

    private string[] SetAside => [.. Directory.GetFiles(DataDirectory, "*.unreadable-*").Select(Path.GetFileName)!];

    [Fact]
    public void Password_OnceSet_TheNextStartIsShutUntilItIsGiven()
    {
        Guid id = Guid.NewGuid();
        var first = new Vault();
        first.Set(id, "server-password");
        first.SetPassword(Password);

        var next = new Vault();

        Assert.True(next.PasswordEnabled);
        Assert.True(next.IsAvailable);
        Assert.True(next.IsLocked);
        Assert.Null(next.Get(id));
        Assert.False(next.UnlockWithPassword("correct horse batterx"));
        Assert.True(next.IsLocked);
        Assert.True(next.UnlockWithPassword(Password));
        Assert.False(next.IsLocked);
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Password_ThatOpensElsewhere_OpensTheVaultOnAnotherComputer_WhichKeepsItToo()
    {
        Guid id = Guid.NewGuid(), added = Guid.NewGuid();
        var home = new Vault();
        home.Set(id, "server-password");
        home.SetPassword(Password, elsewhere: true);
        Assert.True(home.OpensElsewhere);

        using (new TestVaultKeys(new TestKeyProtector(2)))
        {
            var there = new Vault();
            Assert.True(there.PasswordEnabled);
            Assert.True(there.IsLocked);
            Assert.False(there.UnlockWithPassword("correct horse batterx"));
            Assert.True(there.UnlockWithPassword(Password));
            Assert.Equal("server-password", there.Get(id));
            there.Set(added, "added there");
        }

        var back = new Vault();
        Assert.True(back.UnlockWithPassword(Password));
        Assert.Equal(("server-password", "added there"), (back.Get(id), back.Get(added)));
        Assert.Empty(SetAside);
    }

    [Fact]
    public void Password_WithoutThat_OpensNothingOnAnotherComputer()
    {
        var home = new Vault();
        home.SetPassword(Password);
        Assert.False(home.OpensElsewhere);
        Assert.False(VaultPassword.IsPasswordBlob(File.ReadAllBytes(KeyFile)));

        using (new TestVaultKeys(new TestKeyProtector(2))) Assert.False(new Vault().PasswordEnabled);
    }

    [Fact]
    public void Password_WhereItOpens_StaysAsItIsUntilToldOtherwise()
    {
        var vault = new Vault();
        vault.SetPassword(Password, elsewhere: true);
        vault.SetPassword("another password");
        Assert.True(vault.OpensElsewhere);
        Assert.True(vault.IsPassword("another password"));

        vault.SetPassword(Password, elsewhere: false);
        Assert.False(vault.OpensElsewhere);
        Assert.True(new Vault().UnlockWithPassword(Password));
    }

    [Fact]
    public void Password_ThatOpensElsewhere_TakenAway_LeavesTheVaultToThisComputer()
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password, elsewhere: true);
        vault.RemovePassword();

        Assert.False(vault.OpensElsewhere);
        Assert.Equal("server-password", new Vault().Get(id));
        Assert.False(File.Exists(KeyFile + ".bak"));
        using (new TestVaultKeys(new TestKeyProtector(2))) Assert.Null(new Vault().Get(id));
    }

    [Fact]
    public void Password_OfAKeychainsVault_OpensItEverywhere()
    {
        UseKeychain();
        var vault = new Vault();
        Assert.False(vault.OpensElsewhere);
        vault.SetPassword(Password);
        Assert.True(vault.OpensElsewhere);

        // The same folder on a computer that keeps keys in files.
        SystemKeyStore.Override = null;
        VaultKeys.Platform = new TestKeyProtector(2);
        var there = new Vault();
        Assert.True(there.PasswordEnabled);
        Assert.True(there.UnlockWithPassword(Password));
    }

    [Fact]
    public void Password_SetInARunningApp_LeavesTheVaultOpenForThatRun()
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");

        vault.SetPassword(Password);
        vault.Set(Guid.Empty, "added-afterwards");

        Assert.False(vault.IsLocked);
        Assert.Equal("server-password", vault.Get(id));
        var next = new Vault();
        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("added-afterwards", next.Get(Guid.Empty));
    }

    [Fact]
    public void Password_WhileTheVaultIsShut_NothingIsKeptAndNoFileIsTouched()
    {
        // The danger is a vault that takes its own key file for one it cannot read and starts afresh with a new key:
        // everything saved before would be left behind for good.
        Guid id = Guid.NewGuid();
        var first = new Vault();
        first.Set(id, "server-password");
        first.SetPassword(Password);
        byte[] key = File.ReadAllBytes(KeyFile);
        byte[] data = File.ReadAllBytes(DataFile);

        var shut = new Vault();
        shut.Set(Guid.NewGuid(), "typed-while-shut");
        shut.Remove(id);
        shut.SetLocal("name", "value");
        bool opened = shut.TryUnlock();

        Assert.False(opened);
        Assert.True(shut.IsLocked);
        Assert.Empty(shut.Entries);
        Assert.Equal(key, File.ReadAllBytes(KeyFile));
        Assert.Equal(data, File.ReadAllBytes(DataFile));
        Assert.Empty(SetAside);
        Assert.True(shut.UnlockWithPassword(Password));
        Assert.Equal("server-password", shut.Get(id));
    }

    [Fact]
    public void Password_WhileTheVaultIsShut_UnlockSaysThatThePasswordIsNeeded()
    {
        new Vault().SetPassword(Password);

        var refused = Assert.Throws<VaultLockedException>(() => new Vault().Unlock());

        Assert.Equal(VaultLockReason.PasswordNeeded, refused.Reason);
    }

    [Fact]
    public void Password_IsNotInTheKeyFile_AndTheSamePasswordTwiceGivesTwoDifferentFiles()
    {
        var vault = new Vault();
        vault.SetPassword(Password);
        byte[] first = File.ReadAllBytes(KeyFile);
        vault.SetPassword(Password);
        byte[] second = File.ReadAllBytes(KeyFile);

        Assert.NotEqual(first, second);
        Assert.Equal(-1, first.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)));
        Assert.Equal(-1, first.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Password)));
    }

    [Fact]
    public void Password_TheCopyOfTheOldKeyFile_IsNotLeftBesideTheNewOne()
    {
        // The file as it was before still opens without any password, so a copy of it must not stay behind.
        var vault = new Vault();
        vault.Set(Guid.NewGuid(), "server-password");

        vault.SetPassword(Password);

        Assert.False(File.Exists(KeyFile + ".bak"));
    }

    [Fact]
    public void Password_Changed_OnlyTheNewOneOpens()
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);

        vault.SetPassword("another password entirely");

        var next = new Vault();
        Assert.False(next.UnlockWithPassword(Password));
        Assert.True(next.UnlockWithPassword("another password entirely"));
        Assert.Equal("server-password", next.Get(id));
        Assert.False(File.Exists(KeyFile + ".bak"));
    }

    [Fact]
    public void Password_IsPassword_TellsWithoutOpeningAnything()
    {
        new Vault().SetPassword(Password);
        var shut = new Vault();

        Assert.True(shut.IsPassword(Password));
        Assert.False(shut.IsPassword(Password + " "));
        Assert.False(shut.IsPassword(string.Empty));
        Assert.True(shut.IsLocked);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("1234567")]
    public void Password_ThatIsTooShort_IsNotTakenAndTheVaultStaysAsItWas(string password)
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");

        Assert.Throws<ArgumentException>(() => vault.SetPassword(password));

        Assert.False(vault.PasswordEnabled);
        Assert.Equal("server-password", new Vault().Get(id));
    }

    [Fact]
    public void Password_OnAVaultWithoutOne_IsNeverRight()
    {
        var vault = new Vault();

        Assert.False(vault.PasswordEnabled);
        Assert.False(vault.IsPassword(Password));
        Assert.True(vault.UnlockWithPassword("anything"));
    }

    [Fact]
    public void Password_TypedInAnotherForm_StillOpens()
    {
        // The same letters arrive composed from one keyboard and as letter plus accent from another.
        new Vault().SetPassword("caf\u00E9 au lait");

        Assert.True(new Vault().UnlockWithPassword("cafe\u0301 au lait"));
    }

    [Fact]
    public void Password_WithHalfACharacterInIt_IsTriedLikeAnyOther()
    {
        // Half of a pair of code units, as a paste can leave one: text that has no form to be brought to.
        const string Broken = "half a \ud83d character";
        var vault = new Vault();
        vault.Set(Guid.NewGuid(), "secret");
        vault.SetPassword("a whole password");

        var next = new Vault();
        Assert.False(next.UnlockWithPassword(Broken));
        Assert.False(next.IsPassword(Broken));
        Assert.True(next.UnlockWithPassword("a whole password"));

        // Set as a password it opens again, typed the same way, and nothing else does.
        next.SetPassword(Broken);
        var later = new Vault();
        Assert.False(later.UnlockWithPassword("half a  character"));
        Assert.True(later.UnlockWithPassword(Broken));
    }

    [Fact]
    public void Password_TakenAway_TheVaultOpensWithoutOneAgain()
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);

        vault.RemovePassword();

        var next = new Vault();
        Assert.False(next.PasswordEnabled);
        Assert.False(next.IsLocked);
        Assert.Equal("server-password", next.Get(id));
        Assert.False(File.Exists(KeyFile + ".bak"));
    }

    [Fact]
    public void Password_TakenAwayWhileTheVaultIsShut_IsRefusedAndStays()
    {
        new Vault().SetPassword(Password);
        byte[] key = File.ReadAllBytes(KeyFile);
        var shut = new Vault();

        var refused = Assert.Throws<VaultLockedException>(shut.RemovePassword);

        Assert.Equal(VaultLockReason.PasswordNeeded, refused.Reason);
        Assert.Equal(key, File.ReadAllBytes(KeyFile));
        Assert.True(shut.PasswordEnabled);
    }

    [Fact]
    public void Password_SetWhileTheVaultIsShut_IsRefused()
    {
        // Otherwise anyone at the keyboard could give a shut vault a password of their own.
        new Vault().SetPassword(Password);
        byte[] key = File.ReadAllBytes(KeyFile);
        var shut = new Vault();

        Assert.Throws<VaultLockedException>(() => shut.SetPassword("someone else's password"));

        Assert.Equal(key, File.ReadAllBytes(KeyFile));
        Assert.True(new Vault().UnlockWithPassword(Password));
    }

    [Fact]
    public void Password_Forgotten_AnEmptyVaultIsStartedAndTheOldFilesAreKept()
    {
        Guid id = Guid.NewGuid();
        var first = new Vault();
        first.Set(id, "server-password");
        first.SetPassword(Password);
        var shut = new Vault();

        shut.Reset();
        shut.Set(id, "entered-again");

        Assert.False(shut.IsLocked);
        Assert.False(shut.PasswordEnabled);
        Assert.True(shut.IsAvailable);
        Assert.Equal(2, SetAside.Length);
        Assert.Equal("entered-again", new Vault().Get(id));
    }

    [WindowsFact]
    public void Password_AndWindowsHello_AreNeverLaidOverEachOther()
    {
        WindowsHelloProtector.SignerOverride = new FakeHello();
        var withHello = new Vault();
        withHello.EnableHello();

        var first = Assert.Throws<VaultLockedException>(() => withHello.SetPassword(Password));

        Assert.Equal(VaultLockReason.Unavailable, first.Reason);
        Assert.True(withHello.HelloEnabled);
        Assert.False(withHello.PasswordEnabled);

        withHello.DisableHello();
        withHello.SetPassword(Password);
        var second = Assert.Throws<VaultLockedException>(withHello.EnableHello);

        Assert.Equal(VaultLockReason.Unavailable, second.Reason);
        Assert.True(withHello.PasswordEnabled);
        Assert.False(withHello.HelloEnabled);
    }

    [Fact]
    public void Password_TheKeyFile_LooksToAnElioFromBeforePasswordsLikeTheWorkOfANewerOne()
    {
        // That Elio puts a key file it cannot make out aside, and the vault with it. One that begins like a key behind
        // Windows Hello of a later version it leaves alone, and says that a newer Elio is needed.
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);

        byte[] unwrapped = new TestKeyProtector(1).Unprotect(File.ReadAllBytes(KeyFile))!;

        Assert.Equal([.. "ELIOHELO"u8, 2], unwrapped[..9]);
        Assert.False(WindowsHelloProtector.IsHelloBlob(unwrapped));
        Assert.True(VaultPassword.IsPasswordBlob(unwrapped));
        Assert.False(vault.HelloEnabled);
        var next = new Vault();
        Assert.True(next.PasswordEnabled);
        Assert.False(next.HelloEnabled);
        Assert.True(next.IsPassword(Password));
    }

    [Fact]
    public void Password_AKeyFileThatHoldsNothingButTheBlob_OpensAsWell()
    {
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);
        var device = new TestKeyProtector(1);
        File.WriteAllBytes(KeyFile, device.Protect(device.Unprotect(File.ReadAllBytes(KeyFile))![9..])!);

        var next = new Vault();

        Assert.True(next.PasswordEnabled);
        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("server-password", next.Get(id));
    }

    [WindowsFact]
    public void AFileThatCannotBeRead_LeavesTheVaultShutAndEverythingWhereItIs()
    {
        // A virus scanner or a backup holds a file for a moment. Taken for a file that is not there, or is no good, it
        // would be replaced by a new key and an empty vault.
        Guid id = Guid.NewGuid();
        new Vault().Set(id, "server-password");
        byte[] key = File.ReadAllBytes(KeyFile), data = File.ReadAllBytes(DataFile);

        foreach (string held in new[] { KeyFile, DataFile })
        {
            Vault vault;
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                vault = new Vault();
                Assert.True(vault.IsLocked);
                Assert.Null(vault.Get(id));
                vault.Set(Guid.NewGuid(), "typed-meanwhile");
                Assert.Equal(VaultLockReason.Failed, Assert.Throws<VaultLockedException>(vault.Unlock).Reason);
            }

            Assert.Equal(key, File.ReadAllBytes(KeyFile));
            Assert.Equal(data, File.ReadAllBytes(DataFile));
            Assert.Empty(SetAside);
            Assert.True(vault.TryUnlock());
            Assert.Equal("server-password", vault.Get(id));
        }
    }

    [WindowsFact]
    public void Password_GivenWhileAFileCannotBeRead_IsNotCalledWrongAndNothingIsTouched()
    {
        Guid id = Guid.NewGuid();
        var first = new Vault();
        first.Set(id, "server-password");
        first.SetPassword(Password);
        byte[] data = File.ReadAllBytes(DataFile);
        var next = new Vault();

        foreach (string held in new[] { KeyFile, DataFile })
        {
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(VaultLockReason.Failed, Assert.Throws<VaultLockedException>(() => next.UnlockWithPassword(Password)).Reason);

            Assert.True(next.IsLocked);
            Assert.Equal(data, File.ReadAllBytes(DataFile));
            Assert.Empty(SetAside);
        }

        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Password_KeyFileMadeOnAnotherDevice_IsNotTakenForOneOfThisDevice()
    {
        // On a phone and on Windows the key behind the password is wrapped by the device as well, so the file alone,
        // carried elsewhere, is not even recognized as one that a password opens.
        new Vault().SetPassword(Password);

        VaultKeys.Platform = new TestKeyProtector(2);
        var elsewhere = new Vault();

        Assert.False(elsewhere.PasswordEnabled);
    }

    [Fact]
    public void Keychain_PasswordSet_TakesTheKeyOutOfTheKeychain()
    {
        // The key the keychain kept would open the vault without the password for as long as it stayed there.
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        Assert.Equal(1, keychain.Count);
        Assert.False(File.Exists(KeyFile));

        vault.SetPassword(Password);

        Assert.Equal(0, keychain.Count);
        Assert.True(File.Exists(KeyFile));
        var next = new Vault();
        Assert.True(next.IsLocked);
        Assert.Equal(0, keychain.Count);
        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Keychain_ThatWillNotLetGoOfTheKey_NoPasswordIsSetAtAll()
    {
        FakeKeychain keychain = UseKeychain();
        keychain.KeepsEverything = true;
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");

        var refused = Assert.Throws<VaultLockedException>(() => vault.SetPassword(Password));

        Assert.Equal(VaultLockReason.Failed, refused.Reason);
        Assert.False(File.Exists(KeyFile));
        Assert.False(vault.PasswordEnabled);
        var next = new Vault();
        Assert.False(next.IsLocked);
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Keychain_ThatStoppedAnswering_NoPasswordIsSetAtAll()
    {
        // A keychain that does not answer cannot say that it let go of the key. Taking its silence for that would
        // leave the key where it was, behind a password that protects nothing.
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        keychain.Dead = true;

        var refused = Assert.Throws<VaultLockedException>(() => vault.SetPassword(Password));

        Assert.Equal(VaultLockReason.Failed, refused.Reason);
        Assert.False(File.Exists(KeyFile));
        keychain.Dead = false;
        Assert.Equal(1, keychain.Count);
        var next = new Vault();
        Assert.False(next.PasswordEnabled);
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Keychain_ThatDidNotAnswerAtStart_AVaultFromBeforeIsPutAsideAndItsKeyLeftAlone()
    {
        // The keyring is down today. A password gives the vault a key of its own, and what the keyring's key locked
        // is kept for the day the keyring answers again.
        FakeKeychain keychain = UseKeychain();
        new Vault().Set(Guid.NewGuid(), "from-before");
        byte[] before = File.ReadAllBytes(DataFile);
        keychain.Dead = true;
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        Assert.False(vault.IsAvailable);
        vault.Set(id, "typed-this-run");

        vault.SetPassword(Password);

        string aside = Assert.Single(SetAside);
        Assert.StartsWith("vault.dat.unreadable-", aside);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(DataDirectory, aside)));
        keychain.Dead = false;
        Assert.Equal(1, keychain.Count);

        // Changing the password later does not reach for that key either: it is not this vault's.
        var next = new Vault();
        Assert.True(next.UnlockWithPassword(Password));
        next.SetPassword("another password");
        Assert.Equal(1, keychain.Count);
        Assert.Equal("typed-this-run", next.Get(id));
    }

    [Fact]
    public void Keychain_ThatAnswersAgain_TheVaultThatWasPutAsideIsBack()
    {
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        new Vault().Set(id, "server-password");
        byte[] key = keychain.Read(DataDirectory)!;

        // The keyring was set up anew and gives Elio a new key, and Elio works with that for a while. Then the old
        // keyring is brought back.
        keychain.Remove(DataDirectory);
        new Vault().Set(Guid.NewGuid(), "typed-meanwhile");
        Assert.Single(SetAside);
        keychain.Write(DataDirectory, key);

        Assert.Equal("server-password", new Vault().Get(id));

        // What was typed meanwhile is not lost either.
        Assert.Single(SetAside);
    }

    [Fact]
    public void Keychain_OfAnElioFromBeforePasswords_TheVaultIsBackWithThePassword()
    {
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);

        // Such an Elio does not look for a key file on these systems, finds the keychain empty, makes a key of its own
        // and starts with an empty vault.
        string hidden = KeyFile + ".hidden";
        File.Move(KeyFile, hidden);
        new Vault().Set(Guid.NewGuid(), "typed-meanwhile");
        Assert.Equal(1, keychain.Count);
        File.Move(hidden, KeyFile);

        var next = new Vault();
        Assert.True(next.IsLocked);
        Assert.True(next.UnlockWithPassword(Password));

        Assert.Equal("server-password", next.Get(id));
        Assert.Single(SetAside);
        var again = new Vault();
        Assert.True(again.UnlockWithPassword(Password));
        Assert.Equal("server-password", again.Get(id));
    }

    [Fact]
    public void Keychain_AskedJustWhenThePasswordIsSet_NoNewKeyIsMade()
    {
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var window = new Vault();
        window.Set(id, "server-password");
        keychain.WhileAsked = () => window.SetPassword(Password);

        // The copy of Elio that an AI tool starts.
        var other = new Vault();

        Assert.True(other.IsLocked);
        Assert.Equal(0, keychain.Count);
        Assert.Empty(SetAside);
        Assert.True(other.UnlockWithPassword(Password));
        Assert.Equal("server-password", other.Get(id));
    }

    [Fact]
    public void Keychain_ThatStillHasTheKeyWhenThePasswordIsChanged_LetsGoOfItThen()
    {
        // Elio was stopped between writing the key file and emptying the keychain, so the key is in both.
        FakeKeychain keychain = UseKeychain();
        var vault = new Vault();
        vault.Set(Guid.NewGuid(), "server-password");
        byte[] key = keychain.Read(ElioPaths.DataDirectory)!;
        vault.SetPassword(Password);
        keychain.Write(ElioPaths.DataDirectory, key);

        vault.SetPassword("another password");

        Assert.Equal(0, keychain.Count);
        Assert.True(new Vault().UnlockWithPassword("another password"));
    }

    [Fact]
    public void Keychain_ThatKeepsTheKeyWhenThePasswordIsChanged_ThePasswordStaysAsItWas()
    {
        FakeKeychain keychain = UseKeychain();
        var vault = new Vault();
        vault.Set(Guid.NewGuid(), "server-password");
        byte[] key = keychain.Read(ElioPaths.DataDirectory)!;
        vault.SetPassword(Password);
        keychain.Write(ElioPaths.DataDirectory, key);
        keychain.KeepsEverything = true;
        byte[] file = File.ReadAllBytes(KeyFile);

        var refused = Assert.Throws<VaultLockedException>(() => vault.SetPassword("another password"));

        Assert.Equal(VaultLockReason.Failed, refused.Reason);
        Assert.Equal(file, File.ReadAllBytes(KeyFile));
        Assert.True(new Vault().UnlockWithPassword(Password));
    }

    [Fact]
    public void Keychain_ThatTakesTheKeyAndDoesNotGiveItBack_ThePasswordStays()
    {
        // The key file is the only place the key is in. It must not go before the keychain shows that it has the key.
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);
        keychain.Forgetful = true;
        byte[] file = File.ReadAllBytes(KeyFile);

        var refused = Assert.Throws<VaultLockedException>(vault.RemovePassword);

        Assert.Equal(VaultLockReason.Unavailable, refused.Reason);
        Assert.Equal(file, File.ReadAllBytes(KeyFile));
        var next = new Vault();
        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Keychain_PasswordTakenAway_PutsTheKeyBackAndRemovesTheFile()
    {
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        vault.SetPassword(Password);

        vault.RemovePassword();

        Assert.Equal(1, keychain.Count);
        Assert.False(File.Exists(KeyFile));
        var next = new Vault();
        Assert.False(next.IsLocked);
        Assert.False(next.PasswordEnabled);
        Assert.Equal("server-password", next.Get(id));
    }

    [Fact]
    public void Keychain_IsAskedForTheKeyOfTheVaultsOwnFolder_AlsoOnceTheDataFolderIsAnother()
    {
        // The folder is named by a variable, which the tests change while the app's one vault goes on. The files of that
        // vault stay where they are, and its key has to be looked for under the same name.
        FakeKeychain keychain = UseKeychain();
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        vault.Set(id, "server-password");
        Environment.SetEnvironmentVariable("ELIO_DATA_DIR", TestData.Root);

        vault.SetPassword(Password);
        Assert.Equal(0, keychain.Count);
        vault.RemovePassword();
        Assert.Equal(1, keychain.Count);

        Environment.SetEnvironmentVariable("ELIO_DATA_DIR", DataDirectory);
        Assert.Equal("server-password", new Vault().Get(id));
    }

    [Fact]
    public void NoKeyring_APasswordGivesTheVaultAKeyAndKeepsWhatWasOnlyInMemory()
    {
        UseKeychain(dead: true);
        Guid id = Guid.NewGuid();
        var vault = new Vault();
        Assert.False(vault.IsAvailable);
        vault.Set(id, "typed-this-run");
        Assert.False(File.Exists(DataFile));

        vault.SetPassword(Password);

        Assert.True(vault.IsAvailable);
        Assert.True(vault.PasswordEnabled);
        Assert.Equal("typed-this-run", vault.Get(id));
        var next = new Vault();
        Assert.True(next.IsAvailable);
        Assert.True(next.IsLocked);
        Assert.True(next.UnlockWithPassword(Password));
        Assert.Equal("typed-this-run", next.Get(id));
    }

    [Fact]
    public void NoKeyring_ThePasswordCannotBeTakenAway_BecauseTheKeyHasNowhereElseToGo()
    {
        UseKeychain(dead: true);
        var vault = new Vault();
        vault.SetPassword(Password);
        byte[] key = File.ReadAllBytes(KeyFile);

        var refused = Assert.Throws<VaultLockedException>(vault.RemovePassword);

        Assert.Equal(VaultLockReason.Unavailable, refused.Reason);
        Assert.Equal(key, File.ReadAllBytes(KeyFile));
        Assert.True(new Vault().UnlockWithPassword(Password));
    }

    [Fact]
    public void NoKeyring_AVaultStartedAnewAfterALostPassword_KeepsNothingAgainUntilItHasANewOne()
    {
        UseKeychain(dead: true);
        new Vault().SetPassword(Password);
        var shut = new Vault();

        shut.Reset();

        Assert.False(shut.IsAvailable);
        Assert.False(shut.IsLocked);
        Assert.False(shut.PasswordEnabled);
        shut.SetPassword("a new password");
        Assert.True(new Vault().UnlockWithPassword("a new password"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(31)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(92)]
    public void Blob_OfTheWrongLength_IsCalledDamagedAndNothingElseIsThrown(int length)
    {
        byte[] whole = VaultPassword.Seal(RandomNumberGenerator.GetBytes(32), Password);
        Assert.Equal(91, whole.Length);
        byte[] changed = new byte[length];
        whole.AsSpan(0, Math.Min(length, whole.Length)).CopyTo(changed);

        var refused = Assert.Throws<VaultLockedException>(() => VaultPassword.Open(changed, Password));

        Assert.Equal(VaultLockReason.Failed, refused.Reason);
    }

    [Fact]
    public void Blob_WithAnyByteChanged_DoesNotOpen()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] whole = VaultPassword.Seal(key, Password);
        Assert.Equal(key, VaultPassword.Open(whole, Password));

        for (int at = 0; at < whole.Length; at++)
        {
            byte[] changed = (byte[])whole.Clone();
            changed[at] ^= 0x01;

            byte[]? opened;
            try
            {
                opened = VaultPassword.Open(changed, Password);
            }
            catch (VaultLockedException)
            {
                // A changed header can ask for a stretching that is out of range, or name another version.
                continue;
            }

            Assert.True(opened is null, $"The byte at {at} was changed and the key still came out.");
        }
    }

    [Fact]
    public void Blob_FromANewerVersion_SaysSo()
    {
        byte[] whole = VaultPassword.Seal(RandomNumberGenerator.GetBytes(32), Password);
        whole[8] = 2;

        var refused = Assert.Throws<VaultLockedException>(() => VaultPassword.Open(whole, Password));

        Assert.Contains("newer version", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(4, 1, 1)]
    [InlineData(int.MaxValue, 1, 1)]
    [InlineData(-1, 1, 1)]
    [InlineData(2 * 1024 * 1024, 1, 1)]
    [InlineData(64, 0, 1)]
    [InlineData(64, 200, 1)]
    [InlineData(64, 1, 0)]
    [InlineData(64, 1, 200)]
    public void Blob_ThatAsksForAStretchingOutOfRange_IsRefusedBeforeAnyWorkIsDone(int memoryKiB, int iterations, int parallelism)
    {
        // A damaged file must not be able to ask for all the memory there is, or for a day of work.
        byte[] whole = VaultPassword.Seal(RandomNumberGenerator.GetBytes(32), Password);
        BinaryPrimitives.WriteInt32LittleEndian(whole.AsSpan(9), memoryKiB);
        whole[13] = (byte)iterations;
        whole[14] = (byte)parallelism;

        var refused = Assert.Throws<VaultLockedException>(() => VaultPassword.Open(whole, Password));

        Assert.Equal(VaultLockReason.Failed, refused.Reason);
    }

    [Fact]
    public void Blob_IsStretchedTheWayTheAppMeansTo_UnlessATestSaysOtherwise()
    {
        // The light stretching of these tests must never be what the app writes.
        VaultPassword.CostOverride = null;
        byte[] whole = VaultPassword.Seal(RandomNumberGenerator.GetBytes(32), Password);

        Assert.Equal(64 * 1024, BinaryPrimitives.ReadInt32LittleEndian(whole.AsSpan(9)));
        Assert.Equal(3, whole[13]);
        Assert.Equal(4, whole[14]);
        Assert.True(Vault.MinPasswordLength >= 8);
    }
}
