using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elio.Core;

namespace Elio.Remote;

public sealed class WebServerOptions
{
    /// <summary>Where to listen. This computer only, unless the user says otherwise.</summary>
    public IPAddress Address { get; init; } = IPAddress.Loopback;

    public int Port { get; init; }

    /// <summary>The folder with the files a browser is given (see <see cref="WebPackage"/>).</summary>
    public required string Root { get; init; }

    /// <summary>
    /// Names under which a tunnel or a proxy brings browsers here, such as "elio.example.com". A request for any
    /// other name is turned away, so that a page elsewhere cannot reach this server by pointing its own name at it.
    /// </summary>
    public IReadOnlyCollection<string> PublicHosts { get; init; } = [];

    /// <summary>What answers programs under <c>/api/v1</c>, for those with one of <see cref="ApiKeys"/>. Null for none.</summary>
    public IWebApi? Api { get; init; }

    public ApiKeys? ApiKeys { get; init; }
}

/// <summary>
/// Serves Elio to browsers: a page to log in on, then the web version's files, then one WebSocket per tab over
/// which the tab asks for connections. A small HTTP server of its own on a socket, as the MCP server has, since it
/// has to work on a phone. It speaks plain HTTP: it listens on this computer only, and what reaches it from
/// elsewhere comes through a tunnel or a proxy that gives the outside world HTTPS.
/// </summary>
public sealed class WebServer : IAsyncDisposable
{
    private const string Cookie = "elio_session";
    private const int MaxBodyBytes = 4 * 1024;
    private const int MaxApiBodyBytes = 64 * 1024;
    private const string ApiPath = "/api/v1/";
    private const int MaxConnections = 96;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    // How long a connection that no logged-in browser has used may last, whatever it is doing.
    private static readonly TimeSpan StrangerLifetime = TimeSpan.FromMinutes(1);

    // The web version is compiled code, which a browser only runs where it is allowed to. Nothing is loaded from
    // anywhere else, and no other page may show this one in a frame.
    private const string Policy = "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; font-src 'self' data:; worker-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    private readonly TcpListener _listener;
    private readonly WebServerOptions _options;
    private readonly WebLogin _login;
    private readonly Func<WebSocket, CancellationToken, Task> _serve;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connections = new(MaxConnections, MaxConnections);
    private readonly string _root;

    // Connections no logged-in browser has used yet, the oldest first. When every place is taken, that one makes room:
    // somebody who only knows the address must not be able to keep the owner out by holding them all.
    private readonly LinkedList<TcpClient> _strangers = new();
    private Task _accepting = Task.CompletedTask;

    private WebServer(TcpListener listener, WebServerOptions options, WebLogin login, Func<WebSocket, CancellationToken, Task> serve)
    {
        (_listener, _options, _login, _serve) = (listener, options, login, serve);
        _root = Path.GetFullPath(options.Root);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Starts listening. Throws a <see cref="SocketException"/> if the port cannot be had.</summary>
    /// <param name="serve">What serves one tab, for as long as its connection lasts.</param>
    public static WebServer Start(WebServerOptions options, WebLogin login, Func<WebSocket, CancellationToken, Task> serve)
    {
        var listener = new TcpListener(options.Address, options.Port);
        listener.Start();
        var server = new WebServer(listener, options, login, serve);
        server._accepting = server.AcceptAsync();
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;

        _stop.Cancel();
        _listener.Stop();
        await _accepting.ConfigureAwait(false);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (_stop.IsCancellationRequested) return;
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            if (!_connections.Wait(0) && !await MakeRoomAsync().ConfigureAwait(false))
            {
                client.Dispose();
                continue;
            }

            lock (_strangers) _strangers.AddLast(client);
            _ = ServeAsync(client);
        }
    }

    private async Task<bool> MakeRoomAsync()
    {
        TcpClient? oldest;
        lock (_strangers)
        {
            oldest = _strangers.First?.Value;
            if (oldest is null) return false;
            _strangers.RemoveFirst();
        }

        // Closing it ends what serves it, which gives its place back.
        oldest.Dispose();
        return await _connections.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                var reader = new SmallHttp.Reader(stream);
                using var stranger = new CancellationTokenSource(StrangerLifetime);
                using CancellationTokenRegistration expiring = stranger.Token.Register(client.Dispose);
                bool local = client.Client.RemoteEndPoint is IPEndPoint from && IPAddress.IsLoopback(from.Address);
                while (!_stop.IsCancellationRequested)
                {
                    SmallHttp.Head? head;
                    byte[] body;
                    ApiKey? key;
                    try
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        idle.CancelAfter(IdleTimeout);
                        head = await reader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                        if (head is null) break;

                        // Looked at before the body is read: only a program with a key may send a large one.
                        key = head.Path.StartsWith(ApiPath, StringComparison.Ordinal) ? _options.ApiKeys?.Find(Bearer(head)) : null;
                        body = await reader.ReadBodyAsync(head, key is null ? MaxBodyBytes : MaxApiBodyBytes, idle.Token).ConfigureAwait(false);
                    }
                    catch (SmallHttp.RefusedException refused)
                    {
                        await SayAsync(stream, refused.Status, refused.Message, keepOpen: false).ConfigureAwait(false);
                        break;
                    }

                    if (key is not null || _login.Knows(Token(head)))
                    {
                        stranger.CancelAfter(Timeout.InfiniteTimeSpan);
                        lock (_strangers) _strangers.Remove(client);
                    }

                    if (!await RespondAsync(stream, head, body, local, key).ConfigureAwait(false)) break;
                }

                if (client.Client is { } socket) await SmallHttp.CloseGentlyAsync(socket, stream).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or WebSocketException)
        {
            // The other end went away, or was too slow, or the server is stopping.
        }
        finally
        {
            lock (_strangers) _strangers.Remove(client);
            _connections.Release();
        }
    }

    /// <returns>Whether the connection may carry another request.</returns>
    private async Task<bool> RespondAsync(Stream stream, SmallHttp.Head head, byte[] body, bool local, ApiKey? key)
    {
        if (head.Header("Host") is not { } host || !IsOurName(host))
        {
            await SayAsync(stream, 421, "This address is not one Elio was told to answer to.", keepOpen: false).ConfigureAwait(false);
            return false;
        }

        // The API knows nothing of cookies or pages: a key opens it, and nothing else.
        if (head.Path.StartsWith(ApiPath, StringComparison.Ordinal)) return await ApiAsync(stream, head, body, key).ConfigureAwait(false);

        // A tunnel or proxy on this computer says whether the browser reached it over HTTPS. Nobody else is believed.
        bool secure = local && head.Header("X-Forwarded-Proto")?.Equals("https", StringComparison.OrdinalIgnoreCase) == true;
        string? origin = head.Header("Origin");
        bool sameOrigin = origin is null || IsOrigin(origin, host);
        string? token = Token(head);
        string path = head.Path;

        if (path == "/ws")
        {
            // A browser always says where a WebSocket comes from, and only this server's own pages may open one.
            if (origin is null || !sameOrigin) return await RefuseAsync(stream, 403, "Not from this page.").ConfigureAwait(false);
            if (!_login.Knows(token)) return await RefuseAsync(stream, 401, "Log in first.").ConfigureAwait(false);
            await UpgradeAsync(stream, head, token!).ConfigureAwait(false);
            return false;
        }

        if (head.Method == "POST")
        {
            if (!sameOrigin) return await RefuseAsync(stream, 403, "Not from this page.").ConfigureAwait(false);
            if (head.Header("Content-Type")?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
                return await RefuseAsync(stream, 415, "The body has to be JSON.").ConfigureAwait(false);
            return await PostAsync(stream, head, path, body, token, secure).ConfigureAwait(false);
        }

        if (head.Method != "GET") return await RefuseAsync(stream, 405, "Only GET and POST are served here.").ConfigureAwait(false);

        switch (path)
        {
            case "/icon.svg":
                await SendAsync(stream, head, "image/svg+xml", LoginPage.Icon, []).ConfigureAwait(false);
                return head.KeepOpen;
            case "/favicon.ico":
                await SendAsync(stream, head, "image/x-icon", LoginPage.Favicon, []).ConfigureAwait(false);
                return head.KeepOpen;
            case "/login.js":
                await SendAsync(stream, head, "text/javascript; charset=utf-8", Encoding.UTF8.GetBytes(LoginPage.Script), []).ConfigureAwait(false);
                return head.KeepOpen;
            case "/" when !_login.Knows(token):
            case "/login":
                await SendAsync(stream, head, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(LoginPage.Html(_login.HasPassword)), []).ConfigureAwait(false);
                return head.KeepOpen;
        }

        // The web version itself is for those who are logged in: there is nothing for anyone else to do with it.
        if (!_login.Knows(token)) return await RefuseAsync(stream, 401, "Log in first.").ConfigureAwait(false);
        return await FileAsync(stream, head, path).ConfigureAwait(false);
    }

    private async Task<bool> ApiAsync(Stream stream, SmallHttp.Head head, byte[] body, ApiKey? key)
    {
        if (_options.Api is not { } api || _options.ApiKeys is not { List.Count: > 0 }) return await RefuseAsync(stream, 404, "There is nothing here.").ConfigureAwait(false);

        ApiReply reply;
        bool keepOpen = false;
        if (head.Header("Origin") is not null)
        {
            // A key in a page is a key anyone can read there.
            reply = ApiReply.Error(403, "from_a_page", "The API is for programs on a server, not for web pages.");
        }
        else if (key is null)
        {
            reply = ApiReply.Error(401, "no_key", "Send a key of the API: Authorization: Bearer elio_...");
        }
        else if (body.Length > 0 && head.Header("Content-Type")?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            reply = ApiReply.Error(415, "not_json", "The body has to be JSON.");
        }
        else
        {
            int query = head.Target.IndexOf('?');
            var request = new ApiRequest(head.Method, head.Path[(ApiPath.Length - 1)..], query < 0 ? string.Empty : head.Target[(query + 1)..], body, key.RunsCommands);
            try
            {
                reply = await api.HandleAsync(request, _stop.Token).ConfigureAwait(false);
                keepOpen = head.KeepOpen;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                // What went wrong may name files or addresses of this computer, so only its kind is said.
                reply = ApiReply.Error(500, "failed", "Elio could not do that: " + ex.GetType().Name);
            }
        }

        (string, string)[] headers = reply.Status == 401 ? [.. Guards(), ("WWW-Authenticate", "Bearer")] : Guards();
        await SmallHttp.WriteAsync(stream, reply.Status, reply.Json.Length > 0 ? "application/json" : null, reply.Json, keepOpen, headers, _stop.Token).ConfigureAwait(false);
        return keepOpen;
    }

    private static string? Bearer(SmallHttp.Head head) =>
        head.Header("Authorization") is { } value && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : null;

    private async Task<bool> PostAsync(Stream stream, SmallHttp.Head head, string path, byte[] body, string? token, bool secure)
    {
        string? password = null, code = null;
        if (body.Length > 0)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    password = document.RootElement.TryGetProperty("password", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    code = document.RootElement.TryGetProperty("code", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                }
            }
            catch (JsonException)
            {
                return await RefuseAsync(stream, 400, "The body is not JSON.").ConfigureAwait(false);
            }
        }

        string name = head.Header("User-Agent") ?? string.Empty;
        WebLoginResult result;
        string? given;
        switch (path)
        {
            case "/api/login" when password is not null:
                result = _login.LogIn(password, name, out given);
                break;
            case "/api/setup" when password is not null && code is not null:
                result = _login.SetUp(code, password, name, out given);
                break;
            case "/api/logout":
                if (token is not null) _login.LogOut(token);
                await SmallHttp.WriteAsync(stream, 204, null, default, head.KeepOpen, [.. Guards(), ("Set-Cookie", SetCookie(string.Empty, secure, 0))], _stop.Token).ConfigureAwait(false);
                return head.KeepOpen;
            default:
                return await RefuseAsync(stream, 404, "There is nothing here.").ConfigureAwait(false);
        }

        if (result != WebLoginResult.Done)
        {
            int status = result switch { WebLoginResult.Wait => 429, WebLoginResult.TooShort => 400, _ => 401 };
            string said = result switch
            {
                WebLoginResult.Wait => L.T("Too many attempts. Wait a while and try again."),
                WebLoginResult.TooShort => L.T("Use at least {0} characters.", WebLogin.MinPasswordLength),
                _ => code is null ? L.T("That password is not right.") : L.T("That code is not right, or it is too old."),
            };
            await SayAsync(stream, status, said, head.KeepOpen).ConfigureAwait(false);
            return head.KeepOpen;
        }

        await SmallHttp.WriteAsync(stream, 204, null, default, head.KeepOpen, [.. Guards(), ("Set-Cookie", SetCookie(given!, secure, 30 * 24 * 60 * 60))], _stop.Token).ConfigureAwait(false);
        return head.KeepOpen;
    }

    private static string SetCookie(string value, bool secure, int seconds) =>
        $"{Cookie}={value}; Path=/; HttpOnly; SameSite=Strict; Max-Age={seconds}" + (secure ? "; Secure" : string.Empty);

    private static string? Token(SmallHttp.Head head)
    {
        foreach (string part in (head.Header("Cookie") ?? string.Empty).Split(';', StringSplitOptions.TrimEntries))
            if (part.StartsWith(Cookie + "=", StringComparison.Ordinal))
                return part[(Cookie.Length + 1)..];
        return null;
    }

    private bool IsOurName(string host)
    {
        // The port is whatever the browser reached: behind a tunnel it is the tunnel's.
        string name = host;
        if (name.StartsWith('['))
        {
            int end = name.IndexOf(']');
            if (end > 0) name = name[..(end + 1)];
        }
        else if (name.LastIndexOf(':') is int colon and > 0) name = name[..colon];

        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name is "127.0.0.1" or "[::1]"
            || _options.PublicHosts.Contains(name, StringComparer.OrdinalIgnoreCase)
            || (IPAddress.TryParse(name, out IPAddress? address) && !_options.Address.Equals(IPAddress.Loopback) && address.Equals(_options.Address));
    }

    private static bool IsOrigin(string origin, string host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" && uri.Authority.Equals(host, StringComparison.OrdinalIgnoreCase);

    private async Task UpgradeAsync(Stream stream, SmallHttp.Head head, string token)
    {
        if (head.Header("Upgrade")?.Equals("websocket", StringComparison.OrdinalIgnoreCase) != true
            || head.Header("Sec-WebSocket-Version") != "13" || head.Header("Sec-WebSocket-Key") is not { Length: 24 } key)
        {
            await SayAsync(stream, 426, "This address takes a WebSocket.", keepOpen: false).ConfigureAwait(false);
            return;
        }

        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token).ConfigureAwait(false);

        using WebSocket socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20) });
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);

        // A browser that is logged out, here or from the settings, loses what it has open.
        void Check()
        {
            if (!_login.Knows(token)) gone.Cancel();
        }

        _login.Changed += Check;
        try
        {
            await _serve(socket, gone.Token).ConfigureAwait(false);
        }
        finally
        {
            _login.Changed -= Check;
        }
    }

    private async Task<bool> FileAsync(Stream stream, SmallHttp.Head head, string path)
    {
        string relative = Uri.UnescapeDataString(path).TrimStart('/');
        if (relative.Length == 0) relative = "index.html";
        string file = Path.GetFullPath(Path.Combine(_root, relative));
        if (!file.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative.Contains('\0') || (!File.Exists(file) && !File.Exists(file + ".br")))
            return await RefuseAsync(stream, 404, "There is nothing here.").ConfigureAwait(false);

        var extra = new List<(string, string)>();

        // Packed once when the files were built, and much smaller than as they are.
        if (head.Header("Accept-Encoding")?.Contains("br", StringComparison.Ordinal) == true && File.Exists(file + ".br"))
        {
            extra.Add(("Content-Encoding", "br"));
            extra.Add(("Vary", "Accept-Encoding"));
        }

        // A release carries most files only packed, and whoever does not take them like that gets them unpacked here.
        string served = extra.Count > 0 || !File.Exists(file) ? file + ".br" : file;
        bool unpack = extra.Count == 0 && served != file;
        var info = new FileInfo(served);
        string tag = $"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"";
        extra.Add(("ETag", tag));

        // Kept by the browser, and asked about each time, so that a new version of Elio is taken at once.
        extra.Add(("Cache-Control", "no-cache, private"));
        if (head.Header("If-None-Match") == tag)
        {
            await SmallHttp.WriteAsync(stream, 304, null, default, head.KeepOpen, [.. Guards(), .. extra], _stop.Token).ConfigureAwait(false);
            return head.KeepOpen;
        }

        byte[] bytes = await File.ReadAllBytesAsync(served, _stop.Token).ConfigureAwait(false);
        if (unpack)
        {
            using var unpacked = new MemoryStream();
            using (var packed = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress))
                await packed.CopyToAsync(unpacked, _stop.Token).ConfigureAwait(false);
            bytes = unpacked.ToArray();
        }

        await SendAsync(stream, head, TypeOf(file), bytes, extra).ConfigureAwait(false);
        return head.KeepOpen;
    }

    private static string TypeOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json",
        ".wasm" => "application/wasm",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        ".ttf" => "font/ttf",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    private static (string, string)[] Guards() =>
        [("Content-Security-Policy", Policy), ("X-Content-Type-Options", "nosniff"), ("Referrer-Policy", "no-referrer"), ("Cross-Origin-Resource-Policy", "same-origin")];

    private Task SendAsync(Stream stream, SmallHttp.Head head, string type, byte[] body, IEnumerable<(string, string)> extra) =>
        SmallHttp.WriteAsync(stream, 200, type, body, head.KeepOpen, [.. Guards(), .. extra], _stop.Token);

    private Task SayAsync(Stream stream, int status, string message, bool keepOpen) =>
        SmallHttp.WriteAsync(stream, status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message + "\n"), keepOpen, Guards(), _stop.Token);

    private async Task<bool> RefuseAsync(Stream stream, int status, string message)
    {
        await SayAsync(stream, status, message, keepOpen: false).ConfigureAwait(false);
        return false;
    }
}
