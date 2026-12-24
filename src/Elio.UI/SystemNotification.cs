namespace Elio.UI;

/// <summary>
/// What a notification of the operating system says: a title, which is the name of the tab it is about, and a line
/// of text under it.
/// </summary>
/// <remarks>
/// The text is usually a server's, and the title can hold a name that came from somewhere else too, so both are
/// cleaned and cut to length here, as they are taken. Whatever shows a notification is handed one of these and
/// nothing else, so no text reaches the operating system by another way.
/// </remarks>
public sealed class SystemNotification
{
    /// <summary>The longest title. Windows has room for 63 characters, the smallest room of the three systems.</summary>
    public const int MaxTitleLength = 60;

    /// <summary>The longest text. Windows has room for 255 characters.</summary>
    public const int MaxTextLength = 200;

    /// <param name="title">The name of the tab. A notification without one is Elio's.</param>
    /// <param name="text">What happened in it.</param>
    /// <param name="clicked">Called when the user clicks the notification, where the system tells of that.</param>
    public SystemNotification(string? title, string? text, Action? clicked = null)
    {
        Title = NotificationText.Clean(title, MaxTitleLength) ?? "Elio";
        Text = NotificationText.Clean(text, MaxTextLength) ?? string.Empty;
        Clicked = clicked;
    }

    /// <summary>What the notification is about: the name of a tab, or Elio's own where there was none to show.</summary>
    public string Title { get; }

    /// <summary>What happened. Empty when nothing of the text was fit to be shown, and then there is nothing to notify of.</summary>
    public string Text { get; }

    /// <summary>Brings the user to what the notification is about. Only Windows says when one was clicked.</summary>
    public Action? Clicked { get; }
}
