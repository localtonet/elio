using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Files;
using Renci.SshNet.Common;

namespace Elio.UI;

/// <content>Files and pictures pasted or dropped into a terminal. For a terminal on a server they are sent there first.</content>
public sealed partial class WorkspaceView
{
    /// <summary>Where the programs in a terminal look for a file.</summary>
    private enum PasteInto
    {
        /// <summary>On this computer, where the file is already.</summary>
        ThisComputer,

        /// <summary>On a server that files can be sent to over SSH.</summary>
        Server,

        /// <summary>Where Elio has no way of putting one.</summary>
        Nowhere,
    }

    // What is asked about before it is sent. A picture or a document goes at once: pasting it was the question.
    internal const long AskAbove = 20L * 1024 * 1024;

    // Most files are there before this, and then there is no card that only flashes up.
    private static readonly TimeSpan PasteCardAfter = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan PasteCardInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>The pane whose connection a tmux session came over. The panes of that session run on the same server.</summary>
    private static readonly Dictionary<TmuxSession, TerminalPane> TmuxCarriers = [];

    private void ConfigurePastedFiles(TerminalPane pane)
    {
        pane.View.FilesPasted = items => pane.Owner.ReportPasteAsync(pane, () => pane.Owner.PasteFilesAsync(pane, items));
        pane.View.PicturePasted = picture => pane.Owner.ReportPasteAsync(pane, () => pane.Owner.PastePictureAsync(pane, picture));
    }

    // tmux shows its panes here as panes of their own, which have no connection: theirs is that of the pane tmux was started in.
    private static TerminalPane CarrierOf(TerminalPane pane) =>
        pane.Tmux is TmuxSession session && TmuxCarriers.TryGetValue(session, out TerminalPane? carrier) ? carrier : pane;

    private static PasteInto PlaceOf(TerminalPane carrier) => carrier switch
    {
        { OpenTransport: not null } => PasteInto.Nowhere,
        // In a browser a file is on the viewer's device, and a local shell runs on the computer that serves the page.
        { Host.Kind: HostKind.Local } => OperatingSystem.IsBrowser() ? PasteInto.Nowhere : PasteInto.ThisComputer,
        { Host.Kind: HostKind.Ssh } => PasteInto.Server,
        _ => PasteInto.Nowhere,
    };

    /// <summary>Says what went wrong with a paste. The user is looking at the terminal and would wait for what does not come.</summary>
    private async Task ReportPasteAsync(TerminalPane pane, Func<Task> paste)
    {
        TerminalSession? session = pane.View.Session;
        try
        {
            await paste();
        }
        catch (OperationCanceledException)
        {
            // The user's own doing, here or in a question about the login.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A terminal that has gone meanwhile says so itself.
            if (_tabs.Contains(pane.Tab) && pane.View.Session == session) await _dialogs.ShowMessageAsync(L.T("Files"), L.T("Upload failed: {0}", ErrorText.Of(ex)));
        }
    }

    private async Task PasteFilesAsync(TerminalPane pane, IReadOnlyList<IStorageItem> items)
    {
        TerminalPane carrier = CarrierOf(pane);
        PasteInto place = PlaceOf(carrier);
        if (place == PasteInto.Nowhere)
        {
            SayFilesStayHere(pane);
            return;
        }

        if (place == PasteInto.Server && items.Any(i => i is IStorageFolder))
        {
            await _dialogs.ShowMessageAsync(L.T("Files"), L.T("A folder cannot be pasted into a terminal on a server. Open the server's files beside the terminal and drop the folder there."));
            return;
        }

        // What a phone hands over can have no path, and is copied to where it has one.
        var paths = new List<string>();
        var copies = new List<string>();
        try
        {
            foreach (IStorageItem item in items)
            {
                if (item.TryGetLocalPath() is string path)
                {
                    paths.Add(path);
                }
                else if (item is IStorageFile file)
                {
                    copies.Add(await PastedLocally.SaveAsync(file));
                    paths.Add(copies[^1]);
                }
            }

            if (paths.Count == 0) return;

            if (place == PasteInto.ThisComputer)
            {
                EnterPaths(pane, paths);
                copies.Clear();
                return;
            }

            long size = paths.Sum(p => new FileInfo(p).Length);
            if (size > AskAbove && !await _dialogs.ConfirmAsync(L.T("Files"), L.T("{0} will be sent to {1}, into a folder for temporary files.", FileText.Size(size), carrier.Host.Name), L.T("Send"))) return;

            await SendToServerAsync(pane, carrier, paths);
        }
        finally
        {
            foreach (string copy in copies) PastedLocally.Remove(copy);
        }
    }

    private async Task PastePictureAsync(TerminalPane pane, Bitmap picture)
    {
        TerminalPane carrier = CarrierOf(pane);
        PasteInto place = PlaceOf(carrier);
        if (place == PasteInto.Nowhere)
        {
            SayFilesStayHere(pane);
            return;
        }

        string path = await PastedLocally.SaveAsync(picture);
        if (place == PasteInto.ThisComputer)
        {
            EnterPaths(pane, [path]);
            return;
        }

        try
        {
            await SendToServerAsync(pane, carrier, [path]);
        }
        finally
        {
            // It was only a file here so that it could be sent.
            PastedLocally.Remove(path);
        }
    }

    private static void SayFilesStayHere(TerminalPane pane) =>
        SayShortly(pane, L.T("Files and pictures can only be pasted into a terminal of this computer or of a server reached over SSH."));

    private static void EnterPaths(TerminalPane pane, IReadOnlyList<string> paths)
    {
        if (pane.View.EnterPaths(paths)) return;
        string unsafePath = paths.FirstOrDefault(p => p.Any(char.IsControl) || pane.View.QuotePath(p) is null) ?? paths[0];
        SayShortly(pane, L.T("This path cannot be typed safely: {0}", LocalNames.Safe(Path.GetFileName(unsafePath))));
    }

    /// <summary>Sends files to the server a pane is on, and enters their paths there once all of them have arrived.</summary>
    private async Task SendToServerAsync(TerminalPane pane, TerminalPane carrier, IReadOnlyList<string> paths)
    {
        TerminalSession? session = pane.View.Session;

        // What was pasted first is also entered first.
        await pane.PasteTurn.WaitAsync();
        using var cancel = new CancellationTokenSource();
        CancellationToken cancellation = cancel.Token;
        try
        {
            if (session is null || pane.View.Session != session) return;

            pane.PasteCancel = cancel;
            using var card = new PasteCard(pane, cancel);
            long told = 0;
            void Tell(PasteProgress now)
            {
                // Every piece that goes is told about, and nobody can read that fast.
                if (Environment.TickCount64 - told < PasteCardInterval.TotalMilliseconds && now.Done < now.Total) return;
                told = Environment.TickCount64;
                Dispatcher.UIThread.Post(() => card.Tell(now));
            }

            PastedOnServer? sent = null;
            if (carrier.Ssh is ISshTerminal { ConnectionLost: false } terminal && await PastedFiles.TakesCommandsAsync(terminal.Files, cancellation))
            {
                sent = await PastedFiles.SendAsync(terminal.Files, paths, Tell, cancellation);
            }
            else if (await EnsureSecretsAsync(carrier.Host))
            {
                // A server with another kind of shell, or a Mosh terminal, which has no SSH connection left.
                using FileConnection server = await ConnectFilesAsync(carrier.Host, (text, approval) => Dispatcher.UIThread.Post(() => card.Say(text, approval)), cancellation);

                // In a browser a terminal that takes no commands cannot be sent files this way; the file manager can.
                if (server is SftpConnection sftp) sent = await PastedFiles.SendAsync(sftp, paths, Tell, cancellation);
            }

            // Another shell may be in its place by now, and that is not where the user pasted something.
            if (sent is null || pane.View.Session != session) return;

            pane.View.EnterServerPaths(sent.Typed);
            SayShortly(pane, L.T("Sent to {0}: {1}", carrier.Host.Name, sent.Folder));
        }
        finally
        {
            pane.PasteCancel = null;
            pane.PasteTurn.Release();
        }
    }

    /// <summary>The card over a terminal while files are on their way to its server, with a button to stop that.</summary>
    private sealed class PasteCard : IDisposable
    {
        private readonly TerminalPane _pane;
        private readonly CancellationTokenSource _cancel;
        private readonly IDisposable _wait;
        private string _text = L.T("Uploading...");
        private Uri? _approval;
        private string? _shown;
        private bool _over;

        public PasteCard(TerminalPane pane, CancellationTokenSource cancel)
        {
            (_pane, _cancel) = (pane, cancel);
            _wait = DispatcherTimer.RunOnce(Show, PasteCardAfter);
        }

        public void Tell(PasteProgress now)
        {
            _text = $"{L.T("Uploading...")}\n{LocalNames.Safe(now.Name)}\n{FileText.Size(now.Done)} / {FileText.Size(now.Total)}";
            _approval = null;
            if (_shown is not null) Show();
        }

        /// <summary>How the connection for the files is coming along. Where it waits for the user, that is shown at once.</summary>
        public void Say(string text, Uri? approval)
        {
            (_text, _approval) = (text, approval);
            if (_shown is not null || approval is not null) Show();
        }

        private void Show()
        {
            // What the pane says about its connection matters more, and what is left of the sending ends with that.
            if (_over || (_shown is null ? _pane.StatusMessage is not null : _pane.StatusMessage != _shown)) return;

            _shown = _text;
            if (_approval is Uri page) _pane.ShowStatus(_text, L.T("Open approval page"), () => _ = AppServices.OpenUrlAsync(_pane.Owner, page), L.T("Cancel"), _cancel.Cancel);
            else _pane.ShowStatus(_text, L.T("Cancel"), _cancel.Cancel);
        }

        public void Dispose()
        {
            _over = true;
            _wait.Dispose();
            if (_shown is not null && _pane.StatusMessage == _shown) _pane.HideStatus();
        }
    }
}
