using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Rdp;

namespace Elio.UI;

/// <summary>One Remote Desktop session in a tab.</summary>
public sealed class RdpPane : ContentPane
{
    private readonly Button _action = new() { Padding = new Avalonia.Thickness(14, 5), CornerRadius = new Avalonia.CornerRadius(ElioStyle.ControlRadius), HorizontalAlignment = HorizontalAlignment.Center, Background = ElioColors.Accent, Foreground = ElioColors.AccentText, Classes = { "primary" }, Tag = "pane-action" };
    private readonly TextBlock _statusText = new() { Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, LineHeight = 19, TextAlignment = TextAlignment.Center };
    private readonly Border _status;
    private readonly TextBlock _noteText = new() { Foreground = ElioColors.Text, FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.Wrap };
    private readonly Button _noteAction, _noteClose;
    private readonly Border _note;
    private object? _noteOwner;
    private Action? _onNote, _onNoteClose;
    private IDisposable? _noteEnds;
    private readonly Grid _header;
    private readonly Grid _layout;
    private Action? _onAction;

    public RdpView View { get; } = new();
    internal Button CloseButton { get; }
    internal override Border Frame { get; }

    /// <summary>What the pane is showing over the desktop, if anything.</summary>
    public string? StatusMessage => _status.IsVisible ? _statusText.Text : null;

    internal IRdpSession? Session { get; set; }
    internal CancellationTokenSource? ConnectCancel { get; set; }

    /// <summary>The pane shows a Mac's screen, reached over SSH, rather than a Remote Desktop session.</summary>
    internal bool MacScreen { get; }

    /// <summary>The desktop comes over VNC.</summary>
    internal bool Vnc { get; init; }

    /// <summary>The session goes through an SSH connection to the computer: <see cref="Tunnel"/>.</summary>
    internal bool Tunneled { get; init; }

    /// <summary>The desktop is in a window of Windows' own client, and this pane only holds the way there open.</summary>
    internal bool Elsewhere { get; init; }

    /// <summary>Whether the desktop is one that <see cref="HostEntry.Desktop"/> is about.</summary>
    internal bool HasSettings => !MacScreen && !Vnc && !Elsewhere;

    internal IDisposable? Tunnel { get; set; }

    /// <summary>Files on their way to the desktop.</summary>
    internal TransferQueue? Transfers { get; private set; }

    /// <summary>Where files dropped on the desktop go, once one has been.</summary>
    internal DropRoute? DropRoute { get; set; }

    private Control? _transfers;

    internal void AddTransfers(TransferQueue queue, Control list)
    {
        if (_transfers is not null) _layout.Children.Remove(_transfers);
        (Transfers, _transfers) = (queue, list);
        Grid.SetRow(list, 3);
        _layout.Children.Add(list);
    }

    internal RdpPane(HostEntry host, bool macScreen = false) : base(host)
    {
        MacScreen = macScreen;
        _action.Click += (_, _) => _onAction?.Invoke();
        _status = new Border
        {
            Background = ElioColors.Elevated,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(12),
            BoxShadow = ElioStyle.PopoverShadow,
            Padding = new Avalonia.Thickness(22, 16),
            Margin = new Avalonia.Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Child = new StackPanel { Spacing = 12, Children = { _statusText, _action } },
        };

        // Nothing of ours lies over the desktop: the close button of a maximized window is in that very corner.
        CloseButton = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconClose, ElioColors.TextMuted, 12, 1.8), L.T("Close pane"), 20);
        CloseButton.Focusable = false;
        CloseButton.Tag = "pane-close";
        var name = new TextBlock
        {
            Text = host.Name,
            Foreground = ElioColors.TextMuted,
            FontSize = 12,
            Margin = new Avalonia.Thickness(10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = 24,
            Background = ElioColors.Chrome,
            IsVisible = false,
            Children = { name, CloseButton },
        };
        Grid.SetColumn(CloseButton, 1);

        // Clicked on, its buttons leave the keys with the desktop.
        _noteAction = new Button { Padding = new Avalonia.Thickness(10, 3), CornerRadius = new Avalonia.CornerRadius(ElioStyle.ControlRadius), Focusable = false, HorizontalAlignment = HorizontalAlignment.Left, Tag = "note-action" };
        _noteAction.Click += (_, _) =>
        {
            Action? act = _onNote;
            _onNoteClose = null;
            HideNote(_noteOwner);
            act?.Invoke();
        };
        _noteClose = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconClose, ElioColors.TextMuted, 10, 2), L.T("Close"), 22);
        _noteClose.Focusable = false;
        _noteClose.VerticalAlignment = VerticalAlignment.Top;
        _noteClose.Tag = "note-close";
        _noteClose.Click += (_, _) => HideNote(_noteOwner);
        Grid.SetColumn(_noteClose, 1);
        _note = new Border
        {
            Background = ElioColors.Elevated,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(10),
            BoxShadow = ElioStyle.PopoverShadow,
            Padding = new Avalonia.Thickness(14, 10, 10, 10),
            Margin = new Avalonia.Thickness(14),
            MaxWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = false,
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { new StackPanel { Spacing = 8, Children = { _noteText, _noteAction } }, _noteClose } },
        };

        var desktop = new Grid { Children = { View, _note, _status } };
        Grid.SetRow(desktop, 1);
        var layout = _layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Children = { _header, desktop } };
        if (AppServices.MobileLayout)
        {
            var pad = new RdpTouchpad(View) { IsVisible = false };
            Grid.SetRow(pad, 2);
            var keys = new RdpKeyRow(View, () =>
            {
                View.FitAgain();
                return pad.IsVisible = !pad.IsVisible;
            }, macScreen);
            Grid.SetRow(keys, 3);
            layout.Children.Add(pad);
            layout.Children.Add(keys);

            // A third of the pane, so that a phone held sideways keeps most of its height for the desktop.
            layout.SizeChanged += (_, e) => pad.Height = Math.Clamp(e.NewSize.Height * 0.34, 120, 240);
        }

        Frame = MakeFrame(layout, Brushes.Black);
    }

    /// <summary>With several panes in a tab each has a bar to be closed by. Alone, the tab's own close button does.</summary>
    internal void ShowHeader(bool shown) => _header.IsVisible = shown;

    internal void ShowStatus(string text, string? action = null, Action? onAction = null)
    {
        _statusText.Text = text;
        _action.Content = action;
        _action.IsVisible = action is not null;
        _onAction = onAction;
        _status.IsVisible = true;
    }

    internal void HideStatus() => _status.IsVisible = false;

    /// <summary>
    /// Says something in a corner of the desktop. A line beside it would take room away, and a desktop that goes by the
    /// size of the pane would change its own each time.
    /// </summary>
    /// <param name="owner">Whose note it is. Nobody else takes it away.</param>
    /// <param name="time">How long it stays, with a button to close it before. Null for as long as its owner lets it.</param>
    /// <param name="onClose">Called when it goes, or another one comes, without its other button having been pressed.</param>
    internal void ShowNote(object owner, string text, TimeSpan? time, string? action = null, Action? onAction = null, Action? onClose = null)
    {
        _noteEnds?.Dispose();
        Action? before = _onNoteClose;
        (_noteOwner, _onNote, _onNoteClose) = (owner, onAction, onClose);
        _noteText.Text = text;
        _noteAction.Content = action;
        _noteAction.IsVisible = action is not null;
        _noteClose.IsVisible = time is not null;
        _note.IsVisible = true;
        _noteEnds = time is { } shown ? DispatcherTimer.RunOnce(() => HideNote(owner), shown) : null;
        before?.Invoke();
    }

    internal void HideNote(object? owner)
    {
        if (owner is null || _noteOwner != owner) return;
        _noteEnds?.Dispose();
        Action? closed = _onNoteClose;
        (_noteOwner, _onNote, _onNoteClose) = (null, null, null);
        _note.IsVisible = false;
        closed?.Invoke();
    }

    /// <summary>What the note in the corner says, if there is one.</summary>
    internal string? NoteMessage => _note.IsVisible ? _noteText.Text : null;

    internal override void FocusContent() => View.Focus();

    internal override async Task ShutAsync()
    {
        await EndSessionAsync();
        if (Transfers is { } transfers) await transfers.DisposeAsync();
    }

    /// <summary>Ends the connection and keeps the pane, to connect again in it.</summary>
    internal async Task EndSessionAsync()
    {
        ConnectCancel?.Cancel();
        View.Detach();
        if (Session is { } session)
        {
            Session = null;
            await session.DisposeAsync();
        }

        // Taking a tunnel down waits for the network, and for what the server has not taken yet of a long text. That is
        // not for the UI thread to do.
        if (Tunnel is { } tunnel)
        {
            Tunnel = null;
            await Task.Run(tunnel.Dispose);
        }
    }
}

public partial class WorkspaceView
{
    private RdpPane CreateRdpPane(HostEntry host, bool interactive)
    {
        var pane = new RdpPane(host) { Owner = this };
        pane.View.GotFocus += (_, _) => pane.Owner.MakeActive(pane);
        pane.CloseButton.Click += (_, _) => _ = pane.Owner.ClosePaneAsync(pane.Tab, pane);
        if (!AppServices.MobileLayout) AcceptFiles(pane);

        // A restored tab asks for nothing by itself.
        if (interactive || KnownSecret(host) is not null) _ = ConnectRdpAsync(pane, interactive);
        else pane.ShowStatus(L.T("A password is needed for {0}.", host.Name), L.T("Connect"), () => _ = pane.Owner.ConnectRdpAsync(pane, interactive: true));
        return pane;
    }

    // Terminals, desktops and the files of a server that has nothing else open the same ways: a new tab, a grid, a split, a
    // restored tab.
    private ContentPane CreateSessionPane(HostEntry host, bool interactive, string? directory = null, string? shellId = null) =>
        host.Kind == HostKind.Rdp ? CreateRdpPane(host, interactive)
        : host.Kind == HostKind.Vnc ? CreateVncPane(host, interactive)
        : host.Kind == HostKind.Ftp ? CreateFilesPane(host, interactive)
        : CreatePane(host, interactive, directory, shellId: shellId);

    private async Task ConnectRdpAsync(RdpPane pane, bool interactive)
    {
        HostEntry host = pane.Host;
        void Offer(string message) => pane.ShowStatus(message, L.T("Reconnect"), () => _ = pane.Owner.ConnectRdpAsync(pane, interactive: true));

        await pane.EndSessionAsync();
        if (RdpSupport.Connector is not { } connector)
        {
            pane.ShowStatus(L.T("Remote Desktop is not available on this device yet."));
            return;
        }

        if (KnownSecret(host) is null)
        {
            if (!interactive || !await AskSecretAsync(host, L.T("Password")))
            {
                Offer(L.T("A password is needed for {0}.", host.Name));
                return;
            }
        }

        var cancel = new CancellationTokenSource();
        pane.ConnectCancel = cancel;
        pane.ShowStatus(L.T("Connecting to {0}...", host.Address), L.T("Give up"), () => cancel.Cancel());

        ResolvedLogin login = LoginOf(host);
        try
        {
            DesktopSettings? settings = pane.View.Settings = AsItIsNow(host).Desktop;
            var target = new RdpTarget(host.Address, host.Port, login.User, login.Password ?? string.Empty, 0, 0) { SharedFolder = host.Directory };

            IRdpSession session = await connector.ConnectAsync(AsChosen(pane.View.Fit(target), settings), fingerprint => pane.Owner.TrustRdpAsync(host, fingerprint), cancel.Token);
            Store(host.Id);
            if (cancel.IsCancellationRequested)
            {
                await session.DisposeAsync();
                return;
            }

            pane.Session = session;
            pane.View.Attach(session);
            session.Start();
            pane.HideStatus();
            if (pane.Tab?.Active == pane) pane.View.Focus();
            _ = WatchRdpAsync(pane, session, Offer);
        }
        catch (RdpLoginException ex)
        {
            if (login.Password is string sent) Refuse(host.Id, sent);
            Offer(ex.Message);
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

    /// <summary>Lets the user choose how the desktop in a pane is shown, and what it shares with this computer.</summary>
    private async Task EditDesktopAsync(RdpPane pane)
    {
        if (await _dialogs.EditDesktopAsync(pane.Host.Name, AsItIsNow(pane.Host).Desktop, pane.View.IsAttached) is not { } choice) return;
        KeepDesktop(pane.Host, choice.Settings);
        if (choice.Reconnect) await (pane.Tunneled ? pane.Owner.ConnectDesktopAsync(pane, interactive: true) : pane.Owner.ConnectRdpAsync(pane, interactive: true));
    }

    private void KeepDesktop(HostEntry host, DesktopSettings? settings)
    {
        HostEntry now = AsItIsNow(host);
        if (DesktopSettings.Same(now.Desktop, settings)) return;
        if (now.Localtonet)
        {
            AppServices.Localtonet.KeepDesktop(now, settings);
        }
        else
        {
            now.Desktop = settings;
            now.Changed(DateTime.UtcNow);
            if (FindHost(now.Id) is not null) AppServices.SaveLibrary();
        }

        ShowDesktopsAsChosen(now.Id, settings);
    }

    /// <summary>Has the open desktops of a server take up what was chosen for them, as far as they can without being connected again.</summary>
    internal static void ShowDesktopsAsChosen(Guid server, DesktopSettings? settings)
    {
        foreach (RdpPane pane in All.SelectMany(w => w._tabs).SelectMany(t => t.AllPanes).OfType<RdpPane>())
            if (pane.Host.Id == server && pane.HasSettings) pane.View.Settings = settings;
    }

    // What the user has chosen for a desktop, apart from its size, which the view sees to.
    private static RdpTarget AsChosen(RdpTarget target, DesktopSettings? settings) => target with
    {
        Quality = settings?.Quality ?? default,
        // What a browser shows is run by another computer, whose sound and clipboard are not this device's.
        Sound = OperatingSystem.IsBrowser() ? DesktopSound.Nowhere : settings?.Sound ?? DesktopSound.Here,
        Clipboard = !OperatingSystem.IsBrowser() && settings?.OwnClipboard != true,
        KeyboardLayout = settings?.KeyboardLayout,
        // Nothing is dropped on a phone.
        TakesDrops = !AppServices.MobileLayout,
    };

    private static async Task WatchRdpAsync(RdpPane pane, IRdpSession session, Action<string> offer)
    {
        string message;
        try
        {
            await session.Completion;
            message = L.T("Connection closed.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            message = L.T("Connection lost: {0}", ErrorText.Of(ex));
        }

        // Closed from here, or replaced by a newer connection: there is nothing to say about it.
        if (pane.Session != session) return;
        pane.View.Detach();
        pane.Session = null;
        IDisposable? tunnel = pane.Tunnel;
        pane.Tunnel = null;
        await session.DisposeAsync();
        offer(message);
        if (tunnel is not null) await Task.Run(tunnel.Dispose);
    }

    // The certificate is remembered like an SSH host key, and a changed one is asked about the same way.
    private Task<bool> TrustRdpAsync(HostEntry host, string fingerprint) =>
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => ConfirmHostKeyOnceAsync(
            new Connections.SshEndpoint(host.Address, host.Port, host.User), new Connections.HostKeyInfo("rdp-tls", fingerprint)));
}
