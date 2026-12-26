using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Files;

namespace Elio.UI;

/// <summary>
/// Asks one connection how its server is doing, each time it is told to, and keeps what is needed from one answer to
/// the next.
/// </summary>
/// <remarks>
/// <para>
/// Asking runs a command on the server that the user did not type, so it is also decided here when to stop. A server
/// that has never answered is asked once and then left alone: on a Windows server, a router, or a server that allows
/// no second channel, the question only fails, and asking it every few seconds would fill that server's log for
/// nothing. A server that has answered before gets three tries in a row, so that one answer lost on the way costs
/// nothing, and a server in trouble is not given more to do. A new connection starts with a new one of these, and
/// turning the switch off and on starts them all over.
/// </para>
/// <para>All of it is used from the thread the windows live on. Only the asking itself happens elsewhere.</para>
/// </remarks>
/// <param name="read">Asks the server once. Null means it gave nothing that could be read.</param>
/// <param name="clock">The time in milliseconds, from any starting point. Replaced in tests.</param>
internal sealed class ServerWatch(Func<CancellationToken, Task<ServerStatus?>> read, Func<long>? clock = null)
{
    private const int Tries = 3;

    /// <summary>How often the server in front is asked how it is doing.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How far apart two readings of the processors may be and still be compared. What the processors did over the
    /// half hour a tab was at the back is not how busy they are now, and would be shown as if it were.
    /// </summary>
    internal static readonly TimeSpan OldestCpuReading = Interval * 4;

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private bool _asking;
    private bool _answered;
    private int _misses;
    private CpuReading? _cpu;
    private long _cpuAt;
    private long _askedAt;

    /// <summary>The session that runs over this connection, once it has started.</summary>
    public TerminalSession? Session { get; set; }

    /// <summary>Whether the server has been asked at all since this began, or began again.</summary>
    public bool Asked { get; private set; }

    /// <summary>
    /// Whether the server was asked so short a while ago that it is not yet its turn again. What it said then is
    /// still as new as anything shown between two questions.
    /// </summary>
    public bool AskedLately => Asked && _clock() - _askedAt < Interval.TotalMilliseconds;

    /// <summary>What the server said to the last question. Null while that is still out, and when the answer was none.</summary>
    public ServerStatus? Status { get; private set; }

    /// <summary>How busy the processors were between the last two answers, when there were two to compare.</summary>
    public double? CpuPercent { get; private set; }

    /// <summary>Whether the server is no longer asked, for the reasons this class gives.</summary>
    public bool GaveUp => _answered ? _misses >= Tries : _misses > 0;

    /// <summary>
    /// Asks the server, unless it is still busy with the last question or is no longer asked. False when nothing was
    /// asked, and then nothing here has changed.
    /// </summary>
    public async Task<bool> AskAsync()
    {
        if (_asking || GaveUp) return false;

        _asking = true;
        Asked = true;
        _askedAt = _clock();
        (Status, CpuPercent) = (null, null);
        ServerStatus? status;
        try
        {
            // Opening the channel waits for the server, which the UI thread must not do.
            status = await Task.Run(() => read(CancellationToken.None));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever went wrong on the way comes to the same thing: no answer this time.
            status = null;
        }
        finally
        {
            _asking = false;
        }

        Take(status);
        return true;
    }

    private void Take(ServerStatus? status)
    {
        Status = status;
        if (status is null)
        {
            _misses++;
            return;
        }

        _answered = true;
        _misses = 0;

        long now = _clock();
        if (status.Cpu is { } cpu && _cpu is { } before && now - _cpuAt <= OldestCpuReading.TotalMilliseconds) CpuPercent = cpu.PercentSince(before);
        (_cpu, _cpuAt) = (status.Cpu, now);
    }

    /// <summary>Forgets that the server gave nothing, so that it is asked again. The user turning the switch off and on is what calls for it.</summary>
    public void StartOver()
    {
        (_answered, _misses, Asked) = (false, 0, false);
        (Status, CpuPercent) = (null, null);
    }
}

/// <summary>Says how a server is doing in the few words there is room for under a terminal, and the rest in a tooltip.</summary>
internal static class ServerStatusText
{
    // The same mark the line under a terminal puts between its own parts.
    private const string Between = "  \u00b7  ";

    /// <summary>
    /// The short form, such as "CPU 12%  ·  Memory 3.1 / 8 GB  ·  Disk 61%  ·  Load 0.42". What the server did not
    /// say is left out, and null means there is nothing to say at all. On a phone only the three shares are given,
    /// which is what fits beside the address.
    /// </summary>
    public static string? Line(ServerStatus status, double? cpuPercent, bool phone)
    {
        var parts = new List<string>(4);
        if (cpuPercent is double busy && double.IsFinite(busy)) parts.Add(L.T("CPU {0}%", Whole(busy)));
        if (status.Memory is { } memory)
        {
            (string used, string total) = Sizes(memory);
            parts.Add(phone ? L.T("Memory {0}%", Whole(memory.Percent)) : L.T("Memory {0} / {1}", used, total));
        }

        if (status.Disk is { } disk) parts.Add(L.T("Disk {0}%", Whole(disk.Percent)));
        if (!phone && status.Load is { } load) parts.Add(L.T("Load {0}", Average(load.One)));
        return parts.Count == 0 ? null : string.Join(Between, parts);
    }

    /// <summary>
    /// What the short form has no room for, a line each: the disk's sizes, the three load averages and how long the
    /// server has been running. A server that does not say how busy its processors or its memory are, as a Mac and
    /// the BSDs do not, has that said here, so that nobody is left wondering where those two went.
    /// </summary>
    public static string? Tip(ServerStatus status)
    {
        var lines = new List<string>(5);
        if (status.Disk is { } disk) lines.Add(L.T("Disk: {0} of {1} in use", FileText.Size(disk.Used), FileText.Size(disk.Total)));
        if (status.Load is { } load) lines.Add(L.T("Load over 1, 5 and 15 minutes: {0}  {1}  {2}", Average(load.One), Average(load.Five), Average(load.Fifteen)));
        if (status.Uptime is { } running) lines.Add(L.T("Running for {0}", Duration(running)));
        if (status.Cpu is null) lines.Add(L.T("CPU: not known"));
        if (status.Memory is null) lines.Add(L.T("Memory: not known"));
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    // A share as a whole number. Whatever was handed in, what is shown stays between 0 and 100.
    private static int Whole(double percent) => double.IsFinite(percent) ? (int)Math.Round(Math.Clamp(percent, 0, 100)) : 0;

    private static string Average(double load) => load.ToString("0.00", CultureInfo.CurrentCulture);

    // "3.1 / 7.8 GB" when both are in the same unit, which then needs saying only once, and "512 MB / 7.8 GB" when
    // they are not. The sizes are written the way the file lists write them.
    private static (string Used, string Total) Sizes(Usage use)
    {
        string used = FileText.Size(use.Used);
        string total = FileText.Size(use.Total);
        int unit = used.LastIndexOf(' ');
        return unit > 0 && total.EndsWith(used[unit..], StringComparison.Ordinal) ? (used[..unit], total) : (used, total);
    }

    // From a day on, the minutes no longer matter.
    private static string Duration(TimeSpan time) =>
        time.TotalDays >= 1 ? L.T("{0} d {1} h", (int)time.TotalDays, time.Hours) : FileText.Duration(time.TotalSeconds);
}

/// <content>What a terminal's pane keeps and shows about how its server is doing.</content>
public sealed partial class TerminalPane
{
    /// <summary>
    /// The way to ask this pane's server how it is doing: over the connection its shell runs on. Null for every pane
    /// that is not a shell on an SSH server, and those are never asked.
    /// </summary>
    internal ServerWatch? ServerWatch { get; set; }

    /// <summary>What the line under the terminal says about the server, or null while it says nothing about it.</summary>
    internal string? ServerReadout { get; private set; }

    /// <summary>
    /// Takes what the line under the terminal is to say about the server from now on, with the rest in the line's
    /// tooltip, or takes both away. True if the line has to be written again.
    /// </summary>
    internal bool ShowServerStatus(ServerStatus? status, double? cpuPercent)
    {
        string? readout = status is null ? null : ServerStatusText.Line(status, cpuPercent, AppServices.MobileLayout);

        // On the whole foot of the pane, so that the pointer does not have to find the letters.
        ToolTip.SetTip(_bar.Parent as Control ?? _bar, status is null || readout is null ? null : ServerStatusText.Tip(status));
        if (readout == ServerReadout) return false;

        ServerReadout = readout;
        return true;
    }
}

/// <content>How the server in front is doing, asked every few seconds and said in the line under its terminal.</content>
public sealed partial class WorkspaceView
{
    // Whether the app as a whole is out of sight. Only a phone ever says so, and it says so only at the moment it
    // happens, so this listens from the first workspace on, with the switch on or off. Whoever started listening
    // only once the switch is turned would not know where the app is until it next moves.
    private static volatile bool _appInBackground = ListenToApp();

    private DispatcherTimer? _statusTimer;
    private Window? _statusWindow;

    // The pane whose server is being asked. There is never more than one in a window.
    private TerminalPane? _statusPane;

    // The line that said what turning this on means, to take it away again if it is still there.
    private Control? _statusNotice;

    /// <summary>
    /// Turns the readout of how the server in front is doing on or off, for every window and for good. It is off
    /// until someone turns it on here: to read the numbers Elio runs a command on the server that nobody typed, and a
    /// server may record or report every command.
    /// </summary>
    public void ToggleServerStatus()
    {
        AppSettings settings = AppServices.Settings;
        settings.ShowServerStatus = !settings.ShowServerStatus;

        // A server that gave nothing is not asked again by itself. Off and on is how the user says "ask once more".
        foreach (TerminalPane pane in All.SelectMany(w => w._tabs).SelectMany(t => t.Panes)) pane.ServerWatch?.StartOver();

        // Saving tells every window, and each then looks at what it has in front.
        AppServices.SaveSettings();

        foreach (WorkspaceView workspace in All)
        {
            if (workspace._statusNotice is { } notice && ReferenceEquals(workspace._updateBar.Child, notice)) workspace._updateBar.IsVisible = false;
            workspace._statusNotice = null;
        }

        if (!settings.ShowServerStatus) return;

        // Said where the switch was turned: what the readout costs, and that it is on, since with no SSH server in
        // front, or one that cannot answer, there is nothing else to see.
        ShowNotice(L.T("While this is on, Elio runs a short command on the SSH server in front every {0} seconds. A server that records commands records it too.", (int)ServerWatch.Interval.TotalSeconds));
        _statusNotice = _updateBar.Child;
    }

    /// <summary>
    /// Ties the connection made last to the session that has just started over it. A pane that got its session some
    /// other way, such as over Mosh after having been an SSH shell before, keeps nothing to be asked through.
    /// </summary>
    private void ServerSessionStarted(TerminalPane pane, TerminalSession session)
    {
        if (pane.ServerWatch is { Session: null } watch) watch.Session = session;
        else pane.ServerWatch = null;

        WatchServerStatus();
    }

    /// <summary>
    /// Looks again at which server, if any, is to be asked how it is doing, and starts or stops asking to match.
    /// Called whenever that may have changed: a tab or a pane came to the front, a session started or ended, the
    /// window was left or come back to, the switch was turned.
    /// </summary>
    /// <remarks>
    /// Only one server is ever asked: the one in the pane the user is in, in the tab in front, while the window is the
    /// one being worked in. Everything else is left in peace, and so is every server once nobody is looking, which
    /// also keeps an idle app idle. A pane that stops being asked loses its readout at once, since numbers that are
    /// no longer kept up are worse than none.
    /// </remarks>
    /// <param name="due">Whether it is time to ask again.</param>
    private void WatchServerStatus(bool due = false)
    {
        TerminalPane? pane = ServerPaneInFront();
        if (!ReferenceEquals(pane, _statusPane))
        {
            if (_statusPane is { } before && before.ShowServerStatus(null, null)) UpdateBar(before);
            _statusPane = pane;

            // Counted from now, so that the next question follows by a whole interval.
            _statusTimer?.Stop();

            // A pane that is back after a moment shows what its server said a moment ago, and the server is not asked
            // before its turn. Going to and fro between two windows must not be a way to ask it ten times a second.
            if (pane?.ServerWatch is { AskedLately: true } asked)
            {
                if (pane.ShowServerStatus(asked.Status, asked.CpuPercent)) UpdateBar(pane);
            }
            else
            {
                due = true;
            }
        }

        if (pane?.ServerWatch is not { } watch)
        {
            _statusTimer?.Stop();
            return;
        }

        if (_statusTimer is null)
        {
            _statusTimer = new DispatcherTimer { Interval = ServerWatch.Interval };
            _statusTimer.Tick += (_, _) => WatchServerStatus(due: true);
        }

        if (!_statusTimer.IsEnabled) _statusTimer.Start();
        if (due || !watch.Asked) _ = AskServerAsync(pane, watch);
    }

    /// <summary>
    /// The pane whose server is to be asked right now, or null: the switch is off, what is in front is not a live
    /// shell on an SSH server that still answers, or this is not where the user is working.
    /// </summary>
    /// <remarks>
    /// A local shell, a Telnet or serial line, a tmux pane and a terminal someone else shares never have anything to
    /// ask through, and neither has a Mosh session, whose SSH connection ended once Mosh was started.
    /// </remarks>
    private TerminalPane? ServerPaneInFront()
    {
        if (!AppServices.Settings.ShowServerStatus) return null;
        if (_current?.ActiveTerminal is not { Host.Kind: HostKind.Ssh, ServerWatch: { GaveUp: false } watch } pane) return null;
        if (pane.View.Session is not { HasEnded: false } session || !ReferenceEquals(watch.Session, session)) return null;

        return IsInFront() ? pane : null;
    }

    /// <summary>
    /// Whether this is where the user is working: in the window that has the keyboard, or on a phone, which has no
    /// windows, in the app while it is on screen and not locked. Asked for only while the switch is on, and from the
    /// first time on the window says when its answer changes.
    /// </summary>
    private bool IsInFront()
    {
        // While Elio is locked nothing is to be done, and this is something done.
        if (_appInBackground || AppServices.Lock.HidesContent) return false;

        switch (TopLevel.GetTopLevel(this))
        {
            case Window window:
                if (!ReferenceEquals(window, _statusWindow))
                {
                    _statusWindow = window;
                    window.Activated += (_, _) => WatchServerStatus();
                    window.Deactivated += (_, _) => WatchServerStatus();
                }

                // Looked at before every question, so a window that was hidden or minimized without saying that it
                // was left is not taken for the one being worked in.
                return window.IsActive && window.IsVisible && window.WindowState != WindowState.Minimized;
            case null:
                // Not on screen.
                return false;
            default:
                return true;
        }
    }

    private static bool ListenToApp()
    {
        AppServices.WentToBackground += () => AppMoved(toBackground: true);
        AppServices.CameToForeground += () => AppMoved(toBackground: false);
        AppServices.Lock.Changed += LookAgainEverywhere;
        return false;
    }

    private static void AppMoved(bool toBackground)
    {
        _appInBackground = toBackground;
        PauseMacScreens(toBackground);
        LookAgainEverywhere();
    }

    // What says that the app moved or was unlocked says it on a thread of its own choosing. With the switch off
    // there is nothing to look at, and nothing is done.
    private static void LookAgainEverywhere()
    {
        if (!AppServices.Settings.ShowServerStatus) return;

        Dispatcher.UIThread.Post(() =>
        {
            foreach (WorkspaceView workspace in All.ToList()) workspace.WatchServerStatus();
        });
    }

    private static async Task AskServerAsync(TerminalPane pane, ServerWatch watch)
    {
        if (!await watch.AskAsync()) return;

        // The answer may come after the pane went to the back, was closed, connected again or moved to another
        // window. It is shown only if this is still the connection being asked, wherever the pane is by now.
        WorkspaceView owner = pane.Owner;
        if (!ReferenceEquals(owner._statusPane, pane) || !ReferenceEquals(pane.ServerWatch, watch)) return;

        if (pane.ShowServerStatus(watch.Status, watch.CpuPercent)) UpdateBar(pane);

        // A server that is no longer asked needs no timer either.
        if (watch.GaveUp) owner.WatchServerStatus();
    }
}
