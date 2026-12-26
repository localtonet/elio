using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Connections;

/// <summary>A running helper and the way to it. Disposing it takes the tunnel down, which ends the helper.</summary>
public sealed class MacScreenLink(Stream stream, string token, IDisposable carrier, string home = "") : IDisposable
{
    public Stream Stream { get; } = stream;
    public string Token { get; } = token;
    public string Home { get; } = home;

    public void Dispose()
    {
        Stream.Dispose();
        carrier.Dispose();
    }
}

/// <summary>
/// Puts Elio's screen helper on a Mac over SSH, starts it in the session on the Mac's screen and tunnels to it.
/// The helper listens on the Mac alone and wants a token written into a folder only this account can read.
/// </summary>
public static class MacScreenLauncher
{
    private const string Folder = "Library/Application Support/Elio/desktop-host";
    private const string App = "Elio Desktop Host.app";

    private static readonly Lazy<byte[]?> Embedded = new(() =>
    {
        using Stream? resource = typeof(MacScreenLauncher).Assembly.GetManifestResourceStream("Elio.MacHost.zip");
        if (resource is null) return null;
        var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    });

    /// <summary>The helper, zipped. Null in a build made without it.</summary>
    public static byte[]? Helper => Embedded.Value;

    public static async Task<MacScreenLink> StartAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, CancellationToken cancellation)
    {
        byte[] helper = Helper ?? throw new InvalidOperationException(L.T("This build of Elio does not carry the helper for a Mac."));
        string version = Convert.ToHexString(SHA256.HashData(helper))[..16];
        string id = RandomNumberGenerator.GetHexString(12, lowercase: true);
        string token = RandomNumberGenerator.GetHexString(48, lowercase: true);

        SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        TcpClient? client = null;
        try
        {
            string found = await RunAsync(chain, $"""
                [ "$(uname -s)" = Darwin ] || exit 3
                D="$HOME/{Folder}"
                mkdir -p "$D/run" "$D/clip" && chmod 700 "$D" "$D/run" "$D/clip" || exit 4
                find "$D/clip" -mindepth 1 -maxdepth 1 -mtime +1 2>/dev/null | while read -r old; do rm -rf "$old"; done
                printf "%s\n" "$HOME"
                [ -d "$D/{App}" ] && cat "$D/version" 2>/dev/null
                exit 0
                """, cancellation).ConfigureAwait(false);
            string[] lines = found.Split('\n', 2);
            (string home, string installed) = (lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : string.Empty);

            if (installed != version) await UploadAsync(chain, helper, $"{Folder}/helper.zip", cancellation).ConfigureAwait(false);
            await UploadAsync(chain, Encoding.ASCII.GetBytes(token), $"{Folder}/run/{id}.token", cancellation).ConfigureAwait(false);

            string said = await RunAsync(chain, $"""
                D="$HOME/{Folder}"
                cd "$D" || exit 4
                if [ -f helper.zip ]; then
                  rm -rf "{App}" && /usr/bin/ditto -x -k helper.zip . && rm helper.zip && printf %s {version} > version || exit 5
                fi
                R="$D/run/{id}"
                /usr/bin/open -n --stdout "$R.log" --stderr "$R.log" "$D/{App}" --args --token-file "$R.token" --port-file "$R.port"{Options(wish)} || exit 6
                i=0
                while [ ! -s "$R.port" ] && [ $i -lt 100 ]; do sleep 0.1; i=$((i+1)); done
                if [ -s "$R.port" ]; then cat "$R.port"; else cat "$R.log" 2>/dev/null; fi
                rm -f "$R.port" "$R.log"
                """, cancellation).ConfigureAwait(false);

            // The port is the last thing said: a device sends what a command warns of along with what it answers.
            if (!int.TryParse(said.Trim().Split('\n')[^1].Trim(), out int port) || port is < 1 or > 65535) throw new InvalidOperationException(NotStarted(said));

            var tunnel = new ForwardedPortLocal("127.0.0.1", "127.0.0.1", (uint)port);
            chain.Last.AddForwardedPort(tunnel);
            tunnel.Start();

            client = new TcpClient { NoDelay = true };
            await client.ConnectAsync("127.0.0.1", (int)tunnel.BoundPort, cancellation).ConfigureAwait(false);
            return new MacScreenLink(client.GetStream(), token, new Carrier(client, chain), home);
        }
        catch
        {
            client?.Dispose();
            chain.Dispose();
            throw;
        }
    }

    internal static string Options(MacScreenWish wish) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{(wish.MaxWidth is { } width ? $" --max-width {width}" : string.Empty)}{(wish.FramesPerSecond is { } frames ? $" --fps {frames}" : string.Empty)}");

    // Written through a command on the same connection: the way to a Localtonet device carries only one, so file
    // transfer, which would take another, is not used.
    private static async Task UploadAsync(SshChain chain, byte[] content, string path, CancellationToken cancellation)
    {
        using SshCommand command = chain.Last.CreateCommand($"/bin/sh -c 'umask 077; cat > \"$HOME/{path}\"'");
        Task running = command.ExecuteAsync(cancellation);
        using (Stream input = command.CreateInputStream())
        {
            await input.WriteAsync(content, cancellation).ConfigureAwait(false);
        }

        await running.ConfigureAwait(false);
        if (command.ExitStatus != 0) throw new InvalidOperationException(NotStarted(command.Error + command.Result));
    }

    // The login shell may be any shell, so the script is handed to sh. It holds no single quotes.
    private static async Task<string> RunAsync(SshChain chain, string script, CancellationToken cancellation)
    {
        using SshCommand command = chain.Last.CreateCommand($"/bin/sh -c '{script.Replace("\r", string.Empty)}'");
        await command.ExecuteAsync(cancellation).ConfigureAwait(false);
        if (command.ExitStatus == 3) throw new InvalidOperationException(L.T("This server is not a Mac."));
        if (command.ExitStatus != 0) throw new InvalidOperationException(NotStarted(command.Error.Length > 0 ? command.Error : command.Result));
        return command.Result;
    }

    private static string NotStarted(string said) =>
        L.T("The helper did not start on the Mac. Someone has to be logged in on the Mac's screen.") + (said.Trim().Length > 0 ? "\n" + said.Trim() : string.Empty);

    private sealed class Carrier(TcpClient client, SshChain chain) : IDisposable
    {
        public void Dispose()
        {
            client.Dispose();
            chain.Dispose();
        }
    }
}
