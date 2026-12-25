using Avalonia.Controls;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>A terminal on the server the opt-in tests are given, opened in the window the way a user opens one.</summary>
internal static class SshdInWindow
{
    /// <summary>Opens a terminal on the server, whose key and password are known, and takes it all away again after the test.</summary>
    public static void Open(WindowDriver window, Action<TerminalPane> test)
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        var host = new HostEntry { Name = "a server", Address = target.Host, Port = target.Port, User = target.User, AutoReconnect = false };
        HostKeyInfo? key = null;
        Finish(window, SshCommandRunner.RunAsync([target.Endpoint()], "true", (_, seen) =>
        {
            key = seen;
            return true;
        }, CancellationToken.None), "the server's key");
        AppServices.Library.Hosts.Add(host);
        AppServices.KnownHosts.Trust(host.Address, host.Port, key!.Algorithm, key.Fingerprint);
        AppServices.Vault.Set(ServerSecrets.PasswordId(host), target.Password);
        WorkspaceView workspace = window.View.Workspace;
        try
        {
            TerminalPane? pane = null;
            _ = OpenAsync();
            window.Until(() => pane?.Ssh is not null && workspace.LiveConnections == 1, "the login");
            test(pane!);

            async Task OpenAsync() => pane = await workspace.OpenAsync(host);
        }
        finally
        {
            // What the test opened beside the terminal is closed one by one, and so is a question that is still up.
            for (int left = 20; left > 0 && workspace.Tabs.Count > 0; left--)
            {
                while (window.Dialogs.Cancel()) window.Settle();
                _ = workspace.CloseActivePaneAsync();
                window.Settle();
            }

            AppServices.Library.Hosts.Remove(host);
            foreach (Guid id in ServerSecrets.IdsOf(host.Id)) AppServices.Vault.Remove(id);
        }
    }

    public static void Finish(WindowDriver window, Task task, string what)
    {
        window.Until(() => task.IsCompleted, what);
        task.GetAwaiter().GetResult();
    }

    /// <summary>What is on the screen of a terminal, without the breaks a long line gets at its edge.</summary>
    public static string Screen(TerminalPane pane) =>
        string.Concat(Enumerable.Range(0, 60).Select(row => string.Concat(pane.View.Session!.RowCells(row) ?? []).TrimEnd()));

    /// <summary>Types a line and waits until the shell has got to the end of it.</summary>
    public static void Do(WindowDriver window, TerminalPane pane, string line)
    {
        string end = "end-" + Guid.NewGuid().ToString("N")[..8];
        pane.View.Type($"{line}; echo {end[..4]}''{end[4..]}\r");
        window.Until(() => Screen(pane).Contains(end, StringComparison.Ordinal), "the end of: " + line);
    }
}
