using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Media;
using Elio.Remote;
using Elio.UI;

[assembly: SupportedOSPlatform("browser")]

internal static partial class Program
{
    // Narrower than this and the window is laid out as on a phone.
    private const int PhoneWidth = 700;

    private static readonly HttpClient Server = new();

    /// <param name="args">The address the page was loaded from, and the width of the browser's window.</param>
    private static async Task Main(string[] args)
    {
        try
        {
            var page = new Uri(args[0]);
            Server.BaseAddress = new Uri(page, "./");

            // Read once, by what comes after.
            Environment.SetEnvironmentVariable("ELIO_DATA_DIR", "/elio");
            if (int.TryParse(args[1], CultureInfo.InvariantCulture, out int width) && width < PhoneWidth)
                Environment.SetEnvironmentVariable("ELIO_MOBILE_UI", "1");

            var client = new RemoteClient(cancellation => DialAsync(page, cancellation));
            client.Refused += Reload;
            await client.StartAsync(CancellationToken.None);
            await WebMirror.PrepareAsync(client, CancellationToken.None);

            // Nothing of AppServices before this: its first use reads the files, which are only now there.
            AppServices.SaveToDevice = static (name, content) => Save(name, content);

            // Before the first window, which is where the shortcuts are looked up.
            DeviceKeyboard.Mac = OnApple();

            // A browser lends a page no fonts of the system, so a character the one in use lacks, such as an arrow, is looked
            // for in the font that comes with the app.
            var fonts = new FontManagerOptions { FontFallbacks = [new FontFallback { FontFamily = new FontFamily("avares://Elio.UI/Fonts#JetBrains Mono") }] };
            await AppBuilder.Configure<App>().With(fonts).LogToTrace().StartBrowserAppAsync("out");
            Say(string.Empty);
            WebMirror.Watch();
        }
        catch (UnauthorizedAccessException)
        {
            Reload();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Say("Elio could not start: " + ex.Message);
        }
    }

    private static async Task<WebSocket> DialAsync(Uri page, CancellationToken cancellation)
    {
        var address = new UriBuilder(new Uri(page, "ws")) { Scheme = page.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" };
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(address.Uri, cancellation);
            return socket;
        }
        catch (WebSocketException)
        {
            socket.Dispose();

            // A browser is not told why a WebSocket was turned away. Asking for a file says whether it is the login.
            using var request = new HttpRequestMessage(HttpMethod.Get, "main.js");
            using HttpResponseMessage answer = await Server.SendAsync(request, cancellation);
            if (answer.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException();
            throw;
        }
    }

    [JSImport("globalThis.elioSave")]
    private static partial void Save(string name, [JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> content);

    [JSImport("globalThis.elioOnApple")]
    private static partial bool OnApple();

    [JSImport("globalThis.location.reload")]
    private static partial void Reload();

    [JSImport("globalThis.elioSay")]
    private static partial void Say(string text);
}
