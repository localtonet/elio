using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI;

/// <content>
/// Color themes of the user's own: a theme file written for another terminal is copied into Elio's data folder,
/// where it is read at every start like the themes that ship with Elio.
/// </content>
public partial class MainView
{
    // Names of products, the same in every language. They are what someone types into the palette to find this.
    private const string ThemeSources = "Ghostty · Kitty · iTerm2 · Windows Terminal · Alacritty";

    // A theme is a few kilobytes, and a whole settings file of Windows Terminal with its themes not much more.
    private const long LargestThemeFile = 1024 * 1024;

    /// <summary>
    /// Asks for theme files, keeps a copy of each that can be read, and switches to the theme when there is one.
    /// Several at once are only added, since there is no telling which of them is wanted.
    /// </summary>
    public async Task ImportThemeAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;

        string title = L.T("Import a color theme");

        // No filter by type: Ghostty and Kitty themes are often files without an extension.
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true });
        if (files.Count == 0) return;

        // Files that were put into the folder by hand since Elio started count as well.
        TerminalTheme.Reload();
        List<TerminalTheme> listed = [.. TerminalTheme.All];
        var kept = new List<(string File, TerminalTheme Theme)>();
        var refused = new List<string>();
        string? failure = null;
        try
        {
            foreach (IStorageFile file in files)
            {
                string? text = await ReadThemeTextAsync(file);
                IReadOnlyList<TerminalTheme> themes = text is null ? [] : await OwnThemes.AddAsync(file.Name, text, listed);
                if (themes.Count == 0) refused.Add(file.Name);
                kept.AddRange(themes.Select(theme => (file.Name, theme)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What was added before it went wrong stays added.
            failure = ErrorText.Of(ex);
        }

        TerminalTheme.Reload();

        // Only what the list has now is said to be there. The folder is not read without end.
        bool IsListed(TerminalTheme theme) => TerminalTheme.All.Any(t => t.Name == theme.Name && t.LooksLike(theme));
        List<string> added = kept.Where(k => IsListed(k.Theme)).Select(k => k.Theme.Name).Distinct().ToList();
        refused.AddRange(kept.Where(k => !IsListed(k.Theme)).Select(k => k.File).Distinct());

        var notes = new List<string>();
        if (added.Count == 1)
        {
            // Into whichever of the two themes is showing, where the theme follows the system.
            AppSettings settings = AppServices.Settings;
            if (settings.FollowSystemTheme && !AppServices.SystemIsDark) settings.LightTheme = added[0];
            else settings.Theme = added[0];
            AppServices.SaveSettings();
            notes.Add(L.T("The theme {0} was added and is now in use. Settings lists it with the others.", added[0]));
        }
        else if (added.Count > 1)
        {
            notes.Add(L.T("Themes added: {0}. Choose one of them in Settings.", string.Join(", ", added)));
        }

        if (refused.Count > 0) notes.Add(L.T("Not read as a color theme: {0}. Elio reads the theme files of Ghostty, Kitty, iTerm2, Windows Terminal and Alacritty.", string.Join(", ", refused)));
        if (failure is not null) notes.Add(failure);
        await Dialogs.ShowMessageAsync(title, string.Join("\n\n", notes));
    }

    // The text of a file small enough to be a theme, or null for one that is not.
    private static async Task<string?> ReadThemeTextAsync(IStorageFile file)
    {
        await using Stream stream = await file.OpenReadAsync();
        if (stream.CanSeek && stream.Length > LargestThemeFile) return null;

        // Read with a limit of its own as well: not every source of files says how long a file is.
        using var reader = new StreamReader(stream);
        var text = new System.Text.StringBuilder();
        char[] block = new char[16 * 1024];
        while (await reader.ReadAsync(block) is int read and > 0)
        {
            text.Append(block, 0, read);
            if (text.Length > LargestThemeFile) return null;
        }

        return text.ToString();
    }
}
