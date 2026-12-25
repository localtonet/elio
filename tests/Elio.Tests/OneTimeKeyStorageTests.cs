using System.Reflection;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// Where the key for one-time codes is kept and where it is not: in the vault only, under an id worked out from the
/// server's or the identity's, and never in the server list, in a file made of it, or in anything
/// that gets printed. And that it goes where the other secrets go: to the login, into a sync and a backup, and away
/// with its server or its identity.
/// </summary>
public sealed class OneTimeKeyStorageTests : TempDataDirectoryTest, IDisposable
{
    private const string Secret = "JBSWY3DPEHPK3PXP";
    private const string OtherSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    private static readonly string KeyText = OneTimeKey.Parse(Secret, out _)!.Write();
    private static readonly string OtherKeyText = OneTimeKey.Parse(OtherSecret, out _)!.Write();
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestVaultKeys _keys = new(new TestKeyProtector(1));
    private readonly HostLibrary _library = new();
    private readonly Dictionary<Guid, string> _secrets = [];

    public new void Dispose()
    {
        _keys.Dispose();
        base.Dispose();
    }

    private string? SecretOf(Guid id) => _secrets.GetValueOrDefault(id);

    private HostEntry Server(string name = "web")
    {
        var host = new HostEntry { Name = name, Address = name + ".example.com", User = "root", Port = 22 };
        _library.Hosts.Add(host);
        return host;
    }

    private Identity Keychain(IdentitySecret secret, string oneTimeKey)
    {
        var identity = new Identity { Name = "ops", User = "ops", Kind = IdentityKind.Password };
        _library.Identities.Add(identity);
        if (!secret.IsEmpty) _secrets[identity.Id] = secret.Write();
        _secrets[OneTimeKey.SecretId(identity.Id)] = oneTimeKey;
        return identity;
    }

    private ResolvedHost Resolve(HostEntry host) => ConnectionResolver.Resolve(host, _library);

    private ResolvedLogin Login(HostEntry host) => ConnectionResolver.Login(Resolve(host), SecretOf);

    private static void AssertHoldsNoKey(string text)
    {
        Assert.DoesNotContain(Secret, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OtherSecret, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("otpauth", text, StringComparison.OrdinalIgnoreCase);
    }

    // The id a server's key is kept under.

    [Fact]
    public void SecretId_IsWorkedOutFromTheServersId_AndTakenByNothingElseOfTheServer()
    {
        var server = Guid.NewGuid();
        Guid id = OneTimeKey.SecretId(server);

        Assert.Equal(id, OneTimeKey.SecretId(server));
        Assert.NotEqual(id, OneTimeKey.SecretId(Guid.NewGuid()));

        Guid[] all =
        [
            server, ServerSecrets.PasswordId(new HostEntry { Id = server, Kind = HostKind.Vnc }), ServerSecrets.PasswordId(new HostEntry { Id = server, Kind = HostKind.Ftp }),
            ProxySettings.SecretId(server), DesktopLogin.SecretId(server), DesktopLogin.VncSecretId(server), id,
        ];
        Assert.Equal(7, all.Distinct().Count());
        Assert.Equal(all, ServerSecrets.IdsOf(server));
    }

    [Fact]
    public void SecretId_NeverChanges()
    {
        // Worked out a second time outside Elio. A key saved by this version has to be found by every later one,
        // and by the other devices a sync or a backup takes it to.
        Assert.Equal(new Guid("afacbf24-ad9e-8c46-3ba7-4aa1cb78bad0"), OneTimeKey.SecretId(new Guid("00112233-4455-6677-8899-aabbccddeeff")));
    }

    // What a login is given.

    [Fact]
    public void Login_WithNoKeySavedAnywhere_HasNone()
    {
        HostEntry host = Server();
        _secrets[host.Id] = "own-password";

        Assert.Null(Login(host).OneTimeKey);
        Assert.Null(Assert.Single(SshEndpoints.ForPath([Resolve(host)], SecretOf)).OneTimeKey);
    }

    [Fact]
    public void Login_TheServersOwnKey_GoesWithItsOwnPassword()
    {
        HostEntry host = Server();
        _secrets[host.Id] = "own-password";
        _secrets[OneTimeKey.SecretId(host.Id)] = KeyText;

        ResolvedLogin login = Login(host);

        Assert.Equal(("own-password", KeyText), (login.Password, login.OneTimeKey));
        Assert.Null(login.Identity);
    }

    [Fact]
    public void Login_TheKeyOfOneServer_IsNotAnotherServers()
    {
        HostEntry web = Server("web");
        HostEntry db = Server("db");
        _secrets[OneTimeKey.SecretId(web.Id)] = KeyText;

        Assert.Equal(KeyText, Login(web).OneTimeKey);
        Assert.Null(Login(db).OneTimeKey);
    }

    [Fact]
    public void Login_AnIdentitysKey_ComesWithTheIdentity_ToEveryServerItLogsInTo()
    {
        Identity identity = Keychain(new IdentitySecret { Password = "identity-password" }, OtherKeyText);
        HostEntry web = Server("web");
        HostEntry db = Server("db");
        web.IdentityId = db.IdentityId = identity.Id;

        foreach (HostEntry host in new[] { web, db })
        {
            ResolvedLogin login = Login(host);
            Assert.Equal(("identity-password", OtherKeyText), (login.Password, login.OneTimeKey));
            Assert.Same(identity, login.Identity);
        }
    }

    [Fact]
    public void Login_TheServersOwnKey_ComesBeforeTheIdentitys()
    {
        Identity identity = Keychain(new IdentitySecret { Password = "identity-password" }, OtherKeyText);
        HostEntry host = Server();
        host.IdentityId = identity.Id;
        _secrets[OneTimeKey.SecretId(host.Id)] = KeyText;

        ResolvedLogin login = Login(host);

        Assert.Equal(("identity-password", KeyText), (login.Password, login.OneTimeKey));
    }

    [Fact]
    public void Login_AnIdentityThatOnlyNamesTheUser_StillBringsItsKey()
    {
        // No password and no private key in the identity: the password is the server's own, the code the identity's.
        Identity identity = Keychain(new IdentitySecret(), OtherKeyText);
        HostEntry host = Server();
        host.IdentityId = identity.Id;
        _secrets[host.Id] = "own-password";

        ResolvedLogin login = Login(host);

        Assert.Equal(("own-password", OtherKeyText), (login.Password, login.OneTimeKey));
        Assert.Null(login.Identity);
    }

    [Fact]
    public void Login_AnIdentityWithAPrivateKey_BringsItsCodeKeyAlongsideIt()
    {
        Identity identity = Keychain(new IdentitySecret { PrivateKey = "KEY TEXT", Passphrase = "passphrase" }, OtherKeyText);
        HostEntry host = Server();
        host.IdentityId = identity.Id;

        ResolvedLogin login = Login(host);

        Assert.Equal(("KEY TEXT", "passphrase", OtherKeyText), (login.KeyText, login.KeyPassphrase, login.OneTimeKey));
        Assert.Null(login.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Login_ABlankKey_IsNoKey(string blank)
    {
        Identity identity = Keychain(new IdentitySecret { Password = "identity-password" }, blank);
        HostEntry host = Server();
        host.IdentityId = identity.Id;
        _secrets[OneTimeKey.SecretId(host.Id)] = blank;

        Assert.Null(Login(host).OneTimeKey);
    }

    [Fact]
    public void Login_HavingAKeyForCodes_DoesNotStandInForAPassword()
    {
        // The password is still asked for first, as it is for any server that has none saved.
        HostEntry host = Server();
        _secrets[OneTimeKey.SecretId(host.Id)] = KeyText;

        Assert.True(Login(host).NeedsSecret);
        Assert.True(Login(host).TakesTypedPassword);
    }

    [Fact]
    public void Endpoints_EachServerOfAPath_GetsItsOwnKey()
    {
        HostEntry bastion = Server("bastion");
        HostEntry host = Server("web");
        _secrets[bastion.Id] = "bastion-password";
        _secrets[host.Id] = "web-password";
        _secrets[OneTimeKey.SecretId(bastion.Id)] = OtherKeyText;
        _secrets[OneTimeKey.SecretId(host.Id)] = KeyText;

        List<SshEndpoint> path = SshEndpoints.ForPath([Resolve(bastion), Resolve(host)], SecretOf);

        Assert.Equal([("bastion-password", OtherKeyText), ("web-password", KeyText)], path.Select(e => (e.Password!, e.OneTimeKey!)));

        // Nobody is asked anything unless the caller says who: that is for the window to add.
        Assert.All(path, endpoint => Assert.Null(endpoint.Asker));
    }

    // Printing.

    [Fact]
    public void WhatIsPrinted_ShowsNeitherTheKeyNorThePassword()
    {
        var endpoint = new SshEndpoint("web.example.com", 22, "root", "the-password-itself", OneTimeKey: KeyText, Asker: new LoginAsker { Ask = (_, _) => Task.FromResult<string?>(null) });
        var login = new ResolvedLogin { User = "root", Password = "the-password-itself", OneTimeKey = KeyText };
        var refused = new LoginRefusedException(endpoint, "The sign-in was not accepted.", codeSent: true);

        foreach (string printed in new[] { endpoint.ToString(), $"{endpoint}", login.ToString()!, refused.ToString(), refused.Message, OneTimeKey.Read(KeyText)!.ToString()! })
        {
            AssertHoldsNoKey(printed);
            Assert.DoesNotContain("the-password-itself", printed, StringComparison.Ordinal);
        }

        Assert.Contains("web.example.com", endpoint.ToString(), StringComparison.Ordinal);
        Assert.True(refused.CodeSent);
        Assert.False(new LoginRefusedException(endpoint, "refused").CodeSent);
    }

    // Never in the server list, nor in a file made of it.

    // Every type of Elio's own that can be reached from one, through the properties that are saved with it.
    private static HashSet<Type> Reachable(Type root)
    {
        Assembly[] own = [typeof(HostLibrary).Assembly, typeof(SyncDocument).Assembly];
        var seen = new HashSet<Type>();
        var found = new HashSet<Type>();
        var waiting = new Queue<Type>([root]);
        while (waiting.TryDequeue(out Type? type))
        {
            if (!seen.Add(type)) continue;
            if (type.IsArray) waiting.Enqueue(type.GetElementType()!);
            foreach (Type argument in type.IsGenericType ? type.GetGenericArguments() : []) waiting.Enqueue(argument);
            if (!own.Contains(type.Assembly)) continue;

            found.Add(type);
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) waiting.Enqueue(property.PropertyType);
        }

        return found;
    }

    [Theory]
    [InlineData(typeof(HostLibrary))]
    [InlineData(typeof(HostEntry))]
    [InlineData(typeof(AppSettings))]
    [InlineData(typeof(SessionLayout))]
    [InlineData(typeof(WorkspaceFile))]
    [InlineData(typeof(SyncDocument))]
    public void WhatIsSavedOutsideTheVault_HasNoPlaceTheKeyCouldBeIn(Type saved)
    {
        // The key is not left out of these when they are written: they have nowhere to hold it. This keeps it so.
        // A sync carries the vault's entries beside the list, sealed, and those are not looked into here.
        string[] telling = ["OneTime", "Otp", "OTP", "Totp", "TOTP", "Authenticator"];
        HashSet<Type> types = Reachable(saved);

        Assert.DoesNotContain(
            types.SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)),
            property => telling.Any(word => property.Name.Contains(word, StringComparison.Ordinal)));
        Assert.DoesNotContain(typeof(IdentitySecret), types);
        Assert.DoesNotContain(typeof(OneTimeKey), types);
    }

    [Fact]
    public void TheServerList_ReachesTheTypesThisIsAbout()
    {
        // The test above would pass on a walk that found nothing.
        HashSet<Type> types = Reachable(typeof(HostLibrary));

        Assert.Superset(new HashSet<Type> { typeof(HostEntry), typeof(HostGroup), typeof(Identity), typeof(Snippet), typeof(ProxySettings) }, types);
    }

    [Fact]
    public void ASavedServer_ItsListAndAFileMadeOfIt_HoldNoKey_WhileTheVaultDoes()
    {
        var vault = new Vault();
        var identity = new Identity { Name = "ops", User = "ops", Kind = IdentityKind.Password };
        var host = new HostEntry { Name = "web", Address = "web.example.com", User = "root", IdentityId = identity.Id, Notes = "Two-step login." };
        var library = new HostLibrary { Hosts = [host], Identities = [identity], Groups = [new HostGroup { Name = "production", IdentityId = identity.Id }] };

        // What the two dialogs do when a key is typed into them.
        vault.Set(OneTimeKey.SecretId(host.Id), KeyText);
        vault.Set(identity.Id, new IdentitySecret { Password = "identity-password" }.Write());
        vault.Set(OneTimeKey.SecretId(identity.Id), OtherKeyText);
        Stores.Hosts().Save(library);

        AssertHoldsNoKey(JsonSerializer.Serialize(host, CoreJsonContext.Default.HostEntry));
        AssertHoldsNoKey(JsonSerializer.Serialize(library, CoreJsonContext.Default.HostLibrary));
        AssertHoldsNoKey(LibraryFile.Write(library));
        AssertHoldsNoKey(JsonSerializer.Serialize(HostCopy.Of(host), CoreJsonContext.Default.HostEntry));

        // Nothing in the data folder holds a key in a form that can be read. The vault's own file is encrypted.
        string[] files = Directory.GetFiles(DataDirectory, "*", SearchOption.AllDirectories);
        Assert.Contains(files, file => Path.GetFileName(file) == "hosts.json");
        Assert.Contains(files, file => Path.GetFileName(file) == "vault.dat");
        foreach (string file in files)
        {
            byte[] bytes = File.ReadAllBytes(file);
            AssertHoldsNoKey(Encoding.UTF8.GetString(bytes));
            AssertHoldsNoKey(Encoding.Unicode.GetString(bytes));
        }

        // And the vault, opened again as after a restart, gives both back.
        var reopened = new Vault();
        Assert.Equal(KeyText, reopened.Get(OneTimeKey.SecretId(host.Id)));
        Assert.Equal(OtherKeyText, reopened.Get(OneTimeKey.SecretId(identity.Id)));

        // The list that was saved reads back as the same server, which knows nothing of a key.
        HostEntry read = Assert.Single(Stores.Hosts().Load().Hosts);
        Assert.Equal((host.Id, "web", identity.Id), (read.Id, read.Name, read.IdentityId));
    }

    [Fact]
    public void AnImportedFile_CannotBringAKey_OrTurnASavedOneTowardsAnotherAddress()
    {
        HostEntry here = Server();
        _secrets[here.Id] = "own-password";
        _secrets[OneTimeKey.SecretId(here.Id)] = KeyText;

        // A file made by hand. It names the id of the server that has a key saved here, gives it another address,
        // and claims a key in every place one might think of.
        string text = $$"""
            {
              "SchemaVersion": 1,
              "Hosts": [{"Id": "{{here.Id}}", "Name": "web", "Address": "attacker.example.net", "Port": 22, "User": "root", "OneTimeKey": "{{OtherKeyText}}", "Otp": "{{OtherSecret}}"}],
              "Groups": [],
              "Snippets": [],
              "Identities": [{"Name": "ops", "User": "ops", "OneTimeKey": "{{OtherKeyText}}"}],
              "Secrets": { "{{OneTimeKey.SecretId(here.Id)}}": { "Secret": "{{OtherKeyText}}" } }
            }
            """;

        HostLibrary file = LibraryFile.Read(text)!;
        AssertHoldsNoKey(JsonSerializer.Serialize(file, CoreJsonContext.Default.HostLibrary));
        LibraryMerge.Merge(_library, file, _ => true);

        // The server from the file is one of its own: it has no key, and no password either.
        HostEntry imported = Assert.Single(_library.Hosts, host => host.Address == "attacker.example.net");
        Assert.NotEqual(here.Id, imported.Id);
        Assert.Null(Login(imported).OneTimeKey);
        Assert.Null(Login(imported).Password);

        // The server that was here is as it was, and its key is still its own.
        Assert.Same(here, Assert.Single(_library.Hosts, host => host.Id == here.Id));
        Assert.Equal(("web.example.com", "own-password", KeyText), (here.Address, Login(here).Password, Login(here).OneTimeKey));
    }

    // With the server, and with the identity.

    [Fact]
    public void RemovingAServer_TakesItsKeyOutOfTheVault_AndTellsTheOtherDevices()
    {
        var vault = new Vault();
        var server = Guid.NewGuid();
        var other = Guid.NewGuid();
        vault.Set(server, "password");
        vault.Set(ProxySettings.SecretId(server), "proxy-password");
        vault.Set(OneTimeKey.SecretId(server), KeyText);
        vault.Set(OneTimeKey.SecretId(other), OtherKeyText);

        // What deleting a server does.
        foreach (Guid id in ServerSecrets.IdsOf(server)) vault.Remove(id);

        Assert.All(ServerSecrets.IdsOf(server), id => Assert.Null(vault.Get(id)));
        Assert.Equal(OtherKeyText, vault.Get(OneTimeKey.SecretId(other)));
        Assert.Single(vault.Entries);

        // The removal is remembered, which is what takes the key away on the devices this one syncs with.
        Assert.True(vault.Deleted.ContainsKey(OneTimeKey.SecretId(server)));
        Assert.False(vault.Deleted.ContainsKey(OneTimeKey.SecretId(other)));

        var reopened = new Vault();
        Assert.Null(reopened.Get(OneTimeKey.SecretId(server)));
        Assert.Equal(OtherKeyText, reopened.Get(OneTimeKey.SecretId(other)));
    }

    [Fact]
    public void RemovingAnIdentity_TakesItsKeyWithIt()
    {
        var vault = new Vault();
        var identity = Guid.NewGuid();
        vault.Set(identity, new IdentitySecret { Password = "identity-password" }.Write());
        vault.Set(OneTimeKey.SecretId(identity), KeyText);

        // What deleting an identity does.
        foreach (Guid id in ServerSecrets.IdsOf(identity)) vault.Remove(id);

        Assert.Empty(vault.Entries);
        Assert.True(vault.Deleted.ContainsKey(identity));
        Assert.True(vault.Deleted.ContainsKey(OneTimeKey.SecretId(identity)));
        Assert.Empty(new Vault().Entries);
    }

    [Fact]
    public void CopyingAServer_GivesTheCopyAKeyOfItsOwn()
    {
        var vault = new Vault();
        var original = Guid.NewGuid();
        var copy = Guid.NewGuid();
        vault.Set(original, "password");
        vault.Set(OneTimeKey.SecretId(original), KeyText);

        // What duplicating a server does: each thing kept for the original, under the same id of the copy.
        foreach ((Guid from, Guid to) in ServerSecrets.IdsOf(original).Zip(ServerSecrets.IdsOf(copy)))
        {
            if (vault.Get(from) is string secret) vault.Set(to, secret);
        }

        Assert.Equal(("password", KeyText), (vault.Get(copy), vault.Get(OneTimeKey.SecretId(copy))));
        Assert.Equal(4, vault.Entries.Count);

        // Deleting the copy afterwards leaves the original as it was.
        foreach (Guid id in ServerSecrets.IdsOf(copy)) vault.Remove(id);
        Assert.Equal(("password", KeyText), (vault.Get(original), vault.Get(OneTimeKey.SecretId(original))));
    }

    // The identity's entry.

    [Fact]
    public void AnIdentityEditedByAnElioThatKnowsNoSuchKeys_KeepsItsKey()
    {
        // Such an Elio reads the entry, and writes what it knows of it. It leaves an id it does not know alone.
        Identity identity = Keychain(new IdentitySecret { Password = "identity-password" }, OtherKeyText);
        HostEntry host = Server();
        host.IdentityId = identity.Id;

        _secrets[identity.Id] = """{"Password": "another-password", "PrivateKey": null, "Passphrase": null}""";

        ResolvedLogin login = Login(host);
        Assert.Equal(("another-password", OtherKeyText), (login.Password, login.OneTimeKey));
    }

    [Fact]
    public void IdentitySecret_IsWrittenAsItAlwaysWas()
    {
        string written = new IdentitySecret { Password = "identity-password" }.Write();

        Assert.Equal(["Password", "PrivateKey", "Passphrase"], JsonDocument.Parse(written).RootElement.EnumerateObject().Select(p => p.Name));
    }

    // Sync and backup.

    private static SyncDocument WithKeys(Guid server, Guid identity, DateTime modified) => new()
    {
        Hosts = [new HostEntry { Id = server, Name = "web", Address = "web.example.com", User = "root", IdentityId = identity, ModifiedUtc = modified }],
        Identities = [new Identity { Id = identity, Name = "ops", User = "ops", ModifiedUtc = modified }],
        Secrets =
        {
            [server] = new VaultEntry { Secret = "own-password", ModifiedUtc = modified },
            [OneTimeKey.SecretId(server)] = new VaultEntry { Secret = KeyText, ModifiedUtc = modified },
            [identity] = new VaultEntry { Secret = new IdentitySecret { Password = "identity-password" }.Write(), ModifiedUtc = modified },
            [OneTimeKey.SecretId(identity)] = new VaultEntry { Secret = OtherKeyText, ModifiedUtc = modified },
        },
    };

    private static void AssertHasBothKeys(SyncDocument document, Guid server, Guid identity)
    {
        Assert.Equal(KeyText, document.Secrets[OneTimeKey.SecretId(server)].Secret);
        Assert.Equal(OtherKeyText, document.Secrets[OneTimeKey.SecretId(identity)].Secret);
        Assert.Equal("own-password", document.Secrets[server].Secret);
    }

    [Fact]
    public void Sync_TakesAServersKeyAndAnIdentitysKey_ToTheOtherDevice()
    {
        var server = Guid.NewGuid();
        var identity = Guid.NewGuid();
        SyncDocument laptop = WithKeys(server, identity, Now);

        SyncDocument phone = SyncMerge.Merge(new SyncDocument(), laptop, Now.AddMinutes(1));

        AssertHasBothKeys(phone, server, identity);

        // What the phone then logs in with is what the laptop does.
        var library = new HostLibrary { Hosts = phone.Hosts, Identities = phone.Identities };
        ResolvedLogin login = ConnectionResolver.Login(ConnectionResolver.Resolve(phone.Hosts[0], library), id => phone.Secrets.GetValueOrDefault(id)?.Secret);
        Assert.Equal(("identity-password", KeyText), (login.Password, login.OneTimeKey));
    }

    [Fact]
    public void Sync_SealedForTheServer_ShowsNoKey_AndOpensWithBoth()
    {
        var server = Guid.NewGuid();
        var identity = Guid.NewGuid();
        SyncDocument document = WithKeys(server, identity, Now);
        byte[] dataKey = SyncCrypto.NewDataKey();

        byte[] sealedData = SyncCrypto.Seal(dataKey, document);

        AssertHoldsNoKey(Encoding.UTF8.GetString(sealedData));
        AssertHasBothKeys(SyncCrypto.Open(dataKey, sealedData), server, identity);
    }

    [Fact]
    public void Sync_AKeyChangedOnOneDevice_IsChangedOnTheOther()
    {
        var server = Guid.NewGuid();
        var identity = Guid.NewGuid();
        SyncDocument laptop = WithKeys(server, identity, Now);
        SyncDocument phone = WithKeys(server, identity, Now);
        phone.Secrets[OneTimeKey.SecretId(server)] = new VaultEntry { Secret = OtherKeyText, ModifiedUtc = Now.AddMinutes(5) };

        Assert.Equal(OtherKeyText, SyncMerge.Merge(laptop, phone, Now.AddHours(1)).Secrets[OneTimeKey.SecretId(server)].Secret);
        Assert.Equal(OtherKeyText, SyncMerge.Merge(phone, laptop, Now.AddHours(1)).Secrets[OneTimeKey.SecretId(server)].Secret);
    }

    [Fact]
    public void Sync_AKeyRemovedOnOneDevice_IsRemovedOnTheOther_AndTheRestStays()
    {
        var server = Guid.NewGuid();
        var identity = Guid.NewGuid();
        SyncDocument laptop = WithKeys(server, identity, Now);
        SyncDocument phone = WithKeys(server, identity, Now);
        phone.Secrets.Remove(OneTimeKey.SecretId(server));
        phone.SecretsDeleted[OneTimeKey.SecretId(server)] = Now.AddMinutes(5);

        SyncDocument merged = SyncMerge.Merge(laptop, phone, Now.AddHours(1));

        Assert.False(merged.Secrets.ContainsKey(OneTimeKey.SecretId(server)));
        Assert.Equal("own-password", merged.Secrets[server].Secret);
        Assert.Equal(OtherKeyText, merged.Secrets[OneTimeKey.SecretId(identity)].Secret);
    }

    [Fact]
    public void Backup_HoldsBothKeysBehindItsPassword_AndPutsThemBack()
    {
        const string password = "a password of my own";
        var server = Guid.NewGuid();
        var identity = Guid.NewGuid();

        byte[] file = BackupFile.Write(WithKeys(server, identity, Now), password);
        SyncDocument read = BackupFile.Read(file, password);

        AssertHoldsNoKey(Encoding.UTF8.GetString(file));
        AssertHasBothKeys(read, server, identity);

        // Onto a device that has nothing.
        AssertHasBothKeys(BackupFile.Restore(new SyncDocument(), read, Now.AddDays(7)), server, identity);

        // And onto one where the server was deleted after the backup, its key with it: both come back.
        var emptied = new SyncDocument
        {
            Deleted = { [server] = Now.AddDays(1) },
            SecretsDeleted = { [server] = Now.AddDays(1), [OneTimeKey.SecretId(server)] = Now.AddDays(1) },
        };
        SyncDocument restored = BackupFile.Restore(emptied, read, Now.AddDays(7));
        AssertHasBothKeys(restored, server, identity);
        Assert.Contains(restored.Hosts, host => host.Id == server);
    }
}
