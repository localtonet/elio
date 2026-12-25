using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

/// <content>What the programs in a terminal copy, put on the clipboard of this device.</content>
public sealed partial class WorkspaceView
{
    // Long enough to be read, short enough not to be taken for how the terminal is doing.
    private static readonly TimeSpan ShortNoteShown = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Whether what is copied in a pane's programs is the user's to have. In a terminal that someone else shares it is
    /// not: whoever works there copies for themselves, and those who watch keep the clipboard they had.
    /// </summary>
    private static bool ProgramsMayCopy(TerminalPane pane) =>
        AppServices.Settings.ProgramsMayCopy && (pane.OpenTransport is null || pane.Tmux is not null);

    /// <summary>
    /// A program in a pane copied text. It goes on the clipboard when the terminal is on screen, which is where the
    /// user copies something in it. A terminal at the back may have a program in it that nobody is looking after, or
    /// a tmux session someone else works in as well, and must not change what the user is about to paste elsewhere.
    /// </summary>
    private async Task OnProgramCopiedAsync(TerminalPane pane, string text)
    {
        // Turned off, or closed, while this was on its way here.
        if (!ProgramsMayCopy(pane) || !_tabs.Contains(pane.Tab)) return;

        // What is typed into all of a tab's terminals copies in all of them. The one being worked in counts.
        if (pane.Tab.Broadcast && !pane.LeftOutOfBroadcast && pane.Tab.Active != pane) return;

        if (!IsOnScreen(pane) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            pane.Note = L.T("A program copied text while this terminal was not on screen. The clipboard was left as it was.");
            UpdateBar(pane);
            return;
        }

        SayShortly(pane, await CopyForProgramAsync(clipboard, text));
    }

    /// <returns>What to say about it.</returns>
    private static async Task<string> CopyForProgramAsync(IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text);
            return L.T("Copied to the clipboard: {0} characters", text.Length);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Another program can keep the clipboard to itself, and then it is worth knowing that the old text is still on it.
            return L.T("Could not copy to the clipboard: {0}", ErrorText.Of(ex));
        }
    }

    /// <summary>Puts what the AI tool beside the terminals copied on the clipboard.</summary>
    /// <returns>What to say about it. Null where there is no clipboard.</returns>
    internal async Task<string?> CopyForProgramAsync(string text) =>
        TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard ? await CopyForProgramAsync(clipboard, text) : null;

    /// <summary>Whether a pane can be seen: its tab is the one shown, no other pane fills that tab, and neither the window nor Elio is put away or locked.</summary>
    private bool IsOnScreen(TerminalPane pane) =>
        pane.Tab == _current && (pane.Tab.Zoomed is null || pane.Tab.Zoomed == pane) && IsShown();

    /// <summary>Says something in the line under a terminal, and takes it away again after a few seconds.</summary>
    private static void SayShortly(TerminalPane pane, string text)
    {
        pane.ShortNote = text;
        UpdateBar(pane);

        pane.ShortNoteEnds?.Dispose();
        pane.ShortNoteEnds = DispatcherTimer.RunOnce(() =>
        {
            pane.ShortNote = null;
            UpdateBar(pane);
        }, ShortNoteShown);
    }
}
