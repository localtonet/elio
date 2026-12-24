using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Elio.Core;
using Elio.Sync;

namespace Elio.UI;

/// <content>
/// A copy of everything in one file locked with a password, and putting such a file back. Unlike the list of servers
/// that can be exported, this one has the saved passwords and keys in it, which is why nothing opens it but its password.
/// </content>
public partial class MainView
{
    private static readonly FilePickerFileType BackupFiles = new("Elio") { Patterns = ["*" + BackupFile.Extension] };

    // Thousands of servers with their keys come to a few megabytes. Something far larger was picked by mistake.
    private const long LargestBackupFile = 64 * 1024 * 1024;

    /// <summary>Asks for a password and a place, and writes everything this device holds there, locked with the password.</summary>
    public async Task BackUpAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage) return;

        string title = L.T("Back up everything to a file");
        if (!await VaultIsOpenAsync(title)) return;

        CredentialAnswer? answer = await Dialogs.AskCredentialsAsync(
            title,
            L.T("The file will hold your servers, groups, snippets, identities and workspaces, the host keys you trust, and the passwords and keys saved in the vault. Choose a password of at least {0} characters to lock it with. Nothing opens the file without that password, and nobody can recover it for you.", BackupFile.MinPasswordLength),
            [new CredentialField(L.T("Password"), Secret: true), new CredentialField(L.T("The same password again"), Secret: true)],
            offerRemember: false,
            remembered: false,
            confirm: L.T("Back up"));
        if (answer is null) return;

        string password = answer.Values[0];
        if (password != answer.Values[1] || password.Length < BackupFile.MinPasswordLength)
        {
            await Dialogs.ShowMessageAsync(title, L.T("The two passwords must match and be at least {0} characters.", BackupFile.MinPasswordLength));
            return;
        }

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = $"elio-{DateTime.Now:yyyy-MM-dd}{BackupFile.Extension}",
            FileTypeChoices = [BackupFiles],
        });
        if (file is null) return;

        try
        {
            SyncDocument document = SyncCoordinator.Snapshot(withSecrets: true);

            // Making the key from the password is meant to take a while, and must not hold the window up meanwhile.
            byte[] locked = await Task.Run(() => BackupFile.Write(document, password));
            await ChosenFile.WriteAsync(file, locked);
            await Dialogs.ShowMessageAsync(title, L.T("Saved {0} servers and {1} passwords and keys. Keep the file's password somewhere safe: it is the only way back into the file.", document.Hosts.Count, document.Secrets.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    /// <summary>Asks for such a file and its password, and adds what it holds to what is here. Nothing is removed.</summary>
    public async Task RestoreBackupAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;

        string title = L.T("Restore from a backup file");
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [BackupFiles, FilePickerFileTypes.All],
        });
        if (files.Count == 0) return;

        byte[] locked;
        try
        {
            await using Stream stream = await files[0].OpenReadAsync();
            if (stream.CanSeek && stream.Length > LargestBackupFile) throw new IOException(L.T("That file is too large to be a backup made by Elio."));

            using var read = new MemoryStream();
            await stream.CopyToAsync(read);
            locked = read.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
            return;
        }

        CredentialAnswer? answer = await Dialogs.AskCredentialsAsync(
            title,
            L.T("What the file holds is added to what is here. Nothing is removed, and where both have the same server, the one changed last is kept. Only restore a backup you made yourself: it brings its own passwords, keys and trusted host keys with it."),
            [new CredentialField(L.T("Password of the backup"), Secret: true)],
            offerRemember: false,
            remembered: false,
            confirm: L.T("Restore"));
        if (answer is null) return;

        SyncDocument backup;
        try
        {
            string password = answer.Values[0];
            backup = await Task.Run(() => BackupFile.Read(locked, password));
        }
        catch (WrongPassphraseException)
        {
            await Dialogs.ShowMessageAsync(title, L.T("That password does not open this backup."));
            return;
        }
        catch (InvalidDataException ex)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
            return;
        }

        // Asked for only now that the file is known to open: the passwords here have to be read before they can be
        // merged with the ones in the file, and written back whole.
        Vault vault = AppServices.Vault;
        bool withSecrets = vault.IsAvailable && await VaultIsOpenAsync(title);
        if (vault.IsAvailable && !withSecrets) return;

        SyncDocument current = SyncCoordinator.Snapshot(withSecrets);
        SyncDocument restored = BackupFile.Restore(current, backup, DateTime.UtcNow);
        AppServices.Sync.Put(restored, withSecrets);

        // Told to the other devices too, where sync is on.
        AppServices.Sync.Schedule();

        string note = L.T("The backup was restored. Servers added: {0}. Passwords and keys added: {1}.", restored.Hosts.Count - current.Hosts.Count, withSecrets ? restored.Secrets.Count - current.Secrets.Count : 0);
        if (!withSecrets && backup.Secrets.Count > 0) note += " " + L.T("Its passwords and keys were left out: there is nowhere safe to keep them on this device.");
        await Dialogs.ShowMessageAsync(title, note);
    }

    /// <summary>
    /// Opens a vault that waits behind Windows Hello or behind its own password, and says so if it stays shut. True
    /// where the vault can be read, and where there is none to read.
    /// </summary>
    private async Task<bool> VaultIsOpenAsync(string title)
    {
        if (await OpenVaultAsync()) return true;

        await Dialogs.ShowMessageAsync(title, L.T("The saved passwords are locked, so nothing was done. Unlock them and try again."));
        return false;
    }
}
