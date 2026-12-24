using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// A terminal that tries to get its lost connection back counts as an open connection, which a phone keeps the app
/// running for. Whoever keeps count is told when that ends, whichever way it does.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class LostConnectionTests(WindowFixture app)
{
    [EngineFact]
    public void ATerminalThatStopsTrying_IsNoLongerCounted() => app.Run(window =>
    {
        using var server = new GreetingServer();
        server.Entry.AutoReconnect = true;
        WorkspaceView workspace = window.View.Workspace;

        // What the count was each time Elio said that it may have changed.
        var counts = new List<int>();
        void Count() => counts.Add(AppServices.OpenConnections);
        AppServices.ConnectionsChanged += Count;
        try
        {
            _ = workspace.OpenAsync(server.Entry);
            window.Until(() => workspace.LiveConnections == 1 && server.Connections == 1, "the connection");
            var pane = (TerminalPane)Assert.Single(Assert.Single(workspace.Tabs).AllPanes);

            // The next attempt ends the way a login does that the user turns down, after which nothing is tried again.
            pane.OpenTransport = (_, _, _) =>
            {
                pane.RetryAttempt = 0;
                throw new OperationCanceledException(L.T("Login cancelled."));
            };
            server.Break();
            window.Until(() => pane.RetryAttempt > 0, "the connection to be lost");
            Assert.Equal(1, AppServices.OpenConnections);

            window.Until(() => pane.StatusMessage?.Contains(L.T("Login cancelled."), StringComparison.Ordinal) == true, "the terminal to stop trying");
            Assert.Equal(0, AppServices.OpenConnections);
            Assert.Equal(0, counts[^1]);
            Assert.Contains(1, counts);
        }
        finally
        {
            AppServices.ConnectionsChanged -= Count;
        }
    });
}
