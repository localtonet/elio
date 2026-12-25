using Elio.Core;
using Microsoft.Win32;

namespace Elio.Tests;

public sealed class HostImportOtherToolsTests
{
    // What each sample holds in the place where the program keeps a password. None of it may come out of an import.
    private const string FileZillaPassword = "RnpTZWNyZXRQYXNz";
    private const string FileZillaOldPassword = "PlainOldFileZillaPass";
    private const string WinScpPassword = "A35C4A5D0E1F2E3D5C3B7F0A";
    private const string MRemotePassword = "bXJuZ1NlY3JldFBhc3M";
    private const string MRemoteProtected = "u5ojv17tIZ1H1ND1W0YqvCslhrNSkAV6HW3l";
    private const string RdpPassword = "01000000D08C9DDF0115D1118C7A00C04FC297EB";
    private const string MobaXtermPassword = "9jajOXKWkvk5c1hZm0hGbuHJdsE6ZA8H";

    private const string FileZilla = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <FileZilla3 version="3.67.0" platform="windows">
          <Servers>
            <Server>
              <Host>web1.example.com</Host>
              <Port>22</Port>
              <Protocol>1</Protocol>
              <Type>0</Type>
              <User>deploy</User>
              <Pass encoding="base64">{FileZillaPassword}</Pass>
              <Logontype>1</Logontype>
              <EncodingType>Auto</EncodingType>
              <BypassProxy>0</BypassProxy>
              <Name>Web one</Name>
              <SyncBrowsing>0</SyncBrowsing>
              <DirectoryComparison>0</DirectoryComparison>
            </Server>
            <Server>
              <Host>ftp.example.com</Host>
              <Port>21</Port>
              <Protocol>0</Protocol>
              <Type>0</Type>
              <User>anonymous</User>
              <Pass encoding="base64">{FileZillaPassword}</Pass>
              <Logontype>1</Logontype>
              <Name>Public downloads</Name>
            </Server>
            <Folder expanded="1">Production
              <Server>
                <Host>db.example.com</Host>
                <Port>2222</Port>
                <Protocol>1</Protocol>
                <Type>0</Type>
                <User>postgres</User>
                <Keyfile>C:\Users\me\.ssh\db.ppk</Keyfile>
                <Logontype>5</Logontype>
                <Name>Database</Name>
                <Bookmark>
                  <Name>Logs</Name>
                  <RemoteDir>1 0 3 var 3 log</RemoteDir>
                </Bookmark>
              </Server>
              <Folder expanded="0">Edge
                <Server>
                  <Host>2001:db8::10</Host>
                  <Protocol>1</Protocol>
                  <Type>0</Type>
                  <Logontype>2</Logontype>
                  <Name>Edge one</Name>
                </Server>
                <Server>
                  <Host>s3.amazonaws.com</Host>
                  <Port>443</Port>
                  <Protocol>7</Protocol>
                  <Name>Bucket</Name>
                </Server>
              </Folder>
              <Folder expanded="0">Old FTP
                <Server>
                  <Host>ftps.example.com</Host>
                  <Port>990</Port>
                  <Protocol>3</Protocol>
                  <User>mirror</User>
                  <Pass encoding="base64">{FileZillaPassword}</Pass>
                  <Name>Mirror</Name>
                </Server>
              </Folder>
            </Folder>
          </Servers>
        </FileZilla3>
        """;

    private const string WinScp = $"""
        [Configuration]
        DefaultCollectUsage=0
        [Configuration\Interface]
        RandomSeedFile=C:%5CUsers%5Cme%5CAppData%5CRoaming%5Cwinscp.rnd
        [Sessions\Default%20Settings]
        HostName=template.example.com
        UserName=nobody
        [Sessions\web1]
        HostName=web1.example.com
        UserName=deploy
        Password={WinScpPassword}
        [Sessions\prod/db%201]
        HostName=10.0.0.7
        PortNumber=2222
        UserName=postgres
        FSProtocol=0
        PublicKeyFile=C:%5CUsers%5Cme%5C.ssh%5Cdb%20key.ppk
        [Sessions\prod/eu/edge]
        HostName=admin@edge.example.com
        FSProtocol=2
        Password={WinScpPassword}
        [Sessions\prod/ftp%20mirror]
        HostName=ftp.example.com
        PortNumber=21
        UserName=anonymous
        Password={WinScpPassword}
        FSProtocol=5
        [Sessions\cloud/bucket]
        HostName=s3.amazonaws.com
        PortNumber=443
        FSProtocol=7
        [Sessions\cloud/dav]
        HostName=dav.example.com
        FSProtocol=6
        [Sessions\%EF%BB%BFZa%C5%BC%C3%B3%C5%82%C4%87]
        HostName=pl.example.com
        UserName=%EF%BB%BFj%C3%B3zef
        FSProtocol=1
        [Sessions\My%20Workspace/0000]
        HostName=web1.example.com
        UserName=deploy
        IsWorkspace=1
        """;

    private const string MRemote = $"""
        <?xml version="1.0" encoding="utf-8"?>
        <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" EncryptionEngine="AES" BlockCipherMode="GCM" KdfIterations="1000" FullFileEncryption="false" Protected="{MRemoteProtected}" ConfVersion="2.6">
          <Node Name="Jump box" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="5d1c6f2e-6a0b-4b1e-9d57-0b3c5a7d1e01" Username="ops" Domain="" Password="{MRemotePassword}" Hostname="203.0.113.9" Protocol="SSH2" PuttySession="Default Settings" Port="2222" InheritDomain="true" InheritPassword="true" InheritPort="true" InheritProtocol="true" InheritUsername="true" />
          <Node Name="Office" Type="Container" Expanded="true" Descr="" Icon="mRemoteNG" Panel="General" Id="0f6c1c54-93a5-4c56-8d0e-2f3b6c1d7a02" Username="svc-admin" Domain="CORP" Password="{MRemotePassword}" Hostname="" Protocol="RDP" PuttySession="Default Settings" Port="3389" InheritDomain="false" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="false">
            <Node Name="File server" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="a4b0e7b1-1d55-4d0a-9d7c-6b1f0e2c3d03" Username="" Domain="" Password="" Hostname="files.corp.example.com" Protocol="SSH2" PuttySession="Default Settings" Port="22" InheritDomain="true" InheritPassword="true" InheritPort="true" InheritProtocol="true" InheritUsername="true" />
            <Node Name="Print server" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="b7c2d9e3-2e66-4e1b-8e8d-7c2a1f3d4e04" Username="printadmin" Domain="" Password="{MRemotePassword}" Hostname="print.corp.example.com" Protocol="RDP" PuttySession="Default Settings" Port="3390" InheritDomain="true" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="false" />
            <Node Name="Network" Type="Container" Expanded="false" Descr="" Icon="mRemoteNG" Panel="General" Id="c8d3e0f4-3f77-4f2c-9f9e-8d3b2a4e5f05" Username="netops" Domain="" Password="" Hostname="" Protocol="SSH2" PuttySession="Default Settings" Port="22" InheritDomain="false" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="false">
              <Node Name="Core switch" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="d9e4f1a5-4a88-4a3d-8a0f-9e4c3b5f6a06" Username="" Domain="" Password="" Hostname="10.0.0.1" Protocol="Telnet" PuttySession="Default Settings" Port="23" InheritDomain="false" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="true" />
              <Node Name="Edge router" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="e0f5a2b6-5b99-4b4e-9b1a-0f5d4c6a7b07" Username="" Domain="" Password="" Hostname="10.0.0.2" Protocol="RDP" PuttySession="Default Settings" Port="3389" InheritDomain="false" InheritPassword="false" InheritPort="true" InheritProtocol="true" InheritUsername="true" />
              <Node Name="Console" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="f1a6b3c7-6c00-4c5f-8c2b-1a6e5d7b8c08" Username="" Domain="" Password="{MRemotePassword}" Hostname="10.0.0.3" Protocol="VNC" PuttySession="Default Settings" Port="5900" InheritDomain="false" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="false" />
            </Node>
            <Node Name="Web" Type="Container" Expanded="false" Descr="" Icon="mRemoteNG" Panel="General" Id="a2b7c4d8-7d11-4d6a-9d3c-2b7f6e8c9d09" Username="" Domain="" Password="" Hostname="" Protocol="HTTPS" PuttySession="Default Settings" Port="443" InheritDomain="false" InheritPassword="false" InheritPort="false" InheritProtocol="false" InheritUsername="false">
              <Node Name="Intranet" Type="Connection" Descr="" Icon="mRemoteNG" Panel="General" Id="b3c8d5e9-8e22-4e7b-8e4d-3c8a7f9d0e10" Username="" Domain="" Password="" Hostname="intranet.corp.example.com" Protocol="HTTPS" PuttySession="Default Settings" Port="443" InheritDomain="false" InheritPassword="false" InheritPort="true" InheritProtocol="true" InheritUsername="false" />
            </Node>
          </Node>
        </mrng:Connections>
        """;

    private const string Rdp = $"""
        screen mode id:i:2
        use multimon:i:0
        desktopwidth:i:1920
        desktopheight:i:1080
        session bpp:i:32
        full address:s:dc1.corp.example.com
        server port:i:3390
        username:s:CORP\administrator
        password 51:b:{RdpPassword}
        prompt for credentials:i:0
        authentication level:i:2
        gatewayhostname:s:gateway.example.com
        """;

    // Only the first few settings of each session matter to the import: its kind, address, port and user, and for
    // SSH the key. The rest of every line is shaped like what MobaXterm writes without being copied from one file.
    private const string MobaXtermTerminal = "#MobaFont%10%0%0%-1%15%236,236,236%30,30,30%180,180,192%0%-1%0%%xterm%-1%-1%_Std_Colors_0_%80%24%0%1%-1%<none>%%0%0%-1#0# #-1";

    private const string MobaXterm = $"""
        [Bookmarks]
        SubRep=
        ImgNum=42
        web1 (deploy)=#109#0%web1.example.com%22%deploy%%-1%-1%%%22%%0%0%0%%%-1%0%0%0%%1080%%0%0%1{MobaXtermTerminal}
        WSL-Ubuntu=#105#14%1%

        [Bookmarks_1]
        SubRep=Production
        ImgNum=41
        db1=#109#0%10.0.0.7%2222%postgres%%-1%-1%%%22%%0%0%0%_CurrentDrive_:\Users\me\.ssh\id_ed25519%%-1%0%0%0%%1080%%0%0%1{MobaXtermTerminal}
        anyone=#109#0%shared.example.com%22%<default>%%-1%-1%%%22%%0%0%0%_ProfileDir_\.ssh\id_rsa%%-1%0%0%0%%1080%%0%0%1{MobaXtermTerminal}

        [Bookmarks_2]
        SubRep=Production\Windows
        ImgNum=41
        dc1=#91#4%dc1.corp.example.com%3389%CORP\administrator%0%0%0%0%-1%0%0%-1%%%22%%0%0%%-1%%-1%-1%0%-1%0%-1{MobaXtermTerminal}
        switch=#98#1%10.0.0.1%23%%%2%%22%%%0%0%%1080%%{MobaXtermTerminal}
        screen=#128#5%vnc.example.com%5900%-1%0%%%22%%%0%0%%1080%%{MobaXtermTerminal}
        files=#140#7%sftp.example.com%22%deploy%-1%0%0%0%%1080%%0%0{MobaXtermTerminal}

        [Bookmarks_3]
        SubRep=Screens
        ImgNum=41
        kiosk=#128#5%kiosk.example.com%5900%-1%0%%%22%%%0%0%%1080%%{MobaXtermTerminal}

        [Passwords]
        deploy@web1.example.com=_@{MobaXtermPassword}
        postgres@10.0.0.7={MobaXtermPassword}

        [Misc]
        SkinName2=Windows
        """;

    private static HostEntry Host(HostLibrary library, string name) => Assert.Single(library.Hosts, h => h.Name == name);

    private static string? GroupPath(HostLibrary library, Guid? id)
    {
        if (id is null) return null;
        HostGroup group = Assert.Single(library.Groups, g => g.Id == id);
        return group.ParentId is null ? group.Name : GroupPath(library, group.ParentId) + "/" + group.Name;
    }

    private static IEnumerable<string> Names(HostLibrary library) => library.Hosts.Select(h => h.Name).Order(StringComparer.Ordinal);

    private static IEnumerable<string?> GroupPaths(HostLibrary library) => library.Groups.Select(g => GroupPath(library, g.Id)).Order(StringComparer.Ordinal);

    // Everything an import can fill in is written when the library is saved, so the saved text is where a password would show.
    private static void AssertHoldsNone(HostLibrary library, params string[] passwords)
    {
        Assert.Empty(library.Identities);
        Assert.Empty(library.Snippets);

        string saved = LibraryFile.Write(library);
        foreach (string password in passwords) Assert.DoesNotContain(password, saved, StringComparison.OrdinalIgnoreCase);

        // The saved text does hold what was imported, so not finding a password in it means something.
        Assert.NotEmpty(library.Hosts);
        Assert.All(library.Hosts, host => Assert.Contains(host.Address, saved, StringComparison.Ordinal));
    }

    [Fact]
    public void FileZilla_Sites_ComeInWithTheirFoldersAsGroups()
    {
        HostLibrary library = HostImport.FromFileZilla(FileZilla);

        // The S3 site is left out.
        Assert.Equal(["Database", "Edge one", "Mirror", "Public downloads", "Web one"], Names(library));
        Assert.Equal(["Production", "Production/Edge", "Production/Old FTP"], GroupPaths(library));
        Assert.Equal(["Mirror", "Public downloads"], library.Hosts.Where(host => host.Kind == HostKind.Ftp).Select(host => host.Name).Order(StringComparer.Ordinal));
        Assert.All(library.Hosts, host => Assert.True(host.Kind is HostKind.Ssh or HostKind.Ftp));

        // A server that lets anyone in has no user, whatever the other program calls that one.
        HostEntry downloads = Host(library, "Public downloads");
        Assert.Equal(("ftp.example.com", 21, string.Empty, null), (downloads.Address, downloads.Port, downloads.User, GroupPath(library, downloads.GroupId)));
        Assert.Null(downloads.Ftp);

        HostEntry mirror = Host(library, "Mirror");
        Assert.Equal(("ftps.example.com", 990, "mirror", "Production/Old FTP"), (mirror.Address, mirror.Port, mirror.User, GroupPath(library, mirror.GroupId)));
        Assert.Equal(FtpEncryption.FromTheStart, mirror.Ftp!.Encryption);

        HostEntry web = Host(library, "Web one");
        Assert.Equal(("web1.example.com", 22, "deploy", null), (web.Address, web.Port, web.User, GroupPath(library, web.GroupId)));
        Assert.Null(web.KeyPath);
        Assert.True(web.UseAgent);

        // The name is the site's own, not that of the bookmark inside it.
        HostEntry database = Host(library, "Database");
        Assert.Equal(("db.example.com", 2222, "postgres", "Production"), (database.Address, database.Port, database.User, GroupPath(library, database.GroupId)));
        Assert.Equal(@"C:\Users\me\.ssh\db.ppk", database.KeyPath);
        Assert.False(database.UseAgent);

        // No port and no user in the file: the usual port, and the user who is signed in here.
        HostEntry edge = Host(library, "Edge one");
        Assert.Equal(("2001:db8::10", 22, Environment.UserName, "Production/Edge"), (edge.Address, edge.Port, edge.User, GroupPath(library, edge.GroupId)));

        AssertHoldsNone(library, FileZillaPassword);
    }

    [Fact]
    public void FileZilla_FtpSites_KeepHowTheyAreEncryptedAndWhereTheyOpen()
    {
        static string Site(string name, string more) => $"<Server><Host>{name}.example.com</Host>{more}<Name>{name}</Name></Server>";
        HostLibrary library = HostImport.FromFileZilla(
            "<FileZilla3><Servers>"
            + Site("none said", string.Empty)
            + Site("offered", "<Protocol>0</Protocol><Port>2121</Port><RemoteDir>1 0 3 srv 11 the web 2 x</RemoteDir>")
            + Site("start", "<Protocol>3</Protocol><RemoteDir>1 0</RemoteDir>")
            + Site("required", "<Protocol>4</Protocol><RemoteDir>1 0 4 home 8 ayşe web</RemoteDir><EncodingType>Custom</EncodingType><CustomEncoding>windows-1254</CustomEncoding>")
            + Site("plain", "<Protocol>6</Protocol><RemoteDir>5 0 3 dos</RemoteDir><EncodingType>UTF-8</EncodingType>")
            + Site("odd", "<Protocol>0</Protocol><RemoteDir>1 0 400 far</RemoteDir><EncodingType>Custom</EncodingType><CustomEncoding>no such set</CustomEncoding>")
            + "</Servers></FileZilla3>");

        (string, int, FtpEncryption, string?, string?)[] sites = [.. library.Hosts.Select(h => (h.Name, h.Port, h.Ftp?.Encryption ?? FtpEncryption.WhenOffered, h.Directory, h.Charset))];
        Assert.Equal(
            [
                ("none said", 21, FtpEncryption.WhenOffered, null, null),
                ("offered", 2121, FtpEncryption.WhenOffered, "/srv/the web 2 x", null),
                ("start", 990, FtpEncryption.FromTheStart, null, null),
                ("required", 21, FtpEncryption.Required, "/home/ayşe web", "Windows-1254"),
                ("plain", 21, FtpEncryption.None, null, null),
                ("odd", 21, FtpEncryption.WhenOffered, null, null),
            ],
            sites);
        Assert.All(library.Hosts, host => Assert.Equal(HostKind.Ftp, host.Kind));
    }

    [Fact]
    public void FileZilla_OldFile_NamesASiteByItsOwnTextAndOtherwiseByItsAddress()
    {
        HostLibrary library = HostImport.FromFileZilla($"""
            <FileZilla3>
              <Servers>
                <Server>
                  <Host>old.example.com</Host>
                  <Port>22</Port>
                  <Protocol>1</Protocol>
                  <User>root</User>
                  <Pass>{FileZillaOldPassword}</Pass>
                  Old name
                </Server>
                <Server>
                  <Host>unnamed.example.com</Host>
                  <Port>70000</Port>
                  <Protocol>1</Protocol>
                </Server>
                <Server>
                  <Port>22</Port>
                  <Protocol>1</Protocol>
                  <Name>Nowhere</Name>
                </Server>
                <Folder>
                  <Server>
                    <Host>loose.example.com</Host>
                    <Protocol>1</Protocol>
                    <Name>In a folder without a name</Name>
                  </Server>
                </Folder>
              </Servers>
            </FileZilla3>
            """);

        // The site without an address is left out.
        Assert.Equal(["In a folder without a name", "Old name", "unnamed.example.com"], Names(library));
        Assert.Equal("old.example.com", Host(library, "Old name").Address);

        // A port that cannot be one gives way to the usual port.
        Assert.Equal(22, Host(library, "unnamed.example.com").Port);
        Assert.Empty(library.Groups);
        AssertHoldsNone(library, FileZillaOldPassword);
    }

    [Theory]
    [InlineData("<FileZilla3><Settings><Setting name=\"Use Pasv mode\">1</Setting></Settings></FileZilla3>")]
    [InlineData("<Sites><Servers><Server><Host>a.example.com</Host><Protocol>1</Protocol></Server></Servers></Sites>")]
    [InlineData("")]
    public void FileZilla_AFileThatIsNotASiteList_IsTurnedAwayAsAWhole(string xml)
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromFileZilla(xml));

        Assert.Equal(0, error.Line);
        Assert.Contains("FileZilla", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FileZilla_NoSitesAtAll_GivesAnEmptyLibrary()
    {
        HostLibrary library = HostImport.FromFileZilla("\uFEFF<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<FileZilla3 version=\"3.67.0\" platform=\"windows\">\n  <Servers />\n</FileZilla3>\n");

        Assert.Empty(library.Hosts);
        Assert.Empty(library.Groups);
    }

    [Fact]
    public void FileZilla_BrokenXml_SaysWhichLine()
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromFileZilla("""
            <FileZilla3>
              <Servers>
                <Server>
                  <Host>a.example.com</Host>
                </Folder>
              </Servers>
            </FileZilla3>
            """));

        Assert.Equal(5, error.Line);
        Assert.Equal(1, Assert.Throws<ImportFormatException>(() => HostImport.FromFileZilla("web1.example.com,22,deploy")).Line);
    }

    [Theory]
    [InlineData("filezilla")]
    [InlineData("mremoteng")]
    public void Xml_WithADocumentType_IsTurnedAwayBeforeAnythingItNamesIsFetched(string program)
    {
        string body = program == "filezilla"
            ? "<FileZilla3><Servers><Server><Host>&where;</Host><Protocol>1</Protocol></Server></Servers></FileZilla3>"
            : "<Connections><Node Name=\"a\" Type=\"Connection\" Hostname=\"&where;\" Protocol=\"SSH2\" Port=\"22\" /></Connections>";
        string xml = "<?xml version=\"1.0\"?>\n<!DOCTYPE import [<!ENTITY where SYSTEM \"file:///C:/Windows/win.ini\">]>\n" + body;

        // The reader stops at the document type without saying which line it is on, so the file is turned away as a whole.
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => program == "filezilla" ? HostImport.FromFileZilla(xml) : HostImport.FromMRemoteNg(xml));

        Assert.Equal(0, error.Line);
    }

    [Theory]
    [InlineData("filezilla")]
    [InlineData("mremoteng")]
    public void Xml_NestedDeeperThanAnyoneNestsFolders_StopsTheImportInsteadOfTheProgram(string program)
    {
        // Deep enough that loading it would take seconds, and walking it would run out of stack.
        const int Depth = 100_000;
        string xml = program == "filezilla"
            ? "<FileZilla3><Servers>" + string.Concat(Enumerable.Repeat("<Folder>f\n", Depth)) + string.Concat(Enumerable.Repeat("</Folder>", Depth)) + "</Servers></FileZilla3>"
            : "<Connections>" + string.Concat(Enumerable.Repeat("<Node Name=\"f\" Type=\"Container\">\n", Depth)) + string.Concat(Enumerable.Repeat("</Node>", Depth)) + "</Connections>";

        ImportFormatException error = Assert.Throws<ImportFormatException>(() => program == "filezilla" ? HostImport.FromFileZilla(xml) : HostImport.FromMRemoteNg(xml));

        // One folder is opened on each line, so the line is how deep the import looked before it gave up.
        Assert.InRange(error.Line, 120, 135);
    }

    [Fact]
    public void Folders_NestedDeeperThanAnyoneNestsThem_AreKeptToADepthThatEnds()
    {
        string deep = string.Join('/', Enumerable.Repeat("f", 200));
        HostLibrary winScp = HostImport.FromWinScpIni($"[Sessions\\{deep}/web1]\nHostName=web1.example.com\n");

        // The server is still imported, in the deepest folder that was kept.
        Assert.Equal(64, winScp.Groups.Count);
        Assert.Equal(string.Join('/', Enumerable.Repeat("f", 64)), GroupPath(winScp, Assert.Single(winScp.Hosts).GroupId));

        HostLibrary mobaXterm = HostImport.FromMobaXterm($"[Bookmarks]\nSubRep={deep.Replace('/', '\\')}\nweb1=#109#0%web1.example.com%22%deploy%\n");
        Assert.Equal(64, mobaXterm.Groups.Count);
        Assert.Single(mobaXterm.Hosts);

        // XML is allowed its folders up to the same depth, and is turned away only when it nests far beyond that.
        HostLibrary fileZilla = HostImport.FromFileZilla(
            "<FileZilla3><Servers>" + string.Concat(Enumerable.Repeat("<Folder>f", 80))
            + "<Server><Host>web1.example.com</Host><Protocol>1</Protocol></Server>"
            + string.Concat(Enumerable.Repeat("</Folder>", 80)) + "</Servers></FileZilla3>");
        Assert.Equal(64, fileZilla.Groups.Count);
        Assert.Single(fileZilla.Hosts);
    }

    [Fact]
    public void WinScpIni_Sites_ComeInWithTheirFoldersAsGroups()
    {
        HostLibrary library = HostImport.FromWinScpIni(WinScp);

        // Left out: what new sites start from, the S3 and WebDAV sites, and the tabs of a saved workspace.
        Assert.Equal(["Zażółć", "db 1", "edge", "ftp mirror", "web1"], Names(library));
        Assert.Equal(["prod", "prod/eu"], GroupPaths(library));
        Assert.All(library.Hosts, host => Assert.Equal(host.Name == "ftp mirror" ? HostKind.Ftp : HostKind.Ssh, host.Kind));

        HostEntry mirror = Host(library, "ftp mirror");
        Assert.Equal(("ftp.example.com", 21, string.Empty, "prod"), (mirror.Address, mirror.Port, mirror.User, GroupPath(library, mirror.GroupId)));
        Assert.Null(mirror.Ftp);

        HostEntry web = Host(library, "web1");
        Assert.Equal(("web1.example.com", 22, "deploy", null), (web.Address, web.Port, web.User, GroupPath(library, web.GroupId)));
        Assert.Null(web.KeyPath);
        Assert.True(web.UseAgent);

        // The name and the key's path are both written with escapes.
        HostEntry database = Host(library, "db 1");
        Assert.Equal(("10.0.0.7", 2222, "postgres", "prod"), (database.Address, database.Port, database.User, GroupPath(library, database.GroupId)));
        Assert.Equal(@"C:\Users\me\.ssh\db key.ppk", database.KeyPath);
        Assert.False(database.UseAgent);

        // A host name saved as "user@host" is taken apart the way WinSCP takes it apart.
        HostEntry edge = Host(library, "edge");
        Assert.Equal(("edge.example.com", 22, "admin", "prod/eu"), (edge.Address, edge.Port, edge.User, GroupPath(library, edge.GroupId)));

        // Letters outside ASCII are UTF-8 behind a byte order mark, in names and in values alike.
        Assert.Equal(("pl.example.com", "józef"), (Host(library, "Zażółć").Address, Host(library, "Zażółć").User));

        AssertHoldsNone(library, WinScpPassword);
    }

    // WinSCP starts with no encryption, so a site that says so may only never have been asked about it.
    [Theory]
    [InlineData("", 21, FtpEncryption.WhenOffered)]
    [InlineData("Ftps=0", 21, FtpEncryption.WhenOffered)]
    [InlineData("Ftps=1", 990, FtpEncryption.FromTheStart)]
    [InlineData("Ftps=1\nPortNumber=2990", 2990, FtpEncryption.FromTheStart)]
    [InlineData("Ftps=2", 21, FtpEncryption.Required)]
    [InlineData("Ftps=3\nPortNumber=2121", 2121, FtpEncryption.Required)]
    public void WinScpIni_FtpSites_KeepHowTheyAreEncryptedAndWhereTheyOpen(string more, int port, FtpEncryption encryption)
    {
        HostLibrary library = HostImport.FromWinScpIni($"[Sessions\\files]\nHostName=ftp.example.com\nUserName=deploy\nFSProtocol=5\nRemoteDirectory=/srv/the%20web\nPassword={WinScpPassword}\n{more}\n");

        HostEntry site = Host(library, "files");
        Assert.Equal((HostKind.Ftp, "ftp.example.com", port, "deploy", "/srv/the web"), (site.Kind, site.Address, site.Port, site.User, site.Directory));
        Assert.Equal(encryption, site.Ftp?.Encryption ?? FtpEncryption.WhenOffered);
        AssertHoldsNone(library, WinScpPassword);
    }

    [Theory]
    [InlineData("a%20b", "a b")]
    [InlineData("a+b", "a+b")]
    [InlineData("100%25", "100%")]
    [InlineData("50%", "50%")]
    [InlineData("%zz%4", "%zz%4")]
    [InlineData("C:%5CUsers%5Cme", @"C:\Users\me")]
    [InlineData("%EF%BB%BFZa%C5%BC", "Zaż")]
    [InlineData("caf%C3%A9", "café")]
    [InlineData("caf%E9", "café")]
    [InlineData("plain", "plain")]
    public void WinScpEscapes_AreUndone(string written, string meant) =>
        Assert.Equal(meant, HostImport.UnescapeWinScp(written));

    [Fact]
    public void WinScpIni_KeyPathWithAVariable_IsFilledIn()
    {
        Environment.SetEnvironmentVariable("ELIO_IMPORT_TEST_KEYS", @"D:\keys");

        HostLibrary library = HostImport.FromWinScpIni("""
            [Sessions\web1]
            HostName=web1.example.com
            PublicKeyFile=%25ELIO_IMPORT_TEST_KEYS%25%5Cweb1.ppk
            """);

        Assert.Equal(@"D:\keys\web1.ppk", Host(library, "web1").KeyPath);
    }

    [Theory]
    [InlineData("[Configuration]\nDefaultCollectUsage=0\n[Configuration\\Interface]\nTheme=1\n")]
    [InlineData("web1.example.com,22,deploy\n")]
    [InlineData("")]
    public void WinScpIni_WithoutASectionForAnySite_IsTurnedAwayAsAWhole(string text)
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromWinScpIni(text));

        Assert.Equal(0, error.Line);
        Assert.Contains("WinSCP", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WinScpIni_WithNothingToImport_GivesAnEmptyLibrary()
    {
        HostLibrary library = HostImport.FromWinScpIni("""
            [Sessions\Default%20Settings]
            HostName=template.example.com
            [Sessions\bucket]
            HostName=s3.example.com
            FSProtocol=7
            [Sessions\empty]
            UserName=nobody
            [Sessions\web1\Settings]
            HostName=settings.example.com
            """);

        Assert.Empty(library.Hosts);
        Assert.Empty(library.Groups);
    }

    [Fact]
    public void WinScpRegistry_HoldsTheSameNamesAndValuesAsTheFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        // A key of the test's own, laid out like WinSCP's Sessions key. WinSCP's real key is never written to.
        string path = @"Software\Elio.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey sessions = Registry.CurrentUser.CreateSubKey(path);
            using (RegistryKey defaults = sessions.CreateSubKey("Default%20Settings")) defaults.SetValue("HostName", "template.example.com");
            using (RegistryKey web = sessions.CreateSubKey("web1"))
            {
                web.SetValue("HostName", "web1.example.com");
                web.SetValue("PortNumber", 2200, RegistryValueKind.DWord);
                web.SetValue("UserName", "deploy");
                web.SetValue("FSProtocol", 2, RegistryValueKind.DWord);
                web.SetValue("Password", WinScpPassword);
            }

            using (RegistryKey database = sessions.CreateSubKey("prod/db%201"))
            {
                database.SetValue("HostName", "10.0.0.7");
                database.SetValue("UserName", "postgres");
                database.SetValue("PublicKeyFile", "C:%5CUsers%5Cme%5C.ssh%5Cdb%20key.ppk");
            }

            using (RegistryKey ftp = sessions.CreateSubKey("prod/ftp"))
            {
                ftp.SetValue("HostName", "ftp.example.com");
                ftp.SetValue("FSProtocol", 5, RegistryValueKind.DWord);
                ftp.SetValue("Ftps", 3, RegistryValueKind.DWord);
                ftp.SetValue("Password", WinScpPassword);
            }

            HostLibrary library = HostImport.ReadWinScpSessions(sessions);

            Assert.Equal(["db 1", "ftp", "web1"], Names(library));
            Assert.Equal(["prod"], GroupPaths(library));
            Assert.Equal((HostKind.Ftp, FtpEncryption.Required), (Host(library, "ftp").Kind, Host(library, "ftp").Ftp!.Encryption));

            HostEntry web1 = Host(library, "web1");
            Assert.Equal(("web1.example.com", 2200, "deploy", null), (web1.Address, web1.Port, web1.User, GroupPath(library, web1.GroupId)));

            HostEntry db = Host(library, "db 1");
            Assert.Equal(("10.0.0.7", 22, "postgres", "prod"), (db.Address, db.Port, db.User, GroupPath(library, db.GroupId)));
            Assert.Equal(@"C:\Users\me\.ssh\db key.ppk", db.KeyPath);

            AssertHoldsNone(library, WinScpPassword);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }

        // Whatever this computer holds, with WinSCP installed or not, reading it must not fail.
        Assert.NotNull(HostImport.FromWinScpRegistry());
    }

    [Fact]
    public void MRemoteNg_Connections_ComeInWithWhatTheyTakeFromTheirFolders()
    {
        HostLibrary library = HostImport.FromMRemoteNg(MRemote);

        // The web connections are left out, and so is the folder that held nothing else.
        Assert.Equal(["Console", "Core switch", "Edge router", "File server", "Jump box", "Print server"], Names(library));
        Assert.Equal(["Office", "Office/Network"], GroupPaths(library));

        // At the top there is no folder to take anything from, so the connection's own settings hold.
        HostEntry jump = Host(library, "Jump box");
        Assert.Equal((HostKind.Ssh, "203.0.113.9", 2222, "ops", null), (jump.Kind, jump.Address, jump.Port, jump.User, GroupPath(library, jump.GroupId)));
        Assert.True(jump.UseAgent);

        // Everything but the address comes from the folder, whatever the connection still holds itself.
        HostEntry files = Host(library, "File server");
        Assert.Equal((HostKind.Rdp, "files.corp.example.com", 3389, @"CORP\svc-admin", "Office"), (files.Kind, files.Address, files.Port, files.User, GroupPath(library, files.GroupId)));
        Assert.False(files.AutoReconnect);

        // A VNC server knows a password and no user.
        HostEntry console = Host(library, "Console");
        Assert.Equal((HostKind.Vnc, "10.0.0.3", 5900, string.Empty, "Office/Network"), (console.Kind, console.Address, console.Port, console.User, GroupPath(library, console.GroupId)));
        Assert.False(console.AutoReconnect);

        // Its own user and port, with the folder's domain.
        HostEntry print = Host(library, "Print server");
        Assert.Equal((HostKind.Rdp, "print.corp.example.com", 3390, @"CORP\printadmin"), (print.Kind, print.Address, print.Port, print.User));

        HostEntry core = Host(library, "Core switch");
        Assert.Equal((HostKind.Telnet, "10.0.0.1", 23, string.Empty, "Office/Network"), (core.Kind, core.Address, core.Port, core.User, GroupPath(library, core.GroupId)));

        HostEntry router = Host(library, "Edge router");
        Assert.Equal((HostKind.Ssh, "10.0.0.2", 22, "netops", "Office/Network"), (router.Kind, router.Address, router.Port, router.User, GroupPath(library, router.GroupId)));

        AssertHoldsNone(library, MRemotePassword, MRemoteProtected);
    }

    [Fact]
    public void MRemoteNg_OlderSpelling_IsReadTheSame()
    {
        // No namespace on the root, "True" with a capital, and a kind and protocol in lower case.
        HostLibrary library = HostImport.FromMRemoteNg("""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections Name="Connections" Export="False" Protected="x" ConfVersion="2.5">
              <Node Name="Lab" Type="container" Username="lab" Domain="" Protocol="SSH1" Port="2022" InheritUsername="False" InheritPort="False" InheritProtocol="False">
                <Node Name="Inner" Type="Container" Username="" Protocol="RDP" Port="3389" InheritUsername="True" InheritPort="True" InheritProtocol="True">
                  <Node Name="" Type="connection" Hostname="lab1.example.com" Username="" Protocol="rdp" Port="1" InheritUsername="True" InheritPort="True" InheritProtocol="True" />
                </Node>
                <Node Name="Own way" Hostname="lab2.example.com" Username="root" Protocol="ssh2" Port="0" />
                <Node Name="No address" Type="Connection" Hostname="" Protocol="SSH2" Port="22" />
              </Node>
            </Connections>
            """);

        // The inner folder takes everything from the outer one, and hands it on. A connection without a name is called by its address.
        HostEntry inner = Host(library, "lab1.example.com");
        Assert.Equal((HostKind.Ssh, 2022, "lab", "Lab/Inner"), (inner.Kind, inner.Port, inner.User, GroupPath(library, inner.GroupId)));

        // A node that does not say what it is counts as a connection, and a port of zero gives way to the usual one.
        HostEntry own = Host(library, "Own way");
        Assert.Equal((HostKind.Ssh, 22, "root", "Lab"), (own.Kind, own.Port, own.User, GroupPath(library, own.GroupId)));

        Assert.Equal(2, library.Hosts.Count);
    }

    [Theory]
    [InlineData("administrator", "CORP", @"CORP\administrator")]
    [InlineData(@"OTHER\administrator", "CORP", @"OTHER\administrator")]
    [InlineData("administrator@corp.example.com", "CORP", "administrator@corp.example.com")]
    [InlineData("administrator", "", "administrator")]
    public void MRemoteNg_RemoteDesktop_PutsTheDomainInFrontOfTheUser(string user, string domain, string expected)
    {
        HostLibrary library = HostImport.FromMRemoteNg($"""
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" FullFileEncryption="false" ConfVersion="2.6">
              <Node Name="dc1" Type="Connection" Username="{user}" Domain="{domain}" Hostname="dc1.corp.example.com" Protocol="RDP" Port="3389" />
            </mrng:Connections>
            """);

        Assert.Equal(expected, Host(library, "dc1").User);
    }

    [Fact]
    public void MRemoteNg_RemoteDesktopWithoutAUser_GetsTheOneSignedInHere()
    {
        HostLibrary library = HostImport.FromMRemoteNg("""
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" FullFileEncryption="false" ConfVersion="2.6">
              <Node Name="plain" Type="Connection" Username="" Domain="" Hostname="a.example.com" Protocol="RDP" Port="3389" />
              <Node Name="in a domain" Type="Connection" Username="" Domain="CORP" Hostname="b.example.com" Protocol="RDP" Port="3389" />
            </mrng:Connections>
            """);

        Assert.Equal(Environment.UserName, Host(library, "plain").User);
        Assert.Equal(@"CORP\" + Environment.UserName, Host(library, "in a domain").User);
    }

    [Fact]
    public void MRemoteNg_FileEncryptedAsAWhole_SaysSoInsteadOfImportingNothing()
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromMRemoteNg("""
            <?xml version="1.0" encoding="utf-8"?>
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" EncryptionEngine="AES" BlockCipherMode="GCM" KdfIterations="1000" FullFileEncryption="true" Protected="kq2Zy0sHn3mB8vXcT1uJ4wRfLp6dGa9eYhN5oS7iUtQxVbMzCk" ConfVersion="2.6">Yk1XcGQ4bG9hZFRoaXNJc05vdFJlYWxseUVuY3J5cHRlZEJ1dEl0TG9va3NMaWtlSXQwMTIzNDU2Nzg5QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo=</mrng:Connections>
            """));

        Assert.Equal(0, error.Line);
        Assert.Contains("mRemoteNG", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<FileZilla3><Servers /></FileZilla3>")]
    [InlineData("<mrng:Servers xmlns:mrng=\"http://mremoteng.org\" />")]
    [InlineData("")]
    public void MRemoteNg_AFileThatIsNotAConnectionFile_IsTurnedAwayAsAWhole(string xml)
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromMRemoteNg(xml));

        Assert.Equal(0, error.Line);
        Assert.Contains("mRemoteNG", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MRemoteNg_NoConnectionsAtAll_GivesAnEmptyLibrary()
    {
        HostLibrary library = HostImport.FromMRemoteNg("""
            <?xml version="1.0" encoding="utf-8"?>
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" FullFileEncryption="false" ConfVersion="2.6" />
            """);

        Assert.Empty(library.Hosts);
        Assert.Empty(library.Groups);
    }

    [Fact]
    public void RdpFile_GivesOneDesktopNamedAfterTheFile()
    {
        HostLibrary library = HostImport.FromRdpFile(Rdp, "Domain controller.rdp");

        HostEntry desktop = Assert.Single(library.Hosts);
        Assert.Equal(("Domain controller", HostKind.Rdp, "dc1.corp.example.com", 3390, @"CORP\administrator"), (desktop.Name, desktop.Kind, desktop.Address, desktop.Port, desktop.User));
        Assert.Null(desktop.GroupId);
        Assert.Null(desktop.KeyPath);
        Assert.False(desktop.UseAgent);
        Assert.False(desktop.AutoReconnect);
        Assert.Empty(library.Groups);

        AssertHoldsNone(library, RdpPassword);
    }

    [Theory]
    [InlineData("host.example.com", null, "host.example.com", 3389)]
    [InlineData("host.example.com", "3390", "host.example.com", 3390)]
    [InlineData("host.example.com:3391", "3390", "host.example.com", 3391)]
    [InlineData("192.0.2.7:13389", null, "192.0.2.7", 13389)]
    [InlineData("[2001:db8::1]:3390", null, "2001:db8::1", 3390)]
    [InlineData("[2001:db8::1]:3390", "3400", "2001:db8::1", 3390)]
    [InlineData("[2001:db8::1]", "3400", "2001:db8::1", 3400)]
    [InlineData("[2001:db8::1]", null, "2001:db8::1", 3389)]
    [InlineData("2001:db8::1", null, "2001:db8::1", 3389)]
    [InlineData("host.example.com:port", null, "host.example.com", 3389)]
    [InlineData("host.example.com:99999", "70000", "host.example.com", 3389)]
    public void RdpFile_AddressAndPort_AreTakenApart(string fullAddress, string? serverPort, string address, int port)
    {
        string text = $"full address:s:{fullAddress}\r\n" + (serverPort is null ? string.Empty : $"server port:i:{serverPort}\r\n");

        HostEntry desktop = Assert.Single(HostImport.FromRdpFile(text, "office.rdp").Hosts);

        Assert.Equal((address, port), (desktop.Address, desktop.Port));
    }

    [Fact]
    public void RdpFile_UserAndDomain_BecomeOneUserName()
    {
        // The mark some programs leave at the start of a file, names in capitals, and Windows line ends are all taken as they come.
        HostEntry separate = Assert.Single(HostImport.FromRdpFile("\uFEFFFull Address:s:a.example.com\r\nUserName:s:administrator\r\nDomain:s:CORP\r\n", "a.rdp").Hosts);
        Assert.Equal((@"CORP\administrator", "a"), (separate.User, separate.Name));

        HostEntry together = Assert.Single(HostImport.FromRdpFile("full address:s:b.example.com\nusername:s:administrator@corp.example.com\ndomain:s:CORP\n", "b.example.com.rdp").Hosts);
        Assert.Equal(("administrator@corp.example.com", "b.example.com"), (together.User, together.Name));

        // No user in the file: the one signed in here. No name to go by: the address.
        HostEntry bare = Assert.Single(HostImport.FromRdpFile("full address:s:c.example.com\n", string.Empty).Hosts);
        Assert.Equal((Environment.UserName, "c.example.com"), (bare.User, bare.Name));
    }

    [Theory]
    [InlineData("audiomode:i:0\nredirectclipboard:i:1\ndesktopwidth:i:1920\ndesktopheight:i:1080\n", null, null)]
    [InlineData("audiomode:i:1\n", DesktopSound.There, false)]
    [InlineData("audiomode:i:2\nredirectclipboard:i:0\n", DesktopSound.Nowhere, true)]
    [InlineData("AudioMode:i:7\nredirectclipboard:i:0\n", DesktopSound.Here, true)]
    public void RdpFile_SaysWhereTheSoundIsHeard_AndWhetherTheClipboardIsShared(string lines, DesktopSound? sound, bool? ownClipboard)
    {
        HostEntry desktop = Assert.Single(HostImport.FromRdpFile("full address:s:a.example.com\n" + lines, "a.rdp").Hosts);

        Assert.Equal((sound, ownClipboard), (desktop.Desktop?.Sound, desktop.Desktop?.OwnClipboard));
        Assert.Null(desktop.Desktop?.Width);
    }

    [Theory]
    [InlineData("screen mode id:i:2\nusername:s:administrator\n")]
    [InlineData("full address:s:\nusername:s:administrator\n")]
    [InlineData("alternate full address:s:a.example.com\n")]
    [InlineData("")]
    public void RdpFile_WithoutAnAddress_IsTurnedAway(string text)
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromRdpFile(text, "nowhere.rdp"));

        Assert.Equal(0, error.Line);
    }

    [Fact]
    public void MobaXterm_Sessions_ComeInWithTheirFoldersAsGroups()
    {
        HostLibrary library = HostImport.FromMobaXterm(MobaXterm);

        // Left out: the WSL and SFTP sessions, and every other section of the file.
        Assert.Equal(["anyone", "db1", "dc1", "kiosk", "screen", "switch", "web1 (deploy)"], Names(library));
        Assert.Equal(["Production", "Production/Windows", "Screens"], GroupPaths(library));

        // The "-1" where other kinds have the user is not one.
        HostEntry screen = Host(library, "screen");
        Assert.Equal((HostKind.Vnc, "vnc.example.com", 5900, string.Empty, "Production/Windows"), (screen.Kind, screen.Address, screen.Port, screen.User, GroupPath(library, screen.GroupId)));
        Assert.False(screen.AutoReconnect);
        Assert.Equal("Screens", GroupPath(library, Host(library, "kiosk").GroupId));

        HostEntry web = Host(library, "web1 (deploy)");
        Assert.Equal((HostKind.Ssh, "web1.example.com", 22, "deploy", null), (web.Kind, web.Address, web.Port, web.User, GroupPath(library, web.GroupId)));
        Assert.Null(web.KeyPath);
        Assert.True(web.UseAgent);

        HostEntry database = Host(library, "db1");
        Assert.Equal((HostKind.Ssh, "10.0.0.7", 2222, "postgres", "Production"), (database.Kind, database.Address, database.Port, database.User, GroupPath(library, database.GroupId)));
        Assert.Equal(@"C:\Users\me\.ssh\id_ed25519", database.KeyPath);
        Assert.False(database.UseAgent);

        // "<default>" is no user in particular, and _ProfileDir_ is the folder of whoever is signed in.
        HostEntry anyone = Host(library, "anyone");
        Assert.Equal(Environment.UserName, anyone.User);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\.ssh\id_rsa", anyone.KeyPath);

        HostEntry desktop = Host(library, "dc1");
        Assert.Equal((HostKind.Rdp, "dc1.corp.example.com", 3389, @"CORP\administrator", "Production/Windows"), (desktop.Kind, desktop.Address, desktop.Port, desktop.User, GroupPath(library, desktop.GroupId)));
        Assert.False(desktop.AutoReconnect);

        HostEntry telnet = Host(library, "switch");
        Assert.Equal((HostKind.Telnet, "10.0.0.1", 23, string.Empty, "Production/Windows"), (telnet.Kind, telnet.Address, telnet.Port, telnet.User, GroupPath(library, telnet.GroupId)));

        AssertHoldsNone(library, MobaXtermPassword);
    }

    [Fact]
    public void MobaXterm_CharactersItWritesAnotherWay_AreRestored()
    {
        HostLibrary library = HostImport.FromMobaXterm($"""
            [Bookmarks]
            ImgNum=42
            rack__DIEZE__1=#109#0%rack1.example.com%%ops__PIPE__admin%%-1%-1%%%22%%0%0%0%7%%-1%0%0%0%%1080%%0%0%1{MobaXtermTerminal}
            ; note=#109#0%commented.example.com%22%root%
            broken=nothing to read here
            short=#109#
            unknown=#109#x%what.example.com%22%root%
            nowhere=#109#0%%22%root%
            SubRep=R__PERCENT__D\Lab; one
            """);

        // The folder's name is found although it is written after the sessions, and the lines that are not sessions are passed over.
        HostEntry rack = Assert.Single(library.Hosts);
        Assert.Equal(("rack#1", "rack1.example.com", 22, "ops|admin", "R%D/Lab; one"), (rack.Name, rack.Address, rack.Port, rack.User, GroupPath(library, rack.GroupId)));

        // What stands where the key would be is not a path, so it is not taken for one.
        Assert.Null(rack.KeyPath);
        Assert.True(rack.UseAgent);
    }

    [Theory]
    [InlineData("[Misc]\nSkinName2=Windows\n[Passwords]\nroot@a.example.com=secret\n")]
    [InlineData("web1=#109#0%web1.example.com%22%deploy%\n")]
    [InlineData("")]
    public void MobaXterm_WithoutASectionOfBookmarks_IsTurnedAwayAsAWhole(string text)
    {
        ImportFormatException error = Assert.Throws<ImportFormatException>(() => HostImport.FromMobaXterm(text));

        Assert.Equal(0, error.Line);
        Assert.Contains("MobaXterm", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MobaXterm_WithNothingToImport_GivesAnEmptyLibrary()
    {
        HostLibrary library = HostImport.FromMobaXterm("[Bookmarks]\r\nSubRep=\r\nImgNum=42\r\nWSL-Ubuntu=#105#14%1%\r\n");

        Assert.Empty(library.Hosts);
        Assert.Empty(library.Groups);
    }
}
