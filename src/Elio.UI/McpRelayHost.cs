using Elio.Core;

namespace Elio.UI;

/// <summary>
/// Keeps the connection to the server that passes AI tools along (<see cref="McpRelayClient"/>) in step with Settings:
/// there while Elio is open and the switch is on, and gone otherwise. The key that makes this device's address its own,
/// and the secret the address ends in, are kept in the vault on this device only and are never synced.
/// </summary>
public static class McpRelayHost
{
    private static readonly KeptSecret Key = new("mcp-relay-key", McpRelayClient.NewKey);
    private static readonly KeptSecret Secret = new("mcp-relay-secret", McpHttpHost.NewSecret);

    private static readonly Lock Gate = new();
    private static McpRelayClient? _client;
    private static (Uri Server, string Key, string Secret)? _running;
    private static bool _started;

    // Where Localtonet runs its copy of the open-source server. An address of its own and not the sync server's, so that it
    // can be moved without every AI tool having to be given a new one.
    public static string DefaultServer => Environment.GetEnvironmentVariable("ELIO_MCP_URL") is { Length: > 0 } custom ? custom : "https://mcp.elio.sh";

    /// <summary>Whether AI tools can reach Elio this way right now.</summary>
    public static bool Connected
    {
        get
        {
            lock (Gate) return _client?.Connected == true;
        }
    }

    /// <summary>Why not, if a try to connect failed.</summary>
    public static string? Problem
    {
        get
        {
            if (AppServices.Settings.McpRelayEnabled && ServerFor(AppServices.Settings.McpRelayServer) is null) return NotAServer;
            lock (Gate) return _client?.Problem;
        }
    }

    /// <summary>Raised, on any thread, when it connects, is cut off, or cannot connect.</summary>
    public static event Action? Changed;

    /// <summary>Connects if it is switched on, and follows Settings from then on. Once per app.</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }

        AppServices.SettingsChanged += Apply;

        // A phone that comes back into view has often changed networks meanwhile, and so has a computer that was asleep.
        AppServices.CameToForeground += Nudge;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => Nudge();
        Apply();
    }

    /// <summary>Connects, disconnects or moves to another server to match Settings. Does nothing when it already matches.</summary>
    public static void Apply()
    {
        if (OperatingSystem.IsBrowser()) return;

        (Uri, string, string)? wanted =
            AppServices.Settings.McpRelayEnabled
            && ServerFor(AppServices.Settings.McpRelayServer) is Uri chosen
            && Key.Get(create: true) is string key
            && Secret.Get(create: true) is string secret
                ? (chosen, key, secret)
                : null;

        lock (Gate)
        {
            if (wanted == _running) return;

            // Not waited for: it says goodbye in its own time, and the server lets a new connection take its place anyway.
            if (_client is { } old) _ = old.DisposeAsync().AsTask();
            _running = wanted;
            _client = wanted is var (server, deviceKey, deviceSecret) ? McpRelayClient.Start(server, deviceKey, deviceSecret, changed: () => Changed?.Invoke()) : null;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// The server to use, given what is written in Settings for it: that one, or the sync server where the user runs their
    /// own, since it does this too, or Elio's. Null if what is written is no address: using another server than the one
    /// meant would hand it what was to stay with the user's own.
    /// </summary>
    public static Uri? ServerFor(string? chosen)
    {
        if (!string.IsNullOrWhiteSpace(chosen)) return IsServer(chosen, out Uri? own) ? own : null;

        Uri? sync = AppServices.Sync.Server;
        return sync is not null && sync != new Uri(SyncCoordinator.DefaultServer) && sync.Scheme is "https" or "http" ? sync : new Uri(DefaultServer);
    }

    /// <summary>Whether text is the address of a server, as it is written in Settings. Without https:// or http:// it is taken to be https.</summary>
    public static bool IsServer(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? server)
    {
        server = null;
        string address = text?.Trim() ?? string.Empty;
        if (address.Length == 0) return false;
        if (!address.Contains("://", StringComparison.Ordinal)) address = "https://" + address;

        // With the slash, what is asked for is looked up below a folder the server may be published under, not beside it.
        return Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out server) && server.Scheme is "https" or "http";
    }

    /// <summary>What to say about a server address that is none.</summary>
    public static string NotAServer => L.T("What is written for the server is not an address. It looks like https://elio.example.com.");

    /// <summary>The address to give an AI tool. Null if there is no such server, or no secret yet and <paramref name="create"/> does not ask for one.</summary>
    public static string? Address(string? chosenServer, bool create) =>
        ServerFor(chosenServer) is Uri server && Key.Get(create) is string key && Secret.Get(create) is string secret ? McpRelayClient.Address(server, key, secret) : null;

    /// <summary>The address and the secret apart, for a tool that can send a header. Null as for <see cref="Address"/>.</summary>
    public static (string Address, string Secret)? AddressAndSecret(bool create) =>
        ServerFor(AppServices.Settings.McpRelayServer) is Uri server && Key.Get(create) is string key && Secret.Get(create) is string secret ? (McpRelayClient.Address(server, key), secret) : null;

    /// <summary>Makes a new secret, so the old address stops working at once, and connects with it.</summary>
    public static void RenewSecret()
    {
        Secret.Renew();
        Apply();
    }

    private static void Nudge()
    {
        lock (Gate) _client?.Nudge();
    }
}
