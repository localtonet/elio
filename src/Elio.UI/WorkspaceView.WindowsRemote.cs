using System.Diagnostics;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Rdp;

namespace Elio.UI;

// The same desktop, shown by Windows' own client instead of in the pane. It takes the picture as video, which Elio
// cannot yet, so films and much movement stay smooth. The pane holds the way there open.
public partial class WorkspaceView
{
    public async Task OpenWindowsRemoteAsync(HostEntry host)
    {
        if (host.Kind != HostKind.Ssh || !OperatingSystem.IsWindows() || !await EnsureSecretsAsync(host)) return;

        // Kept in a saved workspace as a desktop in Elio: a window of Windows' own is not opened by itself.
        var pane = new RdpPane(host) { Owner = this, Tunneled = true, Elsewhere = true };
        pane.View.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        pane.CloseButton.Click += (_, _) => _ = pane.Owner.ClosePaneAsync(pane.Tab, pane);
        AddTab(pane);
        LayoutChanged();
        await ConnectWindowsRemoteAsync(pane);
    }

    private async Task ConnectWindowsRemoteAsync(RdpPane pane)
    {
        HostEntry host = pane.Host;
        void Offer(string message) => pane.ShowStatus(message, L.T("Reconnect"), () => _ = pane.Owner.ConnectWindowsRemoteAsync(pane));

        await pane.EndSessionAsync();
        if (!await EnsureSecretsAsync(host))
        {
            Offer(L.T("A password is needed for {0}.", host.Name));
            return;
        }

        var cancel = new CancellationTokenSource();
        pane.ConnectCancel = cancel;
        void Waiting(string text) => pane.ShowStatus(text, L.T("Give up"), () => cancel.Cancel());
        Waiting(L.T("Connecting to {0}...", host.Name));

        // Windows' client takes its login itself. Only the port is taken from what was saved for the pane, which is right
        // also where the computer has turned that login down.
        int port = DesktopLogin.Read(KeptUnder(DesktopLogin.SecretId(host.Id)))?.Port ?? DesktopLogin.UsualPort;
        string address = SshTunnel.LoopbackFor(host.Id);
        SshTunnel? tunnel = null;
        try
        {
            tunnel = await WithLoginChecksAsync(
                host,
                () => { },
                (text, _) => Dispatcher.UIThread.Post(() => { if (pane.ConnectCancel == cancel && pane.Tunnel is null) Waiting(text); }),
                (path, policy) => SshTunnel.OpenAsync(path, policy, port, cancel.Token, address),
                cancel.Token);
            if (cancel.IsCancellationRequested) return;

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe")) { UseShellExecute = false };
            start.ArgumentList.Add($"/v:{address}:{tunnel.LocalPort}");
            Process client = Process.Start(start) ?? throw new InvalidOperationException("mstsc.exe");

            var window = new WindowsRemote(client, tunnel);
            tunnel = null;
            pane.Tunnel = window;
            pane.ShowStatus(L.T("Shown in Windows Remote Desktop. Closing this pane ends the connection."));

            await client.WaitForExitAsync();
            if (pane.Tunnel != window) return;
            pane.Tunnel = null;
            window.Dispose();
            Offer(L.T("Connection closed."));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Offer(L.T("Connection closed."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Offer(L.T("Could not open: {0}", ErrorText.Of(ex)));
        }
        finally
        {
            tunnel?.Dispose();
        }
    }

    // Windows' client and the way it goes. Ending the pane ends both.
    private sealed class WindowsRemote(Process client, SshTunnel tunnel) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (!client.HasExited) client.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // It ended by itself in the meantime.
            }

            tunnel.Dispose();
        }
    }
}
