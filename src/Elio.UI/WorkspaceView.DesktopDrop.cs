using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Files;

namespace Elio.UI;

// Files dropped on a desktop. A Mac's screen and a desktop reached over SSH get them in their desktop folder, over SFTP.
// A Remote Desktop that Elio connects to from Windows sees them in a drive of its own. What has neither can have them
// sent over SSH through a server that is saved for the same computer.
public partial class WorkspaceView
{
    // What a note says while files are on their way, apart from what else puts one up.
    private static readonly object DropNote = new();

    private void AcceptFiles(RdpPane pane)
    {
        // A Mac's queue is there from the start: what is pasted there goes through it too.
        if (pane.MacScreen) ShowTransfers(pane, cancel => ConnectFilesAsync(pane.Host, static (_, _) => { }, cancel));

        DragDrop.SetAllowDrop(pane.Frame, true);
        DragDrop.AddDragOverHandler(pane.Frame, (_, e) =>
        {
            if (!e.DataTransfer.Contains(DataFormat.File)) return;
            e.DragEffects = pane.Session is null ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
        });
        DragDrop.AddDropHandler(pane.Frame, (_, e) =>
        {
            if (pane.Session is null || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;
            e.Handled = true;
            _ = pane.Owner.DropFilesAsync(pane, items);
        });
    }

    private void ShowTransfers(RdpPane pane, Func<CancellationToken, Task<FileConnection>> connect)
    {
        var queue = new TransferQueue(async cancel => await connect(cancel))
        {
            ResolveConflict = (_, path) => Dispatcher.UIThread.InvokeAsync(() => pane.Owner._dialogs.AskConflictAsync(path)),
        };
        var list = new TransferListView(queue, _dialogs) { MaxHeight = 160, IsVisible = false };
        queue.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            list.IsVisible = queue.Jobs.Count > 0;

            // In a browser what was dropped is a copy in its memory, which is let go once it has arrived.
            if (OperatingSystem.IsBrowser()) DeviceFiles.Sent(queue.Jobs.Where(j => j.State == TransferState.Completed).SelectMany(j => j.LocalSources));
        });
        pane.AddTransfers(queue, list);
    }

    private async Task DropFilesAsync(RdpPane pane, IStorageItem[] items)
    {
        if (pane.Session is not { } session) return;
        try
        {
            // A file dropped on a browser has no path there, and is copied to where it has one. That is done before
            // anything is asked: what was dropped need not last longer.
            List<string> paths = OperatingSystem.IsBrowser() ? await DeviceFiles.PathsOfAsync(items) : items.Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count == 0) return;

            DropRoute? route = pane.DropRoute is { } known && known.Session == session ? known : await FindDropRouteAsync(pane, session);
            if (route is null || pane.Session != session)
            {
                DeviceFiles.Sent(paths);
                return;
            }

            if (pane.DropRoute != route)
            {
                pane.DropRoute = route;
                if (!pane.MacScreen)
                {
                    TransferQueue? before = pane.Transfers;
                    FileConnection? ready = route.Ready;
                    ShowTransfers(pane, cancel => Interlocked.Exchange(ref ready, null) is { IsConnected: true } open ? Task.FromResult(open) : route.Connect(cancel));
                    if (before is not null) await before.DisposeAsync();
                }
            }

            TransferJob job = pane.Transfers!.Upload(paths, route.Into);
            while (route.Said is not null && !job.IsFinished) await Task.Delay(200);
            if (route.Said is not null && job.State == TransferState.Completed && pane.Session == session)
                pane.ShowNote(DropNote, route.Said, TimeSpan.FromSeconds(12));
        }
        catch (OperationCanceledException)
        {
            // Given up at a question, or the pane was closed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await _dialogs.ShowMessageAsync(pane.Host.Name, L.T("Upload failed: {0}", ErrorText.Of(ex)));
        }
    }

    private async Task<DropRoute?> FindDropRouteAsync(RdpPane pane, IRdpSession session)
    {
        HostEntry host = pane.Host;
        if (session is IMacScreenSession mac)
            return mac.Home.Length == 0 ? null : new(session, cancel => ConnectFilesAsync(host, static (_, _) => { }, cancel), mac.Home.TrimEnd('/') + "/Desktop", null);

        // Over SSH the files are the login's own. Over VNC that is all there is to go by. A Remote Desktop can be
        // somebody else's than the SSH login, and then the drive of the session is the way to them.
        if (pane.Tunneled && (pane.Vnc || session.DropDrive is null || DesktopIsOfSshUser(host))) return await DropThroughAsync(pane, session, host);

        if (session.DropDrive is { } drive)
        {
            Func<CancellationToken, Task<FileConnection>> open = session is IDropSession away
                ? away.OpenDropAsync
                : _ => Task.FromResult<FileConnection>(new FolderConnection(session.DropFolder!));
            return new(session, open, "/", L.T("The files are in the drive \"{0}\" of the remote desktop: under This PC on Windows, in thinclient_drives on Linux.", drive));
        }

        HostEntry? beside = AppServices.Library.Hosts.FirstOrDefault(other => other.Kind == HostKind.Ssh && !other.Localtonet && other.Address.Trim().Equals(host.Address.Trim(), StringComparison.OrdinalIgnoreCase));
        if (beside is null)
        {
            await _dialogs.ShowMessageAsync(host.Name, L.T("This connection cannot carry files. Save this computer as an SSH server too and open its desktop from there; then files can be dropped on it."));
            return null;
        }

        if (!await _dialogs.ConfirmAsync(host.Name, L.T("This connection cannot carry files. Send them over SSH, through {0}?", beside.Name), L.T("Send"))) return null;
        return await EnsureSecretsAsync(beside) ? await DropThroughAsync(pane, session, beside) : null;
    }

    // To the desktop folder of the computer, as whoever logs in to it over SSH.
    private async Task<DropRoute> DropThroughAsync(RdpPane pane, IRdpSession session, HostEntry via)
    {
        pane.ShowNote(DropNote, L.T("Connecting to {0}...", via.Name), null);
        try
        {
            Task<FileConnection> Connect(CancellationToken cancel) => ConnectFilesAsync(via, (text, _) => Dispatcher.UIThread.Post(() => pane.ShowNote(DropNote, text, TimeSpan.FromMinutes(1))), cancel);
            FileConnection files = await Connect(CancellationToken.None);
            string into = await DesktopFolder.FindAsync(files, CancellationToken.None);
            return new(session, Connect, into, L.T("The files are in {0} on {1}.", into, via.Name)) { Ready = files };
        }
        finally
        {
            pane.HideNote(DropNote);
        }
    }

    private bool DesktopIsOfSshUser(HostEntry host)
    {
        // A desktop's user can be written with the computer or the domain it is of.
        static string Plain(string user)
        {
            user = user[(user.LastIndexOf('\\') + 1)..];
            return user.IndexOf('@') is > 0 and int at ? user[..at] : user;
        }

        return DesktopLoginOf(host) is { } login && Plain(login.User).Equals(Plain(Resolve(host).User), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The way that files dropped on a desktop go, for as long as its session lasts.</summary>
/// <param name="Into">The folder they go into, as the connection names it.</param>
/// <param name="Said">Where they are to be found, to be said once they have arrived. Null says nothing.</param>
internal sealed record DropRoute(IRdpSession Session, Func<CancellationToken, Task<FileConnection>> Connect, string Into, string? Said)
{
    /// <summary>A connection already made while the way was looked for.</summary>
    public FileConnection? Ready { get; init; }
}
