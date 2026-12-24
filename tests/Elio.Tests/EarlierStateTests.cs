using System.Text.Json;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// Going back to an earlier state: what comes back, what goes, what is left alone, and that every other device ends
/// up in the same place through nothing but the ordinary merge, whichever of them syncs first.
/// </summary>
public sealed class EarlierStateTests
{
    private static readonly DateTime Now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>When everything was set up.</summary>
    private static readonly DateTime LongAgo = Now.AddDays(-30);

    /// <summary>When the mistake was made.</summary>
    private static readonly DateTime Since = Now.AddHours(-1);

    /// <summary>Every kind of item a state is made of, so that no rule is tried on servers alone.</summary>
    private static readonly string[] AllKinds = ["server", "desktop", "group", "snippet", "identity", "workspace", "secret"];

    public static TheoryData<string> Kinds => [.. AllKinds];

    private static void Put(SyncDocument document, string kind, Guid id, string content, DateTime time)
    {
        Drop(document, kind, id);
        switch (kind)
        {
            case "server": document.Hosts.Add(new HostEntry { Id = id, Name = content, Address = "server.example.invalid", ModifiedUtc = time }); break;
            case "desktop": document.Hosts.Add(new HostEntry { Id = id, Name = content, Kind = HostKind.Rdp, Address = "desktop.example.invalid", ModifiedUtc = time }); break;
            case "group": document.Groups.Add(new HostGroup { Id = id, Name = content, ModifiedUtc = time }); break;
            case "snippet": document.Snippets.Add(new Snippet { Id = id, Name = "command", Command = content, ModifiedUtc = time }); break;
            case "identity": document.Identities.Add(new Identity { Id = id, Name = content, ModifiedUtc = time }); break;
            case "workspace": (document.Workspaces ??= []).Add(new SavedWorkspace { Id = id, Name = content, SavedUtc = time, ModifiedUtc = time }); break;
            case "secret": document.Secrets[id] = new VaultEntry { Secret = content, ModifiedUtc = time }; break;
        }
    }

    private static void Drop(SyncDocument document, string kind, Guid id)
    {
        switch (kind)
        {
            case "server" or "desktop": document.Hosts.RemoveAll(h => h.Id == id); break;
            case "group": document.Groups.RemoveAll(g => g.Id == id); break;
            case "snippet": document.Snippets.RemoveAll(s => s.Id == id); break;
            case "identity": document.Identities.RemoveAll(i => i.Id == id); break;
            case "workspace": document.Workspaces?.RemoveAll(w => w.Id == id); break;
            case "secret": document.Secrets.Remove(id); break;
        }
    }

    private static void Remove(SyncDocument document, string kind, Guid id, DateTime when)
    {
        Drop(document, kind, id);
        RemovalsOf(document, kind)[id] = when;
    }

    private static Dictionary<Guid, DateTime> RemovalsOf(SyncDocument document, string kind) => kind switch
    {
        "workspace" => document.WorkspacesDeleted ??= [],
        "secret" => document.SecretsDeleted,
        _ => document.Deleted,
    };

    private static (string Content, DateTime Time)? Get(SyncDocument document, string kind, Guid id) => kind switch
    {
        "server" or "desktop" => document.Hosts.Where(h => h.Id == id).Select(h => ((string, DateTime)?)(h.Name, h.ModifiedUtc)).SingleOrDefault(),
        "group" => document.Groups.Where(g => g.Id == id).Select(g => ((string, DateTime)?)(g.Name, g.ModifiedUtc)).SingleOrDefault(),
        "snippet" => document.Snippets.Where(s => s.Id == id).Select(s => ((string, DateTime)?)(s.Command, s.ModifiedUtc)).SingleOrDefault(),
        "identity" => document.Identities.Where(i => i.Id == id).Select(i => ((string, DateTime)?)(i.Name, i.ModifiedUtc)).SingleOrDefault(),
        "workspace" => (document.Workspaces ?? []).Where(w => w.Id == id).Select(w => ((string, DateTime)?)(w.Name, w.ChangedUtc)).SingleOrDefault(),
        "secret" => document.Secrets.TryGetValue(id, out VaultEntry? entry) ? (entry.Secret, entry.ModifiedUtc) : null,
        _ => throw new ArgumentException(kind),
    };

    // What a document holds, whatever the order and the times: this is what "the earlier state" means to the user.
    private static string Contents(SyncDocument document) => string.Join("\n",
        document.Hosts.Select(h => $"{h.Kind} {h.Id} {h.Name}")
            .Concat(document.Groups.Select(g => $"group {g.Id} {g.Name}"))
            .Concat(document.Snippets.Select(s => $"snippet {s.Id} {s.Command}"))
            .Concat(document.Identities.Select(i => $"identity {i.Id} {i.Name}"))
            .Concat((document.Workspaces ?? []).Select(w => $"workspace {w.Id} {w.Name}"))
            .Concat(document.Secrets.Select(p => $"secret {p.Key} {p.Value.Secret}"))
            .Order(StringComparer.Ordinal));

    // Everything a document holds, times and removals too, whatever the order.
    private static string Canonical(SyncDocument original)
    {
        SyncDocument document = original.Clone();
        document.Hosts = [.. document.Hosts.OrderBy(h => h.Id)];
        document.Groups = [.. document.Groups.OrderBy(g => g.Id)];
        document.Snippets = [.. document.Snippets.OrderBy(s => s.Id)];
        document.Identities = [.. document.Identities.OrderBy(i => i.Id)];
        document.Workspaces = [.. (document.Workspaces ?? []).OrderBy(w => w.Id)];
        document.WorkspacesDeleted = (document.WorkspacesDeleted ?? []).OrderBy(p => p.Key).ToDictionary();
        document.Deleted = document.Deleted.OrderBy(p => p.Key).ToDictionary();
        document.Secrets = document.Secrets.OrderBy(p => p.Key).ToDictionary();
        document.SecretsDeleted = document.SecretsDeleted.OrderBy(p => p.Key).ToDictionary();
        document.KnownHosts = document.KnownHosts.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary();
        return JsonSerializer.Serialize(document);
    }

    /// <summary>Two devices and the copy on the server between them, synced the way the engine does it.</summary>
    private sealed class TwoDevices(SyncDocument both)
    {
        public SyncDocument Laptop { get; set; } = both.Clone();
        public SyncDocument Phone { get; set; } = both.Clone();
        public SyncDocument Server { get; private set; } = both.Clone();

        public void SyncLaptop() => Server = (Laptop = SyncMerge.Merge(Laptop, Server, Now)).Clone();

        public void SyncPhone() => Server = (Phone = SyncMerge.Merge(Phone, Server, Now)).Clone();

        // Once round for both, in either order, and once more for whoever went first and has not heard of the other yet.
        public void SyncBoth(bool phoneFirst)
        {
            if (phoneFirst) SyncPhone();
            SyncLaptop();
            SyncPhone();
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatWasRemovedSince_ComesBack_ChangedNow_AndItsRemovalIsForgotten(string kind)
    {
        Guid id = Guid.NewGuid();
        var earlier = new SyncDocument();
        Put(earlier, kind, id, "as it was", LongAgo);
        SyncDocument current = earlier.Clone();
        Remove(current, kind, id, Since);

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);

        Assert.Equal(("as it was", Now), Get(result, kind, id));
        Assert.DoesNotContain(id, RemovalsOf(result, kind).Keys);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatWasAddedSince_Goes_WithARemovalRecordedNow(string kind)
    {
        Guid id = Guid.NewGuid();
        var current = new SyncDocument();
        Put(current, kind, id, "added since", Since);

        SyncDocument result = EarlierState.GoBack(current, new SyncDocument { Workspaces = [] }, Now);

        Assert.Null(Get(result, kind, id));
        Assert.Equal(Now, RemovalsOf(result, kind)[id]);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatWasChangedSince_IsAsItWas_ChangedNow(string kind)
    {
        Guid id = Guid.NewGuid();
        var earlier = new SyncDocument();
        Put(earlier, kind, id, "as it was", LongAgo);
        SyncDocument current = earlier.Clone();
        Put(current, kind, id, "the mistake", Since);

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);

        Assert.Equal(("as it was", Now), Get(result, kind, id));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatIsTheSame_KeepsTheTimeItHasNow_SoItIsNotSentAgain(string kind)
    {
        // Saved again without a change: the content is the same, and the time is not.
        Guid id = Guid.NewGuid();
        var earlier = new SyncDocument();
        Put(earlier, kind, id, "the same", LongAgo);
        SyncDocument current = earlier.Clone();
        Put(current, kind, id, "the same", Since);

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);

        Assert.Equal(("the same", Since), Get(result, kind, id));
        Assert.Equal(current.ToBytes(), result.ToBytes());
    }

    [Fact]
    public void NothingDiffers_TheResultIsWhatIsThereNow_ToTheByte()
    {
        SyncDocument earlier = Everything(LongAgo);
        SyncDocument current = Everything(Since);
        current.Deleted[Guid.NewGuid()] = Since;
        current.SecretsDeleted[Guid.NewGuid()] = Since;

        Assert.Equal(current.ToBytes(), EarlierState.GoBack(current, earlier, Now).ToBytes());
    }

    [Fact]
    public void ServersEditedSince_AreTakenBackWhole()
    {
        // Not the name alone: every field of the entry is part of what is compared and of what comes back.
        Guid id = Guid.NewGuid(), jump = Guid.NewGuid();
        var earlier = new SyncDocument { Hosts = [new HostEntry { Id = id, Name = "web", Address = "a", Port = 2222, User = "deploy", Tags = ["x"], JumpHosts = [jump], Notes = "mind the gap", Environment = { ["A"] = "1" } }] };
        earlier.Hosts[0].Changed(LongAgo);
        SyncDocument current = earlier.Clone();
        current.Hosts[0].Environment["A"] = "2";
        current.Hosts[0].Changed(Since);

        HostEntry back = Assert.Single(EarlierState.GoBack(current, earlier, Now).Hosts);

        Assert.Equal("1", back.Environment["A"]);
        Assert.Equal((Now, Now), (back.ModifiedUtc, back.WholeUtc));
        back.Changed(LongAgo);
        Assert.Equal(JsonSerializer.Serialize(earlier.Hosts[0]), JsonSerializer.Serialize(back));
    }

    [Fact]
    public void RemovalsOfWhatStaysAway_AreKept()
    {
        Guid gone = Guid.NewGuid(), secret = Guid.NewGuid(), workspace = Guid.NewGuid();
        var current = new SyncDocument { Deleted = { [gone] = LongAgo }, SecretsDeleted = { [secret] = LongAgo }, Workspaces = [], WorkspacesDeleted = new() { [workspace] = LongAgo } };

        // The earlier state remembers nothing of them, which must not make this device forget.
        SyncDocument result = EarlierState.GoBack(current, new SyncDocument { Workspaces = [] }, Now);

        Assert.Equal(LongAgo, result.Deleted[gone]);
        Assert.Equal(LongAgo, result.SecretsDeleted[secret]);
        Assert.Equal(LongAgo, result.WorkspacesDeleted![workspace]);
    }

    [Fact]
    public void TrustedHostKeysAndSettings_StayAsTheyAreNow()
    {
        var before = new KnownHostKey { Algorithm = "ssh-rsa", Fingerprint = "SHA256:before", AddedAt = LongAgo };
        var after = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:after", AddedAt = Since };
        var earlier = new SyncDocument { KnownHosts = { ["replaced:22"] = before, ["forgotten:22"] = before }, Settings = new() { ["Theme"] = new SyncedSetting { Value = "\"Old\"", ChangedUtc = LongAgo } } };
        var current = new SyncDocument { KnownHosts = { ["replaced:22"] = after, ["new:22"] = after }, Settings = new() { ["Theme"] = new SyncedSetting { Value = "\"New\"", ChangedUtc = Since } } };

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);

        Assert.Equal(["new:22", "replaced:22"], result.KnownHosts.Keys.Order());
        Assert.Equal("SHA256:after", result.KnownHosts["replaced:22"].Fingerprint);
        Assert.Equal("\"New\"", result.Settings!["Theme"].Value);
    }

    [Fact]
    public void FoldingAGroup_IsNoChange_AndIsNotTakenBack()
    {
        Guid folded = Guid.NewGuid(), renamed = Guid.NewGuid();
        var earlier = new SyncDocument { Groups = [new HostGroup { Id = folded, Name = "web", ModifiedUtc = LongAgo }, new HostGroup { Id = renamed, Name = "db", ModifiedUtc = LongAgo }] };
        SyncDocument current = earlier.Clone();
        current.Groups[0].Collapsed = current.Groups[1].Collapsed = true;
        current.Groups[0].ModifiedUtc = current.Groups[1].ModifiedUtc = Since;

        Assert.True(EarlierState.WhatChanges(current, earlier).IsNothing);
        Assert.Equal(EarlierState.Fingerprint(earlier), EarlierState.Fingerprint(current));

        current.Groups[1].Name = "a mistake";
        HostGroup back = EarlierState.GoBack(current, earlier, Now).Groups.Single(g => g.Id == renamed);
        Assert.Equal(("db", true, Now), (back.Name, back.Collapsed, back.ModifiedUtc));
    }

    [Fact]
    public void GoingBack_ChangesNeitherOfTheTwoStatesItWasGiven()
    {
        SyncDocument earlier = Everything(LongAgo);
        var current = new SyncDocument { Hosts = [new HostEntry { Name = "added", ModifiedUtc = Since }], Workspaces = [] };
        byte[] earlierBefore = earlier.ToBytes(), currentBefore = current.ToBytes();

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);
        result.Hosts.ForEach(h => h.Name = "changed afterwards");

        Assert.Equal(earlierBefore, earlier.ToBytes());
        Assert.Equal(currentBefore, current.ToBytes());
    }

    [Fact]
    public void AStateThatSaysNothingOfIdentitiesOrWorkspaces_LeavesThemAlone()
    {
        SyncDocument current = Everything(LongAgo);
        SyncDocument result = EarlierState.GoBack(current, new SyncDocument { Identities = null! }, Now);

        Assert.Single(result.Identities);
        Assert.Single(result.Workspaces!);
        Assert.False(EarlierState.WhatChanges(current, new SyncDocument { Identities = null! }).Identities.Any);
        Assert.False(EarlierState.WhatChanges(current, new SyncDocument { Identities = null! }).Workspaces.Any);
    }

    [Fact]
    public void TheSameItemTwiceInOneCopy_IsNotTakenForOneThatWasAdded()
    {
        Guid id = Guid.NewGuid();
        var earlier = new SyncDocument();
        Put(earlier, "server", id, "web", LongAgo);
        SyncDocument current = earlier.Clone();
        current.Hosts.Add(new HostEntry { Id = id, Name = "web again", ModifiedUtc = LongAgo });

        SyncDocument result = EarlierState.GoBack(current, earlier, Now);

        Assert.Equal("web", Assert.Single(result.Hosts).Name);
        Assert.Empty(result.Deleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterGoingBackOnOneDevice_BothHoldTheEarlierState_WhicheverSyncsFirst(bool phoneFirst)
    {
        // One of each: removed since, changed since, added since, and left alone.
        var ids = AllKinds.ToDictionary(kind => kind, _ => (Removed: Guid.NewGuid(), Changed: Guid.NewGuid(), Added: Guid.NewGuid(), Same: Guid.NewGuid()));
        var earlier = new SyncDocument { Workspaces = [] };
        foreach (var (kind, id) in ids)
        {
            Put(earlier, kind, id.Removed, "removed", LongAgo);
            Put(earlier, kind, id.Changed, "changed", LongAgo);
            Put(earlier, kind, id.Same, "same", LongAgo);
        }

        // The mistake was made on the phone and has reached the laptop.
        SyncDocument mistake = earlier.Clone();
        foreach (var (kind, id) in ids)
        {
            Remove(mistake, kind, id.Removed, Since);
            Put(mistake, kind, id.Changed, "not as it was", Since);
            Put(mistake, kind, id.Added, "added", Since);
        }

        var devices = new TwoDevices(mistake);
        devices.Laptop = EarlierState.GoBack(devices.Laptop, earlier, Now);
        devices.SyncBoth(phoneFirst);

        Assert.Equal(Contents(earlier), Contents(devices.Laptop));
        Assert.Equal(Contents(earlier), Contents(devices.Phone));
        Assert.Equal(Canonical(devices.Laptop), Canonical(devices.Phone));
        foreach (var (kind, id) in ids)
        {
            // What was removed is no longer remembered as removed, what was added is, and what was the same still has its time.
            Assert.DoesNotContain(id.Removed, RemovalsOf(devices.Phone, kind).Keys);
            Assert.Equal(Now, RemovalsOf(devices.Phone, kind)[id.Added]);
            Assert.Equal(LongAgo, Get(devices.Phone, kind, id.Same)!.Value.Time);
        }

        // A second round changes nothing, whichever side is asked.
        string settled = Canonical(devices.Phone);
        devices.SyncBoth(phoneFirst);
        Assert.Equal(settled, Canonical(devices.Laptop));
        Assert.Equal(settled, Canonical(devices.Phone));
        Assert.Equal(settled, Canonical(devices.Server));
    }

    [Fact]
    public void RandomHistories_EndInTheEarlierStateOnBothDevices_AndOneRoundIsEnough()
    {
        var random = new Random(2026);

        // Every change a little later than the one before it, to the tick, all of them before now.
        DateTime clock = LongAgo;
        DateTime Next() => clock = clock.AddTicks(random.NextInt64(1, TimeSpan.TicksPerMinute));

        for (int round = 0; round < 200; round++)
        {
            clock = LongAgo;
            var ids = AllKinds.ToDictionary(kind => kind, _ => Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray());
            var devices = new TwoDevices(new SyncDocument { Workspaces = [] });

            void Live(int changes)
            {
                for (int i = 0; i < changes; i++)
                {
                    SyncDocument device = random.Next(2) == 0 ? devices.Laptop : devices.Phone;
                    string kind = AllKinds[random.Next(AllKinds.Length)];
                    Guid id = ids[kind][random.Next(6)];
                    if (random.Next(3) == 0 && Get(device, kind, id) is not null) Remove(device, kind, id, Next());
                    else Put(device, kind, id, "v" + random.Next(4), Next());

                    if (random.Next(6) == 0) devices.SyncLaptop();
                    if (random.Next(6) == 0) devices.SyncPhone();
                }

                devices.SyncBoth(phoneFirst: false);
                devices.SyncLaptop();
            }

            Live(30);
            SyncDocument earlier = devices.Laptop.Clone();
            Live(20);
            SyncDocument before = devices.Laptop.Clone();
            Assert.Equal(Canonical(before), Canonical(devices.Phone));

            devices.Laptop = EarlierState.GoBack(before, earlier, Now);
            SyncDocument wentBack = devices.Laptop.Clone();
            devices.SyncBoth(phoneFirst: round % 2 == 0);

            Assert.True(Contents(earlier) == Contents(devices.Laptop), $"round {round}: the laptop is not in the earlier state");
            Assert.True(Contents(earlier) == Contents(devices.Phone), $"round {round}: the phone is not in the earlier state");

            // Merging with the other device's copy from before gives the same either way round, and settles at once.
            string settled = Canonical(devices.Phone);
            Assert.True(settled == Canonical(SyncMerge.Merge(wentBack, before, Now)), $"round {round}: the result depends on who merges");
            Assert.True(settled == Canonical(SyncMerge.Merge(before, wentBack, Now)), $"round {round}: the result depends on who merges");
            Assert.True(settled == Canonical(SyncMerge.Merge(devices.Laptop, before, Now)), $"round {round}: merging again changed the result");
            Assert.True(settled == Canonical(devices.Laptop), $"round {round}: the devices differ");

            // What was the same all along is untouched, and what the summary says is what happened.
            GoingBackSummary summary = EarlierState.WhatChanges(before, earlier);
            int touched = 0;
            foreach (string kind in AllKinds)
            {
                foreach (Guid id in ids[kind])
                {
                    var (then, was, now) = (Get(earlier, kind, id), Get(before, kind, id), Get(devices.Phone, kind, id));
                    if (then?.Content == was?.Content) Assert.Equal(was, now);
                    else touched++;
                }
            }

            ChangeCount[] counts = [summary.Servers, summary.Groups, summary.Snippets, summary.Identities, summary.Workspaces, summary.Secrets];
            Assert.Equal(touched, counts.Sum(c => c.Back + c.Gone + c.Changed));
            Assert.Equal(touched == 0, summary.IsNothing);
            Assert.Equal(summary.IsNothing, EarlierState.Fingerprint(before).SequenceEqual(EarlierState.Fingerprint(earlier)));
            Assert.Equal(EarlierState.Fingerprint(earlier), EarlierState.Fingerprint(devices.Phone));
            Assert.True(EarlierState.WhatChanges(devices.Phone, earlier).IsNothing);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ChangesFromAClockThatRunsAhead_AreTakenBackAllTheSame(string kind)
    {
        // The other device's clock is a day fast, so what it did lies in the future of this one.
        DateTime ahead = Now.AddDays(1);
        Guid removed = Guid.NewGuid(), changed = Guid.NewGuid(), added = Guid.NewGuid();
        var earlier = new SyncDocument { Workspaces = [] };
        Put(earlier, kind, removed, "removed", LongAgo);
        Put(earlier, kind, changed, "changed", LongAgo);
        SyncDocument mistake = earlier.Clone();
        Remove(mistake, kind, removed, ahead);
        Put(mistake, kind, changed, "not as it was", ahead);
        Put(mistake, kind, added, "added", ahead);

        SyncDocument result = EarlierState.GoBack(mistake, earlier, Now);

        foreach (SyncDocument merged in new[] { SyncMerge.Merge(result, mistake, Now), SyncMerge.Merge(mistake, result, Now) })
        {
            Assert.Equal(Contents(earlier), Contents(merged));
            Assert.Equal(Canonical(merged), Canonical(SyncMerge.Merge(merged, mistake, Now)));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnEditMadeAfterwardsOnTheOtherDevice_WinsAsAlways(string kind)
    {
        Guid id = Guid.NewGuid();
        var earlier = new SyncDocument { Workspaces = [] };
        Put(earlier, kind, id, "as it was", LongAgo);
        SyncDocument mistake = earlier.Clone();
        Put(mistake, kind, id, "the mistake", Since);

        SyncDocument laptop = EarlierState.GoBack(mistake, earlier, Now);
        SyncDocument phone = mistake.Clone();
        Put(phone, kind, id, "edited after that", Now.AddMinutes(1));

        Assert.Equal("edited after that", Get(SyncMerge.Merge(laptop, phone, Now), kind, id)!.Value.Content);
    }

    [Fact]
    public void WhatAnotherDeviceAddedAndNeverSynced_IsNotTakenAway()
    {
        // This device never saw it, so it could not say anything about it: going back undoes what is known here.
        var phone = new SyncDocument { Hosts = [new HostEntry { Name = "never synced", ModifiedUtc = Since }], Workspaces = [] };

        SyncDocument laptop = EarlierState.GoBack(new SyncDocument { Workspaces = [] }, Everything(LongAgo), Now);

        Assert.Contains(SyncMerge.Merge(laptop, phone, Now).Hosts, h => h.Name == "never synced");
    }

    [Fact]
    public void GoingBack_CanItselfBeTakenBack()
    {
        SyncDocument earlier = Everything(LongAgo);
        SyncDocument current = earlier.Clone();
        foreach (string kind in AllKinds) Put(current, kind, Guid.NewGuid(), "added since", Since);
        Remove(current, "server", current.Hosts[0].Id, Since);

        SyncDocument wentBack = EarlierState.GoBack(current, earlier, Now);
        SyncDocument undone = EarlierState.GoBack(wentBack, current, Now.AddMinutes(1));

        Assert.Equal(Contents(earlier), Contents(wentBack));
        Assert.Equal(Contents(current), Contents(undone));
        Assert.Equal(Contents(current), Contents(SyncMerge.Merge(current, undone, Now.AddMinutes(1))));
        Assert.Equal(Contents(current), Contents(SyncMerge.Merge(wentBack, undone, Now.AddMinutes(1))));
    }

    [Fact]
    public void Summary_CountsEachKindAndNamesTheServers()
    {
        SyncDocument earlier = Everything(LongAgo);
        SyncDocument current = earlier.Clone();
        earlier.Hosts.Add(new HostEntry { Name = "web-1", ModifiedUtc = LongAgo });
        earlier.Hosts.Add(new HostEntry { Name = string.Empty, Address = "192.0.2.7", ModifiedUtc = LongAgo });
        current.Hosts.Add(new HostEntry { Name = "test", ModifiedUtc = Since });
        current.Hosts[0].Port = 2222;
        current.Groups.Clear();
        current.Snippets[0].Command = "changed";
        current.Identities.Add(new Identity { Name = "new" });
        current.Workspaces![0].Name = "changed";
        current.Secrets.Clear();

        GoingBackSummary summary = EarlierState.WhatChanges(current, earlier);

        Assert.Equal(new ChangeCount(Back: 2, Gone: 1, Changed: 1), summary.Servers);
        Assert.Equal(new ChangeCount(Back: 1, Gone: 0, Changed: 0), summary.Groups);
        Assert.Equal(new ChangeCount(Back: 0, Gone: 0, Changed: 1), summary.Snippets);
        Assert.Equal(new ChangeCount(Back: 0, Gone: 1, Changed: 0), summary.Identities);
        Assert.Equal(new ChangeCount(Back: 0, Gone: 0, Changed: 1), summary.Workspaces);
        Assert.Equal(new ChangeCount(Back: 1, Gone: 0, Changed: 0), summary.Secrets);
        Assert.Equal(["web-1", "192.0.2.7"], summary.ServersBack);
        Assert.Equal(["test"], summary.ServersGone);
        Assert.False(summary.IsNothing);
        Assert.True(EarlierState.WhatChanges(earlier, earlier).IsNothing);
    }

    [Fact]
    public void Fingerprint_GoesByContentAlone()
    {
        SyncDocument a = Everything(LongAgo);
        a.Hosts.Add(new HostEntry { Name = "second", ModifiedUtc = LongAgo });
        SyncDocument b = a.Clone();
        b.Hosts.Reverse();
        b.Hosts.ForEach(h => h.ModifiedUtc = Since);
        b.Workspaces![0].SavedUtc = b.Workspaces[0].ModifiedUtc = Since;
        b.Deleted[Guid.NewGuid()] = Since;
        b.KnownHosts["web:22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:x", AddedAt = Since };

        Assert.Equal(EarlierState.Fingerprint(a), EarlierState.Fingerprint(b));

        // One letter of any of it is a difference.
        foreach (string kind in AllKinds)
        {
            SyncDocument other = a.Clone();
            Put(other, kind, Guid.NewGuid(), "one more", LongAgo);
            Assert.NotEqual(EarlierState.Fingerprint(a), EarlierState.Fingerprint(other));
        }

        SyncDocument password = a.Clone();
        password.Secrets.Values.First().Secret += "x";
        Assert.NotEqual(EarlierState.Fingerprint(a), EarlierState.Fingerprint(password));
    }

    // One item of every kind, with the same ids each time.
    private static SyncDocument Everything(DateTime time)
    {
        var document = new SyncDocument { Workspaces = [], WorkspacesDeleted = [] };
        for (int i = 0; i < AllKinds.Length; i++) Put(document, AllKinds[i], new Guid(i + 1, 0, 0, new byte[8]), AllKinds[i], time);
        return document;
    }
}
