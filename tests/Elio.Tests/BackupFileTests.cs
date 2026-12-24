using System.Text;
using System.Text.Json.Nodes;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>One locked file for the whole class: every key derivation costs 64 MiB and about half a second.</summary>
public sealed class BackupFixture
{
    public const string Password = "a password of my own";
    public const string ServerAddress = "db1.backup-test.invalid";
    public const string ServerPassword = "the-password-of-db1";

    public Guid ServerId { get; } = Guid.NewGuid();
    public Guid DesktopId { get; } = Guid.NewGuid();
    public SyncDocument Document { get; }
    public byte[] File { get; }

    public BackupFixture()
    {
        var modified = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        Document = new SyncDocument
        {
            Hosts =
            [
                new HostEntry { Id = ServerId, Name = "db1", Address = ServerAddress, User = "postgres", Notes = "Ask Dana before restarting.", ModifiedUtc = modified },
                new HostEntry { Id = DesktopId, Kind = HostKind.Rdp, Name = "office", Address = "office.backup-test.invalid", Port = 3389, User = "CORP\\me", ModifiedUtc = modified },
            ],
            Groups = [new HostGroup { Name = "production", ModifiedUtc = modified }],
            Snippets = [new Snippet { Name = "disk", Command = "df -h", ModifiedUtc = modified }],
            KnownHosts = { [ServerAddress + ":22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:abc", AddedAt = modified } },
            Secrets = { [ServerId] = new VaultEntry { Secret = ServerPassword, ModifiedUtc = modified } },
            Workspaces = [new SavedWorkspace { Name = "morning", SavedUtc = modified }],
            WorkspacesDeleted = [],
        };
        File = BackupFile.Write(Document, Password);
    }
}

/// <summary>
/// The file that holds everything behind one password: that it comes back whole, that nothing of it can be read or
/// changed without the password, and that putting it back adds to what is there and never takes away.
/// </summary>
public sealed class BackupFileTests(BackupFixture fixture) : IClassFixture<BackupFixture>
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime BackedUp = Now.AddDays(-7);

    private static HostEntry Host(Guid id, string name, DateTime modified) => new() { Id = id, Name = name, Address = name + ".example.invalid", ModifiedUtc = modified };

    [Fact]
    public void Read_WithThePassword_GivesBackWhatWasWritten()
    {
        SyncDocument opened = BackupFile.Read(fixture.File, BackupFixture.Password);

        Assert.Equal(fixture.Document.ToBytes(), opened.ToBytes());
        Assert.Equal(BackupFixture.ServerPassword, opened.Secrets[fixture.ServerId].Secret);
        Assert.Equal(HostKind.Rdp, opened.Hosts.Single(h => h.Id == fixture.DesktopId).Kind);
        Assert.Null(opened.Desktops);
    }

    [Fact]
    public void Read_WithAnotherPassword_SaysThePasswordIsWrong() =>
        Assert.Throws<WrongPassphraseException>(() => BackupFile.Read(fixture.File, "not the password at all"));

    [Fact]
    public void TheFile_ShowsNothingOfWhatItHolds()
    {
        string text = Encoding.UTF8.GetString(fixture.File);

        Assert.DoesNotContain(BackupFixture.ServerAddress, text);
        Assert.DoesNotContain(BackupFixture.ServerPassword, text);
        Assert.DoesNotContain("postgres", text);
        Assert.DoesNotContain("Dana", text);
        Assert.DoesNotContain(BackupFixture.Password, text);
    }

    [Fact]
    public void Write_Twice_NeverGivesTheSameFile() =>
        Assert.NotEqual(fixture.File, BackupFile.Write(fixture.Document, BackupFixture.Password));

    [Theory]
    [InlineData("")]
    [InlineData("not a backup")]
    [InlineData("{}")]
    [InlineData("""{"Format":"something-else","Version":1,"Keyring":{},"Data":"AAAA"}""")]
    [InlineData("""{"Format":"elio-backup","Version":1}""")]
    [InlineData("""{"Format":"elio-backup","Version":1,"Keyring":{},"Data":"AAAA"}""")]
    [InlineData("""[1,2,3]""")]
    public void Read_OfSomethingElse_SaysItIsNotABackup(string content) =>
        Assert.Throws<InvalidDataException>(() => BackupFile.Read(Encoding.UTF8.GetBytes(content), BackupFixture.Password));

    // The file as JSON, for changing one thing in it the way someone who got hold of it could.
    private JsonObject Envelope() => JsonNode.Parse(fixture.File)!.AsObject();

    private static byte[] Bytes(JsonObject envelope) => Encoding.UTF8.GetBytes(envelope.ToJsonString());

    [Fact]
    public void Read_OfAChangedFile_Refuses()
    {
        JsonObject envelope = Envelope();
        byte[] data = Convert.FromBase64String(envelope["Data"]!.GetValue<string>());
        data[^1] ^= 1;
        envelope["Data"] = Convert.ToBase64String(data);

        Assert.Throws<InvalidDataException>(() => BackupFile.Read(Bytes(envelope), BackupFixture.Password));
    }

    [Fact]
    public void Read_OfAFileFromANewerElio_SaysSo()
    {
        JsonObject envelope = Envelope();
        envelope["Version"] = 2;

        var refused = Assert.Throws<InvalidDataException>(() => BackupFile.Read(Bytes(envelope), BackupFixture.Password));
        Assert.Contains("newer", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_DoesNotPutThePasswordThroughWeakenedSettings()
    {
        // A file made to be cheap to guess at: the password is not tried against it at all.
        JsonObject envelope = Envelope();
        envelope["Keyring"]!["Kdf"]!["MemoryKiB"] = 8;
        envelope["Keyring"]!["Kdf"]!["Iterations"] = 1;

        Assert.Throws<InvalidDataException>(() => BackupFile.Read(Bytes(envelope), BackupFixture.Password));
    }

    [Fact]
    public void Restore_AddsWhatIsMissing_AndKeepsWhatIsHere()
    {
        Guid here = Guid.NewGuid(), there = Guid.NewGuid();
        var current = new SyncDocument { Hosts = [Host(here, "only-here", Now.AddDays(-1))] };
        var backup = new SyncDocument { Hosts = [Host(there, "only-in-backup", BackedUp)] };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        Assert.Equal(new[] { "only-here", "only-in-backup" }, restored.Hosts.Select(h => h.Name).Order());
    }

    [Fact]
    public void Restore_NeverRemoves_EvenWhatTheBackupRemembersAsRemoved()
    {
        // Removed on the device the backup came from, after this device last changed it. A sync would remove it here too.
        Guid id = Guid.NewGuid();
        var current = new SyncDocument { Hosts = [Host(id, "still-wanted", BackedUp.AddDays(-30))] };
        var backup = new SyncDocument { Deleted = { [id] = BackedUp } };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        Assert.Equal("still-wanted", Assert.Single(restored.Hosts).Name);
        Assert.Empty(restored.Deleted);
    }

    [Fact]
    public void Restore_BringsBackWhatWasRemovedHereSinceTheBackup()
    {
        Guid id = Guid.NewGuid();
        var current = new SyncDocument { Deleted = { [id] = Now.AddDays(-1) } };
        var backup = new SyncDocument { Hosts = [Host(id, "removed-by-mistake", BackedUp)] };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        HostEntry back = Assert.Single(restored.Hosts);
        Assert.Equal("removed-by-mistake", back.Name);

        // Marked as changed now, which is what carries it to the other devices, where it was removed as well.
        Assert.Equal(Now, back.ModifiedUtc);
        Assert.Empty(restored.Deleted);
        Assert.Equal("removed-by-mistake", Assert.Single(SyncMerge.Merge(restored, current, Now.AddMinutes(1)).Hosts).Name);
    }

    [Fact]
    public void Restore_BringsItBack_EvenWhenAClockAheadDatedTheRemovalInTheFuture()
    {
        Guid id = Guid.NewGuid();
        var current = new SyncDocument { Deleted = { [id] = Now.AddHours(3) } };
        var backup = new SyncDocument { Hosts = [Host(id, "removed-by-mistake", BackedUp)] };

        Assert.Equal("removed-by-mistake", Assert.Single(BackupFile.Restore(current, backup, Now).Hosts).Name);
    }

    [Fact]
    public void Restore_OfAnItemBothHave_KeepsTheOneChangedLast()
    {
        Guid edited = Guid.NewGuid(), untouched = Guid.NewGuid();
        var current = new SyncDocument { Hosts = [Host(edited, "renamed-since", Now.AddDays(-1)), Host(untouched, "old-name", BackedUp.AddDays(-9))] };
        var backup = new SyncDocument { Hosts = [Host(edited, "name-at-backup", BackedUp), Host(untouched, "name-at-backup", BackedUp)] };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        Assert.Equal("renamed-since", restored.Hosts.Single(h => h.Id == edited).Name);
        Assert.Equal("name-at-backup", restored.Hosts.Single(h => h.Id == untouched).Name);
    }

    [Fact]
    public void Restore_BringsBackSecretsAndWorkspacesRemovedHere()
    {
        Guid server = Guid.NewGuid();
        var workspace = new SavedWorkspace { Name = "morning", SavedUtc = BackedUp };
        var current = new SyncDocument
        {
            SecretsDeleted = { [server] = Now.AddDays(-1) },
            Workspaces = [],
            WorkspacesDeleted = new Dictionary<Guid, DateTime> { [workspace.Id] = Now.AddDays(-1) },
        };
        var backup = new SyncDocument
        {
            Secrets = { [server] = new VaultEntry { Secret = "hunter2-but-longer", ModifiedUtc = BackedUp } },
            Workspaces = [workspace],
        };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        Assert.Equal("hunter2-but-longer", restored.Secrets[server].Secret);
        Assert.Empty(restored.SecretsDeleted);
        Assert.Equal("morning", Assert.Single(restored.Workspaces!).Name);
        Assert.Empty(restored.WorkspacesDeleted!);
    }

    [Fact]
    public void Restore_LeavesTheBackupItWasGivenAsItWas()
    {
        Guid id = Guid.NewGuid();
        var current = new SyncDocument { Deleted = { [id] = Now.AddDays(-1) } };
        var backup = new SyncDocument { Hosts = [Host(id, "server", BackedUp)], Deleted = { [Guid.NewGuid()] = BackedUp } };

        BackupFile.Restore(current, backup, Now);

        Assert.Equal(BackedUp, Assert.Single(backup.Hosts).ModifiedUtc);
        Assert.Single(backup.Deleted);
    }

    [Theory]
    [InlineData(-7)]
    [InlineData(7)]
    public void Restore_NeverReplacesAKeyAServerIsAlreadyKnownBy(int daysFromNow)
    {
        // Whichever of the two is dated later: a file must not be a way to swap the key a server is trusted by.
        var current = new SyncDocument { KnownHosts = { ["db1:22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:current", AddedAt = Now.AddDays(-1) } } };
        var backup = new SyncDocument
        {
            KnownHosts =
            {
                ["db1:22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:from-the-file", AddedAt = Now.AddDays(daysFromNow) },
                ["db2:22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:db2", AddedAt = BackedUp },
            },
        };

        SyncDocument restored = BackupFile.Restore(current, backup, Now);

        Assert.Equal("SHA256:current", restored.KnownHosts["db1:22"].Fingerprint);
        Assert.Equal("SHA256:db2", restored.KnownHosts["db2:22"].Fingerprint);
    }
}
