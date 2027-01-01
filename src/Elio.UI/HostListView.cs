using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Core;

namespace Elio.UI;

/// <summary>The saved servers, in nested groups. Choosing one opens it in a new tab.</summary>
public sealed partial class HostListView : UserControl
{
    private const double IndentPerLevel = 14;
    private const double GroupRowHeight = 28;
    private const double SnippetRowHeight = 28;

    // On a Mac the window's own buttons sit in the sidebar's top corner, and on a phone the button that
    // opens the list does. The list starts below them.
    // On Windows and macOS the window's own title and buttons are drawn over the top of the content, so the
    // list starts below them. A phone has its status bar there.
    /// <summary>What a server row carries while it is dragged onto a pane.</summary>
    public static readonly DataFormat<HostEntry[]> HostsFormat = DataFormat.CreateInProcessFormat<HostEntry[]>("elio-hosts");

    private const double DragStartDistance = 6;

    /// <summary>
    /// Lets a row be dragged onto a terminal pane, where the server then opens beside what is there, or into a group of
    /// the list. A press that does not move stays a click.
    /// </summary>
    /// <param name="dragged">What goes along with this row, asked as the drag begins.</param>
    internal static void EnableDrag(Control row, Func<HostEntry[]> dragged)
    {
        // On a phone a finger that moves is scrolling the list, and the list lies over the panes, so there is
        // nowhere to drop a row anyway. A drag started here would take the finger away from the scrolling.
        if (AppServices.MobileLayout) return;

        PointerPressedEventArgs? pressed = null;
        Point pressedAt = default;

        row.PointerPressed += (_, e) =>
        {
            pressed = e.GetCurrentPoint(row).Properties.IsLeftButtonPressed ? e : null;
            pressedAt = e.GetPosition(row);
        };
        row.PointerReleased += (_, _) => pressed = null;
        row.PointerMoved += (_, e) =>
        {
            if (pressed is not PointerPressedEventArgs start) return;

            Point now = e.GetPosition(row);
            if (Math.Abs(now.X - pressedAt.X) + Math.Abs(now.Y - pressedAt.Y) <= DragStartDistance) return;

            pressed = null;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(HostsFormat, dragged()));
            _ = DragDrop.DoDragDropAsync(start, data, DragDropEffects.Copy | DragDropEffects.Move);
        };
    }

    // A row that acts at once on a computer. On a phone it waits for a tap, so that a finger that scrolls the list or is
    // held for the menu does not set it off.
    private static void PressOrTap(Control row, Action act)
    {
        if (AppServices.MobileLayout)
        {
            ConnectOnActivate(row, act);
            return;
        }

        row.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) act();
        };
    }

    // A second tap this soon after one that connected is the same gesture, not a wish for a second connection.
    private static readonly TimeSpan RepeatedTapWindow = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// Makes a row open what it stands for: with a double-click on a computer, where one click only selects, and with
    /// one tap on a phone, where there is nothing to select and a double tap is awkward.
    /// </summary>
    internal static void ConnectOnActivate(Control row, Action connect)
    {
        if (!AppServices.MobileLayout)
        {
            row.DoubleTapped += (_, _) => connect();
            return;
        }

        // A finger that was held down for the menu, or that moved far enough to drag or scroll, was not a tap, even
        // if it comes up where it went down.
        bool spent = false;
        Point pressedAt = default;
        DateTime lastTap = DateTime.MinValue;

        row.PointerPressed += (_, e) => (spent, pressedAt) = (false, e.GetPosition(row));
        row.PointerMoved += (_, e) =>
        {
            Point now = e.GetPosition(row);
            if (Math.Abs(now.X - pressedAt.X) + Math.Abs(now.Y - pressedAt.Y) > DragStartDistance) spent = true;
        };
        row.Holding += (_, _) => spent = true;
        row.ContextRequested += (_, _) => spent = true;
        row.Tapped += (_, e) =>
        {
            if (spent || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

            // The second half of a double tap arrives as a tap of its own.
            DateTime now = DateTime.UtcNow;
            if (now - lastTap < RepeatedTapWindow) return;

            lastTap = now;
            e.Handled = true;
            connect();
        };
    }

    private static readonly double TopInset = OperatingSystem.IsMacOS() || AppServices.MobileLayout ? 44 : OperatingSystem.IsWindows() ? 40 : 6;
    private const double SnippetListHeight = 160;

    private readonly HostLibrary _library = AppServices.Library;
    private readonly DialogHost _dialogs;
    private readonly StackPanel _rows = new() { Spacing = 1 };
    private readonly StackPanel _snippetRows = new() { Spacing = 1 };
    private readonly TextBox _filter;
    private readonly HashSet<Guid> _selected = [];

    // The server that was clicked last, from which a click with Shift selects.
    private Guid? _selectedFrom;

    // The shells of this computer, listed only while there is nothing else to open. Null where there are none.
    private readonly DockPanel? _localShells;

    /// <summary>The account's devices, under the saved servers.</summary>
    public LocaltonetPanel Localtonet { get; }

    public event Action<HostEntry>? ConnectRequested;

    public event Action<HostEntry>? FilesRequested;

    /// <summary>The user wants to see the screen of this server, a Mac.</summary>
    public event Action<HostEntry>? ScreenRequested;

    /// <summary>The user wants the Remote Desktop of this server, through its SSH connection.</summary>
    public event Action<HostEntry>? DesktopRequested;

    /// <summary>The same, asking which user to open it with.</summary>
    public event Action<HostEntry>? DesktopAsRequested;

    /// <summary>The same desktop in the window of Windows' own client.</summary>
    public event Action<HostEntry>? WindowsRemoteRequested;

    /// <summary>The user wants the desktop that a VNC server on this server shows, through its SSH connection.</summary>
    public event Action<HostEntry>? VncRequested;

    /// <summary>The user wants a shell in one of the Docker containers running on this server.</summary>
    public event Action<HostEntry>? DockerRequested;

    /// <summary>The user wants this server's files beside those of another server, yet to be picked.</summary>
    public event Action<HostEntry>? FilesWithAnotherRequested;

    public event Action<IReadOnlyList<HostEntry>>? OpenManyRequested;

    /// <summary>The user wants to run a command on these servers.</summary>
    public event Action<IReadOnlyList<HostEntry>, string?>? RunManyRequested;

    public event Action<Snippet>? SnippetRequested;

    public IReadOnlyList<Snippet> Snippets => _library.Snippets;

    /// <summary>The servers picked with Ctrl+click, or with Shift+click from one to another.</summary>
    public IReadOnlyList<HostEntry> SelectedHosts => Listed.Where(h => _selected.Contains(h.Id)).ToList();

    /// <summary>All that is saved, with the shells that are only in the menu of the button for them.</summary>
    public IReadOnlyList<HostEntry> Hosts => _library.Hosts;

    // What has a row here.
    private IEnumerable<HostEntry> Listed => _library.Hosts.Where(h => h is not { Kind: HostKind.Local, OnlyInMenu: true });

    public IReadOnlyList<HostGroup> Groups => _library.Groups;

    /// <summary>A saved server or a Localtonet device.</summary>
    public HostEntry? Find(Guid id) =>
        _library.Hosts.FirstOrDefault(h => h.Id == id)
        ?? AppServices.Localtonet.Devices.FirstOrDefault(h => h.Id == id)
        ?? AppServices.LocalShells.FirstOrDefault(h => h.Id == id);

    /// <summary>The shells the user added.</summary>
    public IReadOnlyList<HostEntry> OwnShells => Sorted(_library.Hosts.Where(h => h.Kind == HostKind.Local)).ToList();

    /// <summary>The local shell that opens when the user does not say which. Null where there is none, as on a phone.</summary>
    public HostEntry? DefaultShell =>
        AppServices.LocalShells.Concat(OwnShells).FirstOrDefault(shell => shell.Id == AppServices.Settings.DefaultShell)
        ?? AppServices.LocalShells.FirstOrDefault();

    public HostListView(DialogHost dialogs)
    {
        _dialogs = dialogs;

        _filter = ElioStyle.SearchBox(L.T("Search servers"));
        _filter.Margin = new Thickness(0, 0, 0, 10);
        _filter.TextChanged += (_, _) =>
        {
            // The devices first, since what the saved servers say about no match depends on theirs.
            Localtonet!.Filter = _filter.Text?.Trim() ?? string.Empty;
            Rebuild();
        };

        Button add = HeaderButton(ElioStyle.IconPlus, L.T("Add server"));
        add.Click += async (_, _) => await AddAsync();
        Button addGroup = HeaderButton(ElioStyle.IconFolderPlus, L.T("Add group"));
        addGroup.Click += async (_, _) => await AddGroupAsync(null);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { addGroup, add } };

        if (AppServices.LocalShells.Count > 0) buttons.Children.Insert(0, ShellButtons());
        var header = new DockPanel { Margin = new Thickness(6, 0, 0, 6) };
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(ElioStyle.SectionTitle(L.T("Servers")));

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_filter, Dock.Top);
        Button addSnippet = HeaderButton(ElioStyle.IconPlus, L.T("Add snippet"));
        addSnippet.Click += async (_, _) => await AddSnippetAsync();
        var snippetHeader = new DockPanel { Margin = new Thickness(6, 10, 0, 2) };
        snippetHeader.Children.Add(Docked(addSnippet, Dock.Right));
        snippetHeader.Children.Add(ElioStyle.SectionTitle(L.T("Snippets")));
        var snippets = new DockPanel();
        snippets.Children.Add(Docked(snippetHeader, Dock.Top));
        snippets.Children.Add(new ScrollViewer { MaxHeight = SnippetListHeight, Content = _snippetRows });

        if (ShowsBrand) layout.Children.Add(Docked(Brand(), Dock.Top));
        layout.Children.Add(header);
        layout.Children.Add(_filter);
        Localtonet = new LocaltonetPanel(dialogs) { IsVisible = LocaltonetShown };
        layout.Children.Add(Docked(Maker(), Dock.Bottom));
        layout.Children.Add(Docked(Footer(), Dock.Bottom));
        layout.Children.Add(Docked(snippets, Dock.Bottom));
        layout.Children.Add(Docked(Localtonet, Dock.Bottom));
        if (AppServices.LocalShells.Count > 0)
        {
            _localShells = LocalShellList();
            layout.Children.Add(Docked(_localShells, Dock.Bottom));
        }

        layout.Children.Add(ServerRows());

        // The hairline is on the side the workspace is on, whichever way the language reads.
        var list = new Border { Background = ElioColors.Sidebar, BorderBrush = ElioColors.Border, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(10, ShowsBrand ? BrandInset : TopInset, 10, 10), Child = layout };
        Content = AppServices.MobileLayout ? list : new Panel { Children = { list, HideButton(), WidthHandle() } };
        ShowOrHideLocaltonet();
        Rebuild();
        RebuildSnippets();
    }

    private const double UsualWidth = 250;
    private const double Narrowest = 180;
    private const double Widest = 600;
    private const double WidthHandleSize = 6;

    /// <summary>How wide the list is in a window with this much room for it and the terminals together.</summary>
    /// <param name="wanted">What the user has made it. Null if they have not.</param>
    internal static double WidthIn(double room, double? wanted) =>
        Math.Clamp(wanted ?? UsualWidth, Narrowest, Math.Clamp(room / 2, Narrowest, Widest));

    // The edge towards the terminals, to be dragged. A double click brings the usual width back.
    private Border WidthHandle()
    {
        bool resizing = false;
        var handle = new Border { Width = WidthHandleSize, HorizontalAlignment = HorizontalAlignment.Right, Background = ElioColors.Transparent, Cursor = new Cursor(StandardCursorType.SizeWestEast), Tag = "servers-width" };
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                KeepWidth(null);
                return;
            }

            resizing = true;
            e.Pointer.Capture(handle);
        };
        handle.PointerMoved += (_, e) =>
        {
            // Measured in the list, which counts from the right in a language that reads from there. So the same sum is
            // right in both.
            if (resizing && Parent is Control room) Width = WidthIn(room.Bounds.Width, e.GetPosition(this).X);
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (!resizing) return;
            resizing = false;
            if (Width != WidthIn(double.PositiveInfinity, AppServices.Settings.ServerListWidth)) KeepWidth(Math.Round(Width));
        };
        handle.PointerReleased += (_, e) => e.Pointer.Capture(null);
        return handle;
    }

    private static void KeepWidth(double? width)
    {
        AppServices.Settings.ServerListWidth = width;
        AppServices.SaveSettings();
    }

    /// <summary>The Localtonet devices that have a row here: none while the user has that section hidden.</summary>
    // Not in a browser yet: signing in and reaching a device both need what a browser does not have.
    private static bool LocaltonetShown => !OperatingSystem.IsBrowser() && AppServices.Settings.ShowLocaltonet;

    private static IReadOnlyList<HostEntry> ListedDevices => LocaltonetShown ? AppServices.Localtonet.Devices : [];

    private void ShowOrHideLocaltonet()
    {
        if (Localtonet.IsVisible == LocaltonetShown) return;
        Localtonet.IsVisible = LocaltonetShown;
        ShowDevicesChanged();
    }

    /// <summary>Who makes Elio, at the very bottom of the list. A click opens their site.</summary>
    private static Button Maker()
    {
        var name = new TextBlock { Text = MakerName, FontSize = ElioStyle.SmallFontSize, Foreground = ElioColors.TextFaint, TextTrimming = TextTrimming.CharacterEllipsis };
        var maker = new Button
        {
            Content = name,
            Background = ElioColors.Transparent,
            BorderThickness = default,
            Padding = new Thickness(6, 3),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Cursor(StandardCursorType.Hand),

            // The keyboard stays with the terminal.
            Focusable = false,
            Tag = "maker",
        };
        ToolTip.SetTip(maker, MakerSite.Host);
        ToolTip.SetPlacement(maker, PlacementMode.Top);
        ToolTip.SetVerticalOffset(maker, -4);
        maker.PointerEntered += (_, _) => (name.Foreground, name.TextDecorations) = (ElioColors.Text, TextDecorations.Underline);
        maker.PointerExited += (_, _) => (name.Foreground, name.TextDecorations) = (ElioColors.TextFaint, null);
        maker.Click += (_, _) => _ = AppServices.OpenUrlAsync(maker, MakerSite);
        return maker;
    }

    // A name, so it is the same in every language.
    private const string MakerName = "Localtonet Software and Technology Inc";
    private static readonly Uri MakerSite = new("https://localtonet.com");

    // Level with the tabs, and beside the first of them: where the button that brings the list back is while it is hidden.
    private Button HideButton()
    {
        Button hide = HeaderButton(ElioStyle.IconSidebar, L.T("Hide the server list"));
        hide.Tag = "hide-servers";
        hide.Focusable = false;
        hide.HorizontalAlignment = HorizontalAlignment.Right;
        hide.VerticalAlignment = VerticalAlignment.Top;
        hide.Margin = new Thickness(0, 6, 11, 0);
        hide.Click += (_, _) => ActionRequested?.Invoke("server-list");
        return hide;
    }

    /// <summary>Asks the window for something that is not this list's own to do: "settings", "sync", "keychain", "tunnels", "workspaces", "ai-panel", "shortcuts", "palette" or "server-list".</summary>
    public event Action<string>? ActionRequested;

    /// <summary>
    /// The way in to the things that otherwise only a key or the palette opens. They sit at the bottom of the list,
    /// where the eye goes looking for settings.
    /// </summary>
    private WrapPanel Footer()
    {
        Button Entry(string icon, string tip, string action)
        {
            Button button = HeaderButton(icon, tip);
            button.Tag = "footer-" + action;

            // The keyboard stays with the terminal, and goes back to it when what was opened here closes.
            button.Focusable = false;

            // Above the button. There is no room below it in a window that reaches the bottom of the screen: the tip then
            // lay over the button and took the click that was meant for it.
            ToolTip.SetPlacement(button, PlacementMode.Top);
            ToolTip.SetVerticalOffset(button, -4);
            button.Click += (_, _) => ActionRequested?.Invoke(action);
            return button;
        }

        // In a browser both are for the program that serves it: it syncs, and AI tools run beside its terminals.
        var entries = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 2,
            LineSpacing = 2,
            Margin = new Thickness(4, 10, 0, 0),
            Children =
            {
                Entry(ElioStyle.IconGear, L.T("Settings"), "settings"),
                Entry(ElioStyle.IconRefresh, L.T("Sync"), "sync"),
                Entry(ElioStyle.IconPanes, L.T("Workspaces"), "workspaces"),
                Entry(ElioStyle.IconKey, L.T("Keychain"), "keychain"),
                Entry(ElioStyle.IconTunnel, L.T("Port forwards"), "tunnels"),
                Entry(ElioStyle.IconSpark, L.T("AI tools beside the terminals"), "ai-panel"),
                Entry(ElioStyle.IconKeyboard, L.T("Keyboard shortcuts"), "shortcuts"),
                Entry(ElioStyle.IconSearch, L.T("Command palette"), "palette"),
            },
        };
        if (OperatingSystem.IsBrowser())
        {
            foreach (Control entry in entries.Children.Where(c => c.Tag is "footer-sync" or "footer-ai-panel").ToList()) entries.Children.Remove(entry);
        }

        return entries;
    }

    /// <summary>Opens the usual shell of this computer, and beside that, with an arrow or a right click, any other one.</summary>
    private Control ShellButtons()
    {
        Button shell = HeaderButton(ElioStyle.IconTerminal, L.T("Open local shell"));
        shell.Tag = "local-shell";
        shell.Click += (_, _) =>
        {
            if (DefaultShell is HostEntry entry) ConnectRequested?.Invoke(entry);
        };

        // Which one that is changes with the settings, and when a shell of the user's own is renamed or deleted.
        void NameIt()
        {
            string name = L.T("Open local shell: {0}", DefaultShell?.Name ?? string.Empty);
            ToolTip.SetTip(shell, name);
            Avalonia.Automation.AutomationProperties.SetName(shell, name);
        }

        shell.PointerEntered += (_, _) => NameIt();
        shell.AttachedToVisualTree += (_, _) =>
        {
            NameIt();
            AppServices.SettingsChanged += NameIt;
        };
        shell.DetachedFromVisualTree += (_, _) => AppServices.SettingsChanged -= NameIt;

        // Made anew each time, since the user can have added one. A menu that is opened from here does not say that it opens.
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opening += (_, _) => menu.ItemsSource = ShellChoices();
        shell.ContextMenu = menu;

        // Too narrow for a finger, which opens the same menu by staying on the button.
        if (AppServices.MobileLayout) return shell;

        Button others = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconChevronDown, size: 9, weight: 2), L.T("Other shells"), 26);
        others.Width = 16;
        others.Tag = "other-shells";
        others.Click += (_, _) =>
        {
            menu.ItemsSource = ShellChoices();
            menu.Open(shell);
        };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { shell, others } };
    }

    /// <summary>
    /// The shells found on this computer, the user's own, and the ways to add, change and delete one of those, which are
    /// nowhere else unless the user wants them in the list as well.
    /// </summary>
    private List<Control> ShellChoices()
    {
        // A menu takes a single underscore for the mark of the next letter's key, and hides it.
        MenuItem Named(HostEntry shell, Action action) => Item(shell.Name.Replace("_", "__", StringComparison.Ordinal), action);
        MenuItem Open(HostEntry shell) => Named(shell, () => ConnectRequested?.Invoke(shell));

        List<Control> choices = [.. AppServices.LocalShells.Select(Open)];
        IReadOnlyList<HostEntry> own = OwnShells;
        if (own.Count > 0) choices.Add(new Separator());
        choices.AddRange(own.Select(Open));
        choices.Add(new Separator());
        choices.Add(Item(L.T("Add a shell of your own"), () => _ = AddAsync(HostKind.Local)));
        if (own.Count > 0)
        {
            choices.Add(new MenuItem { Header = L.T("Edit"), ItemsSource = own.Select(shell => Named(shell, () => _ = EditAsync(shell))).ToList() });
            choices.Add(new MenuItem { Header = L.T("Delete"), ItemsSource = own.Select(shell => Named(shell, () => _ = RemoveAsync(shell))).ToList() });
        }

        return choices;
    }

    /// <summary>Adds what a file of servers holds that is not here already: its groups, commands and identities too.</summary>
    public int Merge(HostLibrary file)
    {
        // While the vault is locked nobody can say which identities have a secret, so each is treated as having one.
        Vault vault = AppServices.Vault;
        int added = LibraryMerge.Merge(_library, file, identity => vault.IsLocked || vault.Entries.ContainsKey(identity.Id));
        Commit();
        return added;
    }

    /// <summary>
    /// The shells of this computer, as rows like the servers: double-click to open one in a tab, or drag it onto a pane
    /// to have it beside what is there.
    /// </summary>
    private DockPanel LocalShellList()
    {
        var rows = new StackPanel();
        foreach (HostEntry shell in AppServices.LocalShells)
        {
            HostEntry entry = shell;
            var row = new Border
            {
                Background = ElioColors.Transparent,
                CornerRadius = new CornerRadius(ElioStyle.RowRadius),
                Padding = new Thickness(8, 0),
                Height = SnippetRowHeight,
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = "local-shell-row",
                Child = new DockPanel
                {
                    Children =
                    {
                        Docked(ElioStyle.Icon(ElioStyle.IconTerminal, ElioColors.TextFaint, 14), Dock.Left),
                        new TextBlock { Text = entry.Name, Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            ToolTip.SetTip(row, entry.Address);
            Highlight(row);
            ConnectOnActivate(row, () => ConnectRequested?.Invoke(entry));
            row.ContextMenu = new ContextMenu { ItemsSource = new[] { Item(L.T("Open"), () => ConnectRequested?.Invoke(entry)) } };
            EnableDrag(row, () => [entry]);
            rows.Children.Add(row);
        }

        var header = new DockPanel { Margin = new Thickness(6, 10, 0, 2), MinHeight = 26 };
        header.Children.Add(ElioStyle.SectionTitle(L.T("This computer")));

        var list = new DockPanel();
        list.Children.Add(Docked(header, Dock.Top));
        list.Children.Add(new ScrollViewer { MaxHeight = SnippetRowHeight * 4, Content = rows });
        return list;
    }

    // Where the window's title would be, at the top of the list, Elio's mark and name stand instead. Not on macOS,
    // where the window's own buttons are in that corner, nor on a phone.
    private static readonly bool ShowsBrand = !AppServices.MobileLayout && !OperatingSystem.IsMacOS();
    private const double BrandInset = 8;

    private static Control Brand() => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 7,
        Height = 26,
        Margin = new Thickness(5, 0, 0, 8),

        // Left to the window, so that it can still be dragged by this corner.
        IsHitTestVisible = false,
        Tag = "brand",
        Children =
        {
            ElioStyle.Mark(24, ElioColors.Text, ElioColors.Accent),
            new TextBlock
            {
                Text = "elio",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
                FontSize = 15,
                FontWeight = FontWeight.Bold,
                Foreground = ElioColors.Text,
                VerticalAlignment = VerticalAlignment.Center,
            },

            // Which version this is, where it is always in sight.
            new TextBlock
            {
                Text = UpdateCheck.RunningText,
                FontSize = ElioStyle.SmallFontSize,
                Foreground = ElioColors.TextFaint,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
                Tag = "version",
            },
        },
    };

    private static T Docked<T>(T control, Dock dock) where T : Control
    {
        DockPanel.SetDock(control, dock);
        return control;
    }

    private static Button HeaderButton(string icon, string tip) => ElioStyle.IconButton(ElioStyle.Icon(icon), tip, 26);

    /// <summary>Group names indented by depth, led by "no group", for choosing a place in a list.</summary>
    private List<(Guid? Id, string Name)> GroupChoices()
    {
        var choices = new List<(Guid? Id, string Name)> { (null, L.T("No group")) };

        void Add(Guid? parent, int depth)
        {
            foreach (HostGroup group in _library.Groups.Where(g => g.ParentId == parent).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                choices.Add((group.Id, new string(' ', depth * 3) + group.Name));
                Add(group.Id, depth + 1);
            }
        }

        Add(null, 0);
        return choices;
    }

    /// <param name="kind">What the form begins with. It can still be made anything else there.</param>
    public async Task AddAsync(HostKind kind = HostKind.Ssh)
    {
        if (await _dialogs.EditHostAsync(null, GroupChoices(), _library.Hosts, kind) is not HostEntry created) return;
        created.Changed(DateTime.UtcNow);
        _library.Hosts.Add(created);
        Commit();
    }

    /// <returns>The new group, or null if the user backed out.</returns>
    public async Task<HostGroup?> AddGroupAsync(HostGroup? parent)
    {
        string title = parent is null ? L.T("Add group") : L.T("Add group in \"{0}\"", parent.Name);
        if (await _dialogs.EditGroupAsync(title, null, parent?.Id, _library) is not HostGroup created) return null;
        created.Changed(DateTime.UtcNow);
        _library.Groups.Add(created);
        Commit();
        return created;
    }

    /// <summary>
    /// Adds a copy of a server under a name that says it is one, to be changed into the next server of its kind.
    /// What the vault keeps for the original is kept for the copy as well, so the copy connects without asking.
    /// </summary>
    private void Duplicate(HostEntry host)
    {
        HostEntry copy = HostCopy.Of(host);
        copy.Id = Guid.NewGuid();
        copy.Name = L.T("{0} (copy)", host.Name);
        copy.Changed(DateTime.UtcNow);

        // Each secret is kept under an id worked out from its server's, so the copy needs its own of each: the
        // password, the password of the proxy, the logins of its desktops, and the key for one-time codes.
        Vault vault = AppServices.Vault;
        if (vault.IsAvailable && !vault.IsLocked)
        {
            foreach ((Guid from, Guid to) in ServerSecrets.IdsOf(host.Id).Zip(ServerSecrets.IdsOf(copy.Id)))
                if (vault.Get(from) is string secret) vault.Set(to, secret);
        }

        _library.Hosts.Add(copy);
        Commit();
    }

    private async Task EditAsync(HostEntry host)
    {
        if (await _dialogs.EditHostAsync(host, GroupChoices(), _library.Hosts) is not HostEntry edited) return;
        edited.Changed(DateTime.UtcNow);
        LibraryEdits.Replace(_library, edited);
        Commit();
        if (edited.Kind == HostKind.Rdp) WorkspaceView.ShowDesktopsAsChosen(edited.Id, edited.Desktop);
    }

    private async Task RemoveAsync(HostEntry host)
    {
        // A shell of this computer is no server, and has no password.
        bool shell = host.Kind == HostKind.Local;
        string title = shell ? L.T("Delete") : L.T("Delete server");
        string message = shell ? L.T("\"{0}\" will be deleted.", host.Name) : L.T("\"{0}\" and its saved password will be deleted.", host.Name);
        if (!await _dialogs.ConfirmAsync(title, message, L.T("Delete"), danger: true)) return;

        // By id: a sync that ran while the question was up has put other objects in the list.
        _library.Hosts.RemoveAll(h => h.Id == host.Id);
        _library.Deleted[host.Id] = DateTime.UtcNow;
        _selected.Remove(host.Id);

        // Everything the vault keeps for the server goes with it, the key for its one-time codes included. If the vault
        // stays shut, that happens when it is opened the next time.
        foreach (Guid id in ServerSecrets.IdsOf(host.Id)) AppServices.Vault.Remove(id);
        Commit();
    }

    /// <summary>Adds the servers from an OpenSSH client config. Returns a note for the user.</summary>
    public string ImportSshConfig()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        if (!File.Exists(path)) return L.T("{0} not found.", path);

        int added = Merge(HostImport.FromSshConfig(File.ReadAllText(path), ReadInclude));
        return L.T("{0} new servers added.", added);
    }

    private static IEnumerable<string> ReadInclude(string pattern)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string expanded = pattern.StartsWith('~') ? home + pattern[1..] : pattern;
        string full = Path.IsPathRooted(expanded) ? expanded : Path.Combine(home, ".ssh", expanded);
        string? folder = Path.GetDirectoryName(full);
        if (folder is null || !Directory.Exists(folder)) return [];

        return Directory.GetFiles(folder, Path.GetFileName(full)).Order(StringComparer.Ordinal).Select(File.ReadAllText).ToList();
    }

    /// <summary>Adds the sites saved in WinSCP on this computer. Returns a note for the user.</summary>
    public string ImportWinScp()
    {
        // WinSCP keeps its sites in the registry unless it was told to keep them in a file, and then nothing is found here.
        HostLibrary found = OperatingSystem.IsWindows() ? HostImport.FromWinScpRegistry() : new HostLibrary();
        return found.Hosts.Count == 0
            ? L.T("No saved WinSCP sites found. If WinSCP keeps its settings in a file, import that WinSCP.ini instead.")
            : L.T("{0} new servers added.", Merge(found));
    }

    /// <summary>Adds what isn't there yet, so importing twice changes nothing.</summary>
    public int Merge(IReadOnlyList<HostEntry> imported)
    {
        int added = LibraryMerge.Merge(_library, imported);
        Commit();
        return added;
    }

    private async Task AddSnippetAsync()
    {
        if (await _dialogs.EditSnippetAsync(null, SnippetFolders()) is not Snippet created) return;
        created.ModifiedUtc = DateTime.UtcNow;
        _library.Snippets.Add(created);
        Commit();
    }

    private async Task EditSnippetAsync(Snippet snippet)
    {
        if (await _dialogs.EditSnippetAsync(snippet, SnippetFolders()) is not Snippet edited) return;
        edited.ModifiedUtc = DateTime.UtcNow;
        LibraryEdits.Replace(_library, edited);
        Commit();
    }

    private List<string> SnippetFolders() =>
        _library.Snippets
            .Select(s => s.Folder?.Trim())
            .OfType<string>()
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private async Task RemoveSnippetAsync(Snippet snippet)
    {
        if (!await _dialogs.ConfirmAsync(L.T("Delete snippet"), L.T("\"{0}\" will be deleted.", snippet.Name), L.T("Delete"), danger: true)) return;
        _library.Snippets.RemoveAll(s => s.Id == snippet.Id);
        _library.Deleted[snippet.Id] = DateTime.UtcNow;
        Commit();
    }

    /// <summary>The picked servers if this one is among them, otherwise just this one.</summary>
    private List<HostEntry> ActedOn(HostEntry host) => _selected.Contains(host.Id) ? SelectedHosts.ToList() : [host];

    private IEnumerable<HostEntry> HostsUnder(HostGroup group) =>
        Listed.Where(h => h.GroupId == group.Id).Concat(_library.Groups.Where(g => g.ParentId == group.Id).SelectMany(HostsUnder));

    private void ToggleSelected(HostEntry host)
    {
        if (!_selected.Remove(host.Id)) _selected.Add(host.Id);
        ShowSelection();
    }

    // Every server on show from the one clicked last to this one, and no other.
    private void SelectUpTo(HostEntry host)
    {
        List<Guid> shown = _rows.Children.OfType<Border>().Select(row => row.Tag).OfType<Guid>().Where(id => _library.Hosts.Any(h => h.Id == id)).ToList();
        int to = shown.IndexOf(host.Id);
        int from = _selectedFrom is Guid last && shown.Contains(last) ? shown.IndexOf(last) : to;
        _selectedFrom = shown[from];
        _selected.Clear();
        _selected.UnionWith(shown[Math.Min(from, to)..(Math.Max(from, to) + 1)]);
        ShowSelection();
    }

    public void ClearSelection()
    {
        _selected.Clear();
        ShowSelection();
    }

    private IBrush RestingBrush(Border row) =>
        row.Tag is Guid id && _selected.Contains(id) ? ElioColors.Selection : ElioColors.Transparent;

    private void ShowSelection()
    {
        foreach (Border row in _rows.Children.OfType<Border>()) row.Background = RestingBrush(row);
    }

    // The group's name, and what its servers connect with unless they say otherwise.
    private async Task EditGroupAsync(HostGroup group)
    {
        if (await _dialogs.EditGroupAsync(L.T("Edit group"), group, group.ParentId, _library) is not HostGroup edited) return;

        // The list may have been replaced by a sync while the dialog was open, so the group is found again by its id.
        int at = _library.Groups.FindIndex(g => g.Id == group.Id);
        if (at < 0) return;

        // Where the group sits and whether it is open are not the dialog's to change, and may have changed meanwhile.
        edited.ParentId = _library.Groups[at].ParentId;
        edited.Collapsed = _library.Groups[at].Collapsed;
        edited.Changed(DateTime.UtcNow);
        _library.Groups[at] = edited;
        Commit();
    }

    private async Task RemoveGroupAsync(HostGroup group)
    {
        if (!await _dialogs.ConfirmAsync(L.T("Delete group"), L.T("\"{0}\" will be deleted. Its servers move up one level.", group.Name), L.T("Delete"), danger: true)) return;
        DateTime now = DateTime.UtcNow;
        foreach (HostEntry host in _library.Hosts.Where(h => h.GroupId == group.Id))
        {
            host.GroupId = group.ParentId;
            host.Changed(now);
        }

        foreach (HostGroup child in _library.Groups.Where(g => g.ParentId == group.Id))
        {
            child.ParentId = group.ParentId;
            child.Changed(now);
        }

        _library.Groups.RemoveAll(g => g.Id == group.Id);
        _library.Deleted[group.Id] = now;

        // A group has a secret only if its proxy has a password. Deleting a group never asked for the vault to
        // be opened before, so a locked one is left alone, and lets go of the password when it is opened.
        if (!AppServices.Vault.IsLocked) AppServices.Vault.Remove(ProxySettings.SecretId(group.Id));
        Commit();
    }

    /// <summary>Opens or closes a group in the list.</summary>
    public void Toggle(HostGroup group)
    {
        group.Collapsed = !group.Collapsed;
        group.Changed(DateTime.UtcNow);
        Commit();
    }

    private static void Commit() => AppServices.SaveLibrary();

    private void ShowLibrary()
    {
        Rebuild();
        RebuildSnippets();
        ShowLocalShells();
    }

    /// <summary>
    /// The shells of this computer take room that the servers need, and the buttons at the top of the list open them. So
    /// they are only listed here while there is no server or device to show instead.
    /// </summary>
    private void ShowLocalShells()
    {
        if (_localShells is not null) _localShells.IsVisible = !Listed.Any() && ListedDevices.Count == 0;
    }

    private void ShowDevicesChanged()
    {
        // While a search is on, whether it found anything depends on the devices too.
        if (!string.IsNullOrWhiteSpace(_filter.Text)) Rebuild();
        ShowLocalShells();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AppServices.LibraryChanged += ShowLibrary;
        AppServices.Localtonet.Changed += ShowDevicesChanged;
        AppServices.SettingsChanged += ShowOrHideLocaltonet;
        ShowOrHideLocaltonet();
        ShowLibrary();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AppServices.LibraryChanged -= ShowLibrary;
        AppServices.Localtonet.Changed -= ShowDevicesChanged;
        AppServices.SettingsChanged -= ShowOrHideLocaltonet;
    }

    internal static bool Matches(HostEntry host, string filter) =>
        Mentions(host.Name, filter) || Mentions(host.Address, filter) || host.Tags.Any(t => Mentions(t, filter)) || (host.Notes is { } notes && Mentions(notes, filter));

    /// <summary>
    /// Whether text holds what was typed, in either case. Both ways of telling are asked: the user's own language, and
    /// letter for letter, since in Turkish "I" is not the capital of "i" and server names are mostly not Turkish.
    /// </summary>
    internal static bool Mentions(string text, string typed) =>
        text.Contains(typed, StringComparison.CurrentCultureIgnoreCase) || text.Contains(typed, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<HostEntry> Sorted(IEnumerable<HostEntry> hosts) => hosts.OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase);

    private void Rebuild()
    {
        _rows.Children.Clear();

        string filter = _filter.Text?.Trim() ?? string.Empty;
        if (filter.Length > 0)
        {
            // A search shows matches from every group, ignoring what is collapsed.
            foreach (HostEntry host in Sorted(Listed.Where(h => Matches(h, filter)))) _rows.Children.Add(Row(host, 0));
            if (_rows.Children.Count == 0 && !ListedDevices.Any(d => Matches(d, filter))) _rows.Children.Add(Hint(L.T("No matching servers.")));
            return;
        }

        AddLevel(null, 0);
        if (_rows.Children.Count == 0) _rows.Children.Add(Hint(L.T("No servers yet. Add one with +.")));
    }

    private void RebuildSnippets()
    {
        _snippetRows.Children.Clear();
        // Snippets without a folder come first, then each folder under its own name.
        foreach (IGrouping<string, Snippet> folder in _library.Snippets
            .GroupBy(s => s.Folder?.Trim() ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(g => g.Key.Length > 0)
            .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            if (folder.Key.Length > 0)
            {
                _snippetRows.Children.Add(new TextBlock
                {
                    Text = folder.Key,
                    Foreground = ElioColors.TextMuted,
                    FontSize = ElioStyle.SmallFontSize,
                    Margin = new Thickness(8, 6, 8, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Tag = "snippet-folder",
                });
            }

            foreach (Snippet snippet in folder.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)) _snippetRows.Children.Add(SnippetRow(snippet));
        }

        if (_snippetRows.Children.Count == 0) _snippetRows.Children.Add(Hint(L.T("Add the commands you use often here.")));
    }

    private Control SnippetRow(Snippet snippet)
    {
        var row = new Border
        {
            Background = ElioColors.Transparent,
            CornerRadius = new CornerRadius(ElioStyle.RowRadius),
            Padding = new Thickness(8, 0),
            Height = SnippetRowHeight,
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = "snippet",
            Child = new DockPanel
            {
                Children =
                {
                    Docked(ElioStyle.Icon(ElioStyle.IconTerminal, ElioColors.TextFaint, 14), Dock.Left),
                    new TextBlock { Text = snippet.Name, Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        // A snippet for some servers only says which, so it is not typed into the wrong one by surprise.
        List<string> scope = SnippetScope.Names(snippet, _library);
        ToolTip.SetTip(row, scope.Count == 0 ? snippet.Command : snippet.Command + "\n\n" + L.T("For: {0}", string.Join(", ", scope)));
        Highlight(row);
        PressOrTap(row, () => SnippetRequested?.Invoke(snippet));
        row.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item(L.T("Edit"), () => _ = EditSnippetAsync(snippet)),
                Item(L.T("Run on multiple servers"), () => RunManyRequested?.Invoke(SelectedHosts, snippet.Command)),
                Item(L.T("Delete"), () => _ = RemoveSnippetAsync(snippet)),
            },
        };
        return row;
    }

    private void AddLevel(Guid? parent, int depth)
    {
        foreach (HostGroup group in _library.Groups.Where(g => g.ParentId == parent).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            _rows.Children.Add(GroupRow(group, depth));
            if (!group.Collapsed) AddLevel(group.Id, depth + 1);
        }

        foreach (HostEntry host in Sorted(Listed.Where(h => h.GroupId == parent))) _rows.Children.Add(Row(host, depth));
    }

    private static TextBlock Hint(string text) => new() { Text = text, Foreground = ElioColors.TextMuted, FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 4, 6, 6) };

    private void Highlight(Border row) => ElioStyle.HoverFill(row, () => RestingBrush(row));

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private Control GroupRow(HostGroup group, int depth)
    {
        var row = new Border
        {
            Background = ElioColors.Transparent,
            CornerRadius = new CornerRadius(ElioStyle.RowRadius),
            Padding = new Thickness(6 + (depth * IndentPerLevel), 0, 8, 0),
            Height = GroupRowHeight,
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = group.Id,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    ElioStyle.Icon(group.Collapsed ? ElioStyle.IconChevronRight : ElioStyle.IconChevronDown, ElioColors.TextFaint, 11, 2),
                    new TextBlock { Text = group.Name, Foreground = ElioColors.TextMuted, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };

        Highlight(row);
        PressOrTap(row, () => Toggle(group));
        row.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item(L.T("Open all side by side"), () => OpenManyRequested?.Invoke(HostsUnder(group).ToList())),
                Item(L.T("Run a command on all"), () => RunManyRequested?.Invoke(HostsUnder(group).ToList(), null)),
                Item(L.T("Add group inside"), () => _ = AddGroupAsync(group)),
                Item(L.T("Edit"), () => _ = EditGroupAsync(group)),
                Item(L.T("Delete"), () => _ = RemoveGroupAsync(group)),
            },
        };
        return row;
    }

    /// <summary>One line saying where an entry leads.</summary>
    public static string Describe(HostEntry host) => host.Kind switch
    {
        HostKind.Telnet => $"Telnet · {host.Address}" + (host.Port == 23 ? string.Empty : $":{host.Port}"),
        HostKind.RawTcp => $"Raw TCP · {RawTcpEndpoint.Display(host.Address, host.Port)}",
        HostKind.Serial => $"{L.T("Serial")} · {host.Address} · {host.Serial?.BaudRate ?? new SerialSettings().BaudRate}",
        HostKind.Local => $"{L.T("Local")} · {host.Address}",
        HostKind.Rdp => $"RDP · {host.User}@{host.Address}" + (host.Port == 3389 ? string.Empty : $":{host.Port}"),
        HostKind.Vnc => $"VNC · {(host.User.Length == 0 ? string.Empty : host.User + "@")}{host.Address}" + (host.Port == DesktopLogin.UsualVncPort ? string.Empty : $":{host.Port}"),
        HostKind.Ftp => DescribeFtp(host),
        _ => DescribeSsh(host),
    };

    private static string DescribeFtp(HostEntry host)
    {
        FtpEncryption encryption = host.Ftp?.Encryption ?? FtpEncryption.WhenOffered;
        string protocol = encryption is FtpEncryption.Required or FtpEncryption.FromTheStart ? "FTPS" : "FTP";
        return $"{protocol} · {(host.User.Length == 0 ? string.Empty : host.User + "@")}{host.Address}" + (host.Port == FtpSettings.PortFor(encryption) ? string.Empty : $":{host.Port}");
    }

    // The user and port shown are the ones the server really connects with, which its group or its identity may supply.
    private static string DescribeSsh(HostEntry host)
    {
        ResolvedHost resolved = ConnectionResolver.Resolve(host, AppServices.Library);
        return $"{resolved.User}@{host.Address}" + (resolved.Port == ConnectionResolver.DefaultSshPort ? string.Empty : $":{resolved.Port}");
    }

    // The usual way to the screen of the system the server runs is in the menu, and what else can work there is under
    // More. A server that has not said yet what it runs has the usual ways of all systems.
    private void ShowScreensOf(HostEntry host, MenuItem remoteDesktop, MenuItem macScreen, MenuItem vnc, MenuItem more)
    {
        ServerSystem system = ServerSystems.Shared.Of(host);
        bool rdp = RdpSupport.Connector is not null && system != ServerSystem.Mac;
        remoteDesktop.IsVisible = rdp;
        macScreen.IsVisible = WorkspaceView.MacScreenAvailable && system is (ServerSystem.Mac or ServerSystem.Unknown);

        // Every system can have a VNC server. It is at hand where it has been used, or where there is no other way.
        vnc.IsVisible = !(remoteDesktop.IsVisible || macScreen.IsVisible) || AppServices.Vault.Get(DesktopLogin.VncSecretId(host.Id)) is not null;

        var rest = new List<MenuItem>();
        if (rdp) rest.Add(Item(L.T("Open remote desktop as…"), () => DesktopAsRequested?.Invoke(host)));
        if (system != ServerSystem.Mac && OperatingSystem.IsWindows()) rest.Add(Item(L.T("Open with Windows Remote Desktop"), () => WindowsRemoteRequested?.Invoke(host)));
        if (!vnc.IsVisible) rest.Add(VncItem(host));
        more.ItemsSource = rest;
        more.IsVisible = rest.Count > 0;
    }

    private MenuItem VncItem(HostEntry host) => Item(L.T("Open VNC desktop…"), () => VncRequested?.Invoke(host));

    private Control Row(HostEntry host, int depth)
    {
        string details = Describe(host);
        bool ssh = host.Kind == HostKind.Ssh, ftp = host.Kind == HostKind.Ftp;

        // An FTP server has nothing but files, and connecting to it opens them.
        var menu = new List<MenuItem>();
        if (!ftp) menu.Add(Item(L.T("Connect"), () => ConnectRequested?.Invoke(host)));
        if (ssh || ftp) menu.Add(Item(L.T("Open files"), () => FilesRequested?.Invoke(host)));
        if (ssh || ftp) menu.Add(Item(L.T("Open files with another server…"), () => FilesWithAnotherRequested?.Invoke(host)));
        menu.Add(Item(L.T("Open selected side by side"), () => OpenManyRequested?.Invoke(ActedOn(host))));
        if (ssh) menu.Add(Item(L.T("Run a command on selected"), () => RunManyRequested?.Invoke(ActedOn(host), null)));
        if (ssh) menu.Add(Item(L.T("Docker containers…"), () => DockerRequested?.Invoke(host)));
        MenuItem remoteDesktop = Item(L.T("Open remote desktop"), () => DesktopRequested?.Invoke(host));
        MenuItem macScreen = Item(L.T("Open Mac screen"), () => ScreenRequested?.Invoke(host));
        MenuItem vnc = VncItem(host);
        var more = new MenuItem { Header = L.T("More") };
        if (ssh) menu.AddRange([remoteDesktop, macScreen, vnc, more]);
        menu.Add(Item(L.T("Edit"), () => _ = EditAsync(host)));
        var move = new MenuItem { Header = L.T("Move to group") };
        menu.Add(move);
        menu.Add(Item(L.T("Duplicate"), () => Duplicate(host)));
        menu.Add(Item(L.T("Delete"), () => _ = RemoveAsync(host)));
        var row = new Border
        {
            Background = ElioColors.Transparent,
            CornerRadius = new CornerRadius(ElioStyle.RowRadius),
            Padding = new Thickness(8 + (depth * IndentPerLevel), 5, 8, 5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = host.Id,
            Child = new DockPanel
            {
                Children =
                {
                    Docked(ElioStyle.Avatar(host.Name), Dock.Left),
                    new StackPanel
                    {
                        Margin = new Thickness(9, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { Text = host.Name, Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = host.Tags.Count == 0 ? details : $"{details}  ·  {string.Join(", ", host.Tags)}", Foreground = ElioColors.TextMuted, FontSize = ElioStyle.SmallFontSize, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                },
            },
        };

        Highlight(row);
        row.Background = RestingBrush(row);

        // A press on one of several that are selected may begin a drag of all of them. Only when it is let go of again
        // without one is it a click, which leaves nothing selected.
        bool click = false;
        row.PointerPressed += (_, e) =>
        {
            click = false;
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;

            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                SelectUpTo(host);
                return;
            }

            _selectedFrom = host.Id;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || (DeviceKeyboard.Mac && e.KeyModifiers.HasFlag(KeyModifiers.Meta))) ToggleSelected(host);
            else if (_selected.Contains(host.Id)) click = true;
            else if (_selected.Count > 0) ClearSelection();
        };
        row.PointerReleased += (_, _) =>
        {
            if (click) ClearSelection();
            click = false;
        };
        ConnectOnActivate(row, () => ConnectRequested?.Invoke(host));
        EnableDrag(row, () =>
        {
            click = false;
            return [.. ActedOn(host)];
        });
        row.ContextMenu = new ContextMenu { ItemsSource = menu };

        // Made as the menu opens: every row has a menu, and a long list of groups in each would be made for nothing.
        row.ContextMenu.Opening += (_, _) => move.ItemsSource = GroupsToMoveTo(ActedOn(host));
        if (ssh) row.ContextMenu.Opening += (_, _) => ShowScreensOf(host, remoteDesktop, macScreen, vnc, more);

        // What was written down about the server is what someone hovering over it wants to be reminded of.
        if (host.Notes is { Length: > 0 } notes) ToolTip.SetTip(row, notes);
        return row;
    }
}
