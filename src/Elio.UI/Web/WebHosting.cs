using System.Net;
using System.Net.Sockets;
using Elio.Core;
using Elio.Remote;

namespace Elio.UI;

/// <summary>The web version, as this program serves it: its files, who may log in, and the server.</summary>
public static class WebHosting
{
    private static readonly SemaphoreSlim Turn = new(1, 1);
    private static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(10);
    private static WebServer? _server;
    private static WebLogin? _login;
    private static (IPAddress, int, string)? _running;

    public static WebLogin Login => _login ??= new WebLogin(Path.Combine(ElioPaths.DataDirectory, "web-login.json"));

    /// <summary>The keys of the API. With none made, there is no API.</summary>
    public static ApiKeys ApiKeys { get; } = new(Path.Combine(ElioPaths.DataDirectory, "api-keys.json"));

    /// <summary>The files a browser is given. No download of Elio carries them; they are fetched when first wanted.</summary>
    public static WebPackage Package { get; } = new(Path.Combine(ElioPaths.DataDirectory, "web"), UpdateCheck.Running ?? new Version(0, 1, 0));

    /// <summary>Where a browser on this computer finds it, while it is served.</summary>
    public static string? Address => _server is null ? null : $"http://127.0.0.1:{_server.Port}/";

    /// <summary>Why it is not served although it should be.</summary>
    public static string? Problem { get; private set; }

    /// <summary>Whether its files are being downloaded.</summary>
    public static bool Fetching { get; private set; }

    private static bool _started;

    /// <summary>Serves it if it is switched on, and follows Settings from then on. Once per app.</summary>
    public static void Start()
    {
        if (_started || OperatingSystem.IsBrowser()) return;

        _started = true;
        AppServices.SettingsChanged += () => _ = ApplyAsync();
        _ = ApplyAsync();
    }

    /// <summary>Raised when it starts or stops being served, or begins to be downloaded.</summary>
    public static event Action? Changed;

    /// <summary>Starts, stops or moves the server to match the settings. Does nothing when it already matches.</summary>
    public static async Task ApplyAsync()
    {
        if (OperatingSystem.IsBrowser()) return;

        AppSettings settings = AppServices.Settings;
        if (!settings.WebEnabled)
        {
            await StopAsync();
            Problem = null;
            Changed?.Invoke();
            return;
        }

        try
        {
            await StartAsync(IPAddress.Loopback, settings.WebPort, Names(settings.WebPublicHosts), a => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(a).GetTask(), CancellationToken.None);
            Problem = null;
        }
        catch (Exception ex) when (ex is WebPackageException or SocketException or IOException or UnauthorizedAccessException)
        {
            Problem = ex is SocketException ? L.T("Port {0} cannot be used: {1}", settings.WebPort, ex.Message) : ex.Message;
        }

        Changed?.Invoke();
    }

    /// <summary>Names as they are typed in one box, separated by commas or spaces.</summary>
    public static string[] Names(string? typed) =>
        (typed ?? string.Empty).Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Fetches the files if they are not here, and serves them.</summary>
    /// <param name="onWindow">Does something where the data is changed, and returns when that is done.</param>
    /// <exception cref="WebPackageException">The files could not be had.</exception>
    /// <exception cref="SocketException">The port could not be had.</exception>
    /// <param name="runsPrograms">Lets browsers open shells and run proxy commands here, whatever the settings say.</param>
    public static async Task StartAsync(IPAddress address, int port, string[] publicHosts, Func<Action, Task> onWindow, CancellationToken cancellation, bool runsPrograms = false)
    {
        await Turn.WaitAsync(cancellation);
        try
        {
            var wanted = (address, port, string.Join(",", publicHosts));
            if (_server is not null && _running == wanted) return;

            if (_server is not null) await _server.DisposeAsync();
            _server = null;

            string? root = Package.Ready;
            if (root is null)
            {
                Fetching = true;
                Changed?.Invoke();
                try
                {
                    root = await Package.FetchAsync(FetchAsync, UpdateSignature.TrustedKeys, cancellation);
                }
                finally
                {
                    Fetching = false;
                }
            }

            var services = new RemoteServices
            {
                Connector = AppServices.Connect,
                ScreenDecoders = WorkspaceView.Decoders,
                Secret = WebHostData.Kept,
                IsSavedKeyFile = async path =>
                {
                    bool saved = false;
                    await onWindow(() => saved = AppServices.Library.Hosts.Any(host => host.KeyPath == path));
                    return saved;
                },
                Data = new WebHostData(onWindow, () => runsPrograms || AppServices.Settings.WebRunsPrograms),
                RunsProgramsHere = () => runsPrograms || AppServices.Settings.WebRunsPrograms,
            };
            _server = WebServer.Start(new WebServerOptions { Address = address, Port = port, Root = root, PublicHosts = publicHosts, Api = new WebHostApi(onWindow), ApiKeys = ApiKeys }, Login,
                (socket, stop) => ServeAwakeAsync(services, socket, stop));
            _running = wanted;
        }
        finally
        {
            Turn.Release();
        }
    }

    public static async Task StopAsync()
    {
        await Turn.WaitAsync();
        try
        {
            if (_server is null) return;

            await _server.DisposeAsync();
            _server = null;
        }
        finally
        {
            Turn.Release();
        }
    }

    // A phone keeps its processor running for as long as a browser is connected, with the screen off if it is. What
    // keeps it awake lets go by itself after some minutes, so it is taken again while the browser stays.
    private static async Task ServeAwakeAsync(RemoteServices services, System.Net.WebSockets.WebSocket socket, CancellationToken stop)
    {
        if (AppServices.KeepAwake is not { } keepAwake)
        {
            await RemoteTabs.ServeAsync(services, socket, stop);
            return;
        }

        using var ended = new CancellationTokenSource();
        Task serving = RemoteTabs.ServeAsync(services, socket, stop);
        while (!serving.IsCompleted)
        {
            // Not the token that stops the server: once that is cancelled the delay would return at once, over and over.
            using IDisposable awake = keepAwake();
            await Task.WhenAny(serving, Task.Delay(TimeSpan.FromMinutes(5), ended.Token));
        }

        await ended.CancelAsync();
        await serving;
    }

    private static async Task<byte[]> FetchAsync(Uri from, long most, CancellationToken cancellation)
    {
        using var client = new HttpClient { Timeout = DownloadLimit, MaxResponseContentBufferSize = Math.Max(1, most) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Elio");
        return await client.GetByteArrayAsync(from, cancellation);
    }
}
