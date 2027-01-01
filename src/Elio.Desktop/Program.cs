using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Desktop;

internal static partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // No window in this mode: an AI tool started Elio to talk to it over its input and output.
        if (args.Contains(McpServer.Argument))
        {
            (Stream input, Stream output) = (Console.OpenStandardInput(), Console.OpenStandardOutput());

            // A tool that runs in Elio's own window is answered there. This copy decides nothing and only passes on what is said.
            int window = Array.IndexOf(args, McpServer.WindowArgument);
            Task<int> run = window < 0 ? McpServer.RunAsync(input, output) : McpServer.PassOnAsync(args.ElementAtOrDefault(window + 1) ?? string.Empty, input, output);
            Environment.ExitCode = run.GetAwaiter().GetResult();
            return;
        }

        // No window in this mode either: this copy serves the web version.
        if (args.Contains(WebMode.Argument))
        {
            RdpSupport.Connector = new Elio.Rdp.IronRdpConnector();

            // Windows gives a program with a window no console: what it says goes to the one it was started from.
            if (OperatingSystem.IsWindows()) AttachConsole(AttachParentProcess);
            Environment.ExitCode = WebMode.Run(args);
            return;
        }

        // No window in this mode either: this copy keeps local shells running while windows come and go.
        if (args.Contains(ShellHost.Argument))
        {
            Environment.ExitCode = ShellHost.Run();
            return;
        }

        // What the command line asks for: a server, a workspace, a link, or only Elio itself.
        LaunchRequest request = LaunchRequest.Parse(args);
        switch (request.Kind)
        {
            case LaunchKind.Help:
                Print(LaunchRequest.Usage);
                return;
            case LaunchKind.Version:
                Print("Elio " + (UpdateCheck.Running is { } version ? version.ToString(3) : "?") + "\n");
                return;
            case LaunchKind.Invalid:
                Print("elio: " + request.Error + "\n\n" + LaunchRequest.Usage, error: true);
                Environment.ExitCode = 2;
                return;
        }

        // A copy started by an update waits for the old one to finish closing, so that it does not take that one for a
        // copy to hand its launch to, and clears away what the update left.
        UpdateInstaller.AfterUpdate(args);

        // A copy that is already running takes this launch: a new tab, or whatever the command line asked for.
        if (SingleInstance.TryHandOver(request)) return;

        Window? main = null;
        App.WindowOpened += window =>
        {
            window.Icon = AppIcon.Create();
            if (main is not null) return;

            main = window;

            // Set once the app is up: AppServices is not touched before Avalonia is, since some of what it holds needs it.
            AppServices.Links = LinkRegistration.ForThisPlatform();
            if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } path)
                AppServices.ExplorerMenu = new ExplorerIntegration(path);

            // Windows is asked directly. A Mac and Linux each have a program that shows a notification.
            if (OperatingSystem.IsWindows()) AppServices.ShowNotification = WindowsNotifications.Show;
            else AppServices.ShowNotification = (_, notification) => ProgramNotifications.Show(notification);

            // This window may be closed by then, with others still open.
            SingleInstance.Listen(later => Dispatcher.UIThread.Post(() =>
            {
                OpenViews.ComeForward();
                AppServices.Launch(later);
            }));

            // The window is up and listening, so what this launch asked for can be done now. A first launch with
            // nothing asked for shows the window as it is.
            if (request.Kind != LaunchKind.NewTab) AppServices.Launch(request);

            if (AppServices.Settings.SummonKey is not { Length: > 0 } keys) return;

            // The window can be sent away, so there has to be another way back to it than the key.
            AddTrayIcon();
            if (OperatingSystem.IsWindows()) SummonKey.Attach(window, keys, AppServices.Settings.SummonFromTop);
        };

        App.AttentionWanted += window =>
        {
            if (OperatingSystem.IsWindows()) TaskbarAttention.Ask(window);
        };

        // Only the desktop builds carry the Remote Desktop library.
        RdpSupport.Connector = new Elio.Rdp.IronRdpConnector();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// Writes to the console Elio was started from. On Windows Elio is a windowed program, which has no console of its
    /// own, so it borrows the one it was started from, if any.
    /// </summary>
    private static void Print(string text, bool error = false)
    {
        if (OperatingSystem.IsWindows()) AttachConsole(AttachParentProcess);
        (error ? Console.Error : Console.Out).Write(text);
    }

    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);

    private static void AddTrayIcon()
    {
        if (Application.Current is not Application app) return;

        var show = new NativeMenuItem(L.T("Show or hide Elio"));
        show.Click += (_, _) => OpenViews.ShowOrHide();
        var quit = new NativeMenuItem(L.T("Quit"));
        quit.Click += (_, _) => App.Quit();

        var tray = new TrayIcon { Icon = AppIcon.Create(), ToolTipText = "Elio", Menu = new NativeMenu { Items = { show, quit } } };
        tray.Clicked += (_, _) => OpenViews.BringBack();
        TrayIcon.SetIcons(app, [tray]);
    }

    // Also called by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
