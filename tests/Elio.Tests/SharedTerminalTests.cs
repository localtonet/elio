using System.Net;
using System.Text;
using Elio.Connections;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Watching a terminal of the window, as someone does whom the user has sent a link to it.</summary>
[Collection(WindowCollection.Name)]
public sealed class SharedTerminalTests(WindowFixture app)
{
    private const string Password = "correct-horse-battery-staple";

    /// <summary>The character set is a setting of the server's entry, which the viewer's Elio knows nothing of.</summary>
    [EngineFact]
    public void ATerminalOnAServerWithACharacterSetOfItsOwn_IsWatchedInUtf8() => app.Run(window =>
    {
        const string Line = "Günaydın, şöyle buyurun";
        using var server = new GreetingServer();
        server.Entry.Charset = "ISO-8859-9";
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1 && server.Connections == 1, "the connection");
        var pane = (TerminalPane)Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes);
        SessionShare share = pane.Shared!.Share;
        share.Start(IPAddress.Loopback, 0, allowInput: false, Password);
        try
        {
            string seen = string.Empty;
            Task watching = Task.Run(async () =>
            {
                await using SharedSessionTransport viewer = await SharedSessionTransport.ConnectAsync("127.0.0.1", share.Port, Password, CancellationToken.None);
                byte[] buffer = new byte[4096];
                var bytes = new List<byte>();
                while (await viewer.ReadAsync(buffer, CancellationToken.None) is > 0 and int count)
                {
                    bytes.AddRange(buffer.AsSpan(0, count));
                    Volatile.Write(ref seen, Encoding.UTF8.GetString([.. bytes]));
                }
            });
            window.Until(() => Volatile.Read(ref seen).Contains(GreetingServer.Greeting, StringComparison.Ordinal), "what was there before");
            server.Say(Line);
            window.Until(() => Volatile.Read(ref seen).Contains(Line, StringComparison.Ordinal), "what the server says, as the viewer sees it");

            share.Stop();
            window.Until(() => watching.IsCompleted, "the end of the share");
        }
        finally
        {
            share.Stop();
        }
    });
}
