namespace Elio.UI;

/// <summary>
/// The views that are open: one in each window, or the only one a phone has. Not everything that reaches Elio belongs
/// to a window. A link is clicked in another program, the tray icon stands for all of Elio, and a connection that has
/// something to ask does not know where it is shown. Each of these is for one window, and this is the one place that
/// says which: the one that was worked in last.
/// </summary>
public static class OpenViews
{
    // In the order they were last worked in, the latest at the end. Changed on the UI thread only, and always as a
    // whole, so that any thread can read it.
    private static volatile MainView[] _views = [];

    internal static IReadOnlyList<MainView> All => _views;

    /// <summary>The windows the views are in, in the same order. A phone has none.</summary>
    internal static IReadOnlyList<MainWindow> Windows => [.. _views.Select(WindowOf).OfType<MainWindow>()];

    /// <summary>The view that was worked in last. Null while none is open.</summary>
    internal static MainView? Front => _views is [.., MainView front] ? front : null;

    internal static void Add(MainView view) => _views = [.. _views, view];

    internal static void Remove(MainView view) => _views = [.. _views.Where(v => v != view)];

    /// <summary>The user has turned to this view.</summary>
    internal static void BringToFront(MainView view)
    {
        if (_views.Contains(view)) _views = [.. _views.Where(v => v != view), view];
    }

    /// <summary>
    /// Asks the user something for a connection, in the view in front. If its window is closed without an answer, the
    /// next one asks: a question that went away with a window would leave the connection waiting for good. With no
    /// view left there is no answer.
    /// </summary>
    internal static async Task<T?> AskAsync<T>(Func<MainView, Task<T>> ask)
    {
        while (Front is { } view)
        {
            Task<T> answer = ask(view);
            if (await Task.WhenAny(answer, view.Closed) == answer) return await answer;
        }

        return default;
    }

    /// <summary>Puts Elio in front of the user, for something that was asked of it from outside.</summary>
    public static void ComeForward() => WindowOf(Front)?.ComeForward();

    /// <summary>
    /// Brings Elio back, or puts it in front if it is only behind other programs. A window that was sent away is on no
    /// taskbar, so every one of them comes back, with the one worked in last on top.
    /// </summary>
    public static void BringBack()
    {
        List<MainWindow> away = Windows.Where(window => !window.IsVisible).ToList();
        if (away.Count == 0) ComeForward();
        foreach (MainWindow window in away) window.ComeForward();
    }

    /// <summary>Sends the window the user is in away, or brings Elio back when they are in none.</summary>
    public static void ShowOrHide()
    {
        if (WindowOf(Front) is { IsVisible: true, IsActive: true } window) window.Hide();
        else BringBack();
    }

    // The window holds the view as its content. A phone's view is in none.
    private static MainWindow? WindowOf(MainView? view) => view?.Parent as MainWindow;
}
