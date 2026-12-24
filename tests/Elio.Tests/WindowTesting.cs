using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Elio's own application, as the tests of the window start it: with its styles, its fonts and its colors, and without
/// what reaches outside the window.
/// </summary>
/// <remarks>
/// What <see cref="App"/> does once Avalonia is up is left out, all of it: it checks for a new version, starts sync and
/// the servers for AI tools, switches the key repeat of a Mac, and takes the language of the computer the tests run on.
/// A test makes the window itself. The language stays the one the other tests use, which is English.
/// </remarks>
internal sealed class WindowTestApp : App
{
    public override void OnFrameworkInitializationCompleted()
    {
    }
}

/// <summary>
/// The tests that start the window. They share the app's one state (<see cref="AppServices"/>) and one Avalonia to show
/// it with, so they run one after the other, and never beside any other test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WindowCollection : ICollectionFixture<WindowFixture>
{
    public const string Name = "Window";
}

/// <summary>
/// Starts Avalonia without a screen, once for all the tests of the window, and runs each of them on its thread with
/// a window of its own.
/// </summary>
/// <remarks>
/// Avalonia's headless platform draws nothing, opens no window on any desktop and has one font of its own for every
/// name, so nothing here depends on a display or on the fonts of the computer. Its package for xunit is made for
/// xunit 3, and these tests are xunit 2, so the session is started and used here directly. Each test gets an application
/// of its own (Avalonia makes one for every call), and leaves nothing of Avalonia behind for the tests that run on
/// other threads after it.
/// </remarks>
public sealed class WindowFixture : IDisposable
{
    // A test here takes a second or two. This is for one that never ends, which would otherwise hold up the whole run
    // without saying which test it was.
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    // Every vault made while these tests run has a test key, and asks neither Windows nor the system's keychain.
    private readonly TestVaultKeys _keys = new();
    private readonly HeadlessUnitTestSession _session;
    private bool _stuck;

    public WindowFixture()
    {
        // The app reads its settings and servers the first time anything asks for them, and keeps them, with the
        // vault, for as long as the process lives. If no test asked before, that is now.
        _ = AppServices.Settings;
        _session = HeadlessUnitTestSession.StartNew(typeof(WindowTestApp));
    }

    /// <summary>Opens the main window, hands it to the test, and closes it and every other one again whatever the test did.</summary>
    internal void Run(Action<WindowDriver> test)
    {
        if (_stuck) throw new InvalidOperationException("An earlier test of the window never ended, and the thread they all run on is still busy with it.");

        Task run = _session.Dispatch(() => WithWindow(test), CancellationToken.None);
        if (!((IAsyncResult)run).AsyncWaitHandle.WaitOne(Limit))
        {
            _stuck = true;
            throw new TimeoutException($"The test did not end within {Limit.TotalMinutes:0} minutes.");
        }

        run.GetAwaiter().GetResult();
    }

    private static void WithWindow(Action<WindowDriver> test)
    {
        // Sync and a Localtonet account are what make a window reach for a server by itself. A new data folder has
        // neither. Should another test ever leave one behind in the app's state, these tests stop here.
        if (AppServices.Sync.IsOn || AppServices.Localtonet.SignedIn)
            throw new InvalidOperationException("The app these tests would start is signed in to sync or to Localtonet, so they do not start it.");

        // A main view takes these two over for the whole process and never gives them back, and other tests count on
        // what they were: the questions a connection may ask.
        Func<string, CancellationToken, Task<bool>> approve = ProxyCommand.Approve;
        Func<CancellationToken, Task<string?>>? bitwarden = PasswordManagers.AskBitwardenPassword;

        try
        {
            var window = new MainWindow();
            window.Show();
            var driver = new WindowDriver(window);
            driver.Settle();
            test(driver);
        }
        finally
        {
            try
            {
                // Closing lets go of the workspace, which the app counts its windows by. What that queues is run here,
                // before Avalonia forgets this test. Nobody is there to answer a question about a connection that a
                // test left open.
                foreach (MainWindow open in OpenViews.Windows) open.CloseWithoutAsking();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                MainWindow.QuitAgreed = false;
                ProxyCommand.Approve = approve;
                PasswordManagers.AskBitwardenPassword = bitwarden;
            }
        }
    }

    public void Dispose()
    {
        // A thread that is stuck in a test would be waited for here without end.
        if (!_stuck) _session.Dispose();
        _keys.Dispose();
    }
}

/// <summary>What a test does to the window: find a control by its tag, click it, type into it, press a key.</summary>
/// <remarks>
/// Clicks and keys go in where a mouse and a keyboard would put them, at the window, and Avalonia finds the control
/// under the pointer and the one with the keyboard as it does in the app. After each of them everything that was
/// queued is run and laid out before the next line of the test, so no test waits for what the window itself does.
/// Work the app hands to another thread is waited for with <see cref="Until"/>. Timers do not run at all: nothing
/// here moves them along.
/// </remarks>
internal sealed class WindowDriver(MainWindow window)
{
    public MainWindow Window => window;

    public MainView View => window.View;

    public DialogHost Dialogs => window.View.Dialogs;

    /// <summary>Opens a second window from this one, the way the app does, and gives it a driver of its own.</summary>
    public WindowDriver OpenAnother()
    {
        window.OpenAnother();
        Settle();
        return new WindowDriver(OpenViews.Windows[^1]);
    }

    /// <summary>
    /// Asks the window to close as Alt+F4 and the taskbar do, which reach it through the system. The button drawn in
    /// the title bar calls <see cref="Window.Close()"/> instead.
    /// </summary>
    /// <returns>Whether the window lets it happen.</returns>
    public bool CloseFromOutside()
    {
        // The system's side of a window is for Avalonia alone, so what it calls is reached by name.
        object system = window.PlatformImpl ?? throw new InvalidOperationException("The window is closed already.");
        var closing = system.GetType().GetProperty("Closing")?.GetValue(system) as Func<WindowCloseReason, bool>
            ?? throw new InvalidOperationException("Avalonia's window has nothing called Closing any more. Name what the system calls when it closes one.");
        bool stays = closing(WindowCloseReason.WindowClosing);
        Settle();
        return !stays;
    }

    /// <summary>Runs what is queued on the window's thread, and lays the window out, until nothing is left to do.</summary>
    public void Settle()
    {
        for (int round = 0; round < 10; round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (!Dispatcher.UIThread.HasJobsWithPriority(DispatcherPriority.SystemIdle)) return;
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Waits for work the app does away from the window's thread, such as making a key from a password, and runs what
    /// that sends back to the window meanwhile.
    /// </summary>
    /// <param name="what">What is waited for, for the message of a test that waited in vain.</param>
    public void Until(Func<bool> done, string what)
    {
        long limit = Environment.TickCount64 + 30_000;
        while (true)
        {
            Settle();
            if (done()) return;
            Assert.True(Environment.TickCount64 < limit, $"Waited in vain for {what}.");
            Thread.Sleep(5);
        }
    }

    /// <summary>Every control under <paramref name="root"/> (the whole window if none is given) that carries the tag, on show or not.</summary>
    public List<T> Tagged<T>(object tag, Visual? root = null) where T : Control =>
        (root ?? window).GetVisualDescendants().OfType<T>().Where(c => Equals(c.Tag, tag)).ToList();

    /// <summary>Those of them that are on show.</summary>
    public List<T> All<T>(object tag, Visual? root = null) where T : Control => Tagged<T>(tag, root).Where(c => c.IsEffectivelyVisible).ToList();

    /// <summary>The one control on show that carries the tag. A test that finds none, or two, fails here and says so.</summary>
    public T Find<T>(object tag, Visual? root = null) where T : Control
    {
        List<T> found = All<T>(tag, root);
        Assert.True(found.Count == 1, $"Expected one {typeof(T).Name} tagged \"{tag}\" on show, and found {found.Count}.");
        return found[0];
    }

    /// <summary>Every piece of text on show under a control.</summary>
    public static List<string> Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).Select(t => t.Text!).ToList();

    /// <summary>Moves the pointer onto a control and presses and releases a mouse button there.</summary>
    /// <param name="fromLeft">How far in from the control's left edge, for a control only part of which takes a click. The middle if not given.</param>
    public void Click(Control control, MouseButton button = MouseButton.Left, double? fromLeft = null)
    {
        control.BringIntoView();
        Settle();

        // A menu's entries are in the window too here, where on a desktop they would have a window of their own.
        TopLevel top = TopLevel.GetTopLevel(control) ?? throw new InvalidOperationException($"The {Name(control)} is not in a window.");
        Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, $"The {Name(control)} cannot be clicked: it is hidden or disabled.");
        var inside = new Point(fromLeft ?? control.Bounds.Width / 2, control.Bounds.Height / 2);
        Point at = control.TranslatePoint(inside, top) ?? throw new InvalidOperationException($"The {Name(control)} has no place in its window.");

        // The click goes to whatever is under the pointer. If that is not the control or a part of it, something
        // lies over it, and the test would be clicking that without knowing.
        Assert.True(top.InputHitTest(at) is Visual under && (ReferenceEquals(under, control) || control.IsVisualAncestorOf(under)), $"The {Name(control)} is not what a click on it would reach.");

        top.MouseMove(at);
        top.MouseDown(at, button);
        top.MouseUp(at, button);
    }

    /// <summary>Opens a control's menu with the right mouse button and clicks the entry with this text.</summary>
    public void Choose(Control owner, string entry)
    {
        Click(owner, MouseButton.Right);
        ContextMenu menu = owner.ContextMenu ?? throw new InvalidOperationException($"The {Name(owner)} has no menu.");
        Assert.True(menu.IsOpen, $"The menu of the {Name(owner)} did not open.");

        List<MenuItem> entries = menu.Items.OfType<MenuItem>().Where(item => Equals(item.Header, entry)).ToList();
        Assert.True(entries.Count == 1, $"Expected one entry \"{entry}\" in the menu of the {Name(owner)}, and found {entries.Count}.");
        Click(entries[0]);
        Assert.False(menu.IsOpen, $"The menu of the {Name(owner)} stayed open after \"{entry}\" was clicked.");
    }

    /// <summary>Clicks into a text box and types, in place of what the box held.</summary>
    public void Type(TextBox box, string text)
    {
        Click(box);
        Assert.True(box.IsFocused, $"The {Name(box)} did not take the keyboard when it was clicked.");
        box.SelectAll();
        window.KeyTextInput(text);
    }

    /// <summary>Presses and releases a key, which goes to whatever has the keyboard.</summary>
    public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    /// <summary>What the open palette lists: one row for each match, with its name and what it belongs to.</summary>
    public List<List<string>> PaletteRows()
    {
        var rows = (Panel)((Panel)Find<TextBox>("search", Dialogs).Parent!).Children[1];
        return rows.Children.OfType<Border>().Select(Texts).ToList();
    }

    /// <summary>Whether the palette offers a command. Opens it to look, and puts it away again.</summary>
    public bool Offers(string command)
    {
        bool offered = SearchPalette(command) >= 0;
        Press(PhysicalKey.Escape);
        return offered;
    }

    /// <summary>Opens the palette, looks for a command and runs it.</summary>
    public void Run(string command)
    {
        // Enter runs the row that is marked, so the marker is moved onto the one meant before it is pressed.
        int row = SearchPalette(command);
        Assert.True(row >= 0, $"The palette does not list \"{command}\".");
        for (int i = 0; i < row; i++) Press(PhysicalKey.ArrowDown);
        Press(PhysicalKey.Enter);
    }

    // Opens the palette and types the command's name. Answers in which row it is, or -1.
    private int SearchPalette(string command)
    {
        Click(Find<Button>("footer-palette"));
        Type(Find<TextBox>("search", Dialogs), command);
        return PaletteRows().FindIndex(texts => texts.Contains(command));
    }

    /// <summary>What a dialog answered. It has answered by the time a test asks, or the test fails: nothing here waits.</summary>
    public static T Answer<T>(Task<T> dialog)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.True(dialog.IsCompletedSuccessfully, "The dialog has not been answered.");
        return dialog.Result;
    }

    private static string Name(Control control) => control.Tag is null ? control.GetType().Name : $"{control.GetType().Name} tagged \"{control.Tag}\"";

    /// <summary>
    /// What a file of the app holds on disk now. The app reads and saves with stores it makes when it is first used, in
    /// the data folder of that moment, which under test is the folder of whichever test came first. It keeps them to
    /// itself, so the one it saves with is taken out of it by name.
    /// </summary>
    public static T Saved<T>(string store) where T : class, IVersionedFile, new() =>
        typeof(AppServices).GetField(store, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) is JsonFileStore<T> found
            ? found.Load()
            : throw new InvalidOperationException($"AppServices has no store called {store} any more. Name the one it saves with.");

    /// <summary>
    /// Shuts the app's vault the way ending Elio does, which only leaves the files: what it holds in memory is let go
    /// of. The app has one vault for as long as it runs, so a start with a shut vault is acted out like this.
    /// </summary>
    public static void ShutTheVault() =>
        (typeof(Vault).GetMethod("Forget", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("The vault has nothing called Forget any more. Name what lets go of its key.")).Invoke(AppServices.Vault, null);
}
