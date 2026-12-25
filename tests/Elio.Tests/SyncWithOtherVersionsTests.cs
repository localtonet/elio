using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elio.Core;
using Elio.Sync;

namespace Elio.Tests;

/// <summary>
/// The user's devices are not all updated on the same day. Version 0.3.0 drops what it does not know from every server
/// and group it passes on, whether the user changed them there or not, and later versions carry it along. Neither may
/// cost the user anything on the devices that do know it.
/// </summary>
public sealed class SyncWithOtherVersionsTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    // What 0.3.0 keeps of a server and of a group.
    private static readonly string[] ServerIn030 =
    [
        "Id", "Name", "Kind", "Address", "Port", "User", "KeyPath", "IdentityId", "GroupId", "Tags", "JumpHosts", "UseAgent", "ForwardAgent",
        "AllowMcpCommands", "AllowMcpFiles", "AllowMcpRemote", "ForwardX11", "UseMosh", "LoginScript", "RemoteCommand", "Forwards", "AutoReconnect",
        "KeepAliveSeconds", "LogOutput", "RecordSessions", "ShareConnection", "Serial", "Directory", "Environment", "Localtonet",
        "LocaltonetAccountId", "Proxy", "ModifiedUtc",
    ];

    private static readonly string[] GroupIn030 =
    [
        "Id", "Name", "ParentId", "Collapsed", "IdentityId", "User", "Port", "JumpHosts", "UseAgent", "UseMosh", "Proxy", "ModifiedUtc",
    ];

    // The document as a device with 0.3.0 sends it on, having touched nothing.
    private static SyncDocument Through030(SyncDocument document)
    {
        JsonNode json = JsonNode.Parse(document.ToBytes())!;
        foreach ((string list, string[] known) in new[] { ("Hosts", ServerIn030), ("Groups", GroupIn030) })
        {
            foreach (JsonObject item in json[list]!.AsArray().Cast<JsonObject>())
                foreach (string name in item.Select(p => p.Key).Except(known).ToList()) item.Remove(name);
        }

        return JsonSerializer.Deserialize<SyncDocument>(json)!;
    }

    private static HostEntry Server(DateTime changed, string? notes = "Rack 4, ask Ada before a reboot")
    {
        var host = new HostEntry { Id = new Guid(1, 0, 0, new byte[8]), Name = "web", Address = "web.example.invalid", Notes = notes, TerminalType = "vt220", Charset = "GBK", UseKerberos = true, Desktop = new DesktopSettings { Scale = 150 } };
        host.Changed(changed);
        return host;
    }

    private static SyncDocument With(params HostEntry[] hosts) => new() { Hosts = [.. hosts] };

    // Which of the two is this device's own must make no difference.
    private static HostEntry Merged(SyncDocument one, SyncDocument other)
    {
        byte[] before = one.ToBytes(), otherBefore = other.ToBytes();
        SyncDocument merged = SyncMerge.Merge(one, other, Now);
        Assert.Equal(merged.ToBytes(), SyncMerge.Merge(other, one, Now).ToBytes());

        // A merge that is not carried out after all has changed nothing.
        Assert.Equal(before, one.ToBytes());
        Assert.Equal(otherBefore, other.ToBytes());
        return Assert.Single(merged.Hosts);
    }

    [Fact]
    public void AServer_PassedOnBy030_KeepsWhatThatDoesNotKnow()
    {
        SyncDocument mine = With(Server(Now.AddDays(-3)));

        HostEntry merged = Merged(mine, Through030(mine));

        Assert.Equal("Rack 4, ask Ada before a reboot", merged.Notes);
        Assert.Equal("vt220", merged.TerminalType);
        Assert.Equal("GBK", merged.Charset);
        Assert.Equal(150, merged.Desktop?.Scale);
        Assert.True(merged.UseKerberos);
    }

    [Fact]
    public void AServer_ChangedOn030_HasThatChangeAndEverythingElse()
    {
        SyncDocument mine = With(Server(Now.AddDays(-3)));
        SyncDocument old = Through030(mine);
        (old.Hosts[0].Name, old.Hosts[0].ModifiedUtc) = ("web-1", Now.AddDays(-1));

        HostEntry merged = Merged(mine, old);

        Assert.Equal("web-1", merged.Name);
        Assert.Equal(Now.AddDays(-1), merged.ModifiedUtc);
        Assert.Equal("Rack 4, ask Ada before a reboot", merged.Notes);
    }

    [Fact]
    public void AServer_ChangedOn030_DoesNotBringOldNotesBackFromAThirdDevice()
    {
        // The laptop has been off since the notes were written. The desk computer has new ones, and after that the
        // tablet with 0.3.0 gave the server another name.
        SyncDocument laptop = With(Server(Now.AddDays(-9), "Ask Ada"));
        SyncDocument desk = With(Server(Now.AddDays(-3), "Ask Grace, Ada has left"));
        SyncDocument tablet = Through030(desk);
        (tablet.Hosts[0].Name, tablet.Hosts[0].ModifiedUtc) = ("web-1", Now.AddDays(-1));

        // The laptop is the first to sync after that.
        SyncDocument onServer = SyncMerge.Merge(laptop, tablet, Now);
        Assert.Equal("Ask Ada", onServer.Hosts[0].Notes);

        HostEntry merged = Merged(desk, onServer);
        Assert.Equal("web-1", merged.Name);
        Assert.Equal("Ask Grace, Ada has left", merged.Notes);
    }

    [Fact]
    public void NotesTakenAway_StayAway_AlsoWith030InBetween()
    {
        SyncDocument laptop = With(Server(Now.AddDays(-9)));
        SyncDocument desk = With(Server(Now.AddDays(-3), notes: null));

        Assert.Null(Merged(laptop, desk).Notes);
        Assert.Null(Merged(laptop, SyncMerge.Merge(desk, Through030(desk), Now)).Notes);
    }

    [Fact]
    public void AGroup_FoldedOn030_StillHasItsServersUseKerberos()
    {
        var group = new HostGroup { Name = "Office", UseKerberos = true };
        group.Changed(Now.AddDays(-3));
        var mine = new SyncDocument { Groups = [group] };
        SyncDocument old = Through030(mine);
        (old.Groups[0].Collapsed, old.Groups[0].ModifiedUtc) = (true, Now.AddDays(-1));

        foreach (SyncDocument merged in new[] { SyncMerge.Merge(mine, old, Now), SyncMerge.Merge(old, mine, Now) })
        {
            HostGroup left = Assert.Single(merged.Groups);
            Assert.True(left.Collapsed);
            Assert.True(left.UseKerberos);
        }
    }

    [Fact]
    public void AChangeMadeHere_IsWholeAndNewer_InWhateverOrderItArrives()
    {
        SyncDocument before = With(Server(Now.AddDays(-3)));
        HostEntry changed = Server(Now.AddDays(-1), "Moved to rack 5");
        changed.Name = "web-2";

        HostEntry merged = Merged(before, With(changed));

        Assert.Equal("web-2", merged.Name);
        Assert.Equal("Moved to rack 5", merged.Notes);
    }

    // Whoever adds something to a server or a group finds here that it has to survive a device with 0.3.0: it belongs in
    // Later, in Models.cs.
    [Fact]
    public void Everything030DoesNotKnow_IsKept()
    {
        Check<HostEntry>(ServerIn030, (mine, other) => mine.CompletedFrom(other), h => h.WholeUtc = Now);
        Check<HostGroup>(GroupIn030, (mine, other) => mine.CompletedFrom(other), g => g.WholeUtc = Now);

        static void Check<T>(string[] known, Func<T, T, T> completed, Action<T> whole) where T : new()
        {
            var full = new T();
            whole(full);
            List<PropertyInfo> added = [.. typeof(T).GetProperties().Where(p => !known.Contains(p.Name) && p.Name is not ("WholeUtc" or nameof(CarriesUnknown.Unknown)))];
            Assert.NotEmpty(added);
            foreach (PropertyInfo property in added) property.SetValue(full, Sample(property));

            T merged = completed(new T(), full);
            foreach (PropertyInfo property in added) Assert.True(Equals(property.GetValue(full), property.GetValue(merged)), $"{typeof(T).Name}.{property.Name} is lost when an Elio 0.3.0 passes the item on.");
        }

        static object Sample(PropertyInfo property)
        {
            Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (type == typeof(string)) return "something";
            if (type == typeof(bool)) return true;
            if (type == typeof(FtpSettings)) return new FtpSettings { Encryption = FtpEncryption.Required };
            if (type == typeof(int)) return 7;
            if (type == typeof(Guid)) return new Guid(7, 0, 0, new byte[8]);
            if (type == typeof(DesktopSettings)) return new DesktopSettings { Scale = 150 };
            throw new NotSupportedException($"Give {property.Name} a sample here, a {type.Name} that is not what it starts out as.");
        }
    }

    [Fact]
    public void WhatANewerElioKeepsInAnItem_IsWrittenBackAsItCame()
    {
        const string Newer = """
            {
              "Hosts": [{ "Id": "00000001-0000-0000-0000-000000000000", "Name": "web", "Address": "web.example.invalid", "ModifiedUtc": "2026-11-28T12:00:00Z", "WholeUtc": "2026-11-28T12:00:00Z",
                          "Colour": "green", "Wake": { "Mac": "00:00:5e:00:53:01" },
                          "Forwards": [{ "Kind": 0, "BindPort": 8080, "TargetHost": "localhost", "TargetPort": 80, "Label": "Shop" }],
                          "Proxy": { "Kind": 1, "Host": "proxy.example.invalid", "Port": 1080, "Timeout": 30 } }],
              "Groups": [{ "Id": "00000002-0000-0000-0000-000000000000", "Name": "Office", "Colour": "blue" }],
              "Snippets": [{ "Id": "00000003-0000-0000-0000-000000000000", "Name": "disk", "Command": "df -h", "Shortcut": "Ctrl+1" }],
              "Identities": [{ "Id": "00000004-0000-0000-0000-000000000000", "Name": "Ada", "Expires": "2027-01-01" }],
              "Workspaces": [{ "Id": "00000005-0000-0000-0000-000000000000", "Name": "Morning", "Tabs": [{ "Group": "a", "Root": { "Zoom": 2 } }] }]
            }
            """;
        SyncDocument remote = JsonSerializer.Deserialize<SyncDocument>(Newer)!;

        // This device has had the server for longer, and changes its name now.
        HostEntry here = HostCopy.Of(remote.Hosts[0]);
        here.Name = "web-1";
        here.Changed(Now);
        SyncDocument merged = SyncMerge.Merge(With(here), remote, Now);

        Assert.Equal("web-1", merged.Hosts[0].Name);
        string written = System.Text.Encoding.UTF8.GetString(merged.Clone().ToBytes());
        foreach (string kept in new[] { "\"Colour\":\"green\"", "\"Mac\":\"00:00:5e:00:53:01\"", "\"Label\":\"Shop\"", "\"Timeout\":30", "\"Colour\":\"blue\"", "\"Shortcut\":\"Ctrl\\u002B1\"", "\"Expires\":\"2027-01-01\"", "\"Group\":\"a\"", "\"Zoom\":2" })
            Assert.Contains(kept.Replace("\\u002B", "+", StringComparison.Ordinal), written.Replace("\\u002B", "+", StringComparison.Ordinal));
    }

    [Fact]
    public void ANewerDevicesSettingOfAServer_Survives030AsWell()
    {
        HostEntry here = Server(Now.AddDays(-3));
        here.Unknown = new Dictionary<string, JsonElement> { ["Colour"] = JsonSerializer.SerializeToElement("green") };
        SyncDocument old = Through030(With(here));
        old.Hosts[0].ModifiedUtc = Now.AddDays(-1);

        Assert.Equal("green", Merged(With(here), old).Unknown!["Colour"].GetString());
    }

    [Fact]
    public void AFileFromSomeoneElse_BringsNothingThisVersionDoesNotKnow()
    {
        // It could not be asked about, as what an entry does on its own is, and would take effect once Elio is updated.
        const string File = """
            {
              "SchemaVersion": 1,
              "Hosts": [{ "Name": "web", "Address": "web.example.invalid", "RunOnThisComputer": "calc", "Serial": { "Script": "x" },
                          "Forwards": [{ "BindPort": 1, "BindAddress": "127.0.0.1", "TargetHost": "a", "TargetPort": 2, "Everywhere": true }], "Proxy": { "Kind": 1, "Host": "p", "Port": 1, "Run": "calc" } }],
              "Groups": [{ "Name": "Office", "RunOnThisComputer": "calc", "Proxy": { "Kind": 1, "Host": "p", "Port": 1, "Run": "calc" } }],
              "Snippets": [{ "Name": "disk", "Command": "df -h", "RunAtStart": true }],
              "Identities": [{ "Name": "Ada", "Trusted": true }]
            }
            """;

        HostLibrary library = LibraryFile.Read(File)!;

        HostEntry host = Assert.Single(library.Hosts);
        Assert.Equal("web", host.Name);
        CarriesUnknown[] parts = [host, host.Serial!, Assert.Single(host.Forwards), host.Proxy!, library.Groups[0], library.Groups[0].Proxy!, library.Snippets[0], library.Identities[0]];
        Assert.All(parts, part => Assert.Null(part.Unknown));
    }
}
