using System.Security.Cryptography;
using System.Text.Json;

namespace Elio.Core;

/// <summary>
/// Secrets that another program keeps. It hands this one something to use in the place of each, and is told what
/// is saved or removed. The web version works this way: the passwords stay with the program that serves it.
/// </summary>
public interface IVaultElsewhere
{
    IReadOnlyDictionary<Guid, VaultEntry> Entries { get; }

    void Set(Guid id, string secret);

    void Remove(Guid id);
}

/// <summary>
/// Passwords and key passphrases, encrypted on disk. The encryption key is itself locked to the
/// signed-in user by the operating system, so a copied file is useless on its own. The user can put the key
/// behind a password of their own instead, which is also the only way to keep anything where the system has no
/// keyring, and the only one that opens the vault on another computer.
/// </summary>
public sealed class Vault
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly byte[] Context = "elio-vault-v1"u8.ToArray();

    // The folder this vault was opened in. Its files are there, and the system's keychain keeps its key under that name.
    private readonly string _directory = ElioPaths.DataDirectory;
    private readonly string _keyPath = Path.Combine(ElioPaths.DataDirectory, "vault.key");
    private readonly string _dataPath = Path.Combine(ElioPaths.DataDirectory, "vault.dat");
    private readonly Lock _gate = new();

    // How the key is kept in its file: by the platform head's protector, or by DPAPI on Windows. Null where
    // the key does not live in a file at all.
    private readonly IKeyProtector? _protector;

    // On Windows the file is always read through this. It hands back a key stored without Windows Hello as
    // it is, and asks for a gesture for one stored with it.
    private readonly WindowsHelloProtector? _hello;

    // Not fixed for good: a password gives a vault to a system that had nowhere to keep its key.
    private bool _available;
    private byte[]? _key;

    // Null while the vault is locked, behind Windows Hello or behind its password.
    private VaultContents? _contents;

    // Set when the key in memory came through Windows Hello, with the moment it did, so that it is dropped
    // again when Hello is told to forget.
    private bool _keyFromHello;
    private int _helloEpoch;

    /// <summary>False where no system key store is wired up yet. Secrets then last only as long as the app.</summary>
    public bool IsAvailable => _available;

    /// <summary>
    /// What would make the vault work, in words for the user, where it does not and something can be done about it.
    /// Null while the vault works, and where there is nothing to suggest.
    /// </summary>
    /// <remarks>
    /// Only Linux has this to say: its key store is a program that may not be installed, in front of a keyring that
    /// may not be running. Left unsaid, a password that is asked for again after every start looks like a fault.
    /// </remarks>
    public string? KeyStoreHelp =>
        _available || _protector is not null || !OperatingSystem.IsLinux() ? null
        : (SystemKeyStore.Supported ? L.T("Saved passwords are kept with the system's keyring, and none answered. Start one, such as GNOME Keyring, KWallet or KeePassXC, and start Elio again.")
            : L.T("Saved passwords are kept with the system's keyring, and the secret-tool command that reaches it is not installed. Install the libsecret-tools package (libsecret on Fedora and Arch Linux) and start Elio again."))
          + " " + L.T("Or give the vault a password of your own, with \"Set a password for the vault\" in the command palette.");

    /// <summary>A note that something is not kept on this device, and after it what would change that, where something would.</summary>
    public string WithHelp(string note) => KeyStoreHelp is string help ? note + " " + help : note;

    /// <summary>Whether the vault's key is behind a password of the user's own. Never prompts.</summary>
    public bool PasswordEnabled
    {
        get
        {
            try
            {
                return PasswordBlob() is not null;
            }
            catch (VaultLockedException)
            {
                // The file cannot be read right now, so there is nothing to say about it.
                return false;
            }
        }
    }

    /// <summary>
    /// Whether the vault's password opens it wherever its files are copied to. Otherwise the vault opens only on this
    /// computer, with a password as without one. Never prompts.
    /// </summary>
    public bool OpensElsewhere
    {
        get
        {
            try
            {
                return ReadIfThere(_keyPath) is byte[] stored && VaultPassword.IsPasswordBlob(stored);
            }
            catch (VaultLockedException)
            {
                return false;
            }
        }
    }

    /// <summary>The shortest password <see cref="SetPassword"/> takes.</summary>
    public static int MinPasswordLength => VaultPassword.MinLength;

    /// <summary>Whether this vault can be put behind Windows Hello at all. <see cref="WindowsHelloProtector.IsAvailable"/> says whether Hello is set up.</summary>
    public bool HelloSupported => _hello is not null && _available;

    /// <summary>Whether the key file on disk needs a Windows Hello gesture to be read. Never prompts.</summary>
    public bool HelloEnabled
    {
        get
        {
            try
            {
                return _hello is not null && File.Exists(_keyPath) && _hello.IsProtected(AtomicFile.Read(_keyPath));
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Whether the vault is shut: the next use would ask for a Windows Hello gesture, or the vault's password has not been given. Never prompts.</summary>
    public bool IsLocked
    {
        get
        {
            lock (_gate)
            {
                ForgetIfRelocked();
                return _available && _contents is null;
            }
        }
    }

    /// <summary>Raised when a server's secret is set or removed, so it can be synced.</summary>
    public event Action? Changed;

    /// <summary>Set before the vault is first used, where the secrets are kept by another program.</summary>
    public static IVaultElsewhere? Elsewhere { get; set; }

    private readonly IVaultElsewhere? _elsewhere;

    public Vault()
    {
        _elsewhere = Elsewhere;
        if (_elsewhere is not null)
        {
            _contents = new VaultContents { Entries = new(_elsewhere.Entries) };
            _available = true;
            return;
        }

        _protector = VaultKeys.Platform;

        // A test that stands in for the system's keychain wants the way a Mac or a Linux desktop keeps the key,
        // whatever it runs on.
        if (OperatingSystem.IsWindows() && SystemKeyStore.Override is null)
        {
            _protector ??= new DpapiProtector(Context);
            _hello = new WindowsHelloProtector(_protector);
        }

        // Opening the app must not raise a Windows Hello prompt, so a vault behind Hello starts out locked
        // and asks on first use.
        bool locked;
        try
        {
            _key = LoadOrCreateKey(prompt: false, out locked);
            if (!locked) _contents = _key is null ? new VaultContents() : Read(_key);
        }
        catch (VaultLockedException)
        {
            // A key file behind Hello that this copy cannot read, written by a newer Elio or damaged, or a file that
            // cannot be read at all just now. The app still starts, with the vault locked; opening it says why, and the
            // files are left exactly as they are.
            _key = null;
            locked = true;
        }

        _available = _key is not null || locked;
    }

    /// <summary>
    /// Opens the vault if it is locked, asking for a Windows Hello gesture. The prompt blocks the calling
    /// thread until it is answered. Reading or changing a secret does the same on its own; this is for asking
    /// at a moment of the app's choosing. A vault behind a password of its own is not opened this way, since
    /// only the app can ask for that: see <see cref="UnlockWithPassword"/>.
    /// </summary>
    /// <exception cref="VaultLockedException">The user cancelled, Hello could not open the vault, or the vault waits for its password. Nothing was changed.</exception>
    public void Unlock()
    {
        lock (_gate) _declined = false;
        _ = Open();
    }

    /// <summary>As <see cref="Unlock"/>, but answers false in place of throwing.</summary>
    public bool TryUnlock()
    {
        try
        {
            Unlock();
            return true;
        }
        catch (VaultLockedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens a vault that is behind a password. Stretching the password takes a moment by design, so this belongs on
    /// a thread that may wait.
    /// </summary>
    /// <returns>False when this is not the vault's password. True when the vault is open afterwards, which it also is when it was open already.</returns>
    /// <exception cref="VaultLockedException">The key file is damaged, or was written by a newer Elio, and no password opens it here. Or one of the files cannot be read right now.</exception>
    public bool UnlockWithPassword(string password)
    {
        byte[]? blob;
        lock (_gate)
        {
            ForgetIfRelocked();
            if (_contents is not null) return true;
            blob = PasswordBlob();
        }

        // No password on this vault: it opens the way it always has.
        if (blob is null) return TryUnlock();

        // Outside the lock, so that nothing else that looks at the vault waits for the stretching.
        if (VaultPassword.Open(blob, password) is not byte[] key) return false;

        lock (_gate)
        {
            if (_contents is null)
            {
                _contents = Read(key);
                _key = key;
                _declined = false;
            }

            return true;
        }
    }

    /// <summary>Whether this is the vault's password, for asking once more before it is changed or taken away. Takes as long as opening does.</summary>
    public bool IsPassword(string password)
    {
        try
        {
            if (PasswordBlob() is not byte[] blob || VaultPassword.Open(blob, password) is not byte[] key) return false;

            CryptographicOperations.ZeroMemory(key);
            return true;
        }
        catch (VaultLockedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts the vault's key behind a password of the user's own, or changes that password. The stored secrets are
    /// untouched: only the way to the key changes. From the next start on the vault begins shut, and only
    /// <see cref="UnlockWithPassword"/> opens it. Where the system had nowhere to keep a key, this is what gives
    /// the vault one. Stretching the password takes a moment by design.
    /// </summary>
    /// <remarks>
    /// The key itself stays the same. So a copy of the key file from before, or the key as the system's keychain
    /// kept it, would still open the vault without the password, and what Elio itself keeps of either is removed
    /// here. A copy that someone made earlier is beyond reach, as it is when Windows Hello is turned on.
    /// </remarks>
    /// <param name="elsewhere">
    /// Whether the password is to open the vault on other computers too, see <see cref="OpensElsewhere"/>. The key file
    /// is then left without what binds it to this device, and whoever has a copy can try passwords on it. Null leaves
    /// that as it is. Where the system keeps the key in a keychain and not in a file, there is nothing to choose: a
    /// password always opens it everywhere.
    /// </param>
    /// <exception cref="VaultLockedException">The vault is shut and has to be opened first, or the key could not be saved or could not be taken out of the system's keychain. The vault is as it was.</exception>
    /// <exception cref="ArgumentException">The password is shorter than <see cref="MinPasswordLength"/>. Whoever asks the user for it checks that first and says so.</exception>
    public void SetPassword(string password, bool? elsewhere = null)
    {
        if (password.Length < VaultPassword.MinLength) throw new ArgumentException("The vault's password is too short.", nameof(password));

        byte[]? before;
        byte[] key;
        bool changing;
        lock (_gate)
        {
            // One lock at a time. Hello wraps the key in its own way, and laying a password over that would leave a
            // vault that needs both and can be repaired by neither.
            if (HelloEnabled)
                throw new VaultLockedException(VaultLockReason.Unavailable, L.T("The vault is behind Windows Hello. Turn that off in Settings first to give the vault a password."));

            _ = Open();
            before = _key;

            // A password that is being changed: the key came out of the key file, where the password before kept it.
            changing = PasswordBlob() is not null;

            // Where the system keeps no key there has been none so far, and what was saved lived only as long as the app.
            key = before is null ? RandomNumberGenerator.GetBytes(KeySize) : (byte[])before.Clone();
        }

        // Outside the lock, so that nothing else that looks at the vault waits for the stretching.
        byte[] blob = VaultPassword.Seal(key, password);

        lock (_gate)
        {
            try
            {
                // The vault was started anew or shut while the password was being stretched: the key that was
                // wrapped is no longer its key.
                if (!ReferenceEquals(before, _key))
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

                // The key the system's keychain keeps would open the vault without the password for as long as it
                // stayed there. If it cannot be taken out, the password would protect nothing while looking as if
                // it did, so it is not set at all. A keychain that does not answer cannot say that the key is gone:
                // it has to give the key out now, and no longer afterwards. Only this vault's own key is looked for.
                // One that a vault from before left there opens nothing here, and that vault may still want it.
                bool held = before is not null && KeychainHolds(before);
                if (before is not null && !changing && !held && _protector is null && SystemKeyStore.Supported)
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be taken out of the system's keychain, so a password would protect nothing. The vault is as it was."));

                // A password that is being changed found the keychain empty the first time round, unless Elio was
                // stopped between writing the file and emptying it. The key is in the file as well, so it leaves the
                // keychain before anything is written.
                if (held && changing && !LetGoOf(before!))
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be taken out of the system's keychain, so a password would protect nothing. The vault is as it was."));

                byte[]? stored = _protector is null || (elsewhere ?? OpensElsewhere) ? blob : _protector.Protect(VaultPassword.ForKeyFile(blob));
                if (stored is null)
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

                AtomicFile.Write(_keyPath, stream => stream.Write(stored));

                // The copy of the previous file that is kept beside it would still open without the password.
                File.Delete(_keyPath + ".bak");

                if (held && !changing && !LetGoOf(before!))
                {
                    // The keychain still gives the key out, so nothing is lost with the file that was just written.
                    File.Delete(_keyPath);
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be taken out of the system's keychain, so a password would protect nothing. The vault is as it was."));
                }

                if (before is not null) return;

                // A vault file from a time when the system still kept a key cannot be read under the new one. It is
                // put aside, not written over: the keyring that did not answer today may hold its key tomorrow.
                PutAside(_dataPath);

                // What was only held in memory until now is saved, under the key that has just been made.
                _key = (byte[])key.Clone();
                _available = true;
                Write();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    // Whether the system's keychain gives out this very key right now. False where the key is kept another way, and
    // for a keychain that does not answer.
    private bool KeychainHolds(byte[] key) =>
        _protector is null
        && SystemKeyStore.Supported
        && SystemKeyStore.Read(_directory) is byte[] kept
        && CryptographicOperations.FixedTimeEquals(kept, key);

    // Takes the key out of the system's keychain, which gave it out a moment ago. Whether that worked is read from
    // the keychain itself, since the tools answer differently when there was nothing to remove.
    private bool LetGoOf(byte[] key)
    {
        _ = SystemKeyStore.Remove(_directory);
        return !KeychainHolds(key);
    }

    /// <summary>Takes the password away again: the key goes back to where the system keeps it. The vault has to be open.</summary>
    /// <exception cref="VaultLockedException">The vault is shut, or this system has nowhere else to keep the key. The vault is as it was.</exception>
    public void RemovePassword()
    {
        lock (_gate)
        {
            if (PasswordBlob() is null) return;

            _ = Open();
            if (_key is null)
                throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

            if (_protector is not null)
            {
                if (_protector.Protect(_key) is not byte[] wrapped)
                    throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

                AtomicFile.Write(_keyPath, stream => stream.Write(wrapped));
                File.Delete(_keyPath + ".bak");
                return;
            }

            // The file is the only place the key is in, so it goes only once the keychain gives the key back out.
            if (!SystemKeyStore.Supported || !SystemKeyStore.Write(_directory, _key) || !KeychainHolds(_key))
                throw new VaultLockedException(VaultLockReason.Unavailable, L.T("This system has nowhere else to keep the vault's key, so the password stays."));

            File.Delete(_keyPath);
            File.Delete(_keyPath + ".bak");
        }
    }

    /// <summary>
    /// Puts the vault's key behind Windows Hello. The stored secrets are untouched: only the key file is
    /// rewritten. Windows asks for a gesture twice, to lock and to prove the lock opens.
    /// </summary>
    /// <exception cref="VaultLockedException">The user cancelled, or Hello cannot be used. The vault is as it was.</exception>
    public void EnableHello()
    {
        lock (_gate)
        {
            if (_hello is null || !_available)
                throw new VaultLockedException(VaultLockReason.Unavailable, L.T("Windows Hello is not available on this device."));
            if (PasswordBlob() is not null)
                throw new VaultLockedException(VaultLockReason.Unavailable, L.T("The vault has a password of its own. Take that away first to use Windows Hello."));
            if (HelloEnabled) return;

            _ = Open();
            if (_key is null || _hello.Protect(_key) is not byte[] locked)
                throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

            AtomicFile.Write(_keyPath, stream => stream.Write(locked));

            // The copy of the previous file that is kept beside it would still open without a gesture.
            File.Delete(_keyPath + ".bak");
            _keyFromHello = true;
            _helloEpoch = WindowsHelloProtector.Epoch;
        }
    }

    /// <summary>Takes the vault's key back out from behind Windows Hello. Asks for a gesture if the vault is locked.</summary>
    /// <exception cref="VaultLockedException">The user cancelled, or Hello could not open the vault. The vault is as it was.</exception>
    public void DisableHello()
    {
        lock (_gate)
        {
            if (_protector is null || !HelloEnabled) return;

            _ = Open();
            if (_key is null || _protector.Protect(_key) is not byte[] locked)
                throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key could not be saved."));

            AtomicFile.Write(_keyPath, stream => stream.Write(locked));
            _keyFromHello = false;
        }
    }

    /// <summary>
    /// Starts an empty vault with a new key, for when the old one can never be opened again: Windows Hello
    /// was reset, or the files came from another device. The old files are kept beside the new ones under
    /// another name, not deleted.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            PutAside(_keyPath);
            PutAside(_dataPath);

            Forget();
            _key = LoadOrCreateKey(prompt: false, out _);
            _contents = new VaultContents();

            // The vault that was put aside may have had a password on a system that keeps no key of its own.
            _available = _key is not null;
        }
    }

    private bool _declined;

    /// <summary>
    /// The secrets, or null while the vault is locked and the user has already said no to opening it. Asking again on
    /// every password lookup would bury them in prompts, so after one refusal the vault behaves as an empty one that
    /// keeps nothing, until <see cref="Unlock"/> or <see cref="TryUnlock"/> is called.
    /// </summary>
    private VaultContents? OpenUnlessDeclined()
    {
        lock (_gate)
        {
            if (_declined && _contents is null) return null;

            try
            {
                VaultContents contents = Open();
                _declined = false;
                return contents;
            }
            catch (VaultLockedException)
            {
                _declined = true;
                return null;
            }
        }
    }

    // Every read and write of the secrets comes through here, which is what makes a locked vault ask.
    private VaultContents Open()
    {
        lock (_gate)
        {
            ForgetIfRelocked();
            if (_contents is not null) return _contents;

            _key = LoadOrCreateKey(prompt: true, out _);
            return _contents = _key is null ? new VaultContents() : Read(_key);
        }
    }

    private void ForgetIfRelocked()
    {
        if (_keyFromHello && _helloEpoch != WindowsHelloProtector.Epoch) Forget();
    }

    private void Forget()
    {
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
        _contents = null;
        _keyFromHello = false;
    }

    private byte[]? LoadOrCreateKey(bool prompt, out bool locked)
    {
        locked = false;

        // Read once, and everything is decided by these bytes. Another copy of Elio, such as the one an AI tool starts,
        // may be giving the vault a password at this very moment. A second look would see the new file where the first
        // one saw the old, and take it for something that cannot be read.
        byte[]? stored = ReadIfThere(_keyPath);

        // A key behind a password is opened by that password and by nothing else. It must never be taken for a
        // file that cannot be read and be replaced by a new key: every saved secret would be left behind for good.
        if (PasswordBlob(stored) is null)
        {
            if (_protector is not null) return LoadOrCreateProtectedKey(_protector, stored, prompt, out locked);
            if (!SystemKeyStore.Supported) return null;
            if (SystemKeyStore.Read(_directory) is { Length: KeySize } kept) return kept;

            // The keychain has no key. That may be so only since a moment ago: a password that is being set writes the
            // file first and takes the key out of the keychain then. So the file is looked at again before a new key
            // is made.
            if (PasswordBlob() is null) return CreateStoredKey();
        }

        if (prompt) throw new VaultLockedException(VaultLockReason.PasswordNeeded, L.T("The vault is locked with its password."));

        locked = true;
        return null;
    }

    // What the key file holds when it is a key behind a password, already out of the device's own wrapping if it is in
    // one. Null for every other file, and for one that is bound to another device.
    private byte[]? PasswordBlob() => PasswordBlob(ReadIfThere(_keyPath));

    private byte[]? PasswordBlob(byte[]? stored)
    {
        if (stored is null) return null;
        if (VaultPassword.IsPasswordBlob(stored)) return stored;

        return _protector?.Unprotect(stored) is byte[] blob && VaultPassword.IsPasswordBlob(blob) ? blob : null;
    }

    /// <summary>
    /// The bytes of one of the vault's files, or null when it is not there. One that is there and cannot be read says
    /// nothing about what is in it. A new key or an empty vault made because of that would take the place of the one the
    /// user has, so after a short wait for whoever holds the file this gives up instead.
    /// </summary>
    /// <exception cref="VaultLockedException">The file is there and cannot be read right now.</exception>
    private static byte[]? ReadIfThere(string path)
    {
        const int Tries = 10;
        for (int left = Tries - 1; ; left--)
        {
            try
            {
                // While Windows replaces a file there is a moment without one, in which only the copy of the old one is
                // there.
                if (File.Exists(path)) return AtomicFile.Read(path);
                if (left == 0 || !File.Exists(path + ".bak")) return null;
            }
            catch (FileNotFoundException)
            {
                if (left == 0) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (left == 0) throw new VaultLockedException(VaultLockReason.Failed, ErrorText.Of(ex));
            }

            Thread.Sleep(30);
        }
    }

    // The key stays in a file, wrapped by something only this user on this device can undo: the device's own
    // key store on a phone, the Windows account on Windows, and Windows Hello on top of that if it is turned on.
    private byte[]? LoadOrCreateProtectedKey(IKeyProtector protector, byte[]? stored, bool prompt, out bool locked)
    {
        locked = false;
        if (stored is not null)
        {
            bool hello = false;
            byte[]? existing = _hello is not null ? _hello.Open(stored, prompt, out hello) : protector.Unprotect(stored);
            if (existing is { Length: KeySize })
            {
                _keyFromHello = hello;
                if (hello) _helloEpoch = WindowsHelloProtector.Epoch;
                return existing;
            }

            if (hello)
            {
                // A good file that only a gesture can open. It must never be replaced by a new key.
                locked = true;
                return null;
            }

            // Created by another user or machine. Move it aside rather than silently losing it.
            if (OperatingSystem.IsWindows())
            {
                PutAside(_keyPath);
                if (TakeBackKey(protector)) return LoadOrCreateKey(prompt, out locked);
            }
        }

        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        if (protector.Protect(key) is not byte[] wrapped) return null;

        AtomicFile.Write(_keyPath, stream => stream.Write(wrapped));
        return key;
    }

    /// <summary>
    /// Looks through the key files that were put aside for one that is this computer's own, the newest first, and makes
    /// that the vault's key again. There is one when Elio was taken to another computer and back with its files: each of
    /// the two finds the other's key there, cannot read it, and puts it aside.
    /// </summary>
    private bool TakeBackKey(IKeyProtector protector)
    {
        try
        {
            foreach (string aside in Directory.GetFiles(_directory, Path.GetFileName(_keyPath) + SetAside + "*").OrderDescending(StringComparer.Ordinal))
            {
                // Only one that is good for something: a damaged one would be put aside and found here for ever.
                if (protector.Unprotect(AtomicFile.Read(aside)) is not byte[] kept) continue;
                if (kept.Length != KeySize && !VaultPassword.IsPasswordBlob(kept) && !WindowsHelloProtector.IsHelloBlob(kept)) continue;

                File.Move(aside, _keyPath);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It stays where it is, and the vault begins with a new key, as on a computer it has not been on before.
        }

        return false;
    }

    // On macOS and Linux the key lives in the system's keychain, not in a file beside the vault.
    private byte[]? CreateStoredKey()
    {
        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        return SystemKeyStore.Write(_directory, key) ? key : null;
    }

    private const string SetAside = ".unreadable-";

    /// <exception cref="VaultLockedException">The vault file is there and cannot be read right now. Nothing was changed.</exception>
    private VaultContents Read(byte[] key)
    {
        if (ReadIfThere(_dataPath) is byte[] file)
        {
            if (Opened(file, key) is VaultContents contents) return contents;
            if (file.Length < NonceSize + TagSize) return new VaultContents();

            PutAside(_dataPath);
        }

        return TakeBack(key) ?? new VaultContents();
    }

    // Out of the way, under a name that says when, and never over another file that was put aside in the same second.
    private static void PutAside(string path)
    {
        if (!File.Exists(path)) return;

        string aside = $"{path}{SetAside}{DateTime.UtcNow:yyyyMMddHHmmss}", free = aside;
        for (int number = 2; File.Exists(free); number++) free = $"{aside}-{number}";

        try
        {
            File.Move(path, free);
        }
        catch (FileNotFoundException)
        {
            // Another copy of Elio has just done the same.
        }
    }

    // What a vault file holds, or null when this key does not open it.
    private static VaultContents? Opened(byte[] file, byte[] key)
    {
        if (file.Length < NonceSize + TagSize) return null;

        byte[] plain = new byte[file.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(file.AsSpan(0, NonceSize), file.AsSpan(NonceSize + TagSize), file.AsSpan(NonceSize, TagSize), plain, Context);
            return Parse(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Looks through the vault files that were put aside for one this key opens after all, the newest first, and makes
    /// that the vault again. There is one when another key was in use for a while: a keyring that had forgotten this one
    /// has it back, or an Elio from before passwords ran on a Mac or on Linux in the meantime and made a key of its own.
    /// </summary>
    private VaultContents? TakeBack(byte[] key)
    {
        try
        {
            string folder = Path.GetDirectoryName(_dataPath)!;
            if (!Directory.Exists(folder)) return null;

            foreach (string aside in Directory.GetFiles(folder, Path.GetFileName(_dataPath) + SetAside + "*").OrderDescending(StringComparer.Ordinal))
            {
                if (Opened(AtomicFile.Read(aside), key) is not VaultContents contents) continue;

                File.Move(aside, _dataPath);
                return contents;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What was put aside stays where it is, and the next start looks again.
        }

        return null;
    }

    private static VaultContents Parse(byte[] plain)
    {
        using JsonDocument document = JsonDocument.Parse(plain);
        if (document.RootElement.TryGetProperty("Format", out _))
            return JsonSerializer.Deserialize(plain, CoreJsonContext.Default.VaultContents) ?? new VaultContents();

        // The first version kept a plain map of server id to secret, with no times.
        var contents = new VaultContents();
        foreach (var (id, secret) in JsonSerializer.Deserialize(plain, CoreJsonContext.Default.DictionaryStringString) ?? [])
            if (Guid.TryParse(id, out Guid hostId)) contents.Entries[hostId] = new VaultEntry { Secret = secret };
        return contents;
    }

    private void Write()
    {
        if (_elsewhere is not null || _key is null || _contents is null) return;

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(_contents, CoreJsonContext.Default.VaultContents);
        byte[] file = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(file.AsSpan(0, NonceSize));

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(file.AsSpan(0, NonceSize), plain, file.AsSpan(NonceSize + TagSize), file.AsSpan(NonceSize, TagSize), Context);
        AtomicFile.Write(_dataPath, stream => stream.Write(file));
    }

    // Everything below opens the vault first. With Windows Hello turned on that can raise the prompt, and
    // throws VaultLockedException if the user turns it away.

    public string? Get(Guid hostId) => OpenUnlessDeclined() is { } contents && contents.Entries.TryGetValue(hostId, out VaultEntry? entry) ? entry.Secret : null;

    public void Set(Guid hostId, string secret)
    {
        lock (_gate)
        {
            if (OpenUnlessDeclined() is not VaultContents contents) return;
            contents.Entries[hostId] = new VaultEntry { Secret = secret, ModifiedUtc = DateTime.UtcNow };
            contents.Deleted.Remove(hostId);
            Write();
        }

        _elsewhere?.Set(hostId, secret);
        Changed?.Invoke();
    }

    public void Remove(Guid hostId)
    {
        lock (_gate)
        {
            if (OpenUnlessDeclined() is not VaultContents contents) return;
            if (!contents.Entries.Remove(hostId)) return;
            contents.Deleted[hostId] = DateTime.UtcNow;
            Write();
        }

        _elsewhere?.Remove(hostId);
        Changed?.Invoke();
    }

    /// <summary>The servers' secrets, for syncing.</summary>
    public IReadOnlyDictionary<Guid, VaultEntry> Entries => OpenUnlessDeclined()?.Entries ?? [];

    public IReadOnlyDictionary<Guid, DateTime> Deleted => OpenUnlessDeclined()?.Deleted ?? [];

    /// <summary>Replaces the servers' secrets with the result of a sync.</summary>
    public void Replace(Dictionary<Guid, VaultEntry> entries, Dictionary<Guid, DateTime> deleted)
    {
        lock (_gate)
        {
            if (OpenUnlessDeclined() is not VaultContents contents) return;
            contents.Entries = entries;
            contents.Deleted = deleted;
            Write();
        }
    }

    /// <summary>A secret that belongs to this device only.</summary>
    public string? GetLocal(string name) => OpenUnlessDeclined()?.Local.GetValueOrDefault(name);

    public void SetLocal(string name, string? value)
    {
        lock (_gate)
        {
            if (OpenUnlessDeclined() is not VaultContents contents) return;
            if (value is null) contents.Local.Remove(name);
            else contents.Local[name] = value;
            Write();
        }
    }
}
