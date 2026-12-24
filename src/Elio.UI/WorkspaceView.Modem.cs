using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Files;

namespace Elio.UI;

/// <summary>A transfer the user can start in a terminal, under the name the menu and the palette give it.</summary>
internal sealed record ModemChoice(string Title, ModemProtocol Protocol, bool Sends);

/// <summary>Where the user wants the file that Xmodem brings, which itself says neither a name nor a place.</summary>
/// <param name="Name">What the file will be called, for the progress that is shown.</param>
/// <param name="Begin">Begins the file, once something has arrived for it.</param>
internal sealed record ModemPlace(string Name, Func<ModemDownload, Task<Stream>> Begin);

/// <summary>
/// The files that one Xmodem or Ymodem transfer brings to this computer. Each is there whole or not at all: what did not
/// arrive whole is taken away again, and nothing the user has is lost to it.
/// </summary>
/// <remarks>Apart from the window, so that it can be tried without one. A transfer has one file open at a time.</remarks>
internal sealed class ModemDownload
{
    private const string PartSuffix = ".eliopart";

    // What is left to do once the file is closed, told whether it arrived whole.
    private Action<bool>? _end;

    /// <summary>Begins a file in a folder, under the name the other side gave it or, if that is taken, one like it.</summary>
    /// <exception cref="IOException">The name does not lead to a file in the folder, or the file cannot be created.</exception>
    public Stream Into(string folder, string name, DateTimeOffset? modified)
    {
        Directory.CreateDirectory(folder);
        string path = PaneZmodemHost.Unused(Path.Combine(folder, LocalNames.Safe(name)));

        // The name is the other side's word. Whatever could lead out of the folder has been taken out of it, and this makes
        // sure of that in the system's own terms: to Windows some names mean a device, a serial port for one, in whichever
        // folder they are written, and it knows more of them than any list of ours.
        string inside = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetDirectoryName(Path.GetFullPath(path)) != inside) throw new IOException(L.T("That name is not valid."));

        Stream file = Create(path);
        _end = whole =>
        {
            if (!whole) File.Delete(path);
            else if (modified is { } time) SetTime(path, time);
        };
        return file;
    }

    /// <summary>
    /// Begins the file for a place the user chose. It grows beside that place and is put there once it is whole, so that a
    /// transfer that fails does not cost the user the file that was there before.
    /// </summary>
    public Stream At(string place)
    {
        string part = PaneZmodemHost.Unused(place + PartSuffix);
        Stream file = Create(part);
        _end = whole =>
        {
            if (whole) PutInPlace(part, place);
            else File.Delete(part);
        };
        return file;
    }

    // Another program can have the file open that is to be replaced. What took minutes to arrive over a serial line is not
    // thrown away for that: it is left beside the place under another name, and the user is told which.
    private static void PutInPlace(string part, string place)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && File.Exists(place)) File.SetUnixFileMode(part, File.GetUnixFileMode(place));
            File.Move(part, place, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string kept = part;
            try
            {
                string free = PaneZmodemHost.Unused(place);
                File.Move(part, free);
                kept = free;
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                // Then it keeps the name it was received under.
            }

            if (!File.Exists(kept)) throw;
            throw new IOException(L.T("The file arrived, but could not be saved as {0}, which may be open in another program. It was saved as {1} instead.", place, kept), ex);
        }
    }

    /// <summary>The same for a place out of the system's own dialog, which on a phone has no path and can only be written to where it is.</summary>
    public async Task<Stream> AtAsync(IStorageFile place)
    {
        if (place.TryGetLocalPath() is string path) return At(path);

        Stream file = await place.OpenWriteAsync().ConfigureAwait(false);
        _end = whole =>
        {
            if (!whole) _ = RemoveAsync(place);
        };
        return file;
    }

    /// <summary>Closes the file that was begun last.</summary>
    public void Finish(Stream file, bool complete)
    {
        Action<bool>? end = Interlocked.Exchange(ref _end, null);

        // Closing writes out what is still held back, and on a full disk it is that which fails.
        bool whole = false;
        try
        {
            file.Dispose();
            whole = complete;
        }
        finally
        {
            end?.Invoke(whole);
        }
    }

    // Never over a file that is there already, not even one that came to be there a moment ago.
    private static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous);

    private static void SetTime(string path, DateTimeOffset time)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, time.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // Not every time the other side can name is one a file can have, and the file is no worse for it.
        }
    }

    private static async Task RemoveAsync(IStorageFile place)
    {
        try
        {
            await place.DeleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // What is left of the file stays where the user put it.
        }
    }
}

/// <summary>Connects an Xmodem or Ymodem transfer in a terminal to the user: what to accept, how it is going, how it ended.</summary>
/// <param name="session">The connection the transfer has. The pane may have another one by the time something is said about it.</param>
/// <param name="protocol">What the user knows the transfer as.</param>
/// <param name="place">Where the user wants the file, when it is Xmodem that brings one.</param>
internal sealed class PaneModemHost(TerminalPane pane, TerminalSession session, string protocol, ModemPlace? place) : IModemHost
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(120);

    private readonly ModemDownload _download = new();
    private bool _acceptAll;
    private DateTime _lastProgress;

    /// <summary>
    /// Says that the other side has yet to begin. From here on nothing that is typed reaches the connection, so the way
    /// out has to be in sight from the start.
    /// </summary>
    public void ShowWaiting() => ShowCard($"{protocol}\n{L.T("Waiting for the other side to start.")}");

    public async Task<Stream?> AcceptFileAsync(string name, long size, DateTimeOffset? modified, CancellationToken cancellation)
    {
        if (place is not null) return await place.Begin(_download);

        if (!_acceptAll)
        {
            string amount = size > 0 ? FileText.Size(size) : L.T("size unknown");
            Task<(bool Accept, bool ForAll)> question = Dispatcher.UIThread.InvokeAsync(() => pane.Owner.Dialogs.AskZmodemFileAsync(LocalNames.Safe(name), amount, ElioPaths.DownloadDirectory));
            var (accept, forAll) = await question.WaitAsync(cancellation);
            if (!accept) return null;
            _acceptAll = forAll;
        }

        return _download.Into(ElioPaths.DownloadDirectory, name, modified);
    }

    public void FinishFile(Stream file, bool complete) => _download.Finish(file, complete);

    public void ShowProgress(string name, long done, long total)
    {
        if (DateTime.UtcNow - _lastProgress < ProgressInterval && done != total) return;
        _lastProgress = DateTime.UtcNow;

        string amount = total > 0 ? $"{FileText.Size(done)} / {FileText.Size(total)}" : FileText.Size(done);
        OnPane(() => ShowCard($"{protocol}: {LocalNames.Safe(place?.Name ?? name)}\n{amount}"));
    }

    public void Finished(string? problem)
    {
        OnPane(pane.HideStatus);
        if (problem is not null) Dispatcher.UIThread.Post(() => _ = pane.Owner.Dialogs.ShowMessageAsync(protocol, problem));
    }

    // By the time this runs the pane may have been closed or connected anew. And once the connection has ended, the pane
    // says so and offers to connect again, which nothing about the transfer may cover or take away.
    private void OnPane(Action action) => Dispatcher.UIThread.Post(() =>
    {
        if (pane.View.Session == session && !session.HasEnded) action();
    });

    private void ShowCard(string text) => pane.ShowStatus(text, L.T("Cancel"), () =>
    {
        session.CancelModem();

        // The button goes away, and typing is meant for the terminal again. A phone's keyboard waits for a tap.
        if (!AppServices.MobileLayout) pane.View.Focus();
    });
}

/// <content>Sending and receiving files with Xmodem and Ymodem, in a terminal whose other side the user has started by hand.</content>
public sealed partial class WorkspaceView
{
    /// <summary>The transfers there are. Which size of block a sender uses is only asked where Elio is the sender: it receives both.</summary>
    internal static IReadOnlyList<ModemChoice> ModemChoices =>
    [
        new(L.T("Send a file with Xmodem"), ModemProtocol.Xmodem, Sends: true),
        new(L.T("Send a file with Xmodem-1K"), ModemProtocol.Xmodem1K, Sends: true),
        new(L.T("Send files with Ymodem"), ModemProtocol.Ymodem, Sends: true),
        new(L.T("Receive a file with Xmodem"), ModemProtocol.Xmodem, Sends: false),
        new(L.T("Receive files with Ymodem"), ModemProtocol.Ymodem, Sends: false),
    ];

    private static MenuItem ModemMenu(TerminalPane pane) => new()
    {
        Header = L.T("Xmodem and Ymodem"),
        ItemsSource = ModemChoices.Select(choice => MenuItemFor(choice.Title, () => _ = pane.Owner.TransferWithModemAsync(pane, choice))).ToList(),
    };

    /// <summary>Starts a transfer in the terminal in front.</summary>
    internal async Task TransferWithModemAsync(ModemChoice choice)
    {
        if (_current?.ActiveTerminal is TerminalPane active) await TransferWithModemAsync(active, choice);
    }

    /// <summary>Asks what to send or where to save it, and hands the pane's connection over for it.</summary>
    private async Task TransferWithModemAsync(TerminalPane pane, ModemChoice choice)
    {
        if (await FreeForModemAsync(pane, choice) is null) return;

        IReadOnlyList<ModemFile>? files = null;
        ModemPlace? place = null;
        try
        {
            if (choice.Sends) files = await ChooseModemFilesAsync(choice);
            else if (choice.Protocol != ModemProtocol.Ymodem) place = await ChooseModemPlaceAsync(choice);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowMessageAsync(choice.Title, ErrorText.Of(ex));
            return;
        }
        finally
        {
            // What was just closed had the keyboard. Typing is meant for the terminal, whatever was chosen.
            if (!AppServices.MobileLayout) pane.View.Focus();
        }

        bool chosen = choice.Sends ? files is { Count: > 0 } : choice.Protocol == ModemProtocol.Ymodem || place is not null;
        if (!chosen) return;

        // Looked at once more: meanwhile the connection may have ended or been made anew, or another transfer have begun.
        if (await FreeForModemAsync(pane, choice) is not TerminalSession session) return;

        var host = new PaneModemHost(pane, session, choice.Protocol == ModemProtocol.Ymodem ? "Ymodem" : "Xmodem", place);
        bool started = files is not null ? session.SendWithModem(choice.Protocol, files, host) : session.ReceiveWithModem(choice.Protocol, host);
        if (started) host.ShowWaiting();
    }

    /// <summary>The pane's connection if a transfer can have it now. If it cannot, the user is told why and there is none.</summary>
    private async Task<TerminalSession?> FreeForModemAsync(TerminalPane pane, ModemChoice choice)
    {
        // A pane without a connection says so itself.
        if (pane.View.Session is not { HasEnded: false } session) return null;

        string? reason = !CarriesFiles(pane) ? L.T("Files cannot be sent through this terminal: Mosh and the Windows console change what passes through them.")
            : session.ModemActive || session.ZmodemActive ? L.T("Another file transfer is running in this terminal.")
            : null;
        if (reason is null) return session;

        await _dialogs.ShowMessageAsync(choice.Title, reason);
        return null;
    }

    /// <summary>
    /// Whether bytes pass through the pane's connection the way they are. Mosh passes on what is on the server's screen and
    /// not what was printed there, and the console Windows gives a local shell rewrites what programs print.
    /// </summary>
    private static bool CarriesFiles(TerminalPane pane) => pane.OpenTransport is not null || pane.Host.Kind switch
    {
        HostKind.Local => !OperatingSystem.IsWindows(),
        HostKind.Ssh => pane.Host.Localtonet || !Resolve(pane.Host).UseMosh,
        _ => true,
    };

    private async Task<IReadOnlyList<ModemFile>> ChooseModemFilesAsync(ModemChoice choice)
    {
        if (PickLocalFiles is { } pick) return (await pick()).Select(ModemFile.FromPath).ToList();
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return [];

        var files = new List<ModemFile>();
        foreach (IStorageFile file in await storage.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = choice.Protocol == ModemProtocol.Ymodem, Title = choice.Title }))
        {
            if (file.TryGetLocalPath() is string path)
            {
                files.Add(ModemFile.FromPath(path));
                continue;
            }

            // A phone hands over a file without a path, which is read through what the picker gave.
            StorageItemProperties about = await file.GetBasicPropertiesAsync();
            files.Add(new ModemFile(file.Name, about.Size is ulong size and <= long.MaxValue ? (long)size : -1, about.DateModified, _ => file.OpenReadAsync()));
        }

        return files;
    }

    /// <summary>Asks where the file goes that Xmodem brings, since it does not say what it is called.</summary>
    private async Task<ModemPlace?> ChooseModemPlaceAsync(ModemChoice choice)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is { CanSave: true } storage)
        {
            // The dialog is what asks before a file is replaced, so it is told to.
            IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = choice.Title, ShowOverwritePrompt = true });
            return file is null ? null : new ModemPlace(file.Name, download => download.AtAsync(file));
        }

        // An iPhone has no such dialog. The user gives the name, and the file goes where the ones Ymodem brings go.
        string? name = await _dialogs.AskTextAsync(choice.Title, L.T("File name"), null, L.T("Save"));
        return name is null ? null : new ModemPlace(name, download => Task.FromResult(download.Into(ElioPaths.DownloadDirectory, name, null)));
    }
}
