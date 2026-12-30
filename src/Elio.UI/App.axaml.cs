using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace Elio.UI;

public partial class App : Application
{
    /// <summary>Raised for each window the app opens, so a platform head can attach what only it can do.</summary>
    public static event Action<Avalonia.Controls.Window>? WindowOpened;

    internal static void AnnounceWindow(Avalonia.Controls.Window window) => WindowOpened?.Invoke(window);

    /// <summary>Something in a window wants the user's eye while they are in another program.</summary>
    public static event Action<Avalonia.Controls.Window>? AttentionWanted;

    internal static void WantAttention(Avalonia.Controls.Window window) => AttentionWanted?.Invoke(window);

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        CrashLog.Install();

        // A phone has no monospaced font that can be asked for by name, and code in the editor needs one. See ElioStyle.CodeFont.
        FontManager.Current.AddFontCollection(new EmbeddedFontCollection(new Uri("fonts:ElioMono"), new Uri("avares://Elio.UI/Fonts")));

        // The built-in controls follow the same choice as the app's own colors.
        RequestedThemeVariant = AppServices.Settings.LightInterface ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
        ElioStyle.Apply(this);

        // Before anything asks for a text. The first to do so is the menu a Mac shows at the top of its screen.
        Elio.Core.L.Use(AppServices.Settings.Language);
        if (OperatingSystem.IsMacOS()) Avalonia.Controls.NativeMenu.SetMenu(this, MacAppMenu.Create());
    }

    /// <summary>
    /// On a phone a menu opens under a finger that is still on the glass. Avalonia takes it away again as soon as that
    /// finger drifts a few pixels, as it always does while it is held or lifted, so the menu was gone before it could
    /// be used. Here a menu that is open stays open until it is tapped or tapped away, as phones do it.
    /// </summary>
    private static void KeepHeldMenusOpen() =>
        Avalonia.Input.InputElement.ContextCanceledEvent.AddClassHandler<Avalonia.Controls.Control>(
            (control, e) =>
            {
                if (control.ContextMenu is { IsOpen: true }) e.Handled = true;
            },
            Avalonia.Interactivity.RoutingStrategies.Tunnel);

    public override void OnFrameworkInitializationCompleted()
    {
        // Many buttons show only an icon and say what they do in a tooltip. A screen reader is given the same words
        // as the button's name, for every such button wherever it is made.
        Avalonia.Controls.Control.LoadedEvent.AddClassHandler<Avalonia.Controls.Button>((button, _) =>
        {
            if (Avalonia.Automation.AutomationProperties.GetName(button) is null && Avalonia.Controls.ToolTip.GetTip(button) is string tip && tip.Length > 0)
                Avalonia.Automation.AutomationProperties.SetName(button, tip);
        });

        if (AppServices.MobileLayout) KeepHeldMenusOpen();
        if (OperatingSystem.IsMacOS()) MacKeyRepeat.TurnOn();

        if (PlatformSettings is { } platform) platform.ColorValuesChanged += (_, _) => AppServices.SystemAppearanceChanged();

        // The terminal engine leaves reading PNG files to the app, which has Skia for it. Without the engine, which is
        // a file next to the program, no terminal can open, and each one says so when it is tried. That is no reason
        // for the app itself not to start, so a missing engine is let by here.
        try
        {
            Elio.Terminal.TerminalImages.DecodePng = DecodePng;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
        }

        // A vault behind Windows Hello is opened once, before any window needs a password from it. Saying no
        // leaves it shut for this run, and servers ask for their passwords instead.
        if (AppServices.Vault.IsLocked) AppServices.Vault.TryUnlock();

        // Before any view is made, so that a locked Elio never shows its content, not even for one frame.
        AppServices.Lock.Start();

        // On an iPhone a link opened from outside, such as the sync QR code read by the phone's own camera, comes
        // in this way, and on a Mac an ssh:// or elio:// link clicked elsewhere. Android hands its links to the
        // activity instead, and Windows and Linux start Elio with the link as its argument.
        if ((OperatingSystem.IsIOS() || OperatingSystem.IsMacOS()) && this.TryGetFeature<Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime>() is { } activation)
        {
            activation.Activated += (_, e) =>
            {
                if (e is Avalonia.Controls.ApplicationLifetimes.ProtocolActivatedEventArgs { Uri: { } link }) AppServices.OpenLink(link.OriginalString);
            };
        }

        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                var window = new MainWindow();
                window.StandAsBefore(AppServices.LoadLayout().Window);
                desktop.MainWindow = window;
                AnnounceWindow(window);
                window.View.ShowServers(!AppServices.LoadLayout().ServersHidden);
                if (OperatingSystem.IsMacOS()) desktop.ShutdownRequested += (_, e) => AskBeforeQuitting(desktop, e);
                _ = window.View.OpenVaultThenRestoreAsync();
                UpdateCheck.Start();
                if (CrashLog.TakeUnseen() is string report)
                    window.View.Workspace.ShowNotice(Elio.Core.L.T("Elio closed unexpectedly last time. A report was saved on this computer, and nothing was sent anywhere: {0}", report));
                break;
            case IActivityApplicationLifetime activity:
                // Android takes the app's screen down and makes a new one as it sees fit: when the app was swiped away and
                // is opened again while connections keep it running, or when a keyboard is plugged in. Each new screen
                // asks here for what to show, and it is always the same view, with every terminal in it as it was.
                MainView? only = null;
                activity.MainViewFactory = () => (only ??= new MainView()).OffScreen();
                break;
            case ISingleViewApplicationLifetime singleView:
                singleView.MainView = new MainView();
                break;
        }

        base.OnFrameworkInitializationCompleted();
        StartBackgroundWork();
    }

    private static bool _askingToQuit;

    // On a Mac, Quit in the menu and Cmd+Q end the app with all its windows at once, and no window is asked on
    // the way. It is the slip a terminal suffers most from there, so it is asked about like a window being closed.
    // Signing out of the Mac comes the same way and waits for the same answer, as it does for other programs
    // with something to lose. Elsewhere this is only the computer shutting down, which Elio does not hold up.
    private static void AskBeforeQuitting(IClassicDesktopStyleApplicationLifetime desktop, ShutdownRequestedEventArgs e)
    {
        if (MainWindow.QuitAgreed || e.Cancel) return;
        e.Cancel = AsksBeforeQuitting(() => desktop.Shutdown());
    }

    /// <summary>
    /// Ends Elio because the user asked for that outside of any window, as with Quit on the tray icon's menu. Like a
    /// window being closed, it is asked about first if something would be lost.
    /// </summary>
    public static void Quit()
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (!AsksBeforeQuitting(() => desktop.Shutdown())) desktop.Shutdown();
    }

    /// <summary>
    /// Asks about what would be lost if all of Elio ended now, and has it end once the user has agreed. False if there
    /// is nothing to ask about: then nothing was asked, and nothing is ended here.
    /// </summary>
    internal static bool AsksBeforeQuitting(Action quit)
    {
        List<MainWindow> asking = OpenViews.Windows.Where(w => w.View.Workspace.AsksBeforeClosing).ToList();
        if (asking.Count == 0 && !AppServices.Tunnels.AsksBeforeClosing) return false;

        _ = QuitIfAgreedAsync(quit, asking);
        return true;
    }

    private static async Task QuitIfAgreedAsync(Action quit, List<MainWindow> asking)
    {
        if (_askingToQuit) return;

        _askingToQuit = true;
        try
        {
            foreach (MainWindow window in asking)
            {
                // One that was closed while another was being asked about has nothing left to lose.
                if (!OpenViews.Windows.Contains(window)) continue;
                if (!await window.View.Workspace.ConfirmCloseAllAsync(window.ComeForward)) return;
            }

            // The tunnels are in no window, so the question about them is asked once, in the window in front.
            if (OpenViews.Windows.LastOrDefault() is { } front && !await front.View.Workspace.ConfirmStoppingTunnelsAsync(front.ComeForward)) return;

            await Task.WhenAll(OpenViews.Windows.Select(w => w.View.Workspace.AskForLastFoldersAsync()).ToList());
            MainWindow.QuitAgreed = true;
            quit();
        }
        finally
        {
            _askingToQuit = false;
        }
    }

    private static Elio.Terminal.ImagePixels? DecodePng(ReadOnlyMemory<byte> file)
    {
        using SkiaSharp.SKData data = SkiaSharp.SKData.CreateCopy(file.Span);
        using SkiaSharp.SKCodec? codec = SkiaSharp.SKCodec.Create(data);
        if (codec is null) return null;

        // The size is whatever the file's first bytes claim, and a few hundred bytes can claim gigabytes of pixels.
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > Elio.Terminal.TerminalImages.MaxPixels) return null;

        // Plain red, green, blue and opacity, which is the form the engine keeps pictures in.
        var info = new SkiaSharp.SKImageInfo(codec.Info.Width, codec.Info.Height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
        using SkiaSharp.SKBitmap? plain = SkiaSharp.SKBitmap.Decode(codec, info);
        return plain is null ? null : new Elio.Terminal.ImagePixels(info.Width, info.Height, plain.Bytes);
    }

    /// <summary>What runs once per app, whatever the platform: the device list, keeping earlier states, sync, and AI tools from elsewhere if they are let in.</summary>
    public static void StartBackgroundWork()
    {
        // In a browser all of this is done by the program that serves it.
        if (OperatingSystem.IsBrowser()) return;

        _ = AppServices.Localtonet.RefreshAsync();
        AppServices.ForgetSecretsOfDeleted();

        // Before sync, so that what was here when Elio was closed is kept before the changes from other devices come on top of it.
        AppServices.EarlierStates.Start();
        AppServices.Sync.Start();

        // AI tools that reach the app while it is open use the vault the window opened, where it has a password.
        McpServer.AppVault = () => AppServices.Vault;
        McpHttpHost.Start();
        McpRelayHost.Start();
        WebHosting.Start();
    }
}
