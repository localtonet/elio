using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elio.Core;

namespace Elio.Sync;

/// <summary>
/// What is synced: the user's servers and what goes with them. Settings stay per device, but for the few that say
/// how Elio looks, which follow the user where they asked for that.
/// </summary>
public sealed class SyncDocument
{
    public int Format { get; set; } = 1;
    public List<HostEntry> Hosts { get; set; } = [];

    /// <summary>
    /// Remote Desktop servers as they are sent to the server, apart from <see cref="Hosts"/>: a version of Elio from
    /// before there were any would run the address of one as a local command. It does not know this list and so never
    /// sees them. Empty everywhere but on the way there and back.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? Desktops { get; set; }

    /// <summary>
    /// VNC servers, on the same way. They are apart from <see cref="Desktops"/> because the first versions with Remote
    /// Desktop read that list, and would send a kind they do not know back among <see cref="Hosts"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? VncDesktops { get; set; }

    /// <summary>FTP servers, apart from both for the same reason: the first versions with VNC would send them back among <see cref="Hosts"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? FtpServers { get; set; }

    /// <summary>A version that knows FTP must not send a raw TCP endpoint back among ordinary hosts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostEntry>? RawTcpServers { get; set; }

    public List<HostGroup> Groups { get; set; } = [];
    public List<Snippet> Snippets { get; set; } = [];

    /// <summary>The keychain's identities. Their passwords and keys travel in <see cref="Secrets"/>, under the same ids.</summary>
    public List<Identity> Identities { get; set; } = [];

    /// <summary>When each host, group, snippet or identity was removed.</summary>
    public Dictionary<Guid, DateTime> Deleted { get; set; } = [];

    public Dictionary<string, KnownHostKey> KnownHosts { get; set; } = [];

    public Dictionary<Guid, VaultEntry> Secrets { get; set; } = [];
    public Dictionary<Guid, DateTime> SecretsDeleted { get; set; } = [];

    /// <summary>Saved workspaces. Null in a copy written before they were synced, which then says nothing about them.</summary>
    public List<SavedWorkspace>? Workspaces { get; set; }

    /// <summary>When each workspace was removed.</summary>
    public Dictionary<Guid, DateTime>? WorkspacesDeleted { get; set; }

    /// <summary>
    /// The settings that follow the user, by name (<see cref="SyncedSettings"/>). Null in a copy from a device that
    /// does not share its settings, which then says nothing about them and takes none away. Left out of what is
    /// written while it is null, so that a copy without them is the same bytes it always was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, SyncedSetting>? Settings { get; set; }

    /// <summary>The document as it is written for the server.</summary>
    public SyncDocument ForTheServer()
    {
        if (!Hosts.Exists(host => host.Kind is HostKind.Rdp or HostKind.Vnc or HostKind.Ftp or HostKind.RawTcp)) return this;

        var sent = (SyncDocument)MemberwiseClone();
        sent.Desktops = Of(HostKind.Rdp);
        sent.VncDesktops = Of(HostKind.Vnc);
        sent.FtpServers = Of(HostKind.Ftp);
        sent.RawTcpServers = Of(HostKind.RawTcp);
        sent.Hosts = Hosts.Where(host => host.Kind is not (HostKind.Rdp or HostKind.Vnc or HostKind.Ftp or HostKind.RawTcp)).ToList();
        return sent;

        List<HostEntry>? Of(HostKind kind) => Hosts.Where(host => host.Kind == kind).ToList() is { Count: > 0 } some ? some : null;
    }

    /// <summary>Puts a document that came from the server back together.</summary>
    public SyncDocument FromTheServer()
    {
        if (Desktops is null && VncDesktops is null && FtpServers is null && RawTcpServers is null) return this;

        Hosts = [.. Hosts, .. Desktops ?? [], .. VncDesktops ?? [], .. FtpServers ?? [], .. RawTcpServers ?? []];
        Desktops = VncDesktops = FtpServers = RawTcpServers = null;
        return this;
    }

    /// <summary>A copy that shares nothing with the original, so the live library can't change under a sync.</summary>
    public SyncDocument Clone() => JsonSerializer.Deserialize(ToBytes(), SyncJson.Default.SyncDocument)!;

    /// <summary>Reads what <see cref="ToBytes"/> wrote.</summary>
    /// <exception cref="JsonException">It is not a document.</exception>
    public static SyncDocument FromBytes(ReadOnlySpan<byte> bytes) => JsonSerializer.Deserialize(bytes, SyncJson.Default.SyncDocument) ?? new SyncDocument();

    /// <summary>The document as JSON. Two that hold the same, in the same order, give the same bytes.</summary>
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, SyncJson.Default.SyncDocument);
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(SyncDocument))]
[JsonSerializable(typeof(Keyring))]
[JsonSerializable(typeof(HostEntry))]
[JsonSerializable(typeof(HostGroup))]
[JsonSerializable(typeof(Snippet))]
[JsonSerializable(typeof(Identity))]
[JsonSerializable(typeof(VaultEntry))]
[JsonSerializable(typeof(SavedWorkspace))]
internal sealed partial class SyncJson : JsonSerializerContext;

/// <summary>
/// Combines two copies. For each item the newer change wins, and a removal counts as a change, so an
/// item edited on one device and removed on another ends up however it was touched last.
/// </summary>
public static class SyncMerge
{
    // Long enough for a device that was off for a while to hear about removals, short enough to stay small.
    public static readonly TimeSpan RemovalMemory = TimeSpan.FromDays(180);

    public static SyncDocument Merge(SyncDocument local, SyncDocument remote, DateTime now)
    {
        var deleted = MergeRemovals(local.Deleted, remote.Deleted, now);
        var secretsDeleted = MergeRemovals(local.SecretsDeleted, remote.SecretsDeleted, now);
        var workspacesDeleted = MergeRemovals(local.WorkspacesDeleted ?? [], remote.WorkspacesDeleted ?? [], now);

        return new SyncDocument
        {
            // Keep the order in which the lists come back from the server, so a round trip changes nothing.
            Hosts = [.. MergeItems(local.Hosts, remote.Hosts, h => h.Id, h => h.ModifiedUtc, deleted, SyncJson.Default.HostEntry, completed: (newer, other) => newer.CompletedFrom(other)).OrderBy(h => h.Kind switch { HostKind.Rdp => 1, HostKind.Vnc => 2, HostKind.Ftp => 3, HostKind.RawTcp => 4, _ => 0 })],
            Groups = MergeItems(local.Groups, remote.Groups, g => g.Id, g => g.ModifiedUtc, deleted, SyncJson.Default.HostGroup, completed: (newer, other) => newer.CompletedFrom(other)),
            Snippets = MergeItems(local.Snippets, remote.Snippets, s => s.Id, s => s.ModifiedUtc, deleted, SyncJson.Default.Snippet),

            // A copy written before there were identities has no list of them at all.
            Identities = MergeItems(local.Identities ?? [], remote.Identities ?? [], i => i.Id, i => i.ModifiedUtc, deleted, SyncJson.Default.Identity),
            Deleted = deleted,
            KnownHosts = MergeKnownHosts(local.KnownHosts, remote.KnownHosts),
            Secrets = MergeItems(
                local.Secrets.Select(p => (p.Key, p.Value)).ToList(),
                remote.Secrets.Select(p => (p.Key, p.Value)).ToList(),
                p => p.Key,
                p => p.Value.ModifiedUtc,
                secretsDeleted,
                null,

                // Two copies changed at the same moment are settled by what they hold, so every device keeps the same one.
                p => p.Value.Secret).ToDictionary(p => p.Key, p => p.Value),
            SecretsDeleted = secretsDeleted,

            // A copy from before workspaces were synced has none to offer, and takes none away.
            Workspaces = MergeItems(local.Workspaces ?? [], remote.Workspaces ?? [], w => w.Id, w => w.ChangedUtc, workspacesDeleted, SyncJson.Default.SavedWorkspace),
            WorkspacesDeleted = workspacesDeleted,
            Settings = MergeSettings(local.Settings, remote.Settings),
        };
    }

    /// <summary>
    /// For each setting the newer change wins. A name this version of Elio does not know is carried along as it is,
    /// so that an older Elio in between does not take a newer one's settings away. The result is in the order of the
    /// names, whichever side they came from, so that every device writes the same bytes for the same settings.
    /// </summary>
    private static Dictionary<string, SyncedSetting>? MergeSettings(Dictionary<string, SyncedSetting>? a, Dictionary<string, SyncedSetting>? b)
    {
        // A side that says nothing takes nothing away; two that say nothing leave nothing said.
        if (a is null && b is null) return null;

        var merged = new Dictionary<string, SyncedSetting>();
        foreach (string name in (a?.Keys ?? Enumerable.Empty<string>()).Union(b?.Keys ?? Enumerable.Empty<string>()).Order(StringComparer.Ordinal))
        {
            SyncedSetting? mine = a?.GetValueOrDefault(name);
            SyncedSetting? theirs = b?.GetValueOrDefault(name);
            SyncedSetting? winner = mine is null ? theirs : theirs is null ? mine : Newer(mine, theirs);
            if (winner is not null) merged[name] = new SyncedSetting { Value = winner.Value, ChangedUtc = winner.ChangedUtc };
        }

        return merged;
    }

    // Two changed at the same moment are settled by what they hold, so every device keeps the same one. No value
    // counts as less than any value.
    private static SyncedSetting Newer(SyncedSetting a, SyncedSetting b)
    {
        int byTime = a.ChangedUtc.CompareTo(b.ChangedUtc);
        if (byTime != 0) return byTime > 0 ? a : b;
        return string.CompareOrdinal(a.Value, b.Value) >= 0 ? a : b;
    }

    private static Dictionary<Guid, DateTime> MergeRemovals(Dictionary<Guid, DateTime> a, Dictionary<Guid, DateTime> b, DateTime now)
    {
        var merged = new Dictionary<Guid, DateTime>();
        foreach (var (id, when) in a.Concat(b))
        {
            if (now - when > RemovalMemory) continue;
            if (!merged.TryGetValue(id, out DateTime known) || when > known) merged[id] = when;
        }

        return merged;
    }

    /// <param name="completed">The newer of two copies, with what it may lack taken from the other.</param>
    private static List<T> MergeItems<T>(List<T> local, List<T> remote, Func<T, Guid> idOf, Func<T, DateTime> timeOf, Dictionary<Guid, DateTime> deleted, JsonTypeInfo<T>? type, Func<T, string>? contentOf = null, Func<T, T, T>? completed = null) where T : notnull
    {
        var mine = local.GroupBy(idOf).ToDictionary(g => g.Key, g => g.First());
        var theirs = remote.GroupBy(idOf).ToDictionary(g => g.Key, g => g.First());
        var result = new List<T>();

        foreach (Guid id in mine.Keys.Union(theirs.Keys))
        {
            bool haveMine = mine.TryGetValue(id, out T? a);
            bool haveTheirs = theirs.TryGetValue(id, out T? b);
            T winner = !haveTheirs ? a! : !haveMine ? b! : Newer(a!, b!, timeOf, type, contentOf);
            if (haveMine && haveTheirs && completed is not null) winner = completed(winner, ReferenceEquals(winner, a) ? b! : a!);

            // An item changed after it was removed has been brought back on purpose.
            if (deleted.TryGetValue(id, out DateTime removedAt))
            {
                if (removedAt >= timeOf(winner)) continue;
                deleted.Remove(id);
            }

            result.Add(winner);
        }

        return result;
    }

    // Ties are broken by content, so every device picks the same one.
    private static T Newer<T>(T a, T b, Func<T, DateTime> timeOf, JsonTypeInfo<T>? type, Func<T, string>? contentOf)
    {
        int byTime = timeOf(a).CompareTo(timeOf(b));
        if (byTime != 0) return byTime > 0 ? a : b;
        if (contentOf is not null) return string.CompareOrdinal(contentOf(a), contentOf(b)) >= 0 ? a : b;
        if (type is null) return a;
        return string.CompareOrdinal(JsonSerializer.Serialize(a, type), JsonSerializer.Serialize(b, type)) >= 0 ? a : b;
    }

    private static Dictionary<string, KnownHostKey> MergeKnownHosts(Dictionary<string, KnownHostKey> a, Dictionary<string, KnownHostKey> b)
    {
        var merged = new Dictionary<string, KnownHostKey>(a);
        foreach (var (key, value) in b)
            if (!merged.TryGetValue(key, out KnownHostKey? known) || value.AddedAt > known.AddedAt) merged[key] = value;
        return merged;
    }
}
