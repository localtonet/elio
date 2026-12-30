using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

public partial class MainView : UserControl
{
    private const double PhoneDrawerWidth = 300;
    private const double DefaultFontSize = 14;

    public DialogHost Dialogs { get; } = new();

    public WorkspaceView Workspace { get; }

    public HostListView HostList { get; }

    public MainView()
    {
        InitializeComponent();

        // Arabic and Persian read from the right, and the whole layout mirrors with them.
        FlowDirection = L.RightToLeft ? Avalonia.Media.FlowDirection.RightToLeft : Avalonia.Media.FlowDirection.LeftToRight;

        Workspace = new WorkspaceView(Dialogs) { RunCommand = Run };
        StartPlugins();
        HostList = new HostListView(Dialogs);
        Workspace.FindHost = HostList.Find;

        // Not on a phone, where giving the terminal the keyboard brings the on-screen one up.
        if (!AppServices.MobileLayout) Dialogs.KeyboardHome = Workspace.FocusActive;
        HostList.ConnectRequested += host => _ = Workspace.OpenAsync(host);
        HostList.ActionRequested += Run;
        HostList.FilesRequested += host => _ = Workspace.OpenFilesAsync(host);
        HostList.Localtonet.ConnectRequested += host => _ = Workspace.OpenAsync(host);
        HostList.Localtonet.FilesRequested += host => _ = Workspace.OpenFilesAsync(host);
        HostList.DesktopRequested += host => _ = Workspace.OpenDesktopAsync(host);
        HostList.Localtonet.DesktopRequested += host => _ = Workspace.OpenDesktopAsync(host);
        HostList.DesktopAsRequested += host => _ = Workspace.OpenDesktopAsync(host, askLogin: true);
        HostList.Localtonet.DesktopAsRequested += host => _ = Workspace.OpenDesktopAsync(host, askLogin: true);
        HostList.FilesWithAnotherRequested += host => _ = OpenFilesWithAnotherAsync(host);
        HostList.Localtonet.FilesWithAnotherRequested += host => _ = OpenFilesWithAnotherAsync(host);
        HostList.OpenManyRequested += hosts =>
        {
            _ = Workspace.OpenGridAsync(hosts);
            HostList.ClearSelection();
        };
        HostList.RunManyRequested += (hosts, command) => _ = RunOnManyFilledAsync(hosts, command);
        HostList.SnippetRequested += snippet => _ = RunSnippetAsync(snippet);
        HostList.DockerRequested += host => _ = ShowRemoteDockerAsync(host);
        HostList.ScreenRequested += host => _ = Workspace.OpenMacScreenAsync(host);
        HostList.WindowsRemoteRequested += host => _ = Workspace.OpenWindowsRemoteAsync(host);
        HostList.Localtonet.WindowsRemoteRequested += host => _ = Workspace.OpenWindowsRemoteAsync(host);
        HostList.VncRequested += host => _ = Workspace.OpenVncAsync(host);
        HostList.Localtonet.VncRequested += host => _ = Workspace.OpenVncAsync(host);
        HostList.Localtonet.ScreenRequested += host => _ = Workspace.OpenMacScreenAsync(host);
        OpenServerCopy = (original, copy) => Workspace.OpenCopyAsync(original, copy);
        HostList.Localtonet.OpenSync = ShowSyncAsync;
        OpenViews.Add(this);

        // The same for every view: these questions are asked in whichever window is in front when they come up.
        Elio.Connections.ProxyCommand.Approve = ApproveProxyCommandAsync;
        Elio.Connections.PasswordManagers.AskBitwardenPassword = AskBitwardenPasswordAsync;

        // AI tools work in a process of their own; this is how the window gets to say what they did.
        if (!AppServices.MobileLayout && !OperatingSystem.IsBrowser())
        {
            // The line says that something happened; the column it opens shows the commands and what they printed.
            AiRuns.Watch();
            AiActivity.Watch(static command =>
            {
                if (OpenViews.Front?.Workspace is not { } workspace || OpenViews.All.Any(view => view.Workspace.AiPanelOpen)) return;
                workspace.ShowNotice(
                    L.T("An AI tool ran a command on {0}: {1}", command.Server, command.Command),
                    L.T("Show all"),
                    workspace.ShowAiPanel);
            });
        }
        if (AppServices.TakePendingLaunch() is { } waiting) HandleLaunch(waiting);

        FontFamily = ElioStyle.Font;
        FontSize = ElioStyle.BaseFontSize;

        // A window paints what is behind this view, and may let the desktop show through. A phone has no window.
        if (AppServices.MobileLayout) Background = ElioColors.Window;

        Root.Children.Add(AppServices.MobileLayout ? PhoneLayout() : WideLayout());
        Root.Children.Add(Dialogs);

        // Last, so it lies over everything, an open dialog included.
        AddLockScreen();
        TakeShortcutsEverywhere();

        // A phone has one view and no tabs to bring back, so a vault behind a password is asked for as the view comes
        // up. On a computer the first window asks, before it restores its tabs.
        if (AppServices.MobileLayout) _ = OpenVaultAsync();
    }

    private readonly TaskCompletionSource _closed = new();

    /// <summary>Ends when the window this view is in closes. A phone's view never does.</summary>
    internal Task Closed => _closed.Task;

    /// <summary>
    /// Called as the window this view is in closes. From here on nothing that goes on without the window comes to it.
    /// </summary>
    internal void WindowCloses()
    {
        OpenViews.Remove(this);
        StopPlugins();
        _closed.TrySetResult();
    }

    private Grid WideLayout()
    {
        // The first column is as wide as what is in it, so a list that is hidden leaves its room to the terminals.
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        // Every window has the width the user gave the list in one of them, as far as there is room for it.
        void Fit() => HostList.Width = HostListView.WidthIn(layout.Bounds.Width > 0 ? layout.Bounds.Width : double.PositiveInfinity, AppServices.Settings.ServerListWidth);
        Fit();
        layout.SizeChanged += (_, _) => Fit();
        layout.AttachedToVisualTree += (_, _) =>
        {
            AppServices.SettingsChanged += Fit;
            Fit();
        };
        layout.DetachedFromVisualTree += (_, _) => AppServices.SettingsChanged -= Fit;
        Grid.SetColumn(Workspace, 1);
        layout.Children.Add(HostList);
        layout.Children.Add(Workspace);
        return layout;
    }

    /// <summary>Shows the server list beside the terminals, or hides it to give them its room. On a phone it lies over them.</summary>
    internal void ShowServers(bool show)
    {
        if (_showDrawer is not null)
        {
            _showDrawer(show);
            return;
        }

        // What had the keyboard in the list cannot be seen any more.
        bool typedInto = HostList.IsKeyboardFocusWithin;
        HostList.IsVisible = show;
        Workspace.ServersHidden = !show;
        if (!show && typedInto) Workspace.FocusActive();
    }

    // Opens the server list over the terminal, or closes it. Only a phone has one that lies there.
    private Action<bool>? _showDrawer;

    // Closes the server list if it is open, and says whether it was. Only a phone has one that closes.
    private Func<bool>? _closeDrawer;

    // Android's back closes what lies on top, and with nothing open it puts the app away. Left to the system it would
    // end the app, and with it every open connection.
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (Dialogs.Cancel() || _closeDrawer?.Invoke() == true)
        {
            e.Handled = true;
        }
        else if (AppServices.LeaveApp is { } leave)
        {
            e.Handled = true;
            leave();
        }
    }

    // One thing at a time: the terminal fills the screen and the server list slides over it from a button.
    private Grid PhoneLayout()
    {
        HostList.HorizontalAlignment = HorizontalAlignment.Left;
        HostList.Width = PhoneDrawerWidth;
        HostList.IsVisible = true;

        // The list's own fill is a tint meant to lie on the window's backdrop. Over the terminal it needs something solid under it.
        HostList.Background = ElioColors.Window;

        var scrim = new Border { Background = ElioColors.Scrim, IsVisible = true };
        Button toggle = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconMenu, ElioColors.Text), null, 30);
        toggle.Width = 34;
        // Level with the tabs, in the middle of the bar they sit in.
        toggle.Margin = new Thickness(6, 9, 0, 0);
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.VerticalAlignment = VerticalAlignment.Top;
        toggle.Focusable = false;
        toggle.Tag = "drawer-toggle";

        void Show(bool open) => HostList.IsVisible = scrim.IsVisible = open;

        _showDrawer = Show;
        _closeDrawer = () =>
        {
            if (!HostList.IsVisible) return false;
            Show(false);
            return true;
        };

        toggle.Click += (_, _) => Show(!HostList.IsVisible);
        scrim.PointerPressed += (_, _) => Show(false);
        HostList.ConnectRequested += _ => Show(false);
        HostList.FilesRequested += _ => Show(false);
        HostList.OpenManyRequested += _ => Show(false);
        HostList.Localtonet.ConnectRequested += _ => Show(false);
        HostList.Localtonet.FilesRequested += _ => Show(false);
        HostList.DesktopRequested += _ => Show(false);
        HostList.ScreenRequested += _ => Show(false);
        HostList.WindowsRemoteRequested += _ => Show(false);
        HostList.Localtonet.WindowsRemoteRequested += _ => Show(false);
        HostList.VncRequested += _ => Show(false);
        HostList.Localtonet.VncRequested += _ => Show(false);
        HostList.Localtonet.ScreenRequested += _ => Show(false);
        HostList.Localtonet.DesktopRequested += _ => Show(false);
        HostList.DesktopAsRequested += _ => Show(false);
        HostList.Localtonet.DesktopAsRequested += _ => Show(false);
        HostList.FilesWithAnotherRequested += _ => Show(false);
        HostList.Localtonet.FilesWithAnotherRequested += _ => Show(false);

        return new Grid { Children = { Workspace, toggle, scrim, HostList } };
    }

    /// <summary>
    /// The view, ready to be shown on a new screen of the phone. It can be on one at a time only, and the old one is
    /// not always gone by the time the new one is there, so it is taken off that one first.
    /// </summary>
    internal MainView OffScreen()
    {
        if (Parent is ContentControl screen) screen.Content = null;
        return this;
    }

    // Lets go of the screen of the phone this view is on.
    private Action? _leaveScreen;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _leaveScreen?.Invoke();
        _leaveScreen = null;
    }

    // On a phone the keyboard covers the bottom of the screen. Everything moves up out of its way, so the
    // key row ends up resting on top of the keyboard. The system's own bars are already allowed for.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!AppServices.MobileLayout || TopLevel.GetTopLevel(this) is not { } top) return;

        // The window can be up before the platform has said how the app is put away, so that is asked for on the press.
        top.BackRequested -= OnBackRequested;
        top.BackRequested += OnBackRequested;
        // A browser's page makes the window itself smaller while the keyboard is up (see main.js). Making room here as
        // well took the keyboard's height off twice, and left nothing to see.
        if (OperatingSystem.IsBrowser() || top.InputPane is not { } keyboard) return;

        // Android takes the keyboard away from an app that is left and does not say so on the way back, which left its
        // room empty. So the keyboard is let go of on the way out, and a tap brings it back.
        Action putAway = () =>
        {
            top.FocusManager?.Focus(null);
            Root.Margin = default;
        };
        AppServices.WentToBackground += putAway;
        _leaveScreen += () => AppServices.WentToBackground -= putAway;

        // What changes while Android has the app out of sight, such as the account's devices arriving while the browser is
        // in front, comes back drawn wrong. Everything is measured and drawn again on the way back.
        Action drawAgain = () => Dispatcher.UIThread.Post(() =>
        {
            foreach (Layoutable part in this.GetVisualDescendants().OfType<Layoutable>().ToList())
            {
                part.InvalidateMeasure();
                part.InvalidateArrange();
                part.InvalidateVisual();
            }
        }, DispatcherPriority.Background);
        AppServices.CameToForeground += drawAgain;
        _leaveScreen += () => AppServices.CameToForeground -= drawAgain;

        // The room is given back by what the keyboard says it has become, not by the rectangle it last
        // covered: an iPhone goes on reporting that rectangle after the keyboard has gone, and the app stayed
        // squeezed into the top half of the screen.
        EventHandler<Avalonia.Controls.Platform.InputPaneStateEventArgs> makeRoom = (_, e) =>
        {
            double covered = e.NewState == Avalonia.Controls.Platform.InputPaneState.Open ? e.EndRect.Height : 0;

            // Never more than the keyboard can really take, whatever is reported.
            Root.Margin = new Thickness(0, 0, 0, Math.Clamp(covered, 0, Bounds.Height * 0.7));
        };
        keyboard.StateChanged += makeRoom;
        _leaveScreen += () =>
        {
            // The keyboard goes with the screen it was on.
            keyboard.StateChanged -= makeRoom;
            Root.Margin = default;
        };
    }

    /// <summary>Brings back the tabs from last time, if the user wants that.</summary>
    public void RestoreSession()
    {
        if (AppServices.Settings.RestoreSessions) Workspace.Restore(AppServices.LoadLayout(), HostList.Find);
    }

    // The workspace looks at the keys pressed in it before a terminal takes them. Those pressed anywhere else come by here
    // on their way up: with no tab open nothing has the keyboard at all, and the search over the servers is not in the
    // workspace. No shortcut worked in either place, the one that opens the palette included.
    private void TakeShortcutsEverywhere()
    {
        TopLevel? window = null;
        AttachedToVisualTree += (_, _) => (window = TopLevel.GetTopLevel(this))?.AddHandler(KeyDownEvent, OnKeyOutsideWorkspace);
        DetachedFromVisualTree += (_, _) =>
        {
            window?.RemoveHandler(KeyDownEvent, OnKeyOutsideWorkspace);
            window = null;
        };
    }

    private void OnKeyOutsideWorkspace(object? sender, KeyEventArgs e)
    {
        // The workspace has already said no to a key that was pressed in it.
        if (e.Source is Visual source && (source == Workspace || Workspace.IsVisualAncestorOf(source))) return;

        // The lock screen stops the keys that pass through this view. One pressed while nothing has the keyboard goes
        // straight to the window and never does.
        if (AppServices.Lock.HidesContent) return;

        Workspace.TakeShortcut(e);
    }

    private void Run(string action)
    {
        switch (action)
        {
            case "palette": _ = ShowPaletteAsync(); break;
            case "new-tab": _ = ShowHostPickerAsync(); break;
            case "local-shell": OpenLocalShell(); break;
            case "add-server": _ = HostList.AddAsync(); break;
            case "import-ssh": ShowImportResult(L.T("OpenSSH import"), HostList.ImportSshConfig); break;
            case "settings": _ = ShowSettingsAsync(); break;
            case "sync": _ = ShowSyncAsync(); break;
            case "keychain": _ = ShowKeychainAsync(); break;
            case "tunnels": _ = ShowTunnelsAsync(); break;
            case "shortcuts": _ = ShowShortcutsAsync(); break;
            case "workspaces": _ = ShowWorkspacesAsync(); break;
            case "ai-panel": Workspace.ToggleAiPanel(); break;
            case "server-list": ShowServers(!HostList.IsVisible); break;
            case "font-larger": ChangeFontSize(AppServices.Settings.FontSize + 1); break;
            case "font-smaller": ChangeFontSize(AppServices.Settings.FontSize - 1); break;
            case "font-reset": ChangeFontSize(DefaultFontSize); break;
            case "new-window": (TopLevel.GetTopLevel(this) as MainWindow)?.OpenAnother(); break;
            case "fullscreen": (TopLevel.GetTopLevel(this) as MainWindow)?.ToggleFullScreen(); break;
        }
    }

    private static void ChangeFontSize(double size) => Change(settings => settings.FontSize = Math.Clamp(size, 8, 32));

    private static void Change(Action<AppSettings> change)
    {
        change(AppServices.Settings);
        AppServices.SaveSettings();
    }

    /// <summary>Lets the user run one command on many servers, with these already ticked.</summary>
    public Task RunOnManyAsync(IReadOnlyList<HostEntry> preselected, string? command) =>
        Dialogs.RunOnHostsAsync(HostList.Hosts.Where(IsSsh).ToList(), preselected.Where(IsSsh).ToList(), command, Workspace.RunOnHostAsync);

    /// <summary>Types a snippet into the terminal in front, after asking for its blanks if it has any.</summary>
    public async Task RunSnippetAsync(Snippet snippet)
    {
        if (await FillBlanksAsync(snippet.Name, snippet.Command) is string command) Workspace.TypeInActive(command);
    }

    // A snippet sent to many servers has its blanks filled once, for all of them.
    private async Task RunOnManyFilledAsync(IReadOnlyList<HostEntry> hosts, string? command)
    {
        string? filled = command;
        if (command is not null && (filled = await FillBlanksAsync(L.T("Run a command on several servers"), command)) is null) return;
        await RunOnManyAsync(hosts, filled);
    }

    /// <summary>The command with its blanks filled in, or null if the user backed out. A command without blanks comes back as it is.</summary>
    private async Task<string?> FillBlanksAsync(string title, string command)
    {
        IReadOnlyList<SnippetBlank> blanks = SnippetTemplate.Blanks(command);
        if (blanks.Count == 0) return command;
        return await Dialogs.FillBlanksAsync(title, blanks) is { } values ? SnippetTemplate.Fill(command, values) : null;
    }

    /// <summary>
    /// Shows a proxy command before it runs for the first time on this device, and remembers a yes for that command,
    /// word for word. A server entry can come from sync or from a file, and this is a program started on this computer.
    /// </summary>
    private static async Task<bool> ApproveProxyCommandAsync(string command, CancellationToken cancellation)
    {
        Vault vault = AppServices.Vault;
        string name = Elio.Connections.ProxyCommand.ApprovalName(command);
        if (vault.IsAvailable && vault.GetLocal(name) is not null) return true;

        bool yes = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => OpenViews.AskAsync(view => view.Dialogs.ConfirmAsync(
            L.T("Run a command to connect?"),
            L.T("This server connects through a command that runs on this computer, with your rights:\n\n{0}\n\nRun it? Elio remembers the answer for this command.", command),
            L.T("Run it"))));
        cancellation.ThrowIfCancellationRequested();
        if (yes && vault.IsAvailable) vault.SetLocal(name, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return yes;
    }

    /// <summary>Bitwarden's own password, for a server whose password is kept there. Null if the user backed out.</summary>
    private static async Task<string?> AskBitwardenPasswordAsync(CancellationToken cancellation)
    {
        SecretAnswer? answer = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => OpenViews.AskAsync(view =>
            view.Dialogs.AskSecretAsync("Bitwarden", L.T("Bitwarden is locked. Its master password unlocks it for as long as Elio runs; it is given to the bw tool and not kept."), offerRemember: false)));
        return answer?.Secret;
    }

    // Running a command without a shell is something only SSH offers.
    private static bool IsSsh(HostEntry host) => host.Kind == HostKind.Ssh;

    private void ShowImportResult(string title, Func<string> import)
    {
        string note;
        try
        {
            note = import();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note = ErrorText.Of(ex);
        }

        _ = Dialogs.ShowMessageAsync(title, note);
    }

    public async Task ShowSettingsAsync()
    {
        bool connect = false, password = false;
        if (await Dialogs.EditSettingsAsync(AppServices.Settings, () => connect = true, () => password = true, HostList.OwnShells)) AppServices.SaveSettings();
        if (connect) await Dialogs.ShowConnectAiToolAsync();
        if (password) await SetVaultPasswordAsync();
    }

    /// <summary>Opens this computer's usual shell in a new tab.</summary>
    public void OpenLocalShell()
    {
        if (HostList.DefaultShell is HostEntry shell) _ = Workspace.OpenAsync(shell);
    }

    private IEnumerable<PaletteItem> HostItems() =>
        HostList.Hosts.Select(h => new PaletteItem(h.Name, HostListView.Describe(h), () => _ = Workspace.OpenAsync(h)))
            .Concat(AppServices.Localtonet.Devices.Select(d => new PaletteItem(d.Name, L.T("Localtonet device"),() => _ = Workspace.OpenAsync(d))))
            .Concat(AppServices.LocalShells.Select(s => new PaletteItem(s.Name, L.T("Local shell"),() => _ = Workspace.OpenAsync(s))));

    /// <summary>Asks which other server to put beside this one, and opens the files of both to copy between them.</summary>
    public async Task OpenFilesWithAnotherAsync(HostEntry? host)
    {
        if (host is null) return;

        if (!WorkspaceView.HasFiles(host))
        {
            await Dialogs.ShowMessageAsync(L.T("Files"), L.T("The file panel only opens for SSH and FTP servers."));
            return;
        }

        // The same server may be picked again: that is two folders of one machine side by side.
        HostEntry? other = null;
        List<PaletteItem> items = HostList.Hosts.Where(WorkspaceView.HasFiles).Select(h => new PaletteItem(h.Name, HostListView.Describe(h), () => other = h))
            .Concat(AppServices.Localtonet.Devices.Where(IsSsh).Select(d => new PaletteItem(d.Name, L.T("Localtonet device"), () => other = d)))
            .ToList();

        if (await Dialogs.ChooseAsync(items, L.T("Server to copy files to and from")) is not PaletteItem chosen) return;
        chosen.Run();
        if (other is not null) await Workspace.OpenFilesBetweenAsync(host, other);
    }

    public Task ShowSyncAsync() => Dialogs.ShowSyncAsync(AppServices.Sync, () => HostList.Localtonet.SignInAsync(offerSync: false));

    private async Task ShowHostPickerAsync()
    {
        if (await Dialogs.ChooseAsync(HostItems().ToList(), L.T("Server to connect to")) is PaletteItem item) item.Run();
    }

    /// <summary>Lists the containers Docker is running here and opens a shell in the chosen one.</summary>
    public async Task ShowDockerAsync()
    {
        List<HostEntry> containers;
        try
        {
            containers = await AppServices.Connect.ContainersAsync(kubernetes: false, CancellationToken.None);
        }
        catch (IOException ex)
        {
            await Dialogs.ShowMessageAsync("Docker", ErrorText.Of(ex));
            return;
        }

        if (containers.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Docker", L.T("No containers are running."));
            return;
        }

        var items = containers.Select(c => new PaletteItem(c.Name, string.Join("  \u00b7  ", c.Tags), () => _ = Workspace.OpenAsync(c))).ToList();
        if (await Dialogs.ChooseAsync(items, L.T("Container to open a shell in")) is PaletteItem chosen) chosen.Run();
    }

    /// <summary>Lists the pods running in the cluster kubectl points at, and opens a shell in the chosen one.</summary>
    public async Task ShowKubernetesAsync()
    {
        List<HostEntry> pods;
        try
        {
            pods = await AppServices.Connect.ContainersAsync(kubernetes: true, CancellationToken.None);
        }
        catch (IOException ex)
        {
            await Dialogs.ShowMessageAsync("Kubernetes", ErrorText.Of(ex));
            return;
        }

        if (pods.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Kubernetes", L.T("No pods are running."));
            return;
        }

        var items = pods.Select(p => new PaletteItem(p.Name, string.Join("  \u00b7  ", p.Tags), () => _ = Workspace.OpenAsync(p))).ToList();
        if (await Dialogs.ChooseAsync(items, L.T("Pod to open a shell in")) is PaletteItem chosen) chosen.Run();
    }

    /// <summary>The commands that can have a shortcut, under the names the user knows them by.</summary>
    private static List<(string Action, string Name)> ShortcutActions() =>
    [
        ("palette", L.T("Command palette")),
        ("new-tab", L.T("Connect to a server")),
        ("local-shell", L.T("Open local shell")),
        ("split-right", L.T("Split right")),
        ("split-down", L.T("Split down")),
        ("close-pane", L.T("Close pane")),
        ("next-tab", L.T("Next tab")),
        ("previous-tab", L.T("Previous tab")),
        ("broadcast", L.T("Turn broadcast input on / off")),
        ("find", L.T("Find in output")),
        ("reopen-tab", L.T("Reopen closed tab")),
        ("last-tab", L.T("Last used tab")),
        ("zoom-pane", L.T("Zoom pane in / out")),
        ("clear", L.T("Clear screen and history")),
        ("group-tabs", L.T("Group tabs by repository")),
        ("previous-prompt", L.T("Go to the previous command")),
        ("next-prompt", L.T("Go to the next command")),
        ("copy-output", L.T("Copy the last command's output")),
        ("picture", L.T("Take a picture of this terminal")),
        ("history", L.T("Command history")),
        ("next-pane", L.T("Next pane")),
        ("previous-pane", L.T("Previous pane")),
        ("ai-panel", L.T("AI tools beside the terminals")),
        ("server-list", L.T("Server list on / off")),
        .. Enumerable.Range(1, ShortcutMap.TabShortcuts - 1).Select(tab => (ShortcutMap.TabAction(tab), L.T("Go to tab {0}", tab))),
        (ShortcutMap.TabAction(ShortcutMap.TabShortcuts), L.T("Go to the last tab")),
        ("new-window", L.T("New window")),
        ("fullscreen", L.T("Full screen on / off")),
        ("font-larger", L.T("Larger text")),
        ("font-smaller", L.T("Smaller text")),
        ("font-reset", L.T("Reset text size")),
        ("settings", L.T("Settings")),
        ("shortcuts", L.T("Keyboard shortcuts")),
    ];

    public async Task ShowShortcutsAsync()
    {
        if (await Dialogs.EditShortcutsAsync(AppServices.Settings, ShortcutActions())) AppServices.SaveSettings();
    }

    public async Task ShowPaletteAsync()
    {
        var items = new List<PaletteItem>
        {
            new(L.T("Split right"), L.T("Pane"), () => Workspace.SplitActive(Orientation.Horizontal)),
            new(L.T("Split down"), L.T("Pane"), () => Workspace.SplitActive(Orientation.Vertical)),
            new(L.T("Close pane"), L.T("Pane"), () => _ = Workspace.CloseActivePaneAsync()),
            new(L.T("Add server"), L.T("Servers"), () => _ = HostList.AddAsync()),
            new(L.T("Add group"), L.T("Servers"), () => _ = HostList.AddGroupAsync(null)),
            new(L.T("Open selected side by side"), L.T("Servers"), () => _ = Workspace.OpenGridAsync(HostList.SelectedHosts)),
            new(L.T("Run a command on several servers"), L.T("Servers"), () => _ = RunOnManyAsync(HostList.SelectedHosts, null)),
            new(L.T("Import servers…"), ImportSources, () => _ = ShowImportAsync()),
            new(L.T("Export servers to a file"), L.T("Servers"), () => _ = ExportServersAsync()),
            new(L.T("Export SSH sessions"), "MyXterm · MobaXterm · PuTTY", () => _ = ExportSessionsAsync()),
            new(L.T("Export servers as an OpenSSH config file"), "~/.ssh/config", () => _ = ExportSshConfigAsync()),
            new(L.T("Import a color theme"), ThemeSources, () => _ = ImportThemeAsync()),
            new(L.T("Import a highlight scheme"), "JSON", () => _ = ImportHighlightSchemeAsync()),
            new(L.T("Back up everything to a file"), L.T("Servers and saved passwords"), () => _ = BackUpAsync()),
            new(L.T("Restore from a backup file"), L.T("Servers and saved passwords"), () => _ = RestoreBackupAsync()),
            new(L.T("Save this layout as a workspace…"), L.T("Workspaces"), () => _ = SaveWorkspaceAsync()),
            new(L.T("Open workspace…"), L.T("Workspaces"), () => _ = ChooseWorkspaceToOpenAsync()),
            new(L.T("Rename workspace…"), L.T("Workspaces"), () => _ = RenameWorkspaceAsync()),
            new(L.T("Delete workspace…"), L.T("Workspaces"), () => _ = DeleteWorkspaceAsync()),
            new(L.T("Open files beside"), L.T("Pane"), () => _ = Workspace.OpenFilesBesideAsync()),
            new(L.T("Open files with another server…"), L.T("Pane"), () => _ = OpenFilesWithAnotherAsync(Workspace.ActiveHost)),
            new(L.T("Turn broadcast input on / off"), L.T("Pane"), Workspace.ToggleBroadcast),
            new(L.T("Save output / stop"), L.T("Pane"), Workspace.ToggleOutputLog),
            new(L.T("Record this terminal (asciinema) / stop"), L.T("Pane"), Workspace.ToggleRecording),
            new(L.T("Find in output"), L.T("Pane"), Workspace.FindInActive),
            new(L.T("Compare folders"), L.T("Pane"), Workspace.CompareFilesInActive),
            new(L.T("Synchronise folders…"), L.T("Pane"), Workspace.SynchroniseFilesInActive),
            new(L.T("Zoom pane in / out"), L.T("Pane"), Workspace.ToggleZoom),
            new(L.T("Move pane to new tab"), L.T("Pane"), Workspace.MoveActivePaneToNewTab),
            new(L.T("Clear screen and history"), L.T("Pane"), Workspace.ClearActive),
            new(L.T("Reopen closed tab"), L.T("Pane"), Workspace.ReopenClosedTab),
            new(L.T("Last used tab"), L.T("Pane"), Workspace.SelectPreviousTab),
            new(L.T("Diagnose connection"), L.T("Pane"), () => _ = Workspace.DiagnoseActiveAsync()),
            new(L.T("Show how the server is doing / stop"), L.T("CPU, memory, disk and load"), Workspace.ToggleServerStatus),
            new(L.T("Sync"), L.T("App"), () => _ = ShowSyncAsync()),
            new(L.T("Keychain"), L.T("App"), () => _ = ShowKeychainAsync()),
            new(L.T("Port forwards"), L.T("Servers"), () => _ = ShowTunnelsAsync()),
            new(L.T("Certificate authorities"), "@cert-authority", () => _ = ShowHostAuthoritiesAsync()),
            new(L.T("Commands run by AI tools"), L.T("App"), Workspace.ShowAiPanel),
            new(L.T("Connect an AI tool"), L.T("App"), () => _ = Dialogs.ShowConnectAiToolAsync()),
            AppServices.Localtonet.SignedIn
                ? new(L.T("Sign out of Localtonet"), "Localtonet", AppServices.Localtonet.SignOut)
                : new(L.T("Sign in with Localtonet"), "Localtonet", () => _ = HostList.Localtonet.SignInAsync()),
            new(L.T("Refresh Localtonet devices"), "Localtonet", () => _ = AppServices.Localtonet.RefreshAsync()),
            new(L.T("Get access keys for all devices…"), "Localtonet", () => _ = HostList.Localtonet.ImportKeysAsync()),
            new(L.T("Add another Localtonet account"), "Localtonet", () => _ = HostList.Localtonet.SignInAsync()),
            new(L.T("Docker containers"), L.T("Servers"), () => _ = ShowDockerAsync()),
            new(L.T("Kubernetes pods"), L.T("Servers"), () => _ = ShowKubernetesAsync()),
            new(L.T("Docker containers on a server…"), L.T("Servers"), () => _ = ShowRemoteDockerAsync(null)),
            new(L.T("Keyboard shortcuts"), L.T("App"), () => _ = ShowShortcutsAsync()),
            new(L.T("Settings"), L.T("App"), () => _ = ShowSettingsAsync()),
            new(L.T("Group tabs by repository"), L.T("Pane"), Workspace.GroupTabs),
            new(L.T("Share this terminal / stop"), L.T("Pane"), () => _ = Workspace.ShareActiveAsync(allowInput: false)),
            new(L.T("Share and let others type / stop"), L.T("Pane"), () => _ = Workspace.ShareActiveAsync(allowInput: true)),
            new(L.T("Watch a shared terminal"), L.T("App"), () => _ = Workspace.JoinSharedAsync()),
        };
        items.Add(new(L.T("Go to the previous command"), L.T("Pane"), () => Workspace.GoToPrompt(older: true)));
        items.Add(new(L.T("Go to the next command"), L.T("Pane"), () => Workspace.GoToPrompt(older: false)));
        items.Add(new(L.T("Copy the last command's output"), L.T("Pane"), () => _ = Workspace.CopyLastOutputAsync()));
        items.Add(new(L.T("Mark commands in this shell (bash, zsh, PowerShell)"), L.T("Pane"), Workspace.MarkCommandsInActive));
        items.Add(new(L.T("Time beside each line on / off"), L.T("App"), () => Change(settings => settings.LineTimes = !settings.LineTimes)));
        items.Add(new(L.T("Line numbers on / off"), L.T("App"), () => Change(settings => settings.LineNumbers = !settings.LineNumbers)));
        items.Add(new(L.T("Take a picture of this terminal"), L.T("Pane"), Workspace.TakePictureOfActive));
        items.Add(new(L.T("Command history"), L.T("Pane"), () => _ = Workspace.ShowHistoryAsync()));
        items.AddRange(WorkspaceView.ModemChoices.Select(choice => new PaletteItem(choice.Title, L.T("Pane"), () => _ = Workspace.TransferWithModemAsync(choice))));
        if (Workspace.CanTypeClipboard) items.Add(new(L.T("Type the clipboard's text"), L.T("Pane"), () => _ = Workspace.TypeClipboardAsync()));
        items.Add(new(L.T("Server list on / off"), L.T("App"), () => Run("server-list")));
        items.Add(new(L.T("Next pane"), L.T("Pane"), () => Workspace.FocusPane(1)));
        items.Add(new(L.T("Previous pane"), L.T("Pane"), () => Workspace.FocusPane(-1)));
        if (AppServices.LocalShells.Count > 0) items.Add(new(L.T("Add a shell of your own"), L.T("Local shell"), () => _ = HostList.AddAsync(HostKind.Local)));
        if (AiTools.CanRun)
        {
            items.Add(new(L.T("AI tools beside the terminals"), string.Join(", ", AiTools.All.Select(tool => tool.Name)), Workspace.OpenAiTool));
            items.Add(new(L.T("Ask the AI tool about this"), L.T("Pane"), Workspace.AskAiTool));
        }

        if (!AppServices.MobileLayout)
        {
            items.Add(new(L.T("New window"), L.T("App"), () => Run("new-window")));
            items.Add(new(L.T("Full screen on / off"), L.T("App"), () => Run("fullscreen")));
            items.Add(new(L.T("Open Elio's data folder"), ElioPaths.DataDirectory, () => _ = DialogHost.OpenDataFolderAsync(this)));
        }

        if (!AppServices.MobileLayout) items.Add(new(L.T("Check for updates"), L.T("App"), () => _ = UpdateCheck.CheckNowAsync(Workspace)));
        if (!OperatingSystem.IsBrowser())
        {
            items.AddRange(VaultItems());
            items.AddRange(EarlierStateItems());
            items.AddRange(PluginItems());
        }
        // Only the snippets for the server in front, and those for every terminal.
        HostEntry? inFront = Workspace.ActiveHost;
        items.AddRange(HostList.Snippets
            .Where(s => SnippetScope.AppliesTo(s, inFront, AppServices.Library))
            .Select(s => new PaletteItem(s.Name, s.Folder is { Length: > 0 } folder ? folder : L.T("Command"), () => _ = RunSnippetAsync(s))));
        items.AddRange(HostItems());

        // In a browser these are for the program that serves it, or need what a browser does not have.
        if (OperatingSystem.IsBrowser())
        {
            string[] elsewhere =
            [
                L.T("Sync"), L.T("Back up everything to a file"), L.T("Restore from a backup file"),
                L.T("Commands run by AI tools"), L.T("Connect an AI tool"),
                L.T("Share this terminal / stop"), L.T("Share and let others type / stop"), L.T("Watch a shared terminal"),
                L.T("New window"), L.T("Open Elio's data folder"), L.T("Check for updates"),
            ];
            items.RemoveAll(item => item.Detail == "Localtonet" || elsewhere.Contains(item.Title));
        }

        if (await Dialogs.ChooseAsync(items, L.T("Search for a command or server")) is PaletteItem chosen) chosen.Run();
    }
}
