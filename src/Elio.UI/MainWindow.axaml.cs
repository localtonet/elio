using Avalonia;
using Avalonia.Controls;

namespace Elio.UI;

public partial class MainWindow : Window
{
    public MainView View { get; } = new();

    public MainWindow()
    {
        InitializeComponent();

        // Where the system can blur what is behind the window, the sidebar lets it show through. The rest
        // of the window paints itself, so nothing depends on the blur being there.
        TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None];
        TransparencyBackgroundFallback = ElioColors.Window;
        ShowBackdrop();
        FollowSeeThroughSetting();
        Content = View;

        // The window's own buttons change sides with the layout. They would lie over the sidebar's name otherwise.
        Bind(FlowDirectionProperty, View.GetObservable(FlowDirectionProperty));
        View.Workspace.DetachTab = MoveToNewWindow;
        Activated += (_, _) =>
        {
            OpenViews.BringToFront(View);
            AppServices.Sync.OnActivated();
        };

        // Otherwise the search box takes the focus, and its ring is the first thing anyone sees.
        Opened += (_, _) => FocusManager?.Focus(null);
        WatchPlace();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty) ShowBackdrop();
        if (change.Property == WindowStateProperty) NotePlaceSoon();
    }

    // Without a backdrop from the system the window has to be its own, or the sidebar's tint would lie on nothing.
    // Mica is already a calm, even surface. A plain blur is whatever is behind the window, so it gets a layer
    // of the window's color over it first: the sidebar's text must stay readable over a bright wallpaper.
    // Anything else counts as no backdrop: a Linux desktop that cannot blur still reports Transparent, which would
    // put the wallpaper, sharp, behind the sidebar's text.
    private void ShowBackdrop()
    {
        WindowTransparencyLevel level = ActualTransparencyLevel;
        Background = level == WindowTransparencyLevel.Mica ? ElioColors.Transparent
            : level == WindowTransparencyLevel.AcrylicBlur ? new Avalonia.Media.SolidColorBrush(ElioColors.ColorOf(ElioColors.Window), 0.6)
            : ElioColors.Window;
    }

    private void MoveToNewWindow(WorkspaceTab tab)
    {
        MainWindow window = OneLikeThis();
        window.View.Workspace.Adopt(View.Workspace.Release(tab));
        window.Show();
    }

    /// <summary>Opens another window of the same size, with nothing in it yet.</summary>
    public void OpenAnother() => OneLikeThis().Show();

    private MainWindow OneLikeThis()
    {
        var window = new MainWindow { Width = Width, Height = Height };
        window.View.ShowServers(View.HostList.IsVisible);
        App.AnnounceWindow(window);
        return window;
    }

    // What the window was before it filled the screen, to go back to.
    private WindowState _beforeFullScreen = WindowState.Normal;

    /// <summary>Lets the window fill the whole screen, or puts it back the way it was.</summary>
    public void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _beforeFullScreen;
            return;
        }

        // Back from a minimized window would be back to nothing.
        _beforeFullScreen = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        WindowState = WindowState.FullScreen;
    }

    /// <summary>
    /// Set once the user has agreed that every window may go, as when quitting from the menu on a Mac, so that the
    /// windows are not each asked about again on their way out.
    /// </summary>
    internal static bool QuitAgreed { get; set; }

    // Set once the user has agreed that this window may go, so that the closing asked for then goes through.
    private bool _closeAgreed;
    private bool _askingToClose;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        // Asked only about a closing of this one window. When all of Elio ends, for a new version or with the computer
        // shutting down, the reason is another one, and that is not held up. Whether the program asked for the closing
        // says nothing here: the button drawn in the title bar closes the window that way too.
        if (!_closeAgreed && !QuitAgreed && e.CloseReason == WindowCloseReason.WindowClosing && (View.Workspace.AsksBeforeClosing || EndsTunnels))
        {
            // The answer takes as long as the user does, and a closing cannot wait for it. So this one is
            // called off, and asked for again once the answer is yes.
            e.Cancel = true;
            _ = CloseIfAgreedAsync();
            return;
        }

        // Only the last window's tabs are worth bringing back. Closing a secondary window means closing its tabs.
        if (WorkspaceView.All.Count == 1) AppServices.SaveLayout();
        View.WindowCloses();
        _ = CloseAndRecordAsync();
    }

    private async Task CloseIfAgreedAsync()
    {
        if (_askingToClose) return;

        _askingToClose = true;
        try
        {
            if (!await View.Workspace.ConfirmCloseAllAsync(ComeForward)) return;
            if (WorkspaceView.All.Count == 1 && !await View.Workspace.ConfirmStoppingTunnelsAsync(ComeForward)) return;

            CloseWithoutAsking();
        }
        finally
        {
            _askingToClose = false;
        }
    }

    /// <summary>Closes the window whatever ends with it, which the user has been asked about by now if need be.</summary>
    internal void CloseWithoutAsking()
    {
        _closeAgreed = true;
        Close();
    }

    /// <summary>Brings the window in front of the user, also one that was minimized or sent away to the tray.</summary>
    internal void ComeForward()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // The tunnels are in no window. They end with Elio, which ends when its last window closes, so that closing is
    // asked about on their account too.
    private static bool EndsTunnels => WorkspaceView.All.Count == 1 && AppServices.Tunnels.AsksBeforeClosing;

    private async Task CloseAndRecordAsync()
    {
        bool others = WorkspaceView.All.Count > 1;

        // Told to stop rather than left to be cut off with the process, so that each server hears that its connection ends.
        if (!others) _ = AppServices.Tunnels.StopAllAsync();
        await View.Workspace.CloseAllAsync();
        if (others) AppServices.SaveLayout();
    }
}
