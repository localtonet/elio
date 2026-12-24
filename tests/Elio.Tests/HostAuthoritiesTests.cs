using System.Reflection;
using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// The list of certificate authorities a user trusts: that it is kept, that what was removed stays removed, that a
/// file nobody should believe is not believed, and that the list goes nowhere but its own file.
/// </summary>
public sealed class HostAuthoritiesTests : TempDataDirectoryTest
{
    private string FilePath => Path.Combine(DataDirectory, "host-authorities.json");

    private static HostAuthority Authority(TestSshKey key, string patterns = "*.example.com", string comment = "") =>
        HostAuthority.Parse($"@cert-authority {patterns} {key.Line} {comment}");

    private void WriteFile(string json) => File.WriteAllText(FilePath, json);

    // Whether a text is somewhere in a JSON file, in a name or in a value. It is looked for in what a reader gets out
    // of the file: a key is written with its plus signs spelled out as \u002B and would not be found as it stands.
    private static bool Holds(string json, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return json.Contains(text, StringComparison.Ordinal);
        }

        using (document) return Holds(document.RootElement, text);
    }

    private static bool Holds(JsonElement element, string text) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!.Contains(text, StringComparison.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Any(item => Holds(item, text)),
        JsonValueKind.Object => element.EnumerateObject().Any(property => property.Name.Contains(text, StringComparison.Ordinal) || Holds(property.Value, text)),
        _ => false,
    };

    private static string Entry(HostAuthority authority) =>
        $$"""{ "Patterns": {{JsonSerializer.Serialize(authority.Patterns)}}, "KeyType": "{{authority.KeyType}}", "Key": "{{Convert.ToBase64String(authority.Key)}}", "Comment": "", "AddedAt": "2026-12-01T10:00:00+00:00" }""";

    [Fact]
    public void WithoutAFile_NobodyIsTrusted_AndNoFileIsMade()
    {
        Assert.Empty(HostAuthorities.Load());
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void AddedAuthority_IsThereTheNextTimeTheListIsRead()
    {
        TestSshKey key = TestSshKey.Ed25519();
        HostAuthority added = HostAuthority.Parse($"@cert-authority *.example.com,[10.0.*]:2222 {key.Line} the ops team", new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.FromHours(3)));

        Assert.True(HostAuthorities.Add(added));
        HostAuthority read = Assert.Single(HostAuthorities.Load());

        Assert.Equal("*.example.com,[10.0.*]:2222", read.Patterns);
        Assert.Equal("ssh-ed25519", read.KeyType);
        Assert.Equal(key.Blob, read.Key.ToArray());
        Assert.Equal(key.Fingerprint, read.Fingerprint);
        Assert.Equal("the ops team", read.Comment);
        Assert.Equal(added.AddedAt, read.AddedAt);
        Assert.True(read.Covers("db.example.com", 22));
        Assert.True(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("ssh-ed25519")]
    [InlineData("ssh-rsa")]
    [InlineData("ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp521")]
    public void AuthorityOfEachKeyType_ComesBackFromTheFileAsItWentIn(string type)
    {
        HostAuthority added = Authority(TestSshKey.OfType(type));

        HostAuthorities.Add(added);
        HostAuthority read = Assert.Single(HostAuthorities.Load());

        Assert.True(read.IsSameAs(added));
        Assert.Equal(added.Fingerprint, read.Fingerprint);
        Assert.Equal(added.KeyParts.Select(part => Convert.ToHexString(part.Span)), read.KeyParts.Select(part => Convert.ToHexString(part.Span)));
    }

    [Fact]
    public void SameAuthorityAddedTwice_IsThereOnce_ButTheSameKeyForOtherServersIsAnotherEntry()
    {
        TestSshKey key = TestSshKey.Ed25519();

        Assert.True(HostAuthorities.Add(Authority(key)));
        Assert.False(HostAuthorities.Add(Authority(key, comment: "pasted again")));
        Assert.True(HostAuthorities.Add(Authority(key, "*.example.org")));

        Assert.Equal(["*.example.com", "*.example.org"], HostAuthorities.Load().Select(authority => authority.Patterns).ToArray());
    }

    [Fact]
    public void RemovedAuthority_IsGone_AndTheOthersStay()
    {
        HostAuthority first = Authority(TestSshKey.Ed25519(), "first.example.com");
        HostAuthority second = Authority(TestSshKey.Ecdsa(256), "second.example.com");
        HostAuthority third = Authority(TestSshKey.Ed25519(), "third.example.com");
        foreach (HostAuthority authority in new[] { first, second, third }) HostAuthorities.Add(authority);

        HostAuthorities.Remove(second);

        Assert.Equal(["first.example.com", "third.example.com"], HostAuthorities.Load().Select(authority => authority.Patterns).ToArray());
    }

    [Fact]
    public void Removing_TakesOnlyTheEntryWithThoseVeryPatterns()
    {
        TestSshKey key = TestSshKey.Ed25519();
        HostAuthorities.Add(Authority(key, "*.example.com"));
        HostAuthorities.Add(Authority(key, "*.example.org"));

        HostAuthorities.Remove(Authority(key, "*.example.net"));
        HostAuthorities.Remove(Authority(TestSshKey.Ed25519(), "*.example.com"));
        Assert.Equal(2, HostAuthorities.Load().Count);

        HostAuthorities.Remove(Authority(key, "*.example.com"));
        Assert.Equal("*.example.org", Assert.Single(HostAuthorities.Load()).Patterns);
    }

    /// <summary>
    /// Elio's other files keep their last version beside them and fall back on it when the file cannot be read. For
    /// this list that copy would be the list from before an authority was removed, so there must be none.
    /// </summary>
    [Fact]
    public void RemovedAuthority_DoesNotComeBack_WhenTheFileIsDamagedAfterwards()
    {
        HostAuthority kept = Authority(TestSshKey.Ed25519(), "kept.example.com");
        HostAuthority removed = Authority(TestSshKey.Ed25519(), "removed.example.com");
        HostAuthorities.Add(kept);
        HostAuthorities.Add(removed);
        HostAuthorities.Remove(removed);
        Assert.False(File.Exists(FilePath + ".bak"));
        Assert.False(File.Exists(FilePath + ".tmp"));

        Assert.True(Holds(File.ReadAllText(FilePath), Convert.ToBase64String(kept.Key)));
        Assert.DoesNotContain(Directory.GetFiles(DataDirectory), file => Holds(File.ReadAllText(file), Convert.ToBase64String(removed.Key)));
        Assert.DoesNotContain(Directory.GetFiles(DataDirectory), file => Holds(File.ReadAllText(file), "removed.example.com"));

        File.WriteAllText(FilePath, "{ this is not what Elio wrote");

        Assert.Empty(HostAuthorities.Load());
    }

    [Fact]
    public void CopyFromBeforeARemoval_ThatLiesBesideTheFile_IsTakenAwayByTheNextChange()
    {
        HostAuthority kept = Authority(TestSshKey.Ed25519(), "kept.example.com");
        HostAuthority removed = Authority(TestSshKey.Ed25519(), "removed.example.com");
        HostAuthorities.Add(kept);
        HostAuthorities.Add(removed);
        File.Copy(FilePath, FilePath + ".bak");

        HostAuthorities.Remove(removed);
        File.WriteAllText(FilePath, "damaged");

        Assert.False(File.Exists(FilePath + ".bak"));
        Assert.Empty(HostAuthorities.Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": "all of them" }""")]
    public void FileThatCannotBeRead_TrustsNobody(string content)
    {
        WriteFile(content);

        Assert.Empty(HostAuthorities.Load());
    }

    [Theory]
    [InlineData("""{ "SchemaVersion": 1 }""")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": null }""")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": [] }""")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": [null] }""")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": [{}] }""")]
    [InlineData("""{ "SchemaVersion": 1, "Authorities": [{ "Patterns": null, "KeyType": null, "Key": null, "Comment": null }] }""")]
    public void FileWithNothingUsableInIt_TrustsNobody(string content)
    {
        WriteFile(content);

        Assert.Empty(HostAuthorities.Load());
    }

    /// <summary>
    /// The file can be changed by hand, or by something else on the computer. What it says goes through the same
    /// checks as a pasted line: an entry that is not an authority Elio could have written counts for nothing.
    /// </summary>
    [Fact]
    public void EntriesThatAreNotAuthorities_AreLeftOut_AndTheGoodOnesStay()
    {
        HostAuthority good = Authority(TestSshKey.Ed25519(), "good.example.com");
        TestSshKey key = TestSshKey.Ed25519();
        string blob = Convert.ToBase64String(key.Blob);
        string certificate = Convert.ToBase64String(new TestCertificate(TestSshKey.Ed25519(), key).Build());
        string weakRsa = Convert.ToBase64String(new WireWriter().Text("ssh-rsa").Number([1]).Number(key.Blob).ToArray());

        WriteFile($$"""
            {
              "SchemaVersion": 1,
              "Authorities": [
                { "Patterns": "", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                { "Patterns": "!only.excluded.example.com", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                { "Patterns": "a,,b", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                { "Patterns": "|1|salt|hash", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                { "Patterns": "*\u200B", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                { "Patterns": "*", "KeyType": "ssh-ed25519", "Key": "" },
                { "Patterns": "*", "KeyType": "ssh-ed25519", "Key": "not base64" },
                { "Patterns": "*", "KeyType": "ssh-ed25519", "Key": "{{blob}}AAAA" },
                { "Patterns": "*", "KeyType": "ssh-rsa", "Key": "{{blob}}" },
                { "Patterns": "*", "KeyType": "ssh-rsa", "Key": "{{weakRsa}}" },
                { "Patterns": "*", "KeyType": "ssh-dss", "Key": "{{blob}}" },
                { "Patterns": "*", "KeyType": "ssh-ed25519-cert-v01@openssh.com", "Key": "{{certificate}}" },
                { "Patterns": "*", "KeyType": "ssh-ed25519", "Key": "{{certificate}}" },
                { "Patterns": "*", "KeyType": "", "Key": "{{blob}}" },
                { "Patterns": "{{new string('a', 20000)}}", "KeyType": "ssh-ed25519", "Key": "{{blob}}" },
                {{Entry(good)}}
              ]
            }
            """);

        Assert.Equal("good.example.com", Assert.Single(HostAuthorities.Load()).Patterns);

        // The next change writes the list as it was read, so what was left out is out of the file as well.
        HostAuthorities.Add(Authority(TestSshKey.Ed25519(), "added.example.com"));

        string written = File.ReadAllText(FilePath);
        Assert.Equal(2, HostAuthorities.Load().Count);
        Assert.True(Holds(written, Convert.ToBase64String(good.Key)));
        Assert.False(Holds(written, "only.excluded"));
        Assert.False(Holds(written, "ssh-dss"));
        Assert.False(Holds(written, certificate));
        Assert.False(Holds(written, blob));
    }

    [Fact]
    public void CommentInTheFile_IsCleanedLikeOneThatWasPasted()
    {
        HostAuthority good = Authority(TestSshKey.Ed25519());
        WriteFile($$"""{ "SchemaVersion": 1, "Authorities": [{ "Patterns": "*", "KeyType": "ssh-ed25519", "Key": "{{Convert.ToBase64String(good.Key)}}", "Comment": "line one\nline two\u001b[31m \u202Eend" }] }""");

        Assert.Equal("line oneline two[31m end", Assert.Single(HostAuthorities.Load()).Comment);
    }

    [Fact]
    public void FileFromANewerElio_IsNotReadAndNotWrittenOver()
    {
        string newer = """{ "SchemaVersion": 2, "Authorities": [], "SomethingNew": true }""";
        WriteFile(newer);

        Assert.Throws<NewerFileException>(() => HostAuthorities.Load());
        Assert.Throws<NewerFileException>(() => HostAuthorities.Add(Authority(TestSshKey.Ed25519())));
        Assert.Throws<NewerFileException>(() => HostAuthorities.Remove(Authority(TestSshKey.Ed25519())));
        Assert.Equal(newer, File.ReadAllText(FilePath));
    }

    [Fact]
    public void File_HoldsThePatternsTheKeyAndWhenItWasAdded()
    {
        TestSshKey key = TestSshKey.Ed25519();
        HostAuthorities.Add(HostAuthority.Parse($"@cert-authority *.example.com {key.Line} ops", new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero)));

        using JsonDocument file = JsonDocument.Parse(File.ReadAllText(FilePath));
        JsonElement entry = Assert.Single(file.RootElement.GetProperty("Authorities").EnumerateArray());

        Assert.Equal(1, file.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("*.example.com", entry.GetProperty("Patterns").GetString());
        Assert.Equal("ssh-ed25519", entry.GetProperty("KeyType").GetString());
        Assert.Equal(Convert.ToBase64String(key.Blob), entry.GetProperty("Key").GetString());
        Assert.Equal("ops", entry.GetProperty("Comment").GetString());
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero), entry.GetProperty("AddedAt").GetDateTimeOffset());
    }

    /// <summary>
    /// The list stays on the device it was made on. Known hosts are synced and are in a backup; an authority is a far
    /// wider trust, and must not arrive on another device because that device synced or restored a backup.
    /// </summary>
    [Fact]
    public void Authorities_AreInNoFileButTheirOwn_AndInNothingThatTravels()
    {
        TestSshKey key = TestSshKey.Ed25519();
        string blob = Convert.ToBase64String(key.Blob);
        HostAuthorities.Add(Authority(key, "everything.example.com"));

        // What sync sends and a backup holds is this document. The known hosts in it are the ones the app holds.
        var known = new KnownHosts();
        known.Trust("server.example.com", 22, "ssh-ed25519", "SHA256:" + new string('A', 43));
        var library = new HostLibrary { Hosts = [new HostEntry { Name = "server", Address = "server.example.com" }] };
        var document = new SyncDocument { Hosts = library.Hosts, KnownHosts = known.Entries.ToDictionary(pair => pair.Key, pair => pair.Value) };
        string synced = Encoding.UTF8.GetString(document.ToBytes());
        string exported = LibraryFile.Write(library);

        // The known host is in what is synced, which shows that this is the document and that the looking finds things.
        Assert.True(Holds(synced, "SHA256:" + new string('A', 43)));
        Assert.True(Holds(exported, "server.example.com"));
        Assert.False(Holds(synced, blob));
        Assert.False(Holds(synced, "everything.example.com"));
        Assert.False(Holds(exported, blob));
        Assert.False(Holds(exported, "everything.example.com"));
        Assert.Equal(
            ["host-authorities.json"],
            Directory.GetFiles(DataDirectory).Where(file => Holds(File.ReadAllText(file), blob)).Select(file => Path.GetFileName(file)!).ToArray());
    }

    /// <summary>
    /// Nothing that is synced, backed up or exported has a place an authority could be put in. Whoever adds one has
    /// to change this test, and so has to decide it on purpose.
    /// </summary>
    [Theory]
    [InlineData(typeof(SyncDocument))]
    [InlineData(typeof(HostLibrary))]
    [InlineData(typeof(KnownHostsFile))]
    public void WhatTravels_HasNoPlaceForAnAuthority(Type travelling)
    {
        var seen = new HashSet<Type>();
        var waiting = new Queue<Type>([travelling]);
        while (waiting.TryDequeue(out Type? type))
        {
            if (!seen.Add(type)) continue;
            if (type.IsArray) waiting.Enqueue(type.GetElementType()!);
            foreach (Type argument in type.GetGenericArguments()) waiting.Enqueue(argument);
            if (type.Assembly != typeof(HostAuthority).Assembly && type.Assembly != typeof(SyncDocument).Assembly) continue;

            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) waiting.Enqueue(property.PropertyType);
        }

        Assert.DoesNotContain(seen, type => type.Name.Contains("Authorit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            seen.Where(type => type.Assembly == typeof(HostAuthority).Assembly || type.Assembly == typeof(SyncDocument).Assembly).SelectMany(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)),
            property => property.Name.Contains("Authorit", StringComparison.OrdinalIgnoreCase));
    }
}
