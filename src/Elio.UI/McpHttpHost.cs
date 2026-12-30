using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// Keeps the HTTP MCP server (<see cref="McpHttpServer"/>) in step with Settings: running while Elio is open and the
/// switch is on, on the port chosen there, and stopped otherwise. The secret its address carries is kept in the
/// vault, on this device only: it is never synced, because whoever has it can use whatever the AI switches allow.
/// </summary>
public static class McpHttpHost
{
    private static readonly KeptSecret Kept = new("mcp-http-secret", NewSecret);

    private static readonly Lock Gate = new();
    private static McpHttpServer? _server;
    private static (int Port, bool Network, string Secret)? _running;
    private static bool _started;

    /// <summary>Why the server is not running although it is switched on, such as a port another program holds. Null otherwise.</summary>
    public static string? Problem { get; private set; }

    /// <summary>Raised when it starts, stops, or fails to start.</summary>
    public static event Action? Changed;

    /// <summary>Starts it if it is switched on, and follows Settings from then on. Once per app.</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }

        AppServices.SettingsChanged += Apply;
        Apply();
    }

    /// <summary>Starts, stops or moves the server to match Settings. Does nothing when it already matches.</summary>
    public static void Apply()
    {
        if (OperatingSystem.IsBrowser()) return;

        AppSettings settings = AppServices.Settings;
        (int, bool, string)? wanted = settings.McpHttpEnabled && Secret(create: true) is string secret
            ? (settings.McpHttpPort, settings.McpHttpAllInterfaces, secret)
            : null;

        lock (Gate)
        {
            if (wanted == _running && (wanted is null || _server is not null)) return;

            // Stopping returns at once: the listener closes before anything is waited for.
            if (_server is { } old) _ = old.DisposeAsync().AsTask();
            _server = null;
            _running = wanted;
            Problem = null;

            if (wanted is { } chosen)
            {
                (int port, bool network, string key) = chosen;
                try
                {
                    _server = McpHttpServer.Start(network ? IPAddress.Any : IPAddress.Loopback, port, key);
                }
                catch (SocketException ex)
                {
                    Problem = L.T("AI tools cannot reach Elio over HTTP: port {0} could not be opened ({1}).", port.ToString(CultureInfo.InvariantCulture), ex.Message);
                }
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Whether the server is listening now.</summary>
    public static bool Running
    {
        get
        {
            lock (Gate) return _server is not null;
        }
    }

    /// <summary>
    /// The secret a request has to carry. Made the first time it is asked for with <paramref name="create"/>, and kept
    /// in the vault after that, so the address stays the same from one start to the next.
    /// </summary>
    public static string? Secret(bool create) => Kept.Get(create);

    /// <summary>Makes a new secret, so the old address stops working at once, and moves the server to it.</summary>
    public static void RenewSecret()
    {
        Kept.Renew();
        Apply();
    }

    /// <summary>The address on this device, with the secret in it, for a tool that takes no headers.</summary>
    public static string Address(int port, string secret) =>
        $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}{McpHttpServer.Path}/{secret}";

    /// <summary>The port in a box, if it is one: a whole number from 1 to 65535.</summary>
    public static int? ParsePort(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535 ? port : null;

    // 32 random bytes, written in hex so it can stand in an address as it is.
    internal static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
