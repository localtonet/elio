using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI;

/// <content>Local shells that outlive the window: they run in a small background process and are picked up again.</content>
public sealed partial class WorkspaceView
{
    /// <summary>
    /// Opens a local shell. With the setting on it runs in Elio's background process, so that closing the window, or
    /// replacing the program with a newer one, leaves it running for the next window to find.
    /// </summary>
    private static async Task<ITerminalTransport> OpenLocalShellAsync(TerminalPane pane, int columns, int rows, CancellationToken cancellation)
    {
        HostEntry host = pane.Host;
        string? directory = pane.StartDirectory ?? host.Directory;
        Dictionary<string, string> environment = EnvironmentFor(host, directory);

        // A browser's shell is on the computer that serves it, and ends with the page.
        if (OperatingSystem.IsBrowser()) return await AppServices.Connect.ShellAsync(host.Address, columns, rows, directory, environment, cancellation);

        // The detected WSL command explicitly asks for home. Let it inherit the process folder instead.
        string command = host.Address;
        const string home = " --cd ~";
        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(directory) && command.EndsWith(home, StringComparison.Ordinal)
            && command.Contains("wsl.exe", StringComparison.OrdinalIgnoreCase) && AppServices.LocalShells.Contains(host))
            command = command[..^home.Length];

        bool kept = AppServices.Settings.KeepShellsRunning && !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS();
        if (kept && Environment.ProcessPath is string program)
        {
            try
            {
                if (await HostedShellTransport.EnsureHostAsync(program, cancellation))
                {
                    if (pane.ShellId is string saved)
                    {
                        try
                        {
                            HostedShellTransport found = await HostedShellTransport.AttachAsync(saved, columns, rows, cancellation);
                            pane.Hosted = found;
                            return found;
                        }
                        catch (ShellGoneException)
                        {
                            // It ended while nobody was looking. A new one takes its place.
                        }
                    }

                    HostedShellTransport opened = await HostedShellTransport.OpenAsync(Guid.NewGuid().ToString("N"), command, columns, rows, directory, environment, cancellation);
                    pane.ShellId = opened.Id;
                    pane.Hosted = opened;
                    return opened;
                }
            }
            catch (ShellHostUnavailableException)
            {
                // The shell is opened the ordinary way instead.
            }
        }

        pane.ShellId = null;
        pane.Hosted = null;
        return await Task.Run(() => LocalShellTransport.Start(command, columns, rows, directory, environment), cancellation);
    }

    /// <summary>Ends a kept shell for good, for when the user closes its pane rather than the window.</summary>
    private static async Task EndKeptShellAsync(ContentPane pane)
    {
        if (pane is not TerminalPane { Hosted: HostedShellTransport hosted } terminal) return;

        terminal.Hosted = null;
        terminal.ShellId = null;
        try
        {
            await hosted.CloseAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The background process is gone, and the shell with it.
        }
    }

    /// <summary>Ends the kept shells no tab came back for. Left alone they would run unseen for ever.</summary>
    private void EndForgottenShells()
    {
        if (!AppServices.Settings.KeepShellsRunning) return;

        var wanted = All.SelectMany(w => w._tabs).SelectMany(t => t.AllPanes).OfType<TerminalPane>().Select(p => p.ShellId).OfType<string>().ToHashSet();
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (HostedShell shell in await HostedShellTransport.ListAsync(CancellationToken.None))
                {
                    if (wanted.Contains(shell.Id)) continue;

                    HostedShellTransport orphan = await HostedShellTransport.AttachAsync(shell.Id, 80, 24, CancellationToken.None);
                    await orphan.CloseAsync();
                }
            }
            catch (IOException)
            {
                // Nothing is running in the background, so nothing was forgotten.
            }
        });
    }
}
