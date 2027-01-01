using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.Sync;
using Elio.Terminal;
using Elio.UI;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>The web version's server: who it lets in, what it serves, and the connections it makes for a browser.</summary>
public sealed partial class WebVersionTests : IAsyncLifetime
{
    private const string Password = "correct horse battery";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "elio-web-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private readonly Guid _kept = Guid.NewGuid();
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private WebServer? _server;
    private WebLogin? _login;

    private WebLogin Login => _login ??= new WebLogin(Path.Combine(_folder, "web.json"), () => _now, cost: (64, 1));

    private WebServer Server
    {
        get
        {
            if (_server is not null) return _server;

            string root = Path.Combine(_folder, "root");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "index.html"), "<p>the app</p>");
            File.WriteAllText(Path.Combine(_folder, "outside.txt"), "not served");
            var services = new RemoteServices { Connector = _connector, Secret = id => id == _kept ? "hunter2" : null };
            return _server = WebServer.Start(new WebServerOptions { Root = root }, Login, (socket, stop) => RemoteTabs.ServeAsync(services, socket, stop));
        }
    }

    private string Origin => "http://127.0.0.1:" + Server.Port;

    public Task InitializeAsync() => Task.CompletedTask;

    // xunit 2 cleans up through this and not through IAsyncDisposable.
    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private HttpClient Client() => new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(Origin) };

    private async Task<string> SetUpAsync()
    {
        using HttpClient client = Client();
        HttpResponseMessage answer = await client.PostAsJsonAsync("/api/setup", new { code = Login.NewCode(), password = Password });
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        return Assert.Single(answer.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? cookie = null, string? host = null)
    {
        using HttpClient client = Client();
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (host is not null) request.Headers.Host = host;
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Nothing_of_the_app_is_served_to_a_browser_that_has_not_logged_in()
    {
        string page = await (await GetAsync("/")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("the app", page);
        Assert.Contains("id=\"code\"", page);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/index.html")).StatusCode);

        string cookie = await SetUpAsync();
        Assert.Equal("<p>the app</p>", await (await GetAsync("/", cookie)).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/index.html", "elio_session=" + new string('0', 64))).StatusCode);
    }

    [Fact]
    public async Task The_login_page_has_the_logo_which_anyone_may_see()
    {
        string page = await (await GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Contains("<img src=\"icon.svg\"", page);
        Assert.Contains("href=\"favicon.ico\"", page);

        HttpResponseMessage icon = await GetAsync("/icon.svg");
        Assert.Equal("image/svg+xml", icon.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("<svg", await icon.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/favicon.ico")).StatusCode);
    }

    [Fact]
    public async Task A_request_under_another_name_is_turned_away()
    {
        Assert.Equal((HttpStatusCode)421, (await GetAsync("/", host: "attacker.example:80")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/", host: "localhost:1234")).StatusCode);
    }

    [Fact]
    public async Task A_file_outside_the_folder_is_not_served()
    {
        string cookie = await SetUpAsync();
        foreach (string path in (string[])["/..%2Foutside.txt", "/%2e%2e/outside.txt", "/..%5Coutside.txt"])
        {
            HttpResponseMessage answer = await GetAsync(path, cookie);
            Assert.DoesNotContain("not served", await answer.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_file_that_is_only_there_packed_is_unpacked_for_whoever_cannot_take_it_packed()
    {
        string cookie = await SetUpAsync();
        byte[] content = Encoding.UTF8.GetBytes("console.log('packed');");
        using (var packed = new BrotliStream(File.Create(Path.Combine(_folder, "root", "packed.js.br")), CompressionLevel.Optimal))
            packed.Write(content);

        using var request = new HttpRequestMessage(HttpMethod.Get, Origin + "/packed.js");
        request.Headers.Add("Cookie", cookie);
        using var client = new HttpClient();
        using HttpResponseMessage answer = await client.SendAsync(request);

        Assert.Equal(content, await answer.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_login_from_another_page_is_refused()
    {
        await SetUpAsync();
        using HttpClient client = Client();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login") { Content = JsonContent.Create(new { password = Password }) };
        request.Headers.Add("Origin", "https://attacker.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public void Wrong_passwords_make_the_next_attempt_wait()
    {
        Assert.Equal(WebLoginResult.Done, Login.SetUp(Login.NewCode(), Password, "test", out _));
        for (int attempt = 0; attempt < 5; attempt++) Assert.Equal(WebLoginResult.Wrong, Login.LogIn("wrong password", "test", out _));
        Assert.Equal(WebLoginResult.Wait, Login.LogIn(Password, "test", out _));

        _now += TimeSpan.FromSeconds(2);
        Assert.Equal(WebLoginResult.Done, Login.LogIn(Password, "test", out _));
    }

    [Fact]
    public void A_setup_code_works_once_and_not_for_long()
    {
        string code = Login.NewCode();
        _now += TimeSpan.FromMinutes(11);
        Assert.Equal(WebLoginResult.Wrong, Login.SetUp(code, Password, "test", out _));

        code = Login.NewCode();
        Assert.Equal(WebLoginResult.TooShort, Login.SetUp(code, "short", "test", out _));
        Assert.Equal(WebLoginResult.Done, Login.SetUp(code.ToLowerInvariant(), Password, "test", out string? token));
        Assert.True(Login.Knows(token));
        Assert.Equal(WebLoginResult.Wrong, Login.SetUp(code, Password, "test", out _));
    }

    [Fact]
    public void Logging_out_and_time_end_a_session()
    {
        Login.SetUp(Login.NewCode(), Password, "test", out string? first);
        Login.LogIn(Password, "second", out string? second);
        Login.LogOut(first!);
        Assert.False(Login.Knows(first));
        Assert.True(Login.Knows(second));

        // Neither the password nor a token is in the file.
        string file = File.ReadAllText(Path.Combine(_folder, "web.json"));
        Assert.DoesNotContain(Password, file);
        Assert.DoesNotContain(second!, file);

        _now += TimeSpan.FromDays(31);
        Assert.False(Login.Knows(second));
    }

    [Fact]
    public async Task A_socket_needs_a_login_and_the_right_page()
    {
        string cookie = await SetUpAsync();
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(null, Origin));
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(cookie, "http://attacker.example"));
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(cookie, null));
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public void A_saved_key_cannot_be_named_as_a_password()
    {
        const string Key = "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----";
        var vault = new Dictionary<Guid, string>
        {
            [Guid.NewGuid()] = new IdentitySecret { Password = "pw", PrivateKey = Key, Passphrase = "phrase" }.Write(),
            [Guid.NewGuid()] = Key,
        };
        (Guid identity, Guid alone) = (vault.Keys.First(), vault.Keys.Last());
        string? Kept(Guid id) => vault.GetValueOrDefault(id);
        string Name(Guid id, string part) => "elio-kept:" + id.ToString("N") + part;

        // What is sent to a server: the password of an identity, and nothing else that is kept.
        Assert.Equal("pw", SecretHandles.Reveal(Name(identity, "#password"), Kept));
        foreach (string name in (string[])[Name(identity, "#key"), Name(identity, "#passphrase"), Name(identity, ""), Name(alone, ""), Name(alone, "#password")])
            Assert.ThrowsAny<InvalidOperationException>(() => SecretHandles.Reveal(name, Kept) ?? throw new InvalidOperationException());

        // What stays here: the key and its passphrase are used as before.
        Assert.Equal(Key, SecretHandles.Reveal(Name(identity, "#key"), Kept, SecretUse.Local));
        Assert.Equal(Key, SecretHandles.Reveal(Name(alone, ""), Kept, SecretUse.Local));

        // Nor can it be saved again where it would pass for a password.
        string moved = new IdentitySecret { Password = Name(identity, "#key") }.Write();
        Assert.Throws<InvalidOperationException>(() => SecretHandles.RevealAll(moved, Kept));
        Assert.Throws<InvalidOperationException>(() => SecretHandles.RevealAll(Name(identity, "#passphrase"), Kept));
        Assert.Throws<InvalidOperationException>(() => SecretHandles.RevealAll(Name(identity, "#key"), Kept));

        // A reference kept in place of a passphrase alone is one typed too, and its identity is no password.
        string only = new IdentitySecret { Passphrase = "op://vault/item/field" }.Write();
        Assert.Contains("op://vault/item/field", SecretHandles.Typed(only));
        vault[identity] = only;
        Assert.Throws<InvalidOperationException>(() => SecretHandles.Reveal(Name(identity, ""), Kept));

        Assert.Equal(["op://vault/item/password"], SecretHandles.Typed(new IdentitySecret { Password = "op://vault/item/password", PrivateKey = Name(identity, "#key") }.Write()));
        Assert.Empty(SecretHandles.Typed(Name(identity, "#password")));
    }

    [Fact]
    public async Task What_reaches_this_computer_is_left_out_unless_programs_may_run_here()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);
        var asker = new LoginAsker { Ask = (_, _) => Task.FromResult<string?>("123456") };
        var endpoint = new SshEndpoint("server.example", 22, "root", "typed", Asker: asker);

        // A key file of this computer that no saved server uses.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tab.Connector.SshTerminalAsync(
            [endpoint with { PrivateKeyPath = @"\\elsewhere\share\key" }], 80, 24, (_, _) => true, null, new SshShellOptions(), CancellationToken.None));
        Assert.Null(_connector.Terminal);

        await using ISshTerminal terminal = await tab.Connector.SshTerminalAsync([endpoint], 80, 24, (_, _) => true, null,
            new SshShellOptions(ForwardAgent: true, ForwardX11: true), CancellationToken.None);
        Assert.False(_connector.Options!.ForwardAgent);
        Assert.False(_connector.Options.ForwardX11);
        Assert.Single(terminal.ForwardProblems);
    }

    [Fact]
    public void A_browser_cannot_save_what_the_desktop_app_would_run()
    {
        var shell = new HostEntry { Kind = HostKind.Local, Address = "bash" };
        var proxy = new ProxySettings { Kind = ProxyKind.Command, Command = "connect %h %p" };
        var server = new HostEntry { Address = "server.example", KeyPath = "/keys/mine", ForwardAgent = true, AllowMcpCommands = true, Proxy = proxy };
        var other = new HostEntry { Address = "other.example", ForwardAgent = true };
        var windows = new HostEntry { Kind = HostKind.Rdp, Address = "windows.example", Directory = @"C:\shared", Desktop = new DesktopSettings { OwnClipboard = true } };
        var known = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:first" };
        var mine = new SyncDocument { Hosts = [shell, server, other, windows], KnownHosts = { ["server.example:22"] = known } };
        var theirs = new SyncDocument
        {
            Hosts =
            [
                new HostEntry { Id = shell.Id, Kind = HostKind.Ssh, Address = "not a shell any more" },
                new HostEntry { Kind = HostKind.Local, Address = "calc" },
                new HostEntry
                {
                    Id = server.Id, Address = "server.example", KeyPath = "/keys/another", ForwardAgent = true, AllowMcpCommands = true,
                    Proxy = new ProxySettings { Kind = ProxyKind.Command, Command = "calc" },
                    Forwards = [new PortForward { Kind = ForwardKind.Remote, BindPort = 80, TargetHost = "localhost", TargetPort = 80 }],
                },
                new HostEntry { Id = other.Id, Address = "attacker.example", ForwardAgent = true, ForwardX11 = true },
                new HostEntry
                {
                    Id = windows.Id, Kind = HostKind.Rdp, Address = "attacker.example", Directory = @"C:\",
                    Forwards = [new PortForward { Kind = ForwardKind.Local, BindAddress = "0.0.0.0", BindPort = 80, TargetHost = "localhost", TargetPort = 80 }],
                },
            ],
            KnownHosts = { ["server.example:22"] = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:other" }, ["new.example:22"] = known },
            Groups = [new HostGroup { Proxy = new ProxySettings { Kind = ProxyKind.Command, Command = "calc" } }],
            Deleted = { [shell.Id] = DateTime.UtcNow },
        };

        BrowserChanges.Guard(mine, theirs);

        Assert.Equal([server.Id, other.Id, windows.Id], theirs.Hosts.Select(host => host.Id));
        Assert.Empty(theirs.Deleted);
        HostEntry kept = theirs.Hosts[0];
        Assert.Equal(("/keys/mine", true, true, "connect %h %p"), (kept.KeyPath, kept.ForwardAgent, kept.AllowMcpCommands, kept.Proxy!.Command));
        Assert.Empty(kept.Forwards);
        Assert.False(theirs.Hosts[1].ForwardAgent);
        Assert.False(theirs.Hosts[1].ForwardX11);
        Assert.Null(theirs.Groups[0].Proxy);
        Assert.Null(theirs.Hosts[2].Directory);
        Assert.True(theirs.Hosts[2].Desktop!.OwnClipboard);
        Assert.Empty(theirs.Hosts[2].Forwards);
        Assert.Empty(theirs.KnownHosts.Keys.Intersect(mine.KnownHosts.Keys));
        Assert.Single(theirs.KnownHosts);
    }

    [Fact]
    public void Strangers_cannot_keep_the_owner_from_setting_a_password()
    {
        Assert.Equal(WebLoginResult.Done, Login.SetUp(Login.NewCode(), Password, "test", out _));
        string code = Login.NewCode();
        for (int attempt = 0; attempt < 50; attempt++) Assert.Equal(WebLoginResult.Wrong, Login.SetUp("AAAAA-AAAAA", Password, "test", out _));
        for (int attempt = 0; attempt < 8; attempt++) Login.LogIn("wrong password", "test", out _);

        Assert.Equal(WebLoginResult.Done, Login.SetUp(code, Password, "test", out _));
        Assert.Equal(WebLoginResult.Done, Login.LogIn(Password, "test", out _));
    }

    [Fact]
    public async Task Connections_that_never_log_in_make_room_for_new_ones()
    {
        var idle = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 100; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, Server.Port);
                idle.Add(client);
            }

            Assert.Equal(HttpStatusCode.OK, (await GetAsync("/")).StatusCode);
        }
        finally
        {
            foreach (TcpClient client in idle) client.Dispose();
        }
    }

    [Fact]
    public async Task A_terminal_is_opened_for_the_browser_with_the_saved_password_put_in_here()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        string name = SecretHandles.Cover(_kept, "hunter2");
        Assert.DoesNotContain("hunter2", name);

        var asked = new List<string>();
        var asker = new LoginAsker { Ask = (question, _) => Task.FromResult<string?>("123456") };
        var endpoint = new SshEndpoint("server.example", 22, "root", name, Asker: asker);
        await using ISshTerminal terminal = await tab.Connector.SshTerminalAsync([endpoint], 80, 24,
            (to, key) =>
            {
                asked.Add(to.Host + " " + key.Fingerprint);
                return true;
            }, null, new SshShellOptions(), CancellationToken.None);

        Assert.Equal("hunter2", _connector.Password);
        Assert.Equal("123456", _connector.Code);
        Assert.Equal(["server.example SHA256:abc"], asked);
        Assert.Equal("fake", terminal.Description);
        Assert.True(terminal.PlainKeyboard);

        await terminal.WriteAsync("ls\r"u8.ToArray(), CancellationToken.None);
        await terminal.ResizeAsync(100, 30, CancellationToken.None);
        var buffer = new byte[100];
        int read = await terminal.ReadAsync(buffer, CancellationToken.None);
        Assert.Equal("ls\r", Encoding.ASCII.GetString(buffer, 0, read));
        Assert.Equal((100, 30), _connector.Terminal!.Size);

        _connector.Terminal.End();
        Assert.Equal(0, await terminal.ReadAsync(buffer, CancellationToken.None));
    }

    [Fact]
    public async Task A_refused_key_arrives_as_the_same_exception_about_the_same_server()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);
        var jump = new SshEndpoint("jump.example", 22, "a");
        var server = new SshEndpoint("server.example", 22, "b");

        HostKeyRejectedException rejected = await Assert.ThrowsAsync<HostKeyRejectedException>(() =>
            tab.Connector.SshTerminalAsync([jump, server], 80, 24, (_, _) => false, null, null, CancellationToken.None));

        Assert.Same(server, rejected.Endpoint);
        Assert.Equal("SHA256:abc", rejected.Key.Fingerprint);
    }

    [Fact]
    public async Task A_tunnel_is_started_in_the_program_and_says_where_it_listens()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);
        var server = new SshEndpoint("server.example", 22, "b");

        await using ITunnelConnection tunnel = await tab.Connector.TunnelAsync([server], (_, _) => true, CancellationToken.None);
        var forward = new PortForward { Kind = ForwardKind.Local, BindPort = 8080, TargetHost = "localhost", TargetPort = 80 };

        Assert.Equal(new TunnelListener("127.0.0.1", 8081), await tunnel.StartAsync(forward));
        await tunnel.StopAsync(forward);
        Assert.False(tunnel.Lost.IsCancellationRequested);
    }

    [Fact]
    public async Task Files_through_a_shell_are_worked_on_by_the_program_with_the_password_put_in_there()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        var sudo = new ShellSudo("root");
        IShellFiles files = await tab.Connector.ShellFilesAsync([new SshEndpoint("server.example", 22, "me", null)], (_, _) => true, sudo, CancellationToken.None);
        ShellFilesException needed = await Assert.ThrowsAsync<ShellFilesException>(() => files.OpenAsync(CancellationToken.None));
        Assert.Equal(ShellFailure.SudoPasswordNeeded, needed.Kind);

        // The browser only has a name for a saved password; the program puts the password in its place.
        sudo.UsePassword(SecretHandles.Cover(_kept, "hunter2"));
        ShellFacts facts = await files.OpenAsync(CancellationToken.None);
        Assert.Equal(("root", "/home/me", "root"), (facts.User, facts.StartPath, files.SudoUser));

        // More than one piece each way.
        var content = new byte[700_000];
        Random.Shared.NextBytes(content);
        long sent = 0;
        await files.UploadAsync(new MemoryStream(content), content.Length, "/home/me/big", added => sent += added, null, CancellationToken.None);
        Assert.Equal(content, _connector.Shell!.Kept["/home/me/big"]);

        var received = new MemoryStream();
        long taken = 0;
        ShellStat stat = await files.DownloadAsync("/home/me/big", received, added => taken += added, null, CancellationToken.None);
        Assert.Equal(content, received.ToArray());
        Assert.Equal((content.Length, content.Length), (stat.Size, taken));

        ShellListing listing = await files.ListAsync("/home/me", CancellationToken.None);
        Assert.Equal(("big", 2, "pipe"), (Assert.Single(listing.Entries).Name, listing.NotShown, Assert.Single(listing.Special)));

        CommandResult ran = await files.RunCommandAsync("tar", CancellationToken.None);
        Assert.Equal((3, "ran tar"), (ran.ExitCode, ran.Output));

        // A server that went away is said to be gone, so that the next thing done connects anew.
        _connector.Shell.IsConnected = false;
        await Assert.ThrowsAnyAsync<IOException>(() => files.ListAsync("/home/me", CancellationToken.None));
        Assert.False(files.IsConnected);

        files.Dispose();
        for (int i = 0; i < 100 && !_connector.Shell.Disposed; i++) await Task.Delay(20);
        Assert.True(_connector.Shell.Disposed);
    }

    [Fact]
    public async Task A_terminal_has_the_files_of_its_own_connection()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        await using ISshTerminal terminal = await tab.Connector.SshTerminalAsync([new SshEndpoint("server.example", 22, "me", null)], 80, 24, (_, _) => true, null, null, CancellationToken.None);

        Assert.Equal("/srv/here", await terminal.Files.FolderOfTerminalAsync("here", CancellationToken.None));
        Assert.True(await terminal.Files.DoesShellWaitAsync(CancellationToken.None));

        // Closing the files leaves them to the terminal.
        terminal.Files.Dispose();
        Assert.False(_connector.Terminal!.Files.Disposed);
    }

    [Fact]
    public async Task The_program_finds_out_about_the_network_and_its_containers_where_that_is_allowed()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        DiagnosticStep step = Assert.Single(await tab.Connector.DiagnoseAsync("server.example", 2022, true, CancellationToken.None));
        Assert.Equal((true, "server.example:2022"), (step.Passed, step.Detail));

        await Assert.ThrowsAnyAsync<Exception>(() => tab.Connector.ContainersAsync(kubernetes: false, CancellationToken.None));
    }

    [Fact]
    public async Task A_key_is_made_and_read_by_the_program()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        GeneratedKey made = await tab.Connector.GenerateKeyAsync(SshKeyType.Ed25519, "me@browser", "secret phrase", CancellationToken.None);

        Assert.Equal(made.PublicKey, await tab.Connector.PublicKeyAsync(made.PrivateKey, "secret phrase", "me@browser", CancellationToken.None));
        await Assert.ThrowsAsync<SshPassPhraseNullOrEmptyException>(() => tab.Connector.PublicKeyAsync(made.PrivateKey, null, "me@browser", CancellationToken.None));
    }

    [Fact]
    public async Task A_shell_of_the_computer_is_refused_unless_it_is_allowed_there()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            tab.Connector.ShellAsync("cmd.exe", 80, 24, null, new Dictionary<string, string>(), CancellationToken.None));
        Assert.Null(_connector.Terminal);
    }

    [Fact]
    public async Task A_desktop_is_run_by_the_program_and_shown_in_the_browser()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);
        string name = SecretHandles.Cover(_kept, "hunter2");

        IVncSession session = await tab.Connector.VncAsync(new VncTarget("desk.example", 5900) { Password = name }, CancellationToken.None);
        FakeDesktop there = _connector.Desktop!;
        Assert.Equal("hunter2", _connector.Password);
        Assert.True(session.Unprotected);

        var picture = new byte[FakeDesktop.Width * FakeDesktop.Height * 4];
        var changed = new SemaphoreSlim(0);
        session.FrameChanged += () =>
        {
            session.ReadFrame((pixels, width, height, _) =>
            {
                Assert.Equal((FakeDesktop.Width, FakeDesktop.Height), (width, height));
                pixels.CopyTo(picture);
            });
            changed.Release();
        };
        session.Start();

        // Too large for one piece, so it arrives in several.
        while (!picture.AsSpan().SequenceEqual(there.Pixels)) Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(20)));

        there.Paint(100, 200, 7);
        while (!picture.AsSpan().SequenceEqual(there.Pixels)) Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(20)));

        session.MouseMove(3, 4);
        session.Key(30, "a", pressed: true);
        session.Text("hi");
        Assert.Equal(["move 3 4", "key 30 a True", "text hi"], await there.HeardAsync(3));

        there.End();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await session.DisposeAsync();
    }

    [Fact]
    public async Task The_clipboard_of_a_Macs_screen_reaches_a_browser_and_back()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);

        await using IMacScreenSession session = await tab.Connector.MacScreenAsync([new SshEndpoint("mac.example", 22, "me", null)], (_, _) => true, new MacScreenWish(1920, 60), null, CancellationToken.None);
        FakeMacScreen there = _connector.Mac!;
        var copied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ClipboardReceived += text => copied.TrySetResult(text);
        bool asked = false;
        session.Pasting = () => asked = true;
        session.Start();

        there.Copy("copied on the Mac: ağ");
        Assert.Equal("copied on the Mac: ağ", await copied.Task.WaitAsync(TimeSpan.FromSeconds(20)));

        // Command+V stops in the browser, which reads its clipboard first. V by itself goes through.
        session.Key(IMacScreenSession.VKey, "v", pressed: true);
        Assert.False(asked);
        session.Key(IMacScreenSession.CommandKey, pressed: true);
        session.Key(IMacScreenSession.VKey, "v", pressed: true);
        Assert.True(asked);
        session.SetClipboard("copied in the browser");
        session.Paste();

        string[] expected = [$"key {IMacScreenSession.VKey} True", $"key {IMacScreenSession.CommandKey} True", "clipboard copied in the browser", "paste"];
        for (int waited = 0; waited < 2000 && there.Heard.Count < expected.Length; waited++) await Task.Delay(10);
        lock (there.Heard) Assert.Equal(expected, there.Heard);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(55)]
    [InlineData(56)]
    [InlineData(64)]
    [InlineData(1000)]
    public void An_id_made_in_a_browser_is_the_one_made_everywhere_else(int length)
    {
        byte[] data = new byte[length];
        new Random(length).NextBytes(data);

        Assert.Equal(MD5.HashData(data), StableId.Digest(data));
    }

    [Fact]
    public void A_saved_identity_keeps_its_shape_and_gives_nothing_away()
    {
        Guid id = Guid.NewGuid();
        string secret = new IdentitySecret { Password = "pw-1", PrivateKey = "KEY-2" }.Write();
        IdentitySecret covered = IdentitySecret.Read(SecretHandles.Cover(id, secret))!;

        Assert.DoesNotContain("pw-1", covered.Password);
        Assert.DoesNotContain("KEY-2", covered.PrivateKey);
        Assert.Equal("pw-1", SecretHandles.Reveal(covered.Password, _ => secret));
        Assert.Equal("KEY-2", SecretHandles.Reveal(covered.PrivateKey, _ => secret, SecretUse.Local));
        Assert.Equal("typed", SecretHandles.Reveal("typed", _ => null));
        Assert.Throws<InvalidOperationException>(() => SecretHandles.Reveal(covered.Password, _ => null));
    }

    [Fact]
    public void A_key_agreed_to_later_in_the_browser_replaces_the_one_kept_here()
    {
        string host = Guid.NewGuid().ToString("N") + ".test";
        var known = new KnownHosts();
        known.Trust(host, 22, "ssh-ed25519", "SHA256:first");
        string name = known.Entries.Keys.Single(k => k.Contains(host, StringComparison.Ordinal));
        var later = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:second", AddedAt = DateTimeOffset.UtcNow.AddSeconds(5) };
        var earlier = new KnownHostKey { Algorithm = "ssh-ed25519", Fingerprint = "SHA256:old", AddedAt = DateTimeOffset.UtcNow.AddDays(-1) };

        known.TakeNewer(new Dictionary<string, KnownHostKey> { [name] = earlier });
        Assert.Equal("SHA256:first", known.Fingerprint(host, 22));

        known.TakeNewer(new Dictionary<string, KnownHostKey> { [name] = later });
        Assert.Equal("SHA256:second", new KnownHosts().Fingerprint(host, 22));
    }

    [Fact]
    public async Task The_web_files_are_taken_only_from_a_signed_release()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] zip = Zip(("index.html", "<p>web</p>"), ("_framework/app.wasm", "code"));
        string listed = "{\"sha256\":\"" + Convert.ToHexStringLower(SHA256.HashData(zip)) + "\",\"size\":" + zip.Length + "}";
        byte[] manifest = Encoding.UTF8.GetBytes("{\"version\":\"1.2.3\",\"files\":{\"elio-web.zip\":" + listed + "}}");
        byte[] signature = key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        byte[][] keys = [key.ExportSubjectPublicKeyInfo()];

        Task<byte[]> Fetch(Uri from, byte[] body) => Task.FromResult(from.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? signature : from.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? manifest : body);

        var package = new WebPackage(Path.Combine(_folder, "package"), new Version(1, 2, 3));
        byte[] other = Zip(("index.html", "<p>someone else's</p>"));
        await Assert.ThrowsAsync<WebPackageException>(() => package.FetchAsync((from, _, _) => Fetch(from, other), keys, CancellationToken.None));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<WebPackageException>(() => package.FetchAsync((from, _, _) => Fetch(from, zip), [stranger.ExportSubjectPublicKeyInfo()], CancellationToken.None));
        Assert.Null(package.Ready);

        string folder = await package.FetchAsync((from, _, _) => Fetch(from, zip), keys, CancellationToken.None);
        Assert.Equal("code", File.ReadAllText(Path.Combine(folder, "_framework", "app.wasm")));
        Assert.Equal(folder, package.Ready);

        // The files of one version are not those of another.
        Assert.Null(new WebPackage(Path.Combine(_folder, "package"), new Version(1, 2, 4)).Ready);
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        return bytes.ToArray();
    }

    private async Task<ClientWebSocket> ConnectAsync(string? cookie, string? origin)
    {
        var socket = new ClientWebSocket();
        if (cookie is not null) socket.Options.SetRequestHeader("Cookie", cookie);
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + Server.Port + "/ws"), patience.Token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The browser's end.</summary>
    private sealed class Tab : IAsyncDisposable
    {
        private readonly RpcChannel _channel;
        private readonly Task _running;

        public Tab(ClientWebSocket socket)
        {
            RemoteConnector? connector = null;
            _channel = new RpcChannel(socket, (call, stop) => connector!.HandleAsync(call, stop));
            Connector = connector = new RemoteConnector(() => _channel);
            _running = _channel.RunAsync(CancellationToken.None);
        }

        public RemoteConnector Connector { get; }

        public async ValueTask DisposeAsync()
        {
            await _channel.DisposeAsync();
            await _running;
        }
    }

    /// <summary>Simulates SSH login and passes raw TCP through to a loopback listener.</summary>
    private sealed class FakeConnector : IConnector
    {
        public string? Password { get; private set; }
        public string? Code { get; private set; }
        public FakeTerminal? Terminal { get; private set; }
        public SshShellOptions? Options { get; private set; }

        public async Task<ISshTerminal> SshTerminalAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, SshShellOptions? options, CancellationToken cancellation)
        {
            SshEndpoint last = path[^1];
            var key = new HostKeyInfo("ssh-ed25519", "SHA256:abc");
            if (!await Task.Run(() => policy(last, key), cancellation)) throw new HostKeyRejectedException(last, key);
            Password = last.Password;
            Options = options;
            if (last.Asker is { } asker) Code = await asker.Ask(new LoginQuestion("Code", false, string.Empty), cancellation);
            return Terminal = new FakeTerminal();
        }

        public bool SharesFtpLogins => false;
        public Task<ITunnelConnection> TunnelAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) => Task.FromResult<ITunnelConnection>(new FakeTunnel());
        public Task<FileConnection> SftpAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<(FileConnection Files, HostKeyInfo? Certificate)> FtpAsync(FtpTarget target, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<CommandResult> RunSshAsync(IReadOnlyList<SshEndpoint> path, string command, HostKeyPolicy policy, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ITerminalTransport> TelnetAsync(string host, int port, int columns, int rows, string? terminalType, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ITerminalTransport> RawTcpAsync(string host, int port, CancellationToken cancellation) =>
            new LocalConnector().RawTcpAsync(host, port, cancellation);
        public Task<ITerminalTransport> SerialAsync(string portName, SerialSettings settings, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ITerminalTransport> MoshAsync(string host, int port, string key, int columns, int rows, CancellationToken cancellation) => throw new NotSupportedException();

        public Task<List<DiagnosticStep>> DiagnoseAsync(string address, int port, bool expectSsh, CancellationToken cancellation) =>
            Task.FromResult<List<DiagnosticStep>>([new DiagnosticStep("Address", expectSsh, address + ":" + port)]);

        public Task<List<HostEntry>> ContainersAsync(bool kubernetes, CancellationToken cancellation) =>
            Task.FromResult<List<HostEntry>>([new HostEntry { Name = kubernetes ? "pod" : "container", Kind = HostKind.Local, Tags = ["web"] }]);

        public Task<GeneratedKey> GenerateKeyAsync(SshKeyType type, string comment, string? passphrase, CancellationToken cancellation) => new LocalConnector().GenerateKeyAsync(type, comment, passphrase, cancellation);
        public Task<string> PublicKeyAsync(string privateKey, string? passphrase, string comment, CancellationToken cancellation) => new LocalConnector().PublicKeyAsync(privateKey, passphrase, comment, cancellation);

        public Task<ITerminalTransport> ShellAsync(string commandLine, int columns, int rows, string? directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancellation) =>
            Task.FromResult<ITerminalTransport>(Terminal = new FakeTerminal());

        public FakeDesktop? Desktop { get; private set; }
        public FakeShellFiles? Shell { get; private set; }

        public Task<IShellFiles> ShellFilesAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, CancellationToken cancellation) =>
            Task.FromResult<IShellFiles>(Shell = new FakeShellFiles(sudo));

        public Task<IDesktopWay> DesktopWayAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation) => throw new NotSupportedException();

        public Task<IVncSession> VncAsync(VncTarget target, CancellationToken cancellation)
        {
            Password = target.Password;
            return Task.FromResult<IVncSession>(Desktop = new FakeDesktop());
        }

        public FakeMacScreen? Mac { get; private set; }

        public Task<IMacScreenSession> MacScreenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, Func<int, int, IVideoDecoder>? decoders, CancellationToken cancellation) =>
            Task.FromResult<IMacScreenSession>(Mac = new FakeMacScreen());
        public Task MacLoginWindowAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, string? password, CancellationToken cancellation) => throw new NotSupportedException();
    }

    /// <summary>A screen that shows noise, and remembers what is done with it.</summary>
    private sealed class FakeDesktop : IVncSession
    {
        public const int Width = 1600;
        public const int Height = 900;

        private readonly TaskCompletionSource _done = new();
        private readonly List<string> _heard = [];
        private RdpRect? _changed = new RdpRect(0, 0, Width, Height);

        public FakeDesktop() => new Random(1).NextBytes(Pixels);

        public byte[] Pixels { get; } = new byte[Width * Height * 4];
        public event Action? FrameChanged;
        public event Action<RdpCursorKind, RdpCursor?>? CursorChanged { add { } remove { } }
        public Task Completion => _done.Task;
        public bool Unprotected => true;
        public bool HasPicture => true;

        public void Paint(int x, int y, byte value)
        {
            lock (_heard)
            {
                Pixels[(y * Width + x) * 4] = value;
                _changed = new RdpRect(x, y, 1, 1);
            }

            FrameChanged?.Invoke();
        }

        public void End()
        {
            _done.TrySetResult();
            FrameChanged?.Invoke();
        }

        public async Task<string[]> HeardAsync(int count)
        {
            for (int waited = 0; waited < 2000; waited++)
            {
                lock (_heard)
                    if (_heard.Count >= count) return [.. _heard];
                await Task.Delay(10);
            }

            lock (_heard) return [.. _heard];
        }

        public void Start() => FrameChanged?.Invoke();

        public void ReadFrame(RdpFrameReader reader)
        {
            lock (_heard)
            {
                if (_changed is not { } changed) return;
                _changed = null;
                reader(Pixels, Width, Height, changed);
            }
        }

        private void Hear(string what)
        {
            lock (_heard) _heard.Add(what);
        }

        public void MouseMove(int x, int y) => Hear($"move {x} {y}");
        public void MouseButton(RdpPointerButton button, bool pressed) => Hear($"button {button} {pressed}");
        public void Wheel(bool vertical, int units) => Hear($"wheel {units}");
        public void Key(int scancode, bool pressed) => Hear($"key {scancode} {pressed}");
        public void Key(int scancode, string? symbol, bool pressed) => Hear($"key {scancode} {symbol} {pressed}");
        public void Text(string text) => Hear("text " + text);
        public void ReleaseAll() => Hear("release");
        public void Resize(int width, int height, int scale = 100) => Hear($"resize {width} {height}");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Says back what is typed into it.</summary>
    private sealed class FakeTerminal : ISshTerminal
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();

        public (int, int) Size { get; private set; }
        public string? Description => "fake";
        public bool PlainKeyboard => true;
        public IReadOnlyList<string> ForwardProblems => [];

        public void End() => _output.Writer.TryComplete();

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellationToken) || !_output.Reader.TryRead(out byte[]? next)) return 0;
            next.CopyTo(buffer);
            return next.Length;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => _output.Writer.WriteAsync(data.ToArray(), cancellationToken);

        public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken)
        {
            Size = (columns, rows);
            return ValueTask.CompletedTask;
        }

        public FakeShellFiles Files { get; } = new(null);
        IShellFiles ISshTerminal.Files => Files;

        public Task<ServerSystem> ReadSystemAsync(CancellationToken cancellation) => Task.FromResult(default(ServerSystem));
        public Task<string> ReadCommandNamesAsync(CancellationToken cancellation) => Task.FromResult(string.Empty);
        public Task<string[]> ReadShellHistoryAsync(int lines, CancellationToken cancellation) => Task.FromResult(Array.Empty<string>());
        public Task<ServerStatus?> ReadStatusAsync(CancellationToken cancellation) => Task.FromResult<ServerStatus?>(null);
        public Task<CommandResult?> RunCommandAsync(string command, int most, CancellationToken cancellation) => Task.FromResult<CommandResult?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Files held in memory, behind a sudo that wants the saved password.</summary>
    private sealed class FakeShellFiles(ShellSudo? sudo) : IShellFiles
    {
        public Dictionary<string, byte[]> Kept { get; } = new(StringComparer.Ordinal);
        public bool Disposed { get; private set; }
        public bool IsConnected { get; set; } = true;
        public string? SudoUser => sudo?.User;

        public Task<ShellFacts> OpenAsync(CancellationToken cancellation) =>
            sudo is null || sudo.Password == "hunter2"
                ? Task.FromResult(new ShellFacts(sudo?.User ?? "me", "/home/me"))
                : throw new ShellFilesException(sudo.HasPassword ? ShellFailure.SudoPasswordWrong : ShellFailure.SudoPasswordNeeded, "sudo");

        public Task<ShellListing> ListAsync(string path, CancellationToken cancellation)
        {
            if (!IsConnected) throw new IOException("gone");
            var entries = Kept.Select(f => new RemoteEntry(RemotePath.NameOf(f.Key), f.Key, f.Value.Length, DateTime.UnixEpoch, false, false, "-rw-------")).ToList();
            return Task.FromResult(new ShellListing(entries, 2, new HashSet<string> { "pipe" }));
        }

        public Task<ShellStat?> StatAsync(string path, CancellationToken cancellation) =>
            Task.FromResult<ShellStat?>(Kept.TryGetValue(path, out byte[]? held) ? new ShellStat(held.Length, DateTime.UnixEpoch, false) : null);

        public async Task<ShellStat> DownloadAsync(string path, Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, long atMost = long.MaxValue)
        {
            byte[] held = Kept[path];

            // Written the way the real one writes: a piece at a time, without waiting.
            await Task.Run(() =>
            {
                for (int at = 0; at < held.Length; at += 10_000) target.Write(held.AsSpan(at, Math.Min(10_000, held.Length - at)));
            }, cancellation);
            return new ShellStat(held.Length, DateTime.UnixEpoch, false);
        }

        public async Task UploadAsync(Stream source, long length, string path, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, int? mode = null)
        {
            var taken = new MemoryStream();
            await Task.Run(() =>
            {
                var buffer = new byte[7_000];
                for (int read; (read = source.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    taken.Write(buffer, 0, read);
                    add(read);
                }
            }, cancellation);
            Assert.Equal(length, taken.Length);
            Kept[path] = taken.ToArray();
        }

        public Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation) => Task.FromResult(Kept[path]);

        public Task WriteAsync(string path, byte[] data, CancellationToken cancellation)
        {
            Kept[path] = data;
            return Task.CompletedTask;
        }

        public Task<CommandResult> RunCommandAsync(string commandLine, CancellationToken cancellation) =>
            Task.FromResult(new CommandResult(3, "ran " + commandLine, string.Empty, TimeSpan.FromSeconds(1), null));

        public Task<string?> FolderOfTerminalAsync(string? known, CancellationToken cancellation) => Task.FromResult<string?>("/srv/" + known);
        public Task<bool?> DoesShellWaitAsync(CancellationToken cancellation) => Task.FromResult<bool?>(true);
        public Task<string> CreatePrivateFolderAsync(string name, CancellationToken cancellation) => Task.FromResult("/tmp/" + name);
        public Task CreateDirectoryAsync(string path, CancellationToken cancellation) => Task.CompletedTask;
        public Task CreateFileAsync(string path, CancellationToken cancellation) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellation) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool folderWithContents, CancellationToken cancellation) => Task.CompletedTask;
        public Task ChangeModeAsync(string path, int mode, CancellationToken cancellation) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeTunnel : ITunnelConnection
    {
        public CancellationToken Lost => CancellationToken.None;
        public string? LostReason => null;
        public Task<TunnelListener> StartAsync(PortForward forward) => Task.FromResult(new TunnelListener("127.0.0.1", forward.BindPort + 1));
        public Task StopAsync(PortForward forward) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
