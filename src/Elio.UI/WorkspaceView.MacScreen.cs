using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Files;
using Elio.UI.MacScreen;

namespace Elio.UI;

// A Mac's screen is shown the way a Remote Desktop session is. It is reached through the server's SSH login, so it
// is something to open on a server rather than a server of its own.
public partial class WorkspaceView
{
    /// <summary>Whether this build can show a Mac's screen: it has the helper to send and a decoder for its video.</summary>
    internal static bool MacScreenAvailable => Decoders is not null && MacScreenLauncher.Helper is not null;

    private static Func<int, int, IVideoDecoder>? Decoders => MacScreenSupport.Decoder ?? (OperatingSystem.IsWindows() ? WindowsDecoder : null);

    private static IVideoDecoder WindowsDecoder(int width, int height) => OperatingSystem.IsWindows() ? new WindowsH264Decoder(width, height) : throw new PlatformNotSupportedException();

    public async Task OpenMacScreenAsync(HostEntry host)
    {
        if (host.Kind != HostKind.Ssh || !MacScreenAvailable || !await EnsureSecretsAsync(host)) return;

        AddTab(CreateMacScreenPane(host, interactive: true));
        LayoutChanged();
    }

    private RdpPane CreateMacScreenPane(HostEntry host, bool interactive)
    {
        var pane = new RdpPane(host, macScreen: true) { Owner = this };
        pane.View.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        pane.CloseButton.Click += (_, _) => _ = pane.Owner.ClosePaneAsync(pane.Tab, pane);

        // Nothing is dropped on a phone, and what is on its clipboard is typed with the button that is there for it.
        if (!AppServices.MobileLayout) AcceptFiles(pane, host);

        // A restored tab asks for nothing by itself.
        if (interactive || !MissingSecrets(host).Any()) _ = ConnectMacScreenAsync(pane, interactive);
        else pane.ShowStatus(L.T("A password is needed for {0}.", host.Name), L.T("Connect"), () => _ = pane.Owner.ConnectMacScreenAsync(pane, interactive: true));
        return pane;
    }

    private async Task ConnectMacScreenAsync(RdpPane pane, bool interactive)
    {
        HostEntry host = pane.Host;
        void Offer(string message) => pane.ShowStatus(message, L.T("Reconnect"), () => _ = pane.Owner.ConnectMacScreenAsync(pane, interactive: true));

        await pane.EndSessionAsync();
        if (Decoders is not { } decoders) return;
        if (interactive && !await EnsureSecretsAsync(host))
        {
            Offer(L.T("A password is needed for {0}.", host.Name));
            return;
        }

        var cancel = new CancellationTokenSource();
        pane.ConnectCancel = cancel;
        pane.ShowStatus(L.T("Connecting to {0}...", host.Address), L.T("Give up"), () => cancel.Cancel());

        try
        {
            MacScreenLink link = await WithLoginChecksAsync(host, () => { }, static (_, _) => { }, (path, policy) => MacScreenLauncher.StartAsync(path, policy, MacScreenSupport.Wish(), cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested)
            {
                link.Dispose();
                return;
            }

            var session = new MacScreenSession(link, decoders) { Paused = _appInBackground };
            pane.Session = session;
            pane.View.Attach(session);
            Follow(pane, session);
            if (!AppServices.MobileLayout) ShareClipboard(pane, session);
            session.Start();
            if (pane.Tab?.Active == pane) pane.View.Focus();
            _ = WatchRdpAsync(pane, session, Offer);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Given up, or the pane was closed.
            Offer(L.T("Connection closed."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Offer(L.T("Could not open: {0}", ErrorText.Of(ex)));
        }
    }

    // A phone that shows another app, or nothing at all, has no use for the pictures.
    private static void PauseMacScreens(bool paused) => Dispatcher.UIThread.Post(() =>
    {
        foreach (RdpPane pane in All.SelectMany(w => w._tabs).SelectMany(t => t.AllPanes).OfType<RdpPane>())
            if (pane.Session is MacScreenSession session) session.Paused = paused;
    });

    // Files dropped on the Mac's screen go to its desktop, over SFTP like any other transfer.
    private void AcceptFiles(RdpPane pane, HostEntry host)
    {
        var queue = new TransferQueue(async cancel => await ConnectFilesAsync(host, static (_, _) => { }, cancel))
        {
            ResolveConflict = (_, path) => Dispatcher.UIThread.InvokeAsync(() => pane.Owner._dialogs.AskConflictAsync(path)),
        };
        var list = new TransferListView(queue, _dialogs) { MaxHeight = 160, IsVisible = false };
        queue.Changed += () => Dispatcher.UIThread.Post(() => list.IsVisible = queue.Jobs.Count > 0);
        pane.AddTransfers(queue, list);

        DragDrop.SetAllowDrop(pane.Frame, true);
        DragDrop.AddDragOverHandler(pane.Frame, (_, e) =>
        {
            if (!e.DataTransfer.Contains(DataFormat.File)) return;
            e.DragEffects = pane.Session is MacScreenSession ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        DragDrop.AddDropHandler(pane.Frame, (_, e) =>
        {
            if (pane.Session is not MacScreenSession session || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;
            e.Handled = true;

            var paths = items.Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count > 0 && session.Home.Length > 0) queue.Upload(paths, session.Home.TrimEnd('/') + "/Desktop");
        });
    }

    // Text copied on either computer can be pasted on the other, and files copied here can be pasted on the Mac.
    // This computer's text is sent only while the Mac's screen is what is being worked in, so what is copied for
    // something else stays here. Files are not sent until they are pasted there.
    private void ShareClipboard(RdpPane pane, MacScreenSession session)
    {
        uint seen = 0;
        string? last = null;
        bool reading = false;

        // Files are sent when Command+V asks for them, and the key follows them there. Once there, the Mac has them on
        // its clipboard, and the key goes straight through.
        uint sent = 0;
        bool sending = false;

        async Task PasteFilesAsync(uint copy)
        {
            try
            {
                if (TopLevel.GetTopLevel(pane.View)?.Clipboard is not { } clipboard) return;
                List<string> files = (await clipboard.TryGetFilesAsync())?.Select(file => file.TryGetLocalPath()).OfType<string>().ToList() ?? [];
                if (files.Count == 0 || !await SendFilesAsync(pane, session, files) || pane.Session != session) return;
                sent = copy;
                session.Paste();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Another program has the clipboard open. Pasting again asks for it again.
            }
            finally
            {
                sending = false;
            }
        }

        session.Pasting = () =>
        {
            if (!OperatingSystem.IsWindows() || !IsClipboardFormatAvailable(FileList)) return false;
            if (sending) return true;
            uint copy = GetClipboardSequenceNumber();
            if (copy == sent) return false;
            sending = true;
            _ = PasteFilesAsync(copy);
            return true;
        };

        async Task OfferAsync()
        {
            if (reading || pane.Session != session || !pane.View.IsFocused) return;
            if (TopLevel.GetTopLevel(pane.View) is not { Clipboard: { } clipboard } top || top is Window { IsActive: false }) return;
            uint now = OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;
            if (now == seen) return;

            reading = true;
            try
            {
                // Files wait for a paste.
                if (OperatingSystem.IsWindows() && IsClipboardFormatAvailable(FileList))
                {
                    seen = now;
                    last = null;
                    return;
                }

                string? text = (await clipboard.TryGetTextAsync())?.Replace("\r\n", "\n");
                seen = now;
                if (string.IsNullOrEmpty(text) || text == last) return;
                last = text;
                session.SetClipboard(text);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Another program has the clipboard open. It is asked again shortly.
            }
            finally
            {
                reading = false;
            }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (pane.Session != session) timer.Stop();
            else _ = OfferAsync();
        };
        timer.Start();

        session.ClipboardReceived += text => Dispatcher.UIThread.Post(async () =>
        {
            if (pane.Session != session || TopLevel.GetTopLevel(pane.View)?.Clipboard is not { } clipboard) return;
            try
            {
                last = text;
                await clipboard.SetTextAsync(OperatingSystem.IsWindows() ? text.Replace("\n", "\r\n") : text);
                if (OperatingSystem.IsWindows()) seen = GetClipboardSequenceNumber();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Lost to whoever has the clipboard open; copying again on the Mac sends it again.
            }
        });
    }

    // A file cannot be pasted from another computer, so it is sent first and the Mac's clipboard is then given the
    // copy of it there. True when the clipboard holds it.
    private async Task<bool> SendFilesAsync(RdpPane pane, MacScreenSession session, List<string> files)
    {
        if (pane.Transfers is not { } queue || session.Home.Length == 0) return false;

        HostEntry host = pane.Host;
        string folder = $"{session.Home.TrimEnd('/')}/Library/Application Support/Elio/desktop-host/clip/{Guid.NewGuid():N}";
        try
        {
            CommandResult made = await RunFilesCommandAsync(host, static (_, _) => { }, MacPasteboard.MakeFolder(folder), CancellationToken.None);
            if (!made.Succeeded) return false;

            TransferJob job = queue.Upload(files, folder);
            while (!job.IsFinished)
            {
                await Task.Delay(200);
                if (pane.Session != session) return false;
            }

            // A transfer that failed says so in the list.
            if (job.State != TransferState.Completed) return false;

            return (await RunFilesCommandAsync(host, static (_, _) => { }, MacPasteboard.PutFiles(job.Destinations.Distinct()), CancellationToken.None)).Succeeded;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The connection went while this was on its way. The list of transfers says what became of the files.
            return false;
        }
    }

    // The clipboard format under which Windows keeps a list of files.
    private const uint FileList = 15;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    // What lies over the picture: the wait for it, or what the Mac has yet to allow.
    private void Follow(RdpPane pane, MacScreenSession session)
    {
        MacScreenAccess? access = null;
        bool seen = false;
        bool watching = false;

        void Show()
        {
            if (pane.Session != session) return;
            if (access is { Screen: false })
            {
                pane.ShowStatus(
                    L.T("On the Mac, open System Settings, Privacy & Security, and turn on Elio Desktop Host under Screen & System Audio Recording and under Accessibility. Then try again."),
                    L.T("Try again"),
                    () => _ = pane.Owner.ConnectMacScreenAsync(pane, interactive: true));
            }
            else if (access is { Input: false } && !watching)
            {
                pane.ShowStatus(
                    L.T("The Mac does not let its mouse and keyboard be used yet. On the Mac, turn on Elio Desktop Host in System Settings, Privacy & Security, Accessibility."),
                    L.T("Only watch"),
                    () =>
                    {
                        watching = true;
                        pane.HideStatus();
                    });
            }
            else if (seen)
            {
                pane.HideStatus();
            }
        }

        session.AccessChanged += now => Dispatcher.UIThread.Post(() =>
        {
            access = now;
            Show();
        });

        int posted = 0;
        session.FrameChanged += () =>
        {
            if (Interlocked.Exchange(ref posted, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                seen = true;
                Show();
            });
        };
    }
}
