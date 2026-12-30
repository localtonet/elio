using System.Net.WebSockets;
using System.Security.Cryptography;
using Avalonia.Threading;
using Elio.Core;
using Elio.Remote;
using Elio.Sync;

namespace Elio.UI;

/// <summary>
/// The window in a browser: it starts from a copy of the program's data, and this keeps the two together. The window
/// itself reads and writes files as it always does, in the browser's memory; nothing in it knows that it is in a
/// browser. What it writes is looked at once a second and handed to the program.
/// </summary>
public static class WebMirror
{
    private static readonly Dictionary<string, string> Seen = [];
    private static RemoteClient _client = null!;
    private static DispatcherTimer? _timer;
    private static bool _busy;
    private static bool _changedThere;

    /// <summary>
    /// Gets everything the window starts with. To be done before anything of the window is used, since what is read
    /// once at the start is read from what this writes.
    /// </summary>
    public static async Task PrepareAsync(RemoteClient client, CancellationToken cancellation)
    {
        _client = client;
        DataDto data = await client.LoadAsync(cancellation);
        foreach (var (name, content) in data.Files)
        {
            if (!WebFiles.IsOwn(name) && !WebFiles.Shared.Contains(name)) continue;

            string path = PathOf(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }

        Vault.Elsewhere = new Borrowed(SyncDocument.FromBytes(data.Secrets).Secrets);
        Connections.LocalShells.Elsewhere = [.. data.Shells.Where(shell => shell.Length == 2).Select(shell => (shell[0], shell[1]))];

        // This reads the files, so it comes after them.
        AppServices.Connect = client.Connector;
        RdpSupport.Connector = client.RemoteDesktop;
        client.Changed += () => _changedThere = true;
        foreach (string name in Names()) Note(name);
    }

    /// <summary>Begins to hand changes back and forth, once the window is up.</summary>
    public static void Watch()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await TickAsync();
        _timer.Start();
    }

    private static async Task TickAsync()
    {
        if (_busy) return;

        _busy = true;
        try
        {
            AppServices.SaveHistory();
            if (_changedThere || WebFiles.Shared.Any(name => IsNew(name, out _, out _)))
            {
                _changedThere = false;
                await MergeAsync();
            }

            foreach (string name in Names().Where(name => !WebFiles.Shared.Contains(name)).ToList())
            {
                if (!IsNew(name, out byte[] content, out string hash)) continue;

                await _client.SaveFileAsync(name, content, CancellationToken.None);
                Seen[name] = hash;
            }
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // What was not handed over is still different the next time round, and is tried again.
            Console.Error.WriteLine("Elio could not save to the program: " + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private static async Task MergeAsync()
    {
        var before = WebFiles.Shared.Select(name => Hash(Read(name))).ToList();
        byte[] reply = await _client.MergeAsync(SyncCoordinator.Snapshot(withSecrets: false).ToBytes(), CancellationToken.None);

        SyncDocument theirs = SyncDocument.FromBytes(reply);
        var (secrets, removed) = (theirs.Secrets, theirs.SecretsDeleted);
        (theirs.Secrets, theirs.SecretsDeleted) = ([], []);

        // Something may have been changed here while the program was answering. It is kept, and sent next time.
        bool changedMeanwhile = !before.SequenceEqual(WebFiles.Shared.Select(name => Hash(Read(name))));
        DateTime now = DateTime.UtcNow;
        SyncDocument mine = SyncCoordinator.Snapshot(withSecrets: false);
        byte[] unchanged = SyncMerge.Merge(mine, mine, now).ToBytes();
        SyncDocument both = SyncMerge.Merge(mine, theirs, now);
        if (!both.ToBytes().AsSpan().SequenceEqual(unchanged))
        {
            AppServices.KnownHosts.TakeNewer(theirs.KnownHosts);
            AppServices.Sync.Put(both, withSecrets: false);
        }
        AppServices.Vault.Replace(secrets, removed);

        if (changedMeanwhile) _changedThere = true;
        foreach (string name in WebFiles.Shared) Note(name);
    }

    private static IEnumerable<string> Names()
    {
        foreach (string name in WebFiles.Shared) yield return name;
        foreach (string name in WebFiles.Own) yield return name;
        foreach (string folder in WebFiles.OwnFolders)
        {
            string path = Path.Combine(ElioPaths.DataDirectory, folder);
            if (Directory.Exists(path))
                foreach (string file in Directory.GetFiles(path))
                    if (folder + "/" + Path.GetFileName(file) is var name && WebFiles.IsOwn(name))
                        yield return name;

            // Those that were removed here since they were last looked at.
            foreach (string gone in Seen.Keys.Where(n => n.StartsWith(folder + "/", StringComparison.Ordinal) && !File.Exists(PathOf(n))).ToList())
                yield return gone;
        }
    }

    private static string PathOf(string name) => Path.Combine(ElioPaths.DataDirectory, name.Replace('/', Path.DirectorySeparatorChar));

    private static byte[] Read(string name) => File.Exists(PathOf(name)) ? File.ReadAllBytes(PathOf(name)) : [];

    private static string Hash(byte[] content) => content.Length == 0 ? string.Empty : Convert.ToHexStringLower(SHA256.HashData(content));

    private static bool IsNew(string name, out byte[] content, out string hash)
    {
        content = Read(name);
        hash = Hash(content);
        return hash != Seen.GetValueOrDefault(name, string.Empty);
    }

    private static void Note(string name) => Seen[name] = Hash(Read(name));

    /// <summary>The vault of the program, as this window sees it: names in the place of the secrets.</summary>
    private sealed class Borrowed(Dictionary<Guid, VaultEntry> entries) : IVaultElsewhere
    {
        public IReadOnlyDictionary<Guid, VaultEntry> Entries => entries;

        public void Set(Guid id, string secret) => _ = TellAsync(() => _client.SetSecretAsync(id, secret, CancellationToken.None));

        public void Remove(Guid id) => _ = TellAsync(() => _client.RemoveSecretAsync(id, CancellationToken.None));

        private static async Task TellAsync(Func<Task> tell)
        {
            // A connection that has just been lost is soon back.
            for (int left = 5; ; left--)
            {
                try
                {
                    await tell();
                    return;
                }
                catch (RemoteFailureException ex)
                {
                    Console.Error.WriteLine("Elio could not save a password to the program: " + ex.Message);
                    return;
                }
                catch (Exception ex) when (left > 0 && ex is IOException or WebSocketException or OperationCanceledException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }
        }
    }
}
