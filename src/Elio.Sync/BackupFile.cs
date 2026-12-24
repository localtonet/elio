using System.Text.Json;
using System.Text.Json.Serialization;
using Elio.Core;

namespace Elio.Sync;

/// <summary>
/// Everything sync would carry, in one file that only its password opens: servers, groups, commands, identities,
/// the keys of known servers, workspaces, and the passwords and keys of the vault. It is for a copy kept somewhere
/// of the user's own choosing, and for moving to another computer without a sync server.
/// </summary>
/// <remarks>
/// The file is locked the way the synced copy is, with the same code: a random key encrypts the content with
/// AES-GCM, and that key is itself encrypted under one made from the password with Argon2id. Someone who has the
/// file and not the password learns its size and nothing else, and has to pay for Argon2id at every guess.
/// There is no second way in: the recovery key the keyring is made with is thrown away unseen.
/// </remarks>
public static class BackupFile
{
    public const string Extension = ".elio-backup";

    /// <summary>The same as a sync password has to be, for the same reason: the file may end up anywhere.</summary>
    public const int MinPasswordLength = 10;

    private const string FormatName = "elio-backup";
    private const int Version = 1;

    /// <summary>The document as a file locked with the password.</summary>
    public static byte[] Write(SyncDocument document, string password)
    {
        byte[] key = SyncCrypto.NewDataKey();
        (Keyring keyring, _) = SyncCrypto.CreateKeyring(key, password);
        var envelope = new BackupEnvelope
        {
            Format = FormatName,
            Version = Version,
            Keyring = keyring,
            Data = Convert.ToBase64String(SyncCrypto.Seal(key, document)),
        };
        return JsonSerializer.SerializeToUtf8Bytes(envelope, BackupJson.Default.BackupEnvelope);
    }

    /// <summary>Opens a file written by <see cref="Write"/>.</summary>
    /// <exception cref="WrongPassphraseException">The password is not the one the file was locked with.</exception>
    /// <exception cref="InvalidDataException">The file is not such a backup, is damaged, or was made by a newer Elio.</exception>
    public static SyncDocument Read(byte[] file, string password)
    {
        BackupEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(file, BackupJson.Default.BackupEnvelope);
        }
        catch (JsonException)
        {
            envelope = null;
        }

        if (envelope is not { Format: FormatName, Keyring: not null, Data: not null }) throw NotABackup();
        if (envelope.Version > Version) throw new InvalidDataException(L.T("This backup was made by a newer version of Elio. Update Elio to restore it."));

        try
        {
            byte[] key = SyncCrypto.Unlock(envelope.Keyring, password);
            return SyncCrypto.Open(key, Convert.FromBase64String(envelope.Data));
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException or NotSupportedException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            // Whatever part of it would not open, the file is not one that can be restored. The settings its key is
            // made with are checked before the password is put through them, since the file may come from anywhere.
            throw NotABackup();
        }
    }

    private static InvalidDataException NotABackup() => new(L.T("That file is not a backup made by Elio, or it is damaged."));

    /// <summary>
    /// What a device holds once a backup has been put back: everything it has now, and everything the backup has.
    /// Nothing is removed. Where both have the same item, the one changed last is kept.
    /// </summary>
    /// <remarks>
    /// This is a merge that is kinder than the one sync does, in two ways. What the backup remembers as removed is
    /// left out, since putting a backup back should never take anything away. And an item removed here after the
    /// backup was made comes back, which is what a backup is for: it is marked as changed now, so that it wins over
    /// its own removal here, and on the other devices at the next sync.
    /// The key a server is already known by here stays whatever the file says. Were a file able to replace it, a
    /// changed key would pass without the question that a changed key is supposed to raise on connecting.
    /// </remarks>
    public static SyncDocument Restore(SyncDocument current, SyncDocument backup, DateTime now)
    {
        SyncDocument restored = backup.Clone();
        restored.Deleted = [];
        restored.SecretsDeleted = [];
        restored.WorkspacesDeleted = [];

        foreach (HostEntry host in restored.Hosts) host.ModifiedUtc = Revived(current.Deleted, host.Id, host.ModifiedUtc, now);
        foreach (HostGroup group in restored.Groups) group.ModifiedUtc = Revived(current.Deleted, group.Id, group.ModifiedUtc, now);
        foreach (Snippet snippet in restored.Snippets) snippet.ModifiedUtc = Revived(current.Deleted, snippet.Id, snippet.ModifiedUtc, now);
        foreach (Identity identity in restored.Identities ?? []) identity.ModifiedUtc = Revived(current.Deleted, identity.Id, identity.ModifiedUtc, now);
        foreach ((Guid id, VaultEntry secret) in restored.Secrets) secret.ModifiedUtc = Revived(current.SecretsDeleted, id, secret.ModifiedUtc, now);
        foreach (SavedWorkspace workspace in restored.Workspaces ?? [])
            workspace.ModifiedUtc = Revived(current.WorkspacesDeleted ?? [], workspace.Id, workspace.ChangedUtc, now);

        SyncDocument merged = SyncMerge.Merge(current, restored, now);
        foreach ((string server, KnownHostKey key) in current.KnownHosts) merged.KnownHosts[server] = key;
        return merged;
    }

    // The time an item is given so that it outlives a removal recorded here: now, or just after the removal where a
    // clock that ran ahead put the removal in the future. An item that was never removed keeps its own time.
    private static DateTime Revived(Dictionary<Guid, DateTime> removed, Guid id, DateTime changed, DateTime now) =>
        !removed.TryGetValue(id, out DateTime removedAt) || removedAt < changed ? changed
        : removedAt >= now ? removedAt.AddTicks(1)
        : now;
}

/// <summary>The file as it is written: what it is, the key behind the password, and the locked content.</summary>
internal sealed class BackupEnvelope
{
    public string Format { get; set; } = string.Empty;
    public int Version { get; set; }
    public Keyring? Keyring { get; set; }
    public string? Data { get; set; }
}

[JsonSerializable(typeof(BackupEnvelope))]
internal sealed partial class BackupJson : JsonSerializerContext;
