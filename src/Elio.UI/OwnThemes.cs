using Elio.Connections;
using Elio.Terminal;

namespace Elio.UI;

/// <summary>
/// Puts theme files into the folder of the user's own themes (<see cref="TerminalTheme.OwnFolder"/>). A theme that is
/// there already never gives way to one that comes later. Two files are easily called the same, as every theme for
/// Alacritty may be an alacritty.toml, and two themes may call themselves the same. The later one is then listed
/// under a name of its own.
/// </summary>
internal static class OwnThemes
{
    /// <summary>Keeps the themes a file holds.</summary>
    /// <param name="fileName">What the file is called where it was picked. A theme that does not name itself is called after it.</param>
    /// <param name="listed">The themes there are. Those that are new are added to it, so that it can be used for the next file.</param>
    /// <returns>The themes of the file, each called what it is listed as from now on. None if the file is not a color scheme.</returns>
    public static async Task<IReadOnlyList<TerminalTheme>> AddAsync(string fileName, string text, List<TerminalTheme> listed)
    {
        // Made safe: the name comes from wherever the file was picked, and is used for a file in a folder of Elio's.
        string safe = LocalNames.Safe(Path.GetFileName(fileName));
        string stem = Path.GetFileNameWithoutExtension(safe);

        var themes = new List<TerminalTheme>();
        var added = new List<TerminalTheme>();
        foreach (TerminalTheme theme in TerminalThemeFile.Read(text, stem))
        {
            // One that has the name already is this very theme, picked before, or another one, which keeps its name.
            string name = theme.Name;
            TerminalTheme? there = Named(name);
            for (int number = 1; there is not null && !there.LooksLike(theme); number++)
            {
                name = $"{theme.Name} ({number})";
                there = Named(name);
            }

            if (there is null)
            {
                there = theme with { Name = name };
                listed.Add(there);
                added.Add(there);
            }

            themes.Add(there);
        }

        if (added.Count == 0) return themes;

        // The file is kept as it came, if that gives the themes the names found for them. If not, those that are new
        // are written in a form that says what each is called.
        string path = Unused(safe);
        if (!TerminalThemeFile.Read(text, Path.GetFileNameWithoutExtension(path)).All(read => Named(read.Name)?.LooksLike(read) == true))
        {
            path = Unused(stem + ".json");
            text = TerminalThemeFile.Write(added);
        }

        Directory.CreateDirectory(TerminalTheme.OwnFolder);
        await File.WriteAllTextAsync(path, text);
        return themes;

        TerminalTheme? Named(string name) => listed.Find(t => t.Name == name);
    }

    private static string Unused(string fileName) => PaneZmodemHost.Unused(Path.Combine(TerminalTheme.OwnFolder, fileName));
}
