using Avalonia.Controls;
using Elio.Terminal;

namespace Elio.UI;

/// <content>Notifications of the operating system for what asks for attention while the window is not in front.</content>
public sealed partial class WorkspaceView
{
    // One for every window: a tab that moves to another window keeps the pause it is waiting out.
    private static readonly NotificationGate Notifications = new(() => AppServices.Settings.SystemNotifications, () => Environment.TickCount64);

    /// <summary>
    /// Whether the user can see this workspace: its window is the one in front, and is neither minimized nor put away.
    /// A workspace that is in no window counts as seen, since there is nowhere to call anyone back to.
    /// </summary>
    private bool InFront =>
        TopLevel.GetTopLevel(this) is not Window window || (window.IsActive && window.IsVisible && window.WindowState != WindowState.Minimized);

    /// <summary>
    /// Sends what happened in a pane out as a notification of the operating system, when the user is somewhere else
    /// and has not just been told about the same tab. Does nothing where no platform head shows notifications, as
    /// on a phone.
    /// </summary>
    /// <param name="text">What happened. Null, or a text with nothing in it fit to show, sends nothing.</param>
    private void Notify(TerminalPane pane, string? text)
    {
        if (AppServices.ShowNotification is not { } show || TopLevel.GetTopLevel(this) is not Window window || !_tabs.Contains(pane.Tab)) return;

        // The title is not the server's to choose, and says whose words the text below it is. Both are cleaned and
        // cut to length as the notification is made.
        var notification = new SystemNotification(NameOf(pane), text, () => ComeTo(pane));
        if (notification.Text.Length == 0 || !Notifications.Allows(pane.Tab, InFront)) return;

        show(window, notification);
    }

    /// <summary>
    /// The name a notification about a pane goes out under: the one its tab has once that pane is the current one
    /// in it, which is where a click takes the user.
    /// </summary>
    /// <remarks>
    /// A tab is named after its current pane. In a tab split between two servers, the tab's name as it stands could
    /// be the one server's over the words of the other, which is how a server would pass for another.
    /// </remarks>
    private static string NameOf(TerminalPane pane) =>
        pane.Tab.CustomTitle ?? (pane.Repository is string repository ? $"{pane.Host.Name} \u00b7 {repository}" : pane.Host.Name);

    /// <summary>
    /// A command the shell marked has ended. One that ran for a while is worth pointing out unless the user is
    /// watching it end: it marks its tab when another tab is in front, and asks for attention the way a bell does.
    /// </summary>
    private void OnCommandFinished(TerminalPane pane, CommandFinished command)
    {
        if (NotificationText.ForFinished(command) is not string text || (pane.Tab == _current && InFront)) return;

        AskForAttention(pane, text);
        if (pane.Tab == _current) return;
        pane.Tab.NeedsAttention = true;
        RebuildTabStrip();
    }

    /// <summary>
    /// Brings the user to a pane from outside Elio: its window comes to the front, its tab is chosen and the pane
    /// gets the keyboard. A notification can be clicked long after it was sent, and by then the pane may be in
    /// another window, or closed, in which case its window is still the place to look.
    /// </summary>
    private static void ComeTo(TerminalPane pane)
    {
        WorkspaceView owner = pane.Owner;
        if (TopLevel.GetTopLevel(owner) is Window window)
        {
            if (!window.IsVisible) window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        WorkspaceTab tab = pane.Tab;
        if (!owner._tabs.Contains(tab) || !tab.AllPanes.Contains(pane)) return;

        if (tab.Active != pane)
        {
            // A pane that fills the tab would hide the one that asked, which takes its place.
            if (tab.Zoomed is not null)
            {
                owner.RebuildVisual(tab);
                tab.Zoomed = pane;
            }

            tab.Active = pane;
        }

        owner.Select(tab);
    }
}
