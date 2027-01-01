using System.Text.RegularExpressions;
using Elio.Core;
using Elio.Sync;
using Elio.Terminal;
using Elio.UI.Terminal;

namespace Elio.UI;

/// <summary>State shared by every window.</summary>
public static class AppServices
{
    private static readonly JsonFileStore<AppSettings> SettingsStore = Stores.Settings();
    private static readonly JsonFileStore<SessionLayout> LayoutStore = Stores.Layout();
    private static readonly JsonFileStore<HostLibrary> HostStore = Stores.Hosts();
    private static List<(Regex Pattern, uint Color)>? _highlights;

    public static KnownHosts KnownHosts { get; } = new();

    public static LocaltonetAccount Localtonet { get; } = new();

    public static SyncCoordinator Sync { get; } = new();

    /// <summary>
    /// Reads a QR code with the camera and gives its text, or null if the user gave up. Set by a platform head
    /// that has a camera to do it with; null on the desktop, where the code is typed instead.
    /// </summary>
    public static Func<Task<string?>>? ScanQrCode { get; set; }

    /// <summary>
    /// Hands a file to the device's own way of saving it, under a name. Set where the app has no folders of the
    /// device to write into, as in a browser; null elsewhere.
    /// </summary>
    public static Action<string, byte[]>? SaveToDevice { get; set; }

    /// <summary>Puts the app away without ending it, where the system has a back button that would otherwise end it.</summary>
    public static Action? LeaveApp { get; set; }

    /// <summary>
    /// Keeps the system's own gestures out of these parts of the app's view, given in pixels, and lets them have the rest. Set
    /// by a platform head whose system has gestures that start on top of an app, as Android's swipe back does; null elsewhere.
    /// </summary>
    public static Action<IReadOnlyCollection<Avalonia.PixelRect>>? KeepGesturesOut { get; set; }

    /// <summary>
    /// Keeps the device from falling asleep until what it returns is disposed of. Set by a platform head whose device would
    /// otherwise stop in the middle of what an AI tool asked for; null elsewhere.
    /// </summary>
    public static Func<IDisposable>? KeepAwake { get; set; }

    /// <summary>
    /// Whether ssh:// and elio:// links open in Elio, as the operating system has it. Set by a desktop head that can
    /// change it; null where it cannot, as on a phone or a Mac, whose app bundle says so itself.
    /// </summary>
    public static ISystemRegistration? Links { get; set; }

    /// <summary>The menu item that opens a folder in the default local shell. Set by the Windows desktop app.</summary>
    public static ISystemRegistration? ExplorerMenu { get; set; }

    /// <summary>
    /// Shows a notification of the operating system about something in a window the user is not looking at. Set by a
    /// desktop head, which knows how its system shows one; null on a phone, where none is sent.
    /// </summary>
    public static Action<Avalonia.Controls.Window, SystemNotification>? ShowNotification { get; set; }

    private static LaunchRequest? _pendingLaunch;

    /// <summary>
    /// Asks the device to check who is holding it, with its fingerprint, face or passcode, showing the given reason.
    /// True only if the check succeeded. Set by a platform head that can do it; null elsewhere, and then there is no app lock.
    /// </summary>
    public static Func<string, Task<bool>>? Authenticate { get; set; }

    /// <summary>The lock that keeps Elio shut until the device's own check succeeds, for whoever turned it on.</summary>
    public static AppLock Lock { get; } = MakeLock();

    private static AppLock MakeLock()
    {
        var appLock = new AppLock(
            () => Settings.LockApp,
            on =>
            {
                Settings.LockApp = on;
                SaveSettings();
            },
            () => Authenticate,
            () => DateTimeOffset.UtcNow);

        // A link that came in while locked was kept back, and is due now.
        appLock.Changed += () =>
        {
            if (!appLock.IsLocked && TakePendingLaunch() is { } request) Launch(request);
        };
        return appLock;
    }

    /// <summary>Elio went out of sight. Every platform's own way of saying so ends up here.</summary>
    public static void AppWentToBackground()
    {
        Lock.WentToBackground();
        WentToBackground?.Invoke();
    }

    public static event Action? WentToBackground;

    /// <summary>Elio is in front of the user again. Every platform's own way of saying so ends up here.</summary>
    public static void AppCameToForeground()
    {
        Lock.CameToForeground();
        CameToForeground?.Invoke();
    }

    public static event Action? CameToForeground;

    /// <summary>The port forwards that run without a terminal. They belong to no window and end with Elio.</summary>
    public static AppTunnels Tunnels { get; } = MakeTunnels();

    private static AppTunnels MakeTunnels()
    {
        var tunnels = new AppTunnels();

        // A tunnel is a connection like a terminal's: a phone keeps Elio running for it.
        tunnels.Changed += RaiseConnectionsChanged;
        return tunnels;
    }

    /// <summary>
    /// How many connections are open: the terminals, desktops and file panels of all windows together, and one for
    /// each server that tunnels run to.
    /// </summary>
    public static int OpenConnections => WorkspaceView.All.Sum(w => w.OpenConnections) + Tunnels.OpenConnections;

    /// <summary>
    /// Raised on the UI thread whenever a connection may have opened or ended. It says "look again" and not what
    /// changed: <see cref="OpenConnections"/> has the number.
    /// </summary>
    public static event Action? ConnectionsChanged;

    internal static void RaiseConnectionsChanged() => ConnectionsChanged?.Invoke();

    /// <summary>Takes a link from the system. One that arrives before the window is up, or while Elio is locked, waits.</summary>
    public static void OpenLink(string link) => Launch(LaunchRequest.FromLinkText(link));

    /// <summary>
    /// Takes a request to open something: a link the system hands over, such as a QR code read by the phone's own
    /// camera or an ssh:// link, or what Elio was started with on the command line. One window carries it out, the one
    /// in front. One that arrives before the window is up, or while Elio is locked, waits.
    /// </summary>
    public static void Launch(LaunchRequest request)
    {
        MainView? view = OpenViews.Front;
        if (request.Kind == LaunchKind.NewTab && view is null) return;
        if (!Lock.IsLocked && view is not null) view.HandleLaunch(request);
        else _pendingLaunch = request;
    }

    /// <summary>The request that arrived before there was a view, once. Nothing while Elio is locked: it is handed over at unlocking.</summary>
    public static LaunchRequest? TakePendingLaunch()
    {
        if (Lock.IsLocked) return null;

        LaunchRequest? request = _pendingLaunch;
        _pendingLaunch = null;
        return request;
    }

    /// <summary>Replaces opening a web page, in tests.</summary>
    public static Func<Uri, Task>? OpenUrlOverride { get; set; }

    /// <summary>Opens a page in the user's browser.</summary>
    public static async Task OpenUrlAsync(Avalonia.Visual? anchor, Uri url)
    {
        if (OpenUrlOverride is { } open) await open(url);
        else if (Avalonia.Controls.TopLevel.GetTopLevel(anchor)?.Launcher is { } launcher) await launcher.LaunchUriAsync(url);
    }

    private static readonly Lazy<List<HostEntry>> DetectedShells = new(Connections.LocalShells.Detect);

    /// <summary>The shells installed on this computer, the usual one first. Empty where there are none to open, as on a phone.</summary>
    public static IReadOnlyList<HostEntry> LocalShells => DetectedShells.Value;

    /// <summary>
    /// Whether the app is laid out for a phone: one column, a key row above the keyboard, touch that scrolls.
    /// ELIO_MOBILE_UI=1 turns it on elsewhere, for working on that layout without a phone.
    /// </summary>
    public static bool MobileLayout { get; } =
        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || Environment.GetEnvironmentVariable("ELIO_MOBILE_UI") == "1";

    /// <summary>Makes the connections. The web version puts its own here, which asks the program that serves it.</summary>
    public static Elio.Connections.IConnector Connect { get; set; } = new Elio.Connections.LocalConnector();

    public static Vault Vault { get; } = new();

    public static AppSettings Settings { get; } = SettingsStore.Load();

    /// <summary>This device's side of the settings that follow the user to their other devices.</summary>
    internal static SettingsFollower FollowedSettings { get; } = new(Settings);

    public static event Action? SettingsChanged;

    /// <summary>The saved servers and commands. One copy for every window, so no window can overwrite another's changes.</summary>
    public static HostLibrary Library { get; } = HostStore.Load();

    public static event Action? LibraryChanged;

    public static void SaveLibrary()
    {
        HostStore.Save(Library);
        LibraryChanged?.Invoke();
    }

    /// <summary>
    /// Takes out of the vault what belonged to a server, a group or an identity that is gone: deleted on another device,
    /// or here while the vault was shut. A vault that is shut is left alone, since nobody should have to open it to
    /// delete something. What is in it goes when it is opened the next time.
    /// </summary>
    internal static void ForgetSecretsOfDeleted()
    {
        if (Vault.IsLocked) return;

        HashSet<Guid> here = [.. Library.Hosts.Select(h => h.Id), .. Library.Groups.Select(g => g.Id), .. Library.Identities.Select(i => i.Id)];
        foreach (Guid gone in Library.Deleted.Keys.Where(id => !here.Contains(id)).ToList())
            foreach (Guid id in ServerSecrets.IdsOf(gone)) Vault.Remove(id);
    }

    /// <summary>Raised on the window's thread when a vault that was shut has been opened.</summary>
    internal static event Action? VaultOpened;

    /// <summary>A vault that was shut is open now, and whatever found it shut when Elio started is done now.</summary>
    internal static void VaultWasOpened()
    {
        ForgetSecretsOfDeleted();

        // What the other devices saved meanwhile could not be taken in.
        Sync.Schedule();

        // These found no key to ask with, or to let anyone in by.
        _ = Localtonet.RefreshAsync();
        McpHttpHost.Apply();
        McpRelayHost.Apply();
        VaultOpened?.Invoke();
    }

    private static CommandIndex? _localCommands;

    /// <summary>The commands on this computer's path, read once and shared by every terminal that runs here.</summary>
    public static CommandIndex LocalCommands => _localCommands ??= CommandIndex.ForThisComputer();

    // Keep the working copy until the user saves a new choice. Editing a file cannot affect an open terminal.
    internal static HighlightScheme? OutputScheme { get; set; } = LoadOutputScheme();

    private static HighlightScheme? LoadOutputScheme()
    {
        if (Settings.HighlightSchemeFile is not string file) return null;
        try { return HighlightSchemes.Read(HighlightSchemes.Folder, file); }
        catch (Exception ex) when (HighlightSchemes.FileProblem(ex))
        {
            // Settings keeps the filename and shows the problem the next time it opens.
            return null;
        }
    }

    public static TerminalAppearance Appearance =>
        AppearanceFor(TerminalTheme.Named(Settings.FollowSystemTheme && !SystemIsDark ? Settings.LightTheme : Settings.Theme));

    private static TerminalAppearance AppearanceFor(TerminalTheme theme) => new(
        Settings.FontSize,
        Settings.Ligatures,
        theme,
        Settings.CopyOnSelect,
        RightClickRules.Of(Settings),
        OutputScheme?.Resolve(theme) ?? (_highlights ??= CompileHighlights(Settings.Highlights)),
        Settings.FontFamily,
        Settings.ScrollbackLines,
        Settings.CursorShape,
        Settings.CursorBlink,
        SeeThrough.Fraction(Settings.BackgroundOpacity, MobileLayout),
        Settings.LineTimes,
        Settings.LineNumbers) { HighlightText = OutputScheme is not null || Settings.HighlightText };

    /// <summary>Whether the operating system is set to dark. True where that cannot be told, since dark is Elio's own look.</summary>
    public static bool SystemIsDark =>
        Avalonia.Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant != Avalonia.Platform.PlatformThemeVariant.Light;

    /// <summary>Tells every terminal to take its colors again, after the operating system went light or dark.</summary>
    internal static void SystemAppearanceChanged()
    {
        if (Settings.FollowSystemTheme) SettingsChanged?.Invoke();
    }

    /// <summary>
    /// A watcher for the words in Settings under "Tell me when the output shows", or null when there are none. Each
    /// terminal gets its own, since a watcher keeps the line it is in the middle of.
    /// </summary>
    public static OutputWatcher? Triggers => Settings.Triggers.Count == 0 ? null : new OutputWatcher(Settings.Triggers);

    public static void SaveSettings()
    {
        _highlights = null;

        // Before the file is written, so that when each setting was changed is saved with the change itself.
        bool toSend = FollowedSettings.NoteChanges(DateTime.UtcNow);
        SettingsStore.Save(Settings);
        SettingsChanged?.Invoke();
        if (toSend) Sync.Schedule();
    }

    internal static List<(Regex Pattern, uint Color)> CompileHighlights(IEnumerable<HighlightRule> rules)
    {
        var compiled = new List<(Regex Pattern, uint Color)>();
        foreach (HighlightRule rule in rules)
        {
            try
            {
                // Output comes from the server, so a pattern must never be able to stall on it.
                compiled.Add((new Regex(rule.Pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), rule.Color));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // A pattern that can't be used costs that one rule, not the terminal.
            }
        }

        return compiled;
    }

    private static readonly string HistoryPath = Path.Combine(ElioPaths.DataDirectory, "history.txt");

    /// <summary>Commands typed before, offered again while typing when the user has turned that on.</summary>
    public static Elio.Terminal.CommandHistory History { get; } = LoadHistory();

    private static Elio.Terminal.CommandHistory LoadHistory()
    {
        var history = new Elio.Terminal.CommandHistory();
        history.Load(HistoryPath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveHistory();
        return history;
    }

    /// <summary>
    /// Gives a local shell something to suggest from the start: what that shell itself remembers having run. Done once,
    /// while Elio knows of no commands for it, and only when the user has asked for it in the settings.
    /// </summary>
    public static void SeedHistory(HostEntry host)
    {
        if (host.Kind != HostKind.Local || !Settings.SuggestCommands || !Settings.SeedSuggestionsFromShellHistory) return;

        string scope = host.Id.ToString("N");
        if (History.Commands(scope).Count > 0) return;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string shell = host.Address.ToLowerInvariant();
        string? file =
            shell.Contains("pwsh") || shell.Contains("powershell")
                ? (OperatingSystem.IsWindows()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt")
                    : Path.Combine(home, ".local", "share", "powershell", "PSReadLine", "ConsoleHost_history.txt"))
            : shell.Contains("zsh") ? Path.Combine(home, ".zsh_history")
            : shell.Contains("bash") && !shell.Contains("wsl") ? Path.Combine(home, ".bash_history")
            : null;
        if (file is null || !File.Exists(file)) return;

        try
        {
            Remember(File.ReadLines(file).TakeLast(SeededCommands), scope);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without it the shell simply starts with nothing to suggest.
        }
    }

    /// <summary>How many commands are asked of a server's own history when it is first connected to.</summary>
    public const int SeededCommands = 400;

    /// <summary>
    /// Whether there is still too little to suggest for a server, so that its own history is worth asking for.
    /// Never unless the user turned that on: it copies what was typed on the server into a file on this computer.
    /// </summary>
    public static bool WantsHistoryFor(HostEntry host) =>
        Settings.SuggestCommands && Settings.SeedSuggestionsFromShellHistory && History.Commands(host.Id.ToString("N")).Count < 30;

    /// <summary>Takes lines of a shell's history file, oldest first, so that the newest ends up the most recent here too.</summary>
    public static void Remember(IEnumerable<string> lines, string scope)
    {
        foreach (string line in lines)
        {
            // zsh may put ": when:how long;" in front of each command.
            string command = line.StartsWith(": ", StringComparison.Ordinal) && line.IndexOf(';') is > 0 and var semicolon ? line[(semicolon + 1)..] : line;
            History.Add(command, scope);
        }
    }

    public static void SaveHistory()
    {
        if (History.Modified) History.Save(HistoryPath);
    }

    public static SessionLayout LoadLayout() => LayoutStore.Load();

    private static readonly JsonFileStore<WorkspaceFile> WorkspaceStore = Stores.Workspaces();

    /// <summary>The layouts saved under a name. One copy for every window, kept on this device only.</summary>
    public static WorkspaceFile Workspaces { get; } = WorkspaceStore.Load();

    /// <summary>Raised when a workspace was saved, renamed or deleted, here or by sync.</summary>
    public static event Action? WorkspacesChanged;

    public static void SaveWorkspaces()
    {
        WorkspaceStore.Save(Workspaces);
        WorkspacesChanged?.Invoke();
    }

    /// <summary>Keeps what all this comes to as it changes, so that there is a way back from a mistake.</summary>
    internal static EarlierStateKeeper EarlierStates { get; } = new(
        new EarlierStateStore(EarlierStateStore.DefaultFolder),
        Vault,
        () => Settings.KeepEarlierStates,
        () => SyncCoordinator.Snapshot(withSecrets: true),
        () => DateTime.UtcNow);

    /// <summary>Records the tabs open in every window and where the one in front stands, so a restart can bring them back.</summary>
    public static void SaveLayout()
    {
        SaveHistory();
        FrequentFolders.Shared.Flush();
        if (OpenViews.All.Any(view => view.TabsToCome)) return;

        var layout = new SessionLayout { Window = OpenViews.Windows.LastOrDefault()?.Place };
        WorkspaceView? inFront = OpenViews.Front?.Workspace;
        foreach (WorkspaceView workspace in WorkspaceView.All)
        {
            if (workspace == inFront) layout.ActiveTab = layout.Tabs.Count + workspace.CurrentIndex;
            layout.Tabs.AddRange(workspace.ExportTabs());
        }

        layout.ServersHidden = OpenViews.Windows.LastOrDefault()?.View.HostList.IsVisible == false;
        LayoutStore.Save(layout);
    }
}

/// <summary>An entry the desktop app can add to the operating system or take back.</summary>
public interface ISystemRegistration
{
    /// <summary>Whether the entry opens this copy of Elio.</summary>
    bool IsRegistered { get; }

    void Register();

    /// <summary>Takes back what <see cref="Register"/> wrote, and nothing another program wrote.</summary>
    void Unregister();
}
