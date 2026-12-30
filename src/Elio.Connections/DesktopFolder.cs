using System.Text;

namespace Elio.Connections;

/// <summary>Where files dropped on a desktop belong: the folder whose files that desktop shows.</summary>
public static class DesktopFolder
{
    private const string Named = "XDG_DESKTOP_DIR=\"";

    /// <returns>The home folder where no folder of the desktop is found, as on a computer without one.</returns>
    public static async Task<string> FindAsync(FileConnection files, CancellationToken cancellation)
    {
        string home = files.HomeDirectory.TrimEnd('/');

        // Linux names the folder in the user's own language, and writes down where it is.
        const int most = 64 * 1024;
        string directories = home + "/.config/user-dirs.dirs";
        if (await files.StatAsync(directories, cancellation).ConfigureAwait(false) is (long size, _, false) && size <= most)
        {
            string text = Encoding.UTF8.GetString(await files.ReadAsync(directories, most, cancellation).ConfigureAwait(false));
            foreach (string line in text.Split('\n'))
            {
                if (!line.StartsWith(Named, StringComparison.Ordinal)) continue;

                string value = line[Named.Length..].TrimEnd().TrimEnd('"').TrimEnd('/');
                string? named = value.StartsWith("$HOME/", StringComparison.Ordinal) ? home + value["$HOME".Length..]
                    : value.StartsWith('/') ? value
                    : null;

                // "$HOME/" is how it is said that there is none.
                if (named is not null && named != home && await IsFolderAsync(named).ConfigureAwait(false)) return named;
            }
        }

        // OneDrive moves the desktop of Windows into its own folder.
        foreach (string candidate in new[] { home + "/OneDrive/Desktop", home + "/Desktop" })
            if (await IsFolderAsync(candidate).ConfigureAwait(false)) return candidate;

        return home.Length == 0 ? "/" : home;

        async Task<bool> IsFolderAsync(string path) => await files.StatAsync(path, cancellation).ConfigureAwait(false) is (_, _, true);
    }
}
