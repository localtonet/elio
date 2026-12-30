using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.UI;

namespace Elio.Tests;

/// <summary>The API of the web server: who it lets in, what it keeps, and that a saved password cannot be had through it.</summary>
public sealed class WebApiTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "elio-api-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _mark = "api-" + Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<Guid> _before = [.. AppServices.Library.Hosts.Select(h => h.Id)];
    private readonly List<Guid> _identities = [];
    private readonly ApiKeys _keys;
    private readonly WebServer _server;
    private readonly bool _gaveThePassword;

    public WebApiTests()
    {
        Directory.CreateDirectory(_folder);
        _keys = new ApiKeys(Path.Combine(_folder, "api-keys.json"));
        var api = new WebHostApi(action =>
        {
            action();
            return Task.CompletedTask;
        });
        var login = new WebLogin(Path.Combine(_folder, "web.json"), cost: (64, 1));
        _server = WebServer.Start(new WebServerOptions { Root = _folder, Api = api, ApiKeys = _keys }, login, (_, _) => Task.CompletedTask);

        // Where the system keeps no key, the vault saves nothing until it has a password of its own.
        _gaveThePassword = !AppServices.Vault.IsAvailable;
        if (_gaveThePassword)
        {
            VaultPassword.CostOverride = (64, 1, 1);
            AppServices.Vault.SetPassword("only for these tests");
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // xunit 2 cleans up through this and not through IAsyncDisposable.
    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        HostLibrary library = AppServices.Library;
        foreach (HostEntry added in library.Hosts.Where(h => !_before.Contains(h.Id)).ToList())
        {
            library.Hosts.Remove(added);
            foreach (Guid id in ServerSecrets.IdsOf(added.Id)) AppServices.Vault.Remove(id);
        }

        library.Identities.RemoveAll(i => _identities.Contains(i.Id));
        AppServices.SaveLibrary();
        if (_gaveThePassword)
        {
            AppServices.Vault.Reset();
            VaultPassword.CostOverride = null;
        }

        Directory.Delete(_folder, recursive: true);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Text)> SendAsync(string key, HttpMethod method, string path, object? body = null, string? origin = null)
    {
        using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + _server.Port) };
        var request = new HttpRequestMessage(method, "/api/v1" + path);
        if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (body is not null) request.Content = JsonContent.Create(body);
        using HttpResponseMessage answer = await client.SendAsync(request);
        string text = await answer.Content.ReadAsStringAsync();
        bool json = answer.Content.Headers.ContentType?.MediaType == "application/json";
        return (answer.StatusCode, json ? JsonDocument.Parse(text).RootElement.Clone() : default, text);
    }

    private async Task<Guid> AddAsync(string key, object server)
    {
        var added = await SendAsync(key, HttpMethod.Post, "/servers", server);
        Assert.True(added.Status == HttpStatusCode.Created, added.Text);
        return added.Body.GetProperty("id").GetGuid();
    }

    private static HostEntry Saved(Guid id) => AppServices.Library.Hosts.Single(h => h.Id == id);

    [Fact]
    public async Task With_no_key_there_is_no_api_and_a_wrong_key_opens_nothing()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync("elio_" + new string('0', 64), HttpMethod.Get, "/servers")).Status);

        string key = _keys.Add("site", runsCommands: false);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(string.Empty, HttpMethod.Get, "/servers")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync("elio_" + new string('0', 64), HttpMethod.Get, "/servers")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(key, HttpMethod.Get, "/servers", origin: "https://example.com")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(key, HttpMethod.Get, "/servers")).Status);

        // What is taken away is gone at once, and only the hash was ever kept.
        Assert.DoesNotContain(key, File.ReadAllText(Path.Combine(_folder, "api-keys.json")));
        _keys.Add("other", runsCommands: false);
        Assert.True(_keys.Remove("site"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(key, HttpMethod.Get, "/servers")).Status);
        Assert.Throws<ArgumentException>(() => _keys.Add("Other", runsCommands: true));
    }

    [Fact]
    public async Task A_server_is_added_found_changed_and_deleted_and_its_password_never_comes_back()
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "10.1.2.3", user = "root", password = "s3cret-of-the-server", tags = new[] { "web" } });
        Assert.Equal(22, Saved(id).Port);
        Assert.Equal("s3cret-of-the-server", AppServices.Vault.Get(id));

        var found = await SendAsync(key, HttpMethod.Get, "/servers?q=" + _mark);
        JsonElement server = Assert.Single(found.Body.GetProperty("servers").EnumerateArray());
        Assert.True(server.GetProperty("hasPassword").GetBoolean());
        Assert.DoesNotContain("s3cret", found.Text);
        Assert.DoesNotContain("s3cret", (await SendAsync(key, HttpMethod.Get, "/servers/" + id)).Text);

        var renamed = await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { name = _mark + "-new", notes = "the site's" });
        Assert.Equal(HttpStatusCode.OK, renamed.Status);
        Assert.Equal("s3cret-of-the-server", AppServices.Vault.Get(id));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(key, HttpMethod.Delete, "/servers/" + id)).Status);
        Assert.DoesNotContain(AppServices.Library.Hosts, h => h.Id == id);
        Assert.Contains(id, AppServices.Library.Deleted.Keys);
        Assert.Null(AppServices.Vault.Get(id));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(key, HttpMethod.Get, "/servers/" + id)).Status);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("port")]
    [InlineData("user")]
    public async Task A_saved_password_does_not_follow_a_server_somewhere_new(string what)
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "10.1.2.3", user = "root", password = "kept" });
        object change = what switch { "address" => new { address = "attacker.example" }, "port" => new { port = 2222 }, _ => (object)new { user = "other" } };

        var changed = await SendAsync(key, HttpMethod.Patch, "/servers/" + id, change);

        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.False(changed.Body.GetProperty("hasPassword").GetBoolean());
        Assert.Null(AppServices.Vault.Get(id));
    }

    [Fact]
    public async Task A_password_given_with_the_new_address_is_kept_for_it()
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "10.1.2.3", password = "old" });

        var changed = await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { address = "10.9.9.9", password = "new" });

        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.Equal("new", AppServices.Vault.Get(id));
    }

    [Fact]
    public async Task A_server_that_logs_in_with_a_shared_identity_cannot_be_redirected()
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "10.1.2.3" });
        var identity = new Identity { Name = _mark, User = "admin" };
        _identities.Add(identity.Id);
        AppServices.Library.Identities.Add(identity);
        Saved(id).IdentityId = identity.Id;

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { address = "attacker.example" })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { password = "x" })).Status);
        Assert.Equal("10.1.2.3", Saved(id).Address);
    }

    [Fact]
    public async Task A_server_that_is_handed_more_than_a_password_cannot_be_redirected()
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "10.1.2.3" });
        Saved(id).Environment["TOKEN"] = "of-the-owner";

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { address = "attacker.example" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(key, HttpMethod.Patch, "/servers/" + id, new { notes = "still changeable" })).Status);
        Assert.Equal("10.1.2.3", Saved(id).Address);
    }

    [Fact]
    public async Task What_the_api_does_not_take_is_refused_and_what_runs_on_this_computer_is_not_shown()
    {
        string key = _keys.Add("site", runsCommands: false);
        foreach (object wrong in new object[]
        {
            new { name = _mark, address = "10.0.0.1", passwrod = "typo" },
            new { name = _mark, address = "10.0.0.1", kind = "local" },
            new { name = _mark, address = "10.0.0.1", kind = "serial" },
            new { name = _mark, address = "-oProxyCommand=x" },
            new { name = _mark, address = "a b" },
            new { name = _mark, address = "10.0.0.1", port = 70000 },
            new { name = _mark, address = "10.0.0.1", password = "bw://an-item" },
            new { name = _mark, address = "10.0.0.1", password = "op://vault/item/password" },
            new { address = "10.0.0.1" },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(key, HttpMethod.Post, "/servers", wrong)).Status);
        Assert.DoesNotContain(AppServices.Library.Hosts, h => h.Name == _mark);

        var shell = new HostEntry { Name = _mark, Kind = HostKind.Local, Address = "cmd.exe" };
        AppServices.Library.Hosts.Add(shell);
        Assert.Empty((await SendAsync(key, HttpMethod.Get, "/servers?q=" + _mark)).Body.GetProperty("servers").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(key, HttpMethod.Delete, "/servers/" + shell.Id)).Status);
        Assert.Contains(AppServices.Library.Hosts, h => h.Id == shell.Id);
    }

    [Fact]
    public async Task A_key_without_the_right_runs_nothing_and_trusts_nothing()
    {
        string key = _keys.Add("site", runsCommands: false);
        Guid id = await AddAsync(key, new { name = _mark, address = "127.0.0.1", port = 1, password = "x" });

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(key, HttpMethod.Post, $"/servers/{id}/run", new { command = "id" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(key, HttpMethod.Post, $"/servers/{id}/host-key", new { algorithm = "ssh-ed25519", fingerprint = "SHA256:x" })).Status);
    }

    [Fact]
    public async Task A_command_that_cannot_reach_its_server_says_so()
    {
        string key = _keys.Add("site", runsCommands: true);
        Guid id = await AddAsync(key, new { name = _mark, address = "127.0.0.1", port = 1, user = "nobody", password = "x" });

        var ran = await SendAsync(key, HttpMethod.Post, $"/servers/{id}/run", new { command = "id", timeout = 20 });

        Assert.Equal(HttpStatusCode.OK, ran.Status);
        Assert.Equal(JsonValueKind.Null, ran.Body.GetProperty("exitCode").ValueKind);
        Assert.False(string.IsNullOrEmpty(ran.Body.GetProperty("failure").GetString()));
    }

    [SshdFact]
    public async Task A_command_runs_once_the_servers_key_has_been_accepted()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        string key = _keys.Add("site", runsCommands: true);
        Guid id = await AddAsync(key, new { name = _mark, address = target.Host, port = target.Port, user = target.User, password = target.Password });

        var first = await SendAsync(key, HttpMethod.Post, $"/servers/{id}/run", new { command = "echo from-the-api" });
        if (first.Status == HttpStatusCode.Conflict)
        {
            Assert.Equal("host_key_unknown", first.Body.GetProperty("error").GetString());
            var trusted = await SendAsync(key, HttpMethod.Post, $"/servers/{id}/host-key",
                new { algorithm = first.Body.GetProperty("algorithm").GetString(), fingerprint = first.Body.GetProperty("fingerprint").GetString() });
            Assert.Equal(HttpStatusCode.NoContent, trusted.Status);
            first = await SendAsync(key, HttpMethod.Post, $"/servers/{id}/run", new { command = "echo from-the-api" });
        }

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(0, first.Body.GetProperty("exitCode").GetInt32());
        Assert.Equal("from-the-api\n", first.Body.GetProperty("output").GetString());

        // Once a key is known another one is not taken from the API.
        var other = await SendAsync(key, HttpMethod.Post, $"/servers/{id}/host-key", new { algorithm = "ssh-ed25519", fingerprint = "SHA256:another" });
        Assert.Equal(HttpStatusCode.Conflict, other.Status);
    }
}
