using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;

namespace Elio.UI;

/// <summary>
/// The API: a program, such as a website, keeps the list of saved servers and may run commands on them. Passwords go in
/// and never come out, which holds only as long as a saved one cannot be made to go somewhere new: a change of a
/// server's address, port or user forgets what was saved for it.
/// </summary>
/// <param name="onWindow">Does something where the window changes its data, and returns when that is done.</param>
internal sealed class WebHostApi(Func<Action, Task> onWindow) : IWebApi
{
    private const int MostAtOnce = 8;
    private const int LongestOutput = 256 * 1024;
    private const int DefaultSeconds = 60;
    private const int MostSeconds = 600;

    private static readonly HostKind[] Kinds = [HostKind.Ssh, HostKind.Telnet, HostKind.Rdp, HostKind.Vnc, HostKind.Ftp];
    private static readonly string[] Fields = ["name", "kind", "address", "port", "user", "tags", "notes", "password"];

    private readonly SemaphoreSlim _running = new(MostAtOnce, MostAtOnce);

    public async Task<ApiReply> HandleAsync(ApiRequest request, CancellationToken cancellation)
    {
        string[] parts = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["servers", ..] || parts.Length > 3) return NotFound();

        Guid id = default;
        if (parts.Length > 1 && !Guid.TryParse(parts[1], out id)) return NotFound();

        JsonElement body = default;
        if (request.Method is "POST" or "PATCH")
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Bad("The body is not JSON.");
            }

            if (body.ValueKind != JsonValueKind.Object) return Bad("The body has to be a JSON object.");
        }

        return (parts.Length, parts.ElementAtOrDefault(2), request.Method) switch
        {
            (1, _, "GET") => await OnWindowAsync(() => List(request.Query)).ConfigureAwait(false),
            (1, _, "POST") => await OnWindowAsync(() => Add(body)).ConfigureAwait(false),
            (2, _, "GET") => await OnWindowAsync(() => Find(id) is { } host ? ApiReply.Of(writer => Write(writer, host)) : NotFound()).ConfigureAwait(false),
            (2, _, "PATCH") => await OnWindowAsync(() => Change(id, body)).ConfigureAwait(false),
            (2, _, "DELETE") => await OnWindowAsync(() => Delete(id)).ConfigureAwait(false),
            (3, "run", "POST") => request.RunsCommands ? await RunAsync(id, body, cancellation).ConfigureAwait(false) : NoCommands(),
            (3, "host-key", "POST") => request.RunsCommands ? await OnWindowAsync(() => Trust(id, body)).ConfigureAwait(false) : NoCommands(),
            _ => ApiReply.Error(405, "not_allowed", "That cannot be done with this address."),
        };
    }

    private async Task<ApiReply> OnWindowAsync(Func<ApiReply> what)
    {
        ApiReply reply = NotFound();
        await onWindow(() => reply = what()).ConfigureAwait(false);
        return reply;
    }

    // ----- the list -----

    private static ApiReply List(string query)
    {
        string? text = null, tag = null;
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] half = pair.Split('=', 2);
            string value = half.Length > 1 ? Uri.UnescapeDataString(half[1].Replace('+', ' ')) : string.Empty;
            if (half[0] == "q") text = value;
            else if (half[0] == "tag") tag = value;
            else return Bad($"There is no \"{half[0]}\" to ask by. There are q and tag.");
        }

        IEnumerable<HostEntry> hosts = AppServices.Library.Hosts.Where(Shown);
        if (!string.IsNullOrEmpty(text))
            hosts = hosts.Where(h => h.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || h.Address.Contains(text, StringComparison.OrdinalIgnoreCase)
                || h.Tags.Any(t => t.Contains(text, StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrEmpty(tag)) hosts = hosts.Where(h => h.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));

        return ApiReply.Of(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("servers");
            foreach (HostEntry host in hosts.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Id)) Write(writer, host);
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    // What runs on this computer, and devices of a Localtonet account, are not for the API.
    private static bool Shown(HostEntry host) => Kinds.Contains(host.Kind) && !host.Localtonet;

    private static HostEntry? Find(Guid id) => AppServices.Library.Hosts.FirstOrDefault(h => h.Id == id && Shown(h));

    private static void Write(Utf8JsonWriter writer, HostEntry host)
    {
        ResolvedHost resolved = ConnectionResolver.Resolve(host, AppServices.Library);
        writer.WriteStartObject();
        writer.WriteString("id", host.Id);
        writer.WriteString("name", host.Name);
        writer.WriteString("kind", host.Kind.ToString().ToLowerInvariant());
        writer.WriteString("address", host.Address);
        writer.WriteNumber("port", resolved.Port);
        writer.WriteString("user", resolved.User);
        writer.WriteString("group", AppServices.Library.Groups.FirstOrDefault(g => g.Id == host.GroupId)?.Name);
        writer.WriteStartArray("tags");
        foreach (string tag in host.Tags) writer.WriteStringValue(tag);
        writer.WriteEndArray();
        writer.WriteString("notes", host.Notes);
        writer.WriteString("login", resolved.Identity is not null ? "identity" : host.KeyPath is not null ? "keyFile" : "own");

        // Whether one is saved, which is all that is ever said about it. A vault that is shut cannot tell.
        if (AppServices.Vault.IsLocked) writer.WriteNull("hasPassword");
        else writer.WriteBoolean("hasPassword", host.KeyPath is null && AppServices.Vault.Get(ServerSecrets.PasswordId(host)) is not null);
        writer.WriteEndObject();
    }

    // ----- changes -----

    private sealed record Wanted(string? Name, string? Kind, string? Address, int? Port, string? User, List<string>? Tags, string? Notes, string? Password);

    private static Wanted? Read(JsonElement body, out string problem)
    {
        problem = string.Empty;
        string? name = null, kind = null, address = null, user = null, notes = null, password = null;
        int? port = null;
        List<string>? tags = null;
        foreach (JsonProperty field in body.EnumerateObject())
        {
            // A misspelled field must not pass as if it had been done.
            if (!Fields.Contains(field.Name)) return Refuse($"There is no field \"{field.Name}\". There are: {string.Join(", ", Fields)}.", out problem);

            JsonElement value = field.Value;
            if (field.Name == "port")
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number is < 1 or > 65535) return Refuse("port is a number from 1 to 65535.", out problem);
                port = number;
                continue;
            }

            if (field.Name == "tags")
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 30 || value.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String || !Plain(t.GetString()!, 60)))
                    return Refuse("tags is a list of at most 30 short texts.", out problem);
                tags = [.. value.EnumerateArray().Select(t => t.GetString()!.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
                continue;
            }

            if (value.ValueKind != JsonValueKind.String) return Refuse($"{field.Name} is a text.", out problem);
            string text = value.GetString()!;
            switch (field.Name)
            {
                case "name" when Plain(text, 200) && text.Trim().Length > 0: name = text.Trim(); break;
                case "kind": kind = text; break;
                case "address" when IsAddress(text): address = text; break;
                case "user" when Plain(text, 200) && !text.StartsWith('-'): user = text; break;
                case "notes" when text.Length <= 8000: notes = text; break;
                case "password" when text.Length <= 4000: password = text; break;
                default: return Refuse($"That is not a usable {field.Name}.", out problem);
            }
        }

        // A reference would have this computer fetch a secret from its password manager and send it to the server.
        if (password is not null && PasswordManagers.IsReference(password)) return Refuse("A reference to a password manager can only be saved in Elio.", out problem);

        return new Wanted(name, kind, address, port, user, tags, notes, password);

        static Wanted? Refuse(string why, out string said)
        {
            said = why;
            return null;
        }
    }

    private static bool Plain(string text, int longest) => text.Length <= longest && !text.Any(char.IsControl);

    private static bool IsAddress(string text) =>
        text.Length is > 0 and <= 253 && !text.StartsWith('-') && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '%');

    private static ApiReply Add(JsonElement body)
    {
        if (Read(body, out string problem) is not { } wanted) return Bad(problem);
        if (wanted.Name is null || wanted.Address is null) return Bad("A server needs a name and an address.");

        HostKind kind = HostKind.Ssh;
        if (wanted.Kind is not null && !Enum.TryParse(wanted.Kind, ignoreCase: true, out kind) || !Kinds.Contains(kind))
            return Bad("kind is ssh, telnet, rdp, vnc or ftp.");
        if (!string.IsNullOrEmpty(wanted.Password) && !CanKeep()) return NoVault();

        var host = new HostEntry
        {
            Name = wanted.Name,
            Kind = kind,
            Address = wanted.Address,
            Port = wanted.Port ?? kind switch { HostKind.Telnet => 23, HostKind.Rdp => 3389, HostKind.Vnc => 5900, HostKind.Ftp => 21, _ => 22 },
            User = wanted.User ?? string.Empty,
            Tags = wanted.Tags ?? [],
            Notes = string.IsNullOrEmpty(wanted.Notes) ? null : wanted.Notes,
        };
        host.Changed(DateTime.UtcNow);
        if (!string.IsNullOrEmpty(wanted.Password)) AppServices.Vault.Set(ServerSecrets.PasswordId(host), wanted.Password);
        AppServices.Library.Hosts.Add(host);
        Save();
        return ApiReply.Of(writer => Write(writer, host), 201);
    }

    private static ApiReply Change(Guid id, JsonElement body)
    {
        if (Find(id) is not { } host) return NotFound();
        if (Read(body, out string problem) is not { } wanted) return Bad(problem);
        if (wanted.Kind is not null) return Bad("The kind of a server cannot be changed. Delete it and add another.");

        ResolvedHost resolved = ConnectionResolver.Resolve(host, AppServices.Library);
        bool moved = wanted.Address is not null && !wanted.Address.Equals(host.Address, StringComparison.OrdinalIgnoreCase)
            || wanted.Port is int port && port != resolved.Port
            || wanted.User is not null && wanted.User != resolved.User;

        if (moved && (resolved.Identity is not null || HandsOver(host)))
            return ApiReply.Error(409, "change_in_elio", "This server logs in with a shared identity, or is handed more than a password, such as a forward, a script or a folder, so where it goes can only be changed in Elio.");
        if (wanted.Password is not null && (resolved.Identity is not null || host.KeyPath is not null))
            return ApiReply.Error(409, "change_in_elio", "This server logs in with a shared identity or a key file, so it takes no password here.");

        // A vault that is shut may hold a password that would then go to the new place.
        if ((moved && AppServices.Vault.IsLocked) || (wanted.Password is not null && !CanKeep())) return NoVault();

        if (wanted.Name is not null) host.Name = wanted.Name;
        if (wanted.Address is not null) host.Address = wanted.Address;
        if (wanted.Port is int given) host.Port = given;
        if (wanted.User is not null) host.User = wanted.User;
        if (wanted.Tags is not null) host.Tags = wanted.Tags;
        if (wanted.Notes is not null) host.Notes = wanted.Notes.Length == 0 ? null : wanted.Notes;

        if (moved)
        {
            foreach (Guid secret in ServerSecrets.IdsOf(host.Id))
            {
                // A proxy's password goes to the proxy, and the passphrase of a key file never leaves this computer.
                if (secret == ProxySettings.SecretId(host.Id) || (secret == host.Id && host.KeyPath is not null)) continue;
                AppServices.Vault.Remove(secret);
            }
        }

        if (wanted.Password is { Length: > 0 } password) AppServices.Vault.Set(ServerSecrets.PasswordId(host), password);
        else if (wanted.Password is not null) AppServices.Vault.Remove(ServerSecrets.PasswordId(host));

        host.Changed(DateTime.UtcNow);
        Save();
        return ApiReply.Of(writer => Write(writer, host));
    }

    // What a server is given besides its login is not the API's to send somewhere else.
    private static bool HandsOver(HostEntry host) =>
        host.ForwardAgent || host.ForwardX11 || host.UseKerberos || host.Forwards.Count > 0 || host.Environment.Count > 0
        || !string.IsNullOrEmpty(host.LoginScript) || !string.IsNullOrEmpty(host.RemoteCommand)
        || (host.Kind == HostKind.Rdp && !string.IsNullOrEmpty(host.Directory));

    private static ApiReply Delete(Guid id)
    {
        if (Find(id) is null) return NotFound();

        AppServices.Library.Hosts.RemoveAll(h => h.Id == id);
        AppServices.Library.Deleted[id] = DateTime.UtcNow;

        // What a shut vault keeps for it goes when the vault is opened the next time.
        if (!AppServices.Vault.IsLocked)
            foreach (Guid secret in ServerSecrets.IdsOf(id)) AppServices.Vault.Remove(secret);
        Save();
        return ApiReply.Empty;
    }

    private static void Save()
    {
        AppServices.SaveLibrary();
        AppServices.Sync.Schedule();
    }

    private static bool CanKeep() => AppServices.Vault.IsAvailable && !AppServices.Vault.IsLocked;

    // ----- commands -----

    private async Task<ApiReply> RunAsync(Guid id, JsonElement body, CancellationToken cancellation)
    {
        if (!body.TryGetProperty("command", out JsonElement asked) || asked.ValueKind != JsonValueKind.String || asked.GetString() is not { Length: > 0 } command)
            return Bad("Say which command to run.");
        int seconds = body.TryGetProperty("timeout", out JsonElement t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int number) ? Math.Clamp(number, 1, MostSeconds) : DefaultSeconds;

        if (!_running.Wait(0)) return ApiReply.Error(429, "too_many", $"At most {MostAtOnce} commands run at once.");
        try
        {
            var steps = new List<ResolvedHost>();
            ApiReply? refused = null;
            await onWindow(() =>
            {
                if (Find(id) is not { } host) refused = NotFound();
                else if (McpServer.AddToPath(host, AppServices.Library, AppServices.Vault, steps, []) is { } problem) refused = ApiReply.Error(409, "cannot_connect", problem);
            }).ConfigureAwait(false);
            if (refused is not null) return refused;

            Vault vault = AppServices.Vault;
            var fetched = new Dictionary<Guid, string>();
            foreach (ResolvedHost step in steps)
            {
                List<Guid> ids = [step.Host.Id];
                if (step.Identity is { } identity) ids.Add(identity.Id);
                if (step.ProxyOwner is Guid owner) ids.Add(ProxySettings.SecretId(owner));
                foreach (Guid secret in ids)
                {
                    try
                    {
                        if (await PasswordManagers.ResolveStoredAsync(vault.Get(secret), cancellation).ConfigureAwait(false) is string found) fetched[secret] = found;
                    }
                    catch (PasswordManagerException ex)
                    {
                        return ApiReply.Error(409, "cannot_connect", ex.Message);
                    }
                }
            }

            List<SshEndpoint> path = SshEndpoints.ForPath(steps, secret => fetched.TryGetValue(secret, out string? found) ? found : vault.Get(secret));
            for (int i = 0; i < path.Count; i++)
            {
                // Servers lock an account after a few wrong passwords, and a program likes to try again at once.
                if (McpServer.TurnedDownLately(path[i]) is { } said)
                    return ApiReply.Error(409, "login_refused_lately", $"{steps[i].Host.Name} turned down the saved password a short while ago: {said.Why}");
            }

            (SshEndpoint Server, HostKeyInfo Key, HostKeyStatus Status)? unknown = null;
            bool Trusted(SshEndpoint endpoint, HostKeyInfo key)
            {
                HostKeyStatus status = AppServices.KnownHosts.Check(endpoint.Host, endpoint.Port, key.Fingerprint);
                if (status != HostKeyStatus.Trusted) unknown = (endpoint, key, status);
                return status == HostKeyStatus.Trusted;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            CommandResult result = await SshCommandRunner.RunAsync(path, command, Trusted, timeout.Token).ConfigureAwait(false);
            McpServer.NoteRefusal(result.Refused);

            if (unknown is var (server, hostKey, state) && result.ExitCode is null)
            {
                Guid at = steps[Math.Max(0, path.IndexOf(server))].Host.Id;
                return ApiReply.Error(409, state == HostKeyStatus.Changed ? "host_key_changed" : "host_key_unknown",
                    state == HostKeyStatus.Changed
                        ? "The server's key is not the one known for it. Look into why, and accept it in Elio if it is right."
                        : "The server's key is not known yet. If the fingerprint is right, send it to the server's host-key address.",
                    writer =>
                    {
                        writer.WriteString("server", at);
                        writer.WriteString("algorithm", hostKey.Algorithm);
                        writer.WriteString("fingerprint", hostKey.Fingerprint);
                    });
            }

            return ApiReply.Of(writer =>
            {
                writer.WriteStartObject();
                if (result.ExitCode is int code) writer.WriteNumber("exitCode", code);
                else writer.WriteNull("exitCode");
                writer.WriteString("output", Cut(result.Output));
                writer.WriteString("errorOutput", Cut(result.Error));
                writer.WriteBoolean("truncated", result.Output.Length > LongestOutput || result.Error.Length > LongestOutput);
                writer.WriteNumber("seconds", Math.Round(result.Duration.TotalSeconds, 3));
                writer.WriteString("failure", timeout.IsCancellationRequested && result.ExitCode is null ? $"The command did not finish within {seconds} seconds." : result.Failure);
                writer.WriteEndObject();
            });
        }
        finally
        {
            _running.Release();
        }
    }

    private static string Cut(string text) => text.Length > LongestOutput ? text[..LongestOutput] : text;

    // A key that is only unknown may be accepted. One that changed is for a person to look into, in Elio.
    private static ApiReply Trust(Guid id, JsonElement body)
    {
        if (Find(id) is not { Kind: HostKind.Ssh } host) return NotFound();
        if (!body.TryGetProperty("algorithm", out JsonElement a) || a.ValueKind != JsonValueKind.String || a.GetString() is not { Length: > 0 and <= 80 } algorithm
            || !body.TryGetProperty("fingerprint", out JsonElement f) || f.ValueKind != JsonValueKind.String || f.GetString() is not { Length: > 0 and <= 200 } fingerprint)
            return Bad("Send the algorithm and the fingerprint as the run answered them.");

        int port = ConnectionResolver.Resolve(host, AppServices.Library).Port;
        if (AppServices.KnownHosts.Check(host.Address, port, fingerprint) == HostKeyStatus.Changed)
            return ApiReply.Error(409, "host_key_changed", "Another key is known for this server. Accept a changed key in Elio.");

        AppServices.KnownHosts.Trust(host.Address, port, algorithm, fingerprint);
        return ApiReply.Empty;
    }

    private static ApiReply NotFound() => ApiReply.Error(404, "not_found", "There is no such thing.");

    private static ApiReply Bad(string why) => ApiReply.Error(400, "bad_request", why);

    private static ApiReply NoCommands() => ApiReply.Error(403, "no_commands", "This key may not run commands. Make one with --allow-run.");

    private static ApiReply NoVault() => ApiReply.Error(503, "vault_closed", "The vault of the computer that runs Elio is not open, so passwords cannot be kept or removed. Set ELIO_VAULT_PASSWORD or open it in Elio.");
}
