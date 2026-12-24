using System.Net;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

// The port of this computer that a desktop on a server is reached through. Every program here, whoever runs it, can
// connect to such a port, so what is looked at is who gets from there to the server.
public sealed partial class SshLoginQuestionsTests
{
    private static readonly Script TakesThePassword = new() { Offers = "keyboard-interactive", Rounds = [AsksForPassword], Accepts = answers => answers is [Password] };

    /// <summary>What listens on the server. It says back what it is told, and counts who came.</summary>
    private sealed class Echo : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _visitors;

        public Echo()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync());
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // The test is over.
                }
            });

            async Task AnswerAsync(TcpClient client)
            {
                Interlocked.Increment(ref _visitors);
                using (client) await client.GetStream().CopyToAsync(client.GetStream());
            }
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Visitors => Volatile.Read(ref _visitors);

        public void Dispose() => _listener.Dispose();
    }

    // What comes back from the other end. Null from a connection that was closed instead.
    private static async Task<string?> HearAsync(TcpClient client, string said)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(said);
        try
        {
            await client.GetStream().WriteAsync(bytes).AsTask().WaitAsync(Patience);
            await client.GetStream().ReadExactlyAsync(bytes).AsTask().WaitAsync(Patience);
            return Encoding.ASCII.GetString(bytes);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // Connects the way any program could that found the port.
    private static async Task<string?> HearAsAnotherProgramAsync(SshTunnel tunnel)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, tunnel.LocalPort);
        return await HearAsync(client, "anybody there");
    }

    [Fact]
    public async Task ATunnelOfElio_LetsNobodyElseThrough_AndElioAsOftenAsItWants()
    {
        using var server = new StandingServer(TakesThePassword);
        using var behind = new Echo();
        using SshTunnel tunnel = await SshTunnel.OpenAsync([Login() with { Port = server.Port }], (_, _) => true, behind.Port, CancellationToken.None);

        Assert.Null(await HearAsAnotherProgramAsync(tunnel));

        using var first = new TcpClient();
        await tunnel.ConnectAsync(first, CancellationToken.None);
        Assert.Equal("hello", await HearAsync(first, "hello"));

        // While it is in use, after a second connection, and once the first is gone.
        Assert.Null(await HearAsAnotherProgramAsync(tunnel));
        using var second = new TcpClient();
        await tunnel.ConnectAsync(second, CancellationToken.None);
        Assert.Equal("hello again", await HearAsync(second, "hello again"));
        Assert.Equal("still here", await HearAsync(first, "still here"));
        first.Dispose();
        Assert.Null(await HearAsAnotherProgramAsync(tunnel));

        // The server never heard of the others.
        Assert.Equal(2, behind.Visitors);
    }

    [Fact]
    public async Task ATunnelForAnotherProgram_LetsThatOneThrough()
    {
        using var server = new StandingServer(TakesThePassword);
        using var behind = new Echo();
        using SshTunnel tunnel = await SshTunnel.OpenAsync([Login() with { Port = server.Port }], (_, _) => true, behind.Port, CancellationToken.None, "127.0.0.1");

        // More than once: Windows' own Remote Desktop looks at a server's certificate before it connects for good.
        Assert.Equal("anybody there", await HearAsAnotherProgramAsync(tunnel));
        Assert.Equal("anybody there", await HearAsAnotherProgramAsync(tunnel));
    }
}
