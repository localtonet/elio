using Avalonia.Controls;
using Avalonia.Input;
using Elio.Core;
using static Elio.UI.ObjectiveC;

namespace Elio.UI;

/// <summary>
/// The menu under Elio's name at the top of a Mac's screen. Avalonia adds what every program has there, such as Hide and
/// Quit, and without a menu of Elio's own it would put itself in as what the program is about.
/// </summary>
internal static class MacAppMenu
{
    public static NativeMenu Create()
    {
        NativeMenuItem about = Item(L.T("About Elio"), ShowAbout);
        NativeMenuItem update = Item(L.T("Check for updates"), () => InFront(view => _ = UpdateCheck.CheckNowAsync(view.Workspace)));
        NativeMenuItem settings = Item(L.T("Settings"), () => InFront(view => _ = view.ShowSettingsAsync()));

        // macOS gives a key that is in this menu to it alone, so it has to be the one the user has chosen.
        void ShowKeys() => settings.Gesture = KeysOf("settings");
        ShowKeys();
        AppServices.SettingsChanged += ShowKeys;

        return new NativeMenu { Items = { about, update, new NativeMenuItemSeparator(), settings } };
    }

    private static NativeMenuItem Item(string text, Action chosen)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => chosen();
        return item;
    }

    // A menu can show one key and not two that are pressed after each other.
    internal static KeyGesture? KeysOf(string action) =>
        new ShortcutMap(AppServices.Settings.Shortcuts).KeysFor(action) is { } keys && !keys.Contains(' ') ? KeyGesture.Parse(keys) : null;

    // The menu can be used while Elio is locked and while a dialog waits for an answer, and does nothing then.
    private static void InFront(Action<MainView> act)
    {
        if (OpenViews.Front is not { } view || AppServices.Lock.HidesContent || view.Dialogs.CurrentDialog is not null) return;
        OpenViews.ComeForward();
        act(view);
    }

    // The window macOS makes from what the app's package says of it: its name, its icon and its version.
    private static void ShowAbout() => Send(Send(Class("NSApplication"), Selector("sharedApplication")), Selector("orderFrontStandardAboutPanel:"), 0);
}
