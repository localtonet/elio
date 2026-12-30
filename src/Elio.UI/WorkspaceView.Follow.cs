using Avalonia.Controls;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Files;

namespace Elio.UI;

/// <summary>
/// Which folder a terminal on a server is in. A shell that says so by itself is believed, and where none does the server
/// is asked, over the terminal's own connection.
/// </summary>
/// <remarks>
/// <para>
/// Only a command takes a shell to another folder, and after a command there is output. So the server is asked once the
/// output has come to rest, and not by the clock: a terminal in which nothing happens costs nothing. One that never rests
/// for long, as with a program that shows the time, is asked about ever less often until Enter is pressed again.
/// </para>
/// <para>
/// A server that has never had an answer is asked once and then left alone, as <see cref="ServerWatch"/> does it and for
/// the same reasons. A new session starts with a new one of these, and turning the switch on starts it over.
/// </para>
/// <para>All of it is used from the thread the windows live on, except where something else is said.</para>
/// </remarks>
/// <param name="ask">Asks the server once, given where the terminal is thought to be. Null where there is no way to ask.</param>
/// <param name="enteredAt">When Enter was last pressed in the terminal, on the same clock. Zero for never.</param>
/// <param name="clock">The time in milliseconds, from any starting point. Replaced in tests.</param>
/// <param name="doesShellWait">Asks the server whether a shell waits for commands in the terminal, which it may not be able to tell. Null where there is no way to ask.</param>
internal sealed class TerminalFolder(Func<string?, CancellationToken, Task<string?>>? ask, Func<long> enteredAt, Func<long>? clock = null, Func<CancellationToken, Task<bool?>>? doesShellWait = null)
{
    private const int Tries = 3;

    /// <summary>How long nothing has to be printed before the output counts as at rest.</summary>
    internal static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(250);

    /// <summary>How long is waited at least between two questions, right after a command and in the long run.</summary>
    internal static readonly TimeSpan ShortestPause = TimeSpan.FromMilliseconds(500), LongestPause = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private TimeSpan _pause = ShortestPause;
    private string? _computer;
    private volatile bool _unsure = true;
    private long _outputAt = long.MinValue / 2;
    private long _askedAt = long.MinValue / 2;
    private long? _saidAt;
    private Task<bool>? _question;
    private bool _answered;
    private int _misses;

    /// <summary>The folder, as far as it is known.</summary>
    public string? Path { get; private set; }

    /// <summary>Whether the server is no longer asked, for the reasons this class gives.</summary>
    public bool GaveUp => ask is null || (_answered ? _misses >= Tries : _misses > 0);

    /// <summary>
    /// How long to wait before the server is asked, or null when nothing calls for it: nothing was printed since it last
    /// was, or the shell has said by itself where it is since the last command.
    /// </summary>
    public TimeSpan? Due
    {
        get
        {
            if (!_unsure || _question is { IsCompleted: false } || GaveUp || _saidAt >= enteredAt()) return null;

            TimeSpan pause = enteredAt() > _askedAt ? ShortestPause : _pause;
            double at = Math.Max(Volatile.Read(ref _outputAt) + Rest.TotalMilliseconds, _askedAt + pause.TotalMilliseconds);
            return TimeSpan.FromMilliseconds(Math.Max(0, at - _clock()));
        }
    }

    /// <summary>Whether something was printed, and nothing more for a moment, as when a shell waits at its prompt.</summary>
    public bool AtRest => Volatile.Read(ref _outputAt) is > 0 and long at && _clock() - at >= Rest.TotalMilliseconds;

    /// <summary>Whether anything was printed yet.</summary>
    public bool HasPrinted => Volatile.Read(ref _outputAt) > 0;

    /// <summary>Something was printed. Called on whatever thread notices it.</summary>
    public void Printed()
    {
        Volatile.Write(ref _outputAt, _clock());
        _unsure = true;
    }

    /// <summary>The shell said where it is. True if that is another folder than before.</summary>
    public bool Said(string reported)
    {
        if (ReportedDirectory.OnServer(reported) is not (string computer, string path)) return false;

        // The shell of the login is the first to say something. A name other than the one it gave its computer comes from
        // a shell somewhere else, reached from there, and the folders it speaks of are not on this server.
        if (computer.Length > 0)
        {
            _computer ??= computer;
            if (!computer.Equals(_computer, StringComparison.OrdinalIgnoreCase)) return false;
        }

        _saidAt = _clock();
        return Moved(path);
    }

    /// <summary>Asks the server, unless it is no longer asked. While it thinks, this is that same question. True if the terminal is in another folder than before.</summary>
    public Task<bool> AskAsync()
    {
        if (_question is { IsCompleted: false } asked) return asked;
        return GaveUp ? Task.FromResult(false) : _question = AskOnceAsync();
    }

    /// <summary>Whether a shell waits for commands in the terminal. Null where that cannot be known.</summary>
    public async Task<bool?> DoesShellWaitAsync()
    {
        if (doesShellWait is null) return null;
        try
        {
            using var patience = new CancellationTokenSource(Patience);
            return await Task.Run(() => doesShellWait(patience.Token));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<bool> AskOnceAsync()
    {
        if (enteredAt() > _askedAt) _pause = ShortestPause;
        _unsure = false;
        _askedAt = _clock();
        string? known = Path;
        string? folder = null;
        bool failed = false;
        try
        {
            using var patience = new CancellationTokenSource(Patience);

            // Opening the channel waits for the server, which the UI thread must not do.
            folder = await Task.Run(() => ask!(known, patience.Token));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failed = true;
        }

        if (folder is null)
        {
            // A server that has said it before cannot always: what is in front may hide where it is.
            if (failed || !_answered) _misses++;
            return false;
        }

        (_answered, _misses) = (true, 0);

        // What the shell said meanwhile is newer.
        if (Path != known) return false;

        bool moved = Moved(folder);
        _pause = moved ? ShortestPause : _pause * 2 > LongestPause ? LongestPause : _pause * 2;
        return moved;
    }

    private bool Moved(string path)
    {
        if (path == Path) return false;
        Path = path;
        return true;
    }

    /// <summary>Asks again soon, also a server that gave nothing. The user turning the switch on is what calls for it.</summary>
    public void StartOver()
    {
        (_answered, _misses, _unsure) = (false, 0, true);
        _pause = ShortestPause;
    }
}

/// <summary>One server's side of a file pane, and the terminal beside it whose folder it can follow.</summary>
internal sealed class ServerSide(FilePanel panel, HostEntry server)
{
    public FilePanel Panel { get; } = panel;

    public HostEntry Server { get; } = server;

    public TerminalPane? Terminal { get; set; }
}

/// <content>The list of a server's files goes where the terminal beside it goes.</content>
public sealed partial class WorkspaceView
{
    // What is waited for the folder when files are opened beside a terminal. They are connected to meanwhile.
    private static readonly TimeSpan FolderPatience = TimeSpan.FromSeconds(3);

    // Runs only while a server is due to be asked.
    private DispatcherTimer? _folderTimer;

    private static IEnumerable<ServerSide> SidesOf(WorkspaceTab tab) => tab.AllPanes.OfType<FilesPane>().SelectMany(f => f.Sides);

    private static void ListenToSides(FilesPane files)
    {
        foreach (ServerSide side in files.Sides) side.Panel.FollowsChanged += () => _ = OnFollowsChangedAsync(files, side);
    }

    /// <summary>Has a pane's new session tell which folder it is in, if it is on a server.</summary>
    private static void WatchFolderOf(TerminalPane pane, TerminalSession session)
    {
        // A tmux pane and a terminal someone else shares have entries of their own, which no list of files belongs to.
        if (pane.Host.Kind != HostKind.Ssh || pane.OpenTransport is not null)
        {
            pane.Folder = null;
            return;
        }

        // Following takes commands beside the shell.
        var transport = pane.Ssh as ISshTerminal;
        var folder = new TerminalFolder(transport is null ? null : (known, cancellation) => transport.Files.FolderOfTerminalAsync(known, cancellation), () => session.EnteredAt,
            doesShellWait: transport is null ? null : cancellation => transport.Files.DoesShellWaitAsync(cancellation));
        pane.Folder = folder;

        // Both arrive on the thread output is read on, and the first may do so without end. The window is told once until it has looked.
        int told = 0;
        session.Printed += () =>
        {
            folder.Printed();
            if (!pane.IsFollowed || Interlocked.Exchange(ref told, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref told, 0);
                pane.Owner.AskForFolders();
            });
        };
        session.WorkingDirectoryChanged += reported => Dispatcher.UIThread.Post(() =>
        {
            if (folder.Said(reported) && ReferenceEquals(pane.Folder, folder)) OnFolderChanged(pane);
        });

        pane.Owner.AskForFolders();
    }

    /// <summary>
    /// Finds the terminal each file pane of a tab can follow: the one in use if it is on the same server, or else the one
    /// used last. Called whenever the panes of the tab in front, or which of them is in use, may have changed.
    /// </summary>
    private void FindTerminals(WorkspaceTab tab)
    {
        List<TerminalPane> terminals = tab.Panes.ToList();
        foreach (ServerSide side in SidesOf(tab))
        {
            bool Fits(TerminalPane? pane) => pane is not null && terminals.Contains(pane) && pane.Host.Id == side.Server.Id;

            var active = tab.Active as TerminalPane;
            TerminalPane? terminal = Fits(active) ? active : Fits(side.Terminal) ? side.Terminal : terminals.Find(Fits);
            side.Panel.CanFollow = terminal is not null;
            if (ReferenceEquals(terminal, side.Terminal)) continue;

            side.Terminal = terminal;
            GoAlong(side);
        }

        MarkFollowed(tab);
        AskForFolders();
    }

    private static void MarkFollowed(WorkspaceTab tab)
    {
        foreach (TerminalPane pane in tab.Panes) pane.IsFollowed = SidesOf(tab).Any(s => s.Terminal == pane && s.Panel.Follows);
    }

    private static void GoAlong(ServerSide side)
    {
        if (side.Panel.Follows && side.Terminal?.Folder?.Path is string path) side.Panel.GoAlong(path);
    }

    private static void OnFolderChanged(TerminalPane pane)
    {
        foreach (ServerSide side in SidesOf(pane.Tab).Where(s => s.Terminal == pane)) GoAlong(side);
    }

    /// <summary>
    /// Asks the servers of the terminals being followed where those are, each when it is its turn. Only those whose list
    /// of files is on screen are asked about: with nobody to see it, nothing has to go anywhere.
    /// </summary>
    internal void AskForFolders()
    {
        TimeSpan? next = null;
        if (_current is WorkspaceTab tab && IsShown())
        {
            IEnumerable<TerminalPane> followed = tab.AllPanes.OfType<FilesPane>().Where(f => tab.Zoomed is null || tab.Zoomed == f)
                .SelectMany(f => f.Sides).Where(s => s.Panel.Follows).Select(s => s.Terminal).OfType<TerminalPane>().Distinct();
            foreach (TerminalPane pane in followed.ToList())
            {
                if (pane.Folder?.Due is not TimeSpan wait) continue;
                if (wait <= TimeSpan.Zero) _ = AskForFolderAsync(pane);
                else if (next is null || wait < next) next = wait;
            }
        }

        _folderTimer?.Stop();
        if (next is not TimeSpan soon) return;

        if (_folderTimer is null)
        {
            _folderTimer = new DispatcherTimer();
            _folderTimer.Tick += (_, _) => AskForFolders();
        }

        _folderTimer.Interval = soon;
        _folderTimer.Start();
    }

    private static async Task AskForFolderAsync(TerminalPane pane)
    {
        if (pane.Folder is not { } folder) return;
        bool moved = await folder.AskAsync();

        // The pane may have been connected again, or moved to another tab or window, while the server thought.
        if (!ReferenceEquals(pane.Folder, folder)) return;
        if (moved) OnFolderChanged(pane);
        pane.Owner.AskForFolders();
    }

    /// <summary>The user had a list of files follow the terminal, or no longer. It goes there at once, or says why it cannot.</summary>
    private static async Task OnFollowsChangedAsync(FilesPane files, ServerSide side)
    {
        MarkFollowed(files.Tab);
        if (!side.Panel.Follows || side.Terminal is not { Folder: { } folder } terminal) return;

        folder.StartOver();
        GoAlong(side);
        await AskForFolderAsync(terminal);
        if (folder.Path is null && side.Panel.Follows && side.Terminal == terminal)
            side.Panel.ShowNotice(L.T("This server does not say which folder the terminal is in. \"Mark commands in this shell\" in the command palette makes bash, zsh and PowerShell say it."));
    }

    /// <summary>The folder a terminal is in, for files that are about to be opened beside it. Null if it cannot be known, or not soon enough.</summary>
    private static async Task<string?> FolderOfAsync(TerminalPane pane)
    {
        if (pane.Folder is not { } folder) return null;
        try
        {
            await folder.AskAsync().WaitAsync(FolderPatience);
        }
        catch (TimeoutException)
        {
            // What was known before the question has to do.
        }

        return folder.Path;
    }

    // How long a login may take, with what is typed after it, before a terminal is left where it is. This runs from the
    // first thing that is printed: some servers are busy for as long as that before they say anything.
    internal static TimeSpan LoginPatience { get; set; } = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SilentPatience = TimeSpan.FromMinutes(1);

    // How long closing waits at most for the servers to say where their terminals are.
    private static readonly TimeSpan LastFolderPatience = TimeSpan.FromSeconds(1);

    // Where a list of files is, or where it is to begin once it is connected.
    private static string? ShownIn(FilePanel panel) => panel.CurrentPath.Length > 0 ? panel.CurrentPath : panel.FirstFolder;

    private static bool GoesBack(TerminalPane pane) => pane.Host.Kind == HostKind.Ssh && pane.OpenTransport is null;

    // What a server runs in place of a shell, or types by itself after the login, may be a program that would get the command.
    // A server that cannot say whether a shell waits for it is not taken for one where it does.
    private static bool MayNotBeAShell(TerminalPane pane) => !string.IsNullOrWhiteSpace(pane.Host.RemoteCommand) || !string.IsNullOrWhiteSpace(pane.Host.LoginScript);

    // What cmd, PowerShell or Git Bash would not take as it is between double quotes.
    private const string NotForWindows = "\"\u201C\u201D\u201E$`%![]";

    /// <summary>The command that takes a shell to a folder, or null for one that it is not safe to go to.</summary>
    internal static string? CommandFor(string? path)
    {
        if (path is not { Length: > 0 } || path[0] != '/' || path.Any(char.IsControl)) return null;
        if (!(path.Length > 2 && char.IsAsciiLetter(path[1]) && path[2] == ':')) return $"cd {ShellQuote.Posix(path)}";

        // Windows, where it is not known which shell there is. All of them take this. Only cmd stays where it is when the
        // folder is on another drive.
        string windows = path.Length == 3 ? path[1..] + "\\" : path[1..].Replace('/', '\\');
        if (path.Any(NotForWindows.Contains)) return null;
        return windows.EndsWith('\\') ? $"cd {windows[..2]}/" : $"cd \"{windows}\"";
    }

    /// <summary>The folder of a terminal on a server that it is to be in again when it is opened the next time.</summary>
    private static string? FolderToKeep(TerminalPane pane) =>
        GoesBack(pane) && (pane.StartDirectory ?? pane.Folder?.Path) is string path && CommandFor(path) is not null ? path : null;

    /// <summary>
    /// Waits until a shell waits for commands in a terminal that was just connected. That can take a while: a login has its
    /// own things to run, and what is typed before it is through goes to whatever it starts. False if it is not to be waited
    /// for any longer, because it takes too long, the user has begun to type, or the terminal was connected again.
    /// </summary>
    private static async Task<bool> ShellWaitsAsync(TerminalPane pane, TerminalSession session, TerminalFolder folder)
    {
        bool printed = false;
        for (long end = Environment.TickCount64 + (long)SilentPatience.TotalMilliseconds; Environment.TickCount64 < end && !session.Typed && ReferenceEquals(pane.Folder, folder);)
        {
            if (!printed && folder.HasPrinted) (printed, end) = (true, Environment.TickCount64 + (long)LoginPatience.TotalMilliseconds);

            bool atRest = folder.AtRest;
            if (atRest)
            {
                bool? waits = await folder.DoesShellWaitAsync();

                // Where a script has more to type, a shell is at its prompt between two lines, and what it prints then is new.
                if (waits != false && folder.AtRest && Environment.TickCount64 < end) return waits ?? !MayNotBeAShell(pane);
            }

            await Task.Delay(atRest ? 250 : 50);
        }

        return false;
    }

    /// <summary>
    /// Takes a shell on a server to the folder it was in the last time, by typing the command for it once the prompt is there.
    /// Not if it is there already, nor if the user was faster and has begun to type.
    /// </summary>
    internal static async Task GoBackAsync(TerminalPane pane, TerminalSession session)
    {
        if (pane.StartDirectory is not string path || pane.Folder is not { } folder || !GoesBack(pane)) return;

        string? command = CommandFor(path);
        bool ready = command is not null && await ShellWaitsAsync(pane, session, folder);

        // Only now is the login through, which may have gone somewhere itself.
        if (ready) await FolderOfAsync(pane);

        // Connected again meanwhile, which has a try of its own.
        if (!ReferenceEquals(pane.Folder, folder)) return;

        pane.StartDirectory = null;
        if (!ready || session.Typed || folder.Path == path) return;

        // The blank in front keeps it out of the history of a shell that is set to leave such lines out.
        session.SendText($" {command}\r");
        await Task.Delay(TerminalFolder.Rest * 2);
        await AskForFolderAsync(pane);
    }

    private static List<TerminalPane> Unsure(IEnumerable<ContentPane> panes) =>
        panes.OfType<TerminalPane>().Where(p => GoesBack(p) && p.StartDirectory is null && p.Folder?.Due is not null).ToList();

    /// <summary>Whether servers have to be asked where their terminals are before what is open now can be saved.</summary>
    internal bool FoldersToAsk => AppServices.Settings.RestoreSessions && Unsure(_tabs.SelectMany(t => t.AllPanes)).Count > 0;

    /// <summary>Asks them, all at once and for a moment at most.</summary>
    internal Task AskForLastFoldersAsync() => FoldersToAsk ? AskForLastFoldersAsync(_tabs.SelectMany(t => t.AllPanes)) : Task.CompletedTask;

    private static async Task AskForLastFoldersAsync(IEnumerable<ContentPane> panes)
    {
        try
        {
            await Task.WhenAll(Unsure(panes).Select(p => p.Folder!.AskAsync())).WaitAsync(LastFolderPatience);
        }
        catch (TimeoutException)
        {
            // What was known before has to do.
        }
    }

    // Has a tab that was closed come back in the folders its terminals were in at the end. It is off the screen by now.
    private async Task NoteFoldersAsync(WorkspaceTab tab, List<ContentPane> panes, TabLayout kept)
    {
        if (Unsure(panes).Count == 0) return;

        await AskForLastFoldersAsync(panes);
        int place = _closedTabs.IndexOf(kept);
        if (place >= 0) _closedTabs[place] = tab.Describe(Export(tab.Root));
    }

    /// <summary>Whether this workspace can be seen: neither its window nor Elio is put away or locked.</summary>
    private bool IsShown() =>
        !_appInBackground && !AppServices.Lock.HidesContent
        && TopLevel.GetTopLevel(this) is { } top && (top is not Window window || (window.IsVisible && window.WindowState != WindowState.Minimized));
}
