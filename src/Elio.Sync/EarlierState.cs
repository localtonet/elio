using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elio.Core;

namespace Elio.Sync;

/// <summary>How many items of one kind come back, go, and change.</summary>
public readonly record struct ChangeCount(int Back, int Gone, int Changed)
{
    public bool Any => Back > 0 || Gone > 0 || Changed > 0;
}

/// <summary>What going back to an earlier state would do, to be told before it is done.</summary>
public sealed class GoingBackSummary
{
    public ChangeCount Servers { get; init; }
    public ChangeCount Groups { get; init; }
    public ChangeCount Snippets { get; init; }
    public ChangeCount Identities { get; init; }
    public ChangeCount Workspaces { get; init; }

    /// <summary>The passwords and keys saved in the vault.</summary>
    public ChangeCount Secrets { get; init; }

    /// <summary>What the servers that come back are called, or their address where they have no name.</summary>
    public IReadOnlyList<string> ServersBack { get; init; } = [];

    /// <summary>What the servers that go are called, or their address where they have no name.</summary>
    public IReadOnlyList<string> ServersGone { get; init; } = [];

    /// <summary>The state holds what is there now, so going back to it would do nothing.</summary>
    public bool IsNothing => !(Servers.Any || Groups.Any || Snippets.Any || Identities.Any || Workspaces.Any || Secrets.Any);
}

/// <summary>
/// Going back to an earlier state of the servers and what goes with them, in such a way that the ordinary merge then
/// takes every other device back as well.
/// </summary>
/// <remarks>
/// An earlier state put back as it was, with its old times, would last until the next sync: on the other devices the
/// mistake is the later change, and the later change wins. So going back is itself a change, made now, and nothing
/// but the ordinary rules of <see cref="SyncMerge"/> carries it on. That is also why it touches as little as it can:
/// what is the same in both states keeps the time it has, is not sent again, and does not win over an edit made
/// meanwhile on a device that has not synced yet.
/// </remarks>
public static class EarlierState
{
    /// <summary>
    /// What this device holds once it has gone back: the servers, groups, snippets, identities, workspaces and saved
    /// passwords and keys of the earlier state, marked so that they win on every device.
    /// </summary>
    /// <remarks>
    /// The host keys the user trusts stay as they are now, since going back must not make a server that is known
    /// look like a stranger, nor bring back trust in a key that has been replaced since. Settings are no part of a state.
    /// </remarks>
    /// <param name="current">What this device holds now. Left as it is.</param>
    /// <param name="earlier">The state to go back to. Left as it is.</param>
    /// <param name="now">The time the change is made at, in UTC.</param>
    public static SyncDocument GoBack(SyncDocument current, SyncDocument earlier, DateTime now)
    {
        SyncDocument result = current.Clone();
        SyncDocument then = earlier.Clone();

        // Whether a group is open or folded in the list is how the list looks and not what it holds. Every click on
        // one is a change that is synced, and none that anybody would want to go back to.
        foreach (HostGroup group in then.Groups)
            if (result.Groups.Find(g => g.Id == group.Id) is { } same) group.Collapsed = same.Collapsed;

        result.Hosts = Return(Servers, result.Hosts, then.Hosts, result.Deleted, now);
        result.Groups = Return(Groups, result.Groups, then.Groups, result.Deleted, now);
        result.Snippets = Return(Snippets, result.Snippets, then.Snippets, result.Deleted, now);

        // A copy without a list of its own says nothing about these, which is not the same as saying there were none.
        if (then.Identities is not null) result.Identities = Return(Identities, result.Identities ?? [], then.Identities, result.Deleted, now);
        if (then.Workspaces is not null)
        {
            Dictionary<Guid, DateTime> removed = result.WorkspacesDeleted ?? [];
            result.Workspaces = Return(Workspaces, result.Workspaces ?? [], then.Workspaces, removed, now);
            if (removed.Count > 0) result.WorkspacesDeleted = removed;
        }

        result.Secrets = Return(Secrets, SecretsOf(result), SecretsOf(then), result.SecretsDeleted, now).ToDictionary(s => s.Id, s => s.Entry);
        return result;
    }

    /// <summary>What <see cref="GoBack"/> would do, without doing it.</summary>
    public static GoingBackSummary WhatChanges(SyncDocument current, SyncDocument earlier) => new()
    {
        Servers = Count(Servers, current.Hosts, earlier.Hosts),
        Groups = Count(Groups, current.Groups, earlier.Groups),
        Snippets = Count(Snippets, current.Snippets, earlier.Snippets),
        Identities = earlier.Identities is null ? default : Count(Identities, current.Identities ?? [], earlier.Identities),
        Workspaces = earlier.Workspaces is null ? default : Count(Workspaces, current.Workspaces ?? [], earlier.Workspaces),
        Secrets = Count(Secrets, SecretsOf(current), SecretsOf(earlier)),
        ServersBack = [.. Pairs(Servers, current.Hosts, earlier.Hosts).Where(p => p.Now is null).Select(p => NameOf(p.Then!))],
        ServersGone = [.. Pairs(Servers, current.Hosts, earlier.Hosts).Where(p => p.Then is null).Select(p => NameOf(p.Now!))],
    };

    /// <summary>
    /// A hash of what a state holds, for telling whether anything changed since: two states have the same one when
    /// going back from either to the other would change nothing.
    /// </summary>
    /// <remarks>It covers passwords, so it stays in memory. Written down in the open, guesses could be tried against it.</remarks>
    public static byte[] Fingerprint(SyncDocument document)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, Servers, document.Hosts);
        Add(hash, Groups, document.Groups);
        Add(hash, Snippets, document.Snippets);
        Add(hash, Identities, document.Identities ?? []);
        Add(hash, Workspaces, document.Workspaces ?? []);
        Add(hash, Secrets, SecretsOf(document));
        return hash.GetHashAndReset();
    }

    /// <summary>What has to be known about a kind of item to compare two states of it and to go back to one.</summary>
    /// <param name="IdOf">What says that an item here and an item there are the same one.</param>
    /// <param name="TimeOf">The time a merge goes by.</param>
    /// <param name="SetTime">Puts another in its place.</param>
    /// <param name="ContentOf">Everything the item holds but its times.</param>
    private sealed record Kind<T>(Func<T, Guid> IdOf, Func<T, DateTime> TimeOf, Action<T, DateTime> SetTime, Func<T, byte[]> ContentOf) where T : class;

    private sealed record Secret(Guid Id, VaultEntry Entry);

    // The JSON the items are synced in, without what does not count when two states are compared: when an item was
    // changed or a workspace was saved, and whether a group is folded in the list.
    private static readonly JsonSerializerOptions ContentOnly = new()
    {
        TypeInfoResolver = SyncJson.Default.WithAddedModifier(static type =>
        {
            for (int i = type.Properties.Count - 1; i >= 0; i--)
                if (type.Properties[i].Name is nameof(HostEntry.ModifiedUtc) or nameof(HostEntry.WholeUtc) or nameof(SavedWorkspace.SavedUtc) or nameof(HostGroup.Collapsed)) type.Properties.RemoveAt(i);
        }),
    };

    private static readonly Kind<HostEntry> Servers = new(h => h.Id, h => h.ModifiedUtc, (h, time) => h.Changed(time), ContentAsJson<HostEntry>());
    private static readonly Kind<HostGroup> Groups = new(g => g.Id, g => g.ModifiedUtc, (g, time) => g.Changed(time), ContentAsJson<HostGroup>());
    private static readonly Kind<Snippet> Snippets = new(s => s.Id, s => s.ModifiedUtc, (s, time) => s.ModifiedUtc = time, ContentAsJson<Snippet>());
    private static readonly Kind<Identity> Identities = new(i => i.Id, i => i.ModifiedUtc, (i, time) => i.ModifiedUtc = time, ContentAsJson<Identity>());
    private static readonly Kind<SavedWorkspace> Workspaces = new(w => w.Id, w => w.ChangedUtc, (w, time) => w.ModifiedUtc = time, ContentAsJson<SavedWorkspace>());
    private static readonly Kind<Secret> Secrets = new(s => s.Id, s => s.Entry.ModifiedUtc, (s, time) => s.Entry.ModifiedUtc = time, s => Encoding.UTF8.GetBytes(s.Entry.Secret));

    private static Func<T, byte[]> ContentAsJson<T>()
    {
        var type = (JsonTypeInfo<T>)ContentOnly.GetTypeInfo(typeof(T));
        return item => JsonSerializer.SerializeToUtf8Bytes(item, type);
    }

    private static List<Secret> SecretsOf(SyncDocument document) => document.Secrets.Select(p => new Secret(p.Key, p.Value)).ToList();

    private static bool Same<T>(Kind<T> kind, T a, T b) where T : class => kind.ContentOf(a).AsSpan().SequenceEqual(kind.ContentOf(b));

    /// <summary>
    /// Every item that either state has, as it is now and as it was then: in the order of the list as it is now, and
    /// after that what is no longer in it. Of two with the same id the first one counts, as it does in a merge.
    /// </summary>
    private static IEnumerable<(T? Now, T? Then)> Pairs<T>(Kind<T> kind, List<T> current, List<T> earlier) where T : class
    {
        Dictionary<Guid, T> then = earlier.DistinctBy(kind.IdOf).ToDictionary(kind.IdOf);
        foreach (T item in current.DistinctBy(kind.IdOf))
        {
            then.Remove(kind.IdOf(item), out T? before);
            yield return (item, before);
        }

        foreach (T before in earlier)
            if (then.Remove(kind.IdOf(before))) yield return (null, before);
    }

    private static List<T> Return<T>(Kind<T> kind, List<T> current, List<T> earlier, Dictionary<Guid, DateTime> removed, DateTime now) where T : class
    {
        var result = new List<T>();
        foreach ((T? item, T? before) in Pairs(kind, current, earlier))
        {
            if (before is null)
            {
                // Added since, so it goes, and goes everywhere. A removal wins over a change of the same moment.
                removed[kind.IdOf(item!)] = Later(now, kind.TimeOf(item!));
            }
            else if (item is not null && Same(kind, item, before))
            {
                result.Add(item);
            }
            else
            {
                // As it was then, and changed last of all: later than what has become of it, and than its removal.
                // That is now, unless a device whose clock runs ahead has put either of them into the future.
                DateTime time = now;
                if (item is not null) time = Later(time, kind.TimeOf(item).AddTicks(1));
                if (removed.Remove(kind.IdOf(before), out DateTime removedAt)) time = Later(time, removedAt.AddTicks(1));
                kind.SetTime(before, time);
                result.Add(before);
            }
        }

        return result;
    }

    private static DateTime Later(DateTime a, DateTime b) => a >= b ? a : b;

    private static ChangeCount Count<T>(Kind<T> kind, List<T> current, List<T> earlier) where T : class
    {
        int back = 0, gone = 0, changed = 0;
        foreach ((T? item, T? before) in Pairs(kind, current, earlier))
        {
            if (item is null) back++;
            else if (before is null) gone++;
            else if (!Same(kind, item, before)) changed++;
        }

        return new ChangeCount(back, gone, changed);
    }

    private static string NameOf(HostEntry host) => host.Name.Length > 0 ? host.Name : host.Address;

    // In the order of the ids, since the order of the lists says nothing. How many there are and how long each one is
    // goes in too, so that two different states cannot run together into the same bytes.
    private static void Add<T>(IncrementalHash hash, Kind<T> kind, List<T> items) where T : class
    {
        List<T> ordered = items.DistinctBy(kind.IdOf).OrderBy(kind.IdOf).ToList();
        Span<byte> number = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(number, ordered.Count);
        hash.AppendData(number);

        foreach (T item in ordered)
        {
            byte[] content = kind.ContentOf(item);
            BinaryPrimitives.WriteInt32LittleEndian(number, content.Length);
            hash.AppendData(kind.IdOf(item).ToByteArray());
            hash.AppendData(number);
            hash.AppendData(content);
        }
    }
}
