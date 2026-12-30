using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.Sync;

namespace Elio.UI;

/// <summary>This program's side of what a browser is shown and may change (see <see cref="WebFiles"/>).</summary>
/// <param name="onWindow">Does something where the window changes its data, and returns when that is done.</param>
internal sealed class WebHostData(Func<Action, Task> onWindow, Func<bool> runsPrograms) : IWebData
{
    private static string OwnFolder => Path.Combine(ElioPaths.DataDirectory, "web-own");

    /// <summary>What the vault keeps under an id, or null. A vault that is shut is left shut: nobody here is asked.</summary>
    public static string? Kept(Guid id) => AppServices.Vault.IsLocked ? null : AppServices.Vault.Get(id);

    public async Task<DataDto> LoadAsync(CancellationToken cancellation)
    {
        var data = new DataDto();
        await onWindow(() =>
        {
            if (runsPrograms()) data.Shells = [.. AppServices.LocalShells.Select(shell => new[] { shell.Name, shell.Address })];

            foreach (string name in WebFiles.Shared) Add(data, name, In(ElioPaths.DataDirectory, name));

            // What the browser has not saved yet starts as it is here, but for the tabs that were open here.
            foreach (string name in WebFiles.Own)
            {
                string own = In(OwnFolder, name);
                Add(data, name, File.Exists(own) || name == "session.json" ? own : In(ElioPaths.DataDirectory, name));
            }

            foreach (string folder in WebFiles.OwnFolders)
                foreach (string from in (string[])[ElioPaths.DataDirectory, OwnFolder])
                    if (Directory.Exists(Path.Combine(from, folder)))
                        foreach (string path in Directory.GetFiles(Path.Combine(from, folder)))
                            if (folder + "/" + Path.GetFileName(path) is var name && WebFiles.IsOwn(name))
                                Add(data, name, path);

            var secrets = new SyncDocument();
            Cover(secrets);
            data.Secrets = secrets.ToBytes();
        }).ConfigureAwait(false);
        return data;
    }

    public async Task<byte[]> MergeAsync(byte[] fromBrowser, CancellationToken cancellation)
    {
        SyncDocument theirs = SyncDocument.FromBytes(fromBrowser);

        // A browser's secrets are names for the ones here, and are saved one at a time as they are typed.
        (theirs.Secrets, theirs.SecretsDeleted, theirs.Settings) = ([], [], null);

        byte[] reply = [];
        await onWindow(() =>
        {
            DateTime now = DateTime.UtcNow;
            SyncDocument mine = SyncCoordinator.Snapshot(withSecrets: false);
            byte[] before = SyncMerge.Merge(mine, mine, now).ToBytes();
            if (!runsPrograms()) BrowserChanges.Guard(mine, theirs);
            SyncDocument both = SyncMerge.Merge(mine, theirs, now);
            if (!both.ToBytes().AsSpan().SequenceEqual(before))
            {
                // A key the user has just agreed to in the browser replaces the one kept here.
                AppServices.KnownHosts.TakeNewer(theirs.KnownHosts);
                AppServices.Sync.Put(both, withSecrets: false);
                AppServices.ForgetSecretsOfDeleted();
                AppServices.Sync.Schedule();
            }

            SyncDocument answer = SyncCoordinator.Snapshot(withSecrets: false);
            Cover(answer);
            reply = answer.ToBytes();
        }).ConfigureAwait(false);
        return reply;
    }

    public Task SaveFileAsync(string name, byte[] content, CancellationToken cancellation)
    {
        if (!WebFiles.IsOwn(name)) throw new UnauthorizedAccessException("That file is not one a browser may save.");

        // An empty one stays, so that what was removed in the browser does not come back from the folder here.
        AtomicFile.Write(In(OwnFolder, name), stream => stream.Write(content));
        return Task.CompletedTask;
    }

    public Task SetSecretAsync(Guid id, string value, CancellationToken cancellation) => onWindow(() =>
    {
        MustBeOpen();

        // A reference is handed to the password manager's own program, on this computer, and fetches what it names.
        if (!runsPrograms() && SecretHandles.Typed(value).Any(PasswordManagers.IsReference))
            throw new InvalidOperationException(L.T("A reference to a password manager can only be saved on the computer that runs Elio."));

        AppServices.Vault.Set(id, SecretHandles.RevealAll(value, Kept));
    });

    public Task RemoveSecretAsync(Guid id, CancellationToken cancellation) => onWindow(() =>
    {
        MustBeOpen();
        AppServices.Vault.Remove(id);
    });

    public IDisposable Watch(Action changed) => new Watching(changed);

    private static void MustBeOpen()
    {
        if (AppServices.Vault.IsLocked) throw new InvalidOperationException(L.T("A saved password could not be read. Open the vault on the computer that runs Elio."));
    }

    private static void Cover(SyncDocument document)
    {
        if (AppServices.Vault.IsLocked) return;

        document.Secrets = AppServices.Vault.Entries.ToDictionary(p => p.Key, p => new VaultEntry { Secret = SecretHandles.Cover(p.Key, p.Value.Secret), ModifiedUtc = p.Value.ModifiedUtc });
        document.SecretsDeleted = AppServices.Vault.Deleted.ToDictionary(p => p.Key, p => p.Value);
    }

    private static string In(string folder, string name) => Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));

    private static void Add(DataDto data, string name, string path)
    {
        try
        {
            if (File.Exists(path) && AtomicFile.Read(path) is { Length: > 0 and <= WebFiles.Largest } content) data.Files[name] = content;
            else data.Files.Remove(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without it the browser starts as if it had never been saved.
        }
    }

    private sealed class Watching : IDisposable
    {
        private readonly Action _changed;

        public Watching(Action changed)
        {
            _changed = changed;
            AppServices.LibraryChanged += _changed;
            AppServices.WorkspacesChanged += _changed;
            AppServices.Vault.Changed += _changed;
        }

        public void Dispose()
        {
            AppServices.LibraryChanged -= _changed;
            AppServices.WorkspacesChanged -= _changed;
            AppServices.Vault.Changed -= _changed;
        }
    }
}
