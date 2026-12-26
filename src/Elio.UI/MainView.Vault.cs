using Elio.Core;

namespace Elio.UI;

/// <content>
/// The vault's own password: asking for it when Elio starts, and setting, changing and taking it away. The system
/// keeps the vault's key by default; a password is for where the system has no keyring to keep it, and for anyone
/// who wants the saved passwords shut until they say otherwise.
/// </content>
public partial class MainView
{
    /// <summary>
    /// What the first window does once it is up. A vault behind a password is asked for before the tabs from last
    /// time come back, so that their servers find their saved passwords instead of asking for each one.
    /// </summary>
    public async Task OpenVaultThenRestoreAsync()
    {
        TabsToCome = true;
        try
        {
            await OpenVaultAsync();
        }
        finally
        {
            TabsToCome = false;
        }

        RestoreSession();
    }

    /// <summary>
    /// Set while the vault is being opened at the start. The tabs of last time are only in their file until then, so it is not
    /// to be written over: Elio may be closed at the question for the password.
    /// </summary>
    internal bool TabsToCome { get; private set; }

    /// <summary>
    /// Opens the vault where it is shut: by asking for its password if it has one, and otherwise the way Windows
    /// Hello does. Saying no leaves it shut, and servers ask for their passwords as if none were saved.
    /// </summary>
    /// <returns>True when the vault can be read afterwards, and where there is none to read.</returns>
    internal async Task<bool> OpenVaultAsync()
    {
        Vault vault = AppServices.Vault;
        if (!vault.IsLocked) return true;

        // Windows Hello shows its own prompt and waits for it, which is why this is kept off the thread the window lives on.
        if (!vault.PasswordEnabled)
        {
            if (!await Task.Run(vault.TryUnlock)) return false;

            AppServices.VaultWasOpened();
            return true;
        }

        string title = L.T("Unlock the vault");
        try
        {
            await Dialogs.AskCredentialsAsync(
                title,
                L.T("The passwords and keys saved for your servers are locked with the vault's password. Without it, servers ask for their passwords as if none were saved."),
                [new CredentialField(L.T("Vault password"), Secret: true)],
                offerRemember: false,
                remembered: false,
                confirm: L.T("Unlock"),
                check: async typed =>
                {
                    // Making the key from the password is meant to take a while, ten seconds on an old phone, and must not
                    // hold the window up meanwhile. The question stays: a server opened before the vault is would ask for
                    // the password that is saved for it.
                    string password = typed[0];
                    if (!await Task.Run(() => vault.UnlockWithPassword(password)))
                        return L.T("That is not the vault's password.") + " " + L.T("If the password is lost, \"{0}\" in the command palette begins again without what was saved.", L.T("Start an empty vault"));

                    AppServices.VaultWasOpened();
                    return null;
                });
        }
        catch (VaultLockedException ex)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }

        return !vault.IsLocked;
    }

    /// <summary>Asks for a password and puts the vault's key behind it, or changes the password the vault has.</summary>
    public async Task SetVaultPasswordAsync()
    {
        Vault vault = AppServices.Vault;
        bool changing = vault.PasswordEnabled;
        string title = changing ? L.T("Change the vault's password") : L.T("Set a password for the vault");

        if (vault.HelloEnabled)
        {
            await Dialogs.ShowMessageAsync(title, L.T("The vault is behind Windows Hello. Turn that off in Settings first to give the vault a password."));
            return;
        }

        // A vault that was just opened with its password has had that password proven. One that was open already is
        // asked for it again: an unlocked Elio left alone must not be enough to change it.
        bool proven = vault.IsLocked;
        if (!await OpenVaultAsync()) return;

        var fields = new List<CredentialField>();
        if (changing && !proven) fields.Add(new CredentialField(L.T("Current vault password"), Secret: true));
        fields.Add(new CredentialField(L.T("New vault password"), Secret: true));
        fields.Add(new CredentialField(L.T("The same password again"), Secret: true));

        // Windows locks the key to the account that is signed in, under a password as without one, unless it is told not to.
        // In portable mode that would lock the vault out of every other computer it is taken to.
        bool? elsewhere = OperatingSystem.IsWindows() ? (changing ? vault.OpensElsewhere : ElioPaths.IsPortable) : null;
        var answer = await Dialogs.AskVaultPasswordAsync(
            title,
            L.T("The vault holds the passwords and keys saved for your servers. With a password of its own it stays shut at every start until the password is typed, and where this system has no keyring a password is what lets the vault keep anything at all. Choose at least {0} characters. Nobody can recover this password: if it is lost, what the vault holds is lost with it.", Vault.MinPasswordLength),
            fields,
            elsewhere);
        if (answer is null) return;

        (IReadOnlyList<string> typed, elsewhere) = answer.Value;
        string password = typed[^2];
        if (password != typed[^1] || password.Length < Vault.MinPasswordLength)
        {
            await Dialogs.ShowMessageAsync(title, L.T("The two passwords must match and be at least {0} characters.", Vault.MinPasswordLength));
            return;
        }

        try
        {
            // Making the key from the password is meant to take a while, and must not hold the window up meanwhile.
            string? current = changing && !proven ? typed[0] : null;
            if (current is not null && !await Task.Run(() => vault.IsPassword(current)))
            {
                await Dialogs.ShowMessageAsync(title, L.T("That is not the vault's password."));
                return;
            }

            await Task.Run(() => vault.SetPassword(password, elsewhere));
            await Dialogs.ShowMessageAsync(title, changing
                ? L.T("The vault's password was changed.")
                : L.T("The vault has a password now. Elio asks for it each time it starts."));
        }
        catch (Exception ex) when (ex is VaultLockedException or IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    /// <summary>Asks for the vault's password once more and then lets the system keep the vault's key again.</summary>
    public async Task RemoveVaultPasswordAsync()
    {
        Vault vault = AppServices.Vault;
        if (!vault.PasswordEnabled) return;

        string title = L.T("Remove the vault's password");
        CredentialAnswer? answer = await Dialogs.AskCredentialsAsync(
            title,
            L.T("Without a password of its own the vault's key is kept by the system again, and the vault opens by itself when Elio starts."),
            [new CredentialField(L.T("Current vault password"), Secret: true)],
            offerRemember: false,
            remembered: false,
            confirm: L.T("Remove the password"));
        if (answer is null) return;

        string typed = answer.Values[0];
        try
        {
            // The password is checked even while the vault is open: an unlocked Elio left alone must not be enough
            // to take it away. Checking opens the vault too where it was shut.
            bool shut = vault.IsLocked;
            if (!await Task.Run(() => vault.IsPassword(typed) && vault.UnlockWithPassword(typed)))
            {
                await Dialogs.ShowMessageAsync(title, L.T("That is not the vault's password."));
                return;
            }

            if (shut) AppServices.VaultWasOpened();
            await Task.Run(vault.RemovePassword);
            await Dialogs.ShowMessageAsync(title, L.T("The vault's password was removed."));
        }
        catch (Exception ex) when (ex is VaultLockedException or IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    /// <summary>The way out when the vault's password is lost: an empty vault, with the old one's files kept beside it.</summary>
    public async Task StartEmptyVaultAsync()
    {
        Vault vault = AppServices.Vault;
        if (!vault.PasswordEnabled || !vault.IsLocked) return;

        string title = L.T("Start an empty vault");
        bool agreed = await Dialogs.ConfirmAsync(
            title,
            L.T("Without its password the vault cannot be opened, and nobody can get the password back. An empty vault takes its place, and every saved password and key has to be entered again. The old vault's files stay in Elio's folder under another name, in case the password comes back to you."),
            title,
            danger: true);
        if (!agreed) return;

        try
        {
            vault.Reset();

            // Where sync carries the saved passwords, they come back from the other devices.
            AppServices.VaultWasOpened();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    // Only what can be done now is offered: a vault without a password can be given one, and one that has a
    // password can be opened, or have it changed or taken away.
    private IEnumerable<PaletteItem> VaultItems()
    {
        Vault vault = AppServices.Vault;
        string about = L.T("Servers and saved passwords");
        if (!vault.PasswordEnabled)
        {
            yield return new(L.T("Set a password for the vault"), about, () => _ = SetVaultPasswordAsync());
            yield break;
        }

        if (vault.IsLocked)
        {
            yield return new(L.T("Unlock the vault"), about, () => _ = OpenVaultAsync());
            yield return new(L.T("Start an empty vault"), about, () => _ = StartEmptyVaultAsync());
        }

        yield return new(L.T("Change the vault's password"), about, () => _ = SetVaultPasswordAsync());
        yield return new(L.T("Remove the vault's password"), about, () => _ = RemoveVaultPasswordAsync());
    }
}
