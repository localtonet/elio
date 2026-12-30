using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Elio.Connections;

// Where the files of a job go. Several can want one name: the results of a search lie in many folders and go into one, and
// "Makefile" and "makefile" of a Linux server are a single file on most computers with Windows or macOS. None of them may
// take the place of another, so the later one gets a name with a number. Nobody is asked about that, since nothing is lost
// and there can be hundreds of them. Folders of one name are filled as one.
public sealed partial class TransferQueue
{
    /// <summary>A file system a job writes to, as far as it takes to find a name there.</summary>
    /// <param name="HasFile">Whether a file that is written to a path would replace something.</param>
    /// <param name="Exists">Whether there is anything at a path.</param>
    /// <param name="Make">Makes an empty file.</param>
    internal sealed record Place(Func<string, string, string> Combine, Func<string, Task<bool>> HasFile, Func<string, Task<bool>> Exists, Func<string, Task> Make, Func<string, Task> Remove);

    internal static readonly Place Here = new(
        Path.Combine,
        static path => Task.FromResult(File.Exists(path)),
        static path => Task.FromResult(Path.Exists(path)),
        static path => Task.Run(() => new FileStream(path, FileMode.CreateNew).Dispose()),
        static path => Task.Run(() => File.Delete(path)));

    // What was made is removed whether or not the job goes on, so that does not end with the job.
    private static Place On(FileConnection server, CancellationToken cancellation) => OnServer(
        async path => await server.StatAsync(path, cancellation).ConfigureAwait(false) is not null,
        path => server.CreateFileAsync(path, cancellation),
        path => server.DeleteFileAsync(path, server.Lost));

    private static Place On(IShellFiles server, CancellationToken cancellation) => OnServer(
        async path => await server.StatAsync(path, cancellation).ConfigureAwait(false) is not null,
        path => server.CreateFileAsync(path, cancellation),
        path => server.DeleteAsync(path, folderWithContents: false, CancellationToken.None));

    private static Place OnServer(Func<string, Task<bool>> exists, Func<string, Task> make, Func<string, Task> remove) => new(RemotePath.Combine, exists, exists, make, remove);

    /// <summary>What a folder on a server holds, in the form <see cref="Naming.FileAsync"/> looks a name up in.</summary>
    internal static Dictionary<string, string> Listed(IEnumerable<RemoteEntry> entries)
    {
        var names = new Dictionary<string, string>();
        foreach (RemoteEntry entry in entries) names[GivenName.Folded(entry.Name)] = entry.Name;
        return names;
    }

    /// <summary>Finds the names for what one job puts into a file system, while the job is planned.</summary>
    internal sealed class Naming(TransferQueue queue, TransferJob job, Place place, CancellationToken cancellation)
    {
        /// <summary>Where a folder goes. One whose name the job has given to a folder before goes into that one.</summary>
        public async Task<string> FolderAsync(string parent, string name)
        {
            GivenName? given = await FindAsync(parent, name).ConfigureAwait(false);
            if (given is null) given = Give(parent, name, null);
            else if (given.Source is not null) given = given.Folder ??= Give(parent, await FreeAsync(parent, name, given, isFolder: true).ConfigureAwait(false), null);
            return PathOf(parent, given.Name);
        }

        /// <summary>Where a file goes, or null if there is one already that the user wants to keep.</summary>
        /// <param name="source">The path it is read from, which is what tells it from the job's other files.</param>
        /// <param name="existing">What is in the folder, from <see cref="Listed"/>, or null to look for the one file.</param>
        public async Task<string?> FileAsync(string folder, string name, string source, Dictionary<string, string>? existing = null)
        {
            // Planned once more, the job gives each file the name it had, or what has arrived by now would be copied again.
            GivenName? given = null;
            if (job.Renamed.TryGetValue((folder, source), out string? before))
            {
                name = before;
            }
            else if ((given = await FindAsync(folder, name).ConfigureAwait(false)) is not null && given.Source != source)
            {
                string free = await FreeAsync(folder, name, given, isFolder: false).ConfigureAwait(false);
                job.Renamed[(folder, source)] = free;
                Give(folder, free, source);
                return PathOf(folder, free);
            }

            string target = place.Combine(folder, name);

            // A name that is there in other capitals, or the like, can be this very file or another one. Only the server knows.
            bool exists = existing is null
                ? await place.HasFile(target).ConfigureAwait(false)
                : existing.TryGetValue(GivenName.Folded(name), out string? listed) && (listed == name || await place.Exists(target).ConfigureAwait(false));
            if (exists && !await queue.ShouldCopyAsync(job, target, cancellation).ConfigureAwait(false)) return null;
            if (exists) job.AddReplaced(target);

            if (before is null && given is null) Give(folder, name, source);
            return PathOf(folder, name);
        }

        private string PathOf(string folder, string name)
        {
            string path = place.Combine(folder, name);
            if (folder == job.Target) job.AddDestination(path);
            return path;
        }

        private GivenName Give(string folder, string name, string? source)
        {
            var given = new GivenName(name, source);
            (string, string) key = (folder, GivenName.Folded(name));
            if (job.Names.TryGetValue(key, out GivenName? other)) (given.Next, other.Next) = (other.Next, given);
            else job.Names[key] = given;
            return given;
        }

        /// <summary>What the job has given this name to, in this or another way of writing it that is the same file there.</summary>
        private async Task<GivenName?> FindAsync(string folder, string name)
        {
            GivenName? first = job.Names.GetValueOrDefault((folder, GivenName.Folded(name)));
            for (GivenName? given = first; given is not null; given = given.Next)
            {
                if (given.Name == name || given.Same.Contains(name)) return given;
            }

            for (GivenName? given = first; given is not null; given = given.Next)
            {
                if (!await AreOneAsync(folder, given.Name, name).ConfigureAwait(false)) continue;

                given.Same = [.. given.Same, name];
                return given;
            }

            return null;
        }

        // Windows and macOS mostly overlook capitals and Linux does not, but it is each disk, stick or shared folder that
        // decides, and a server does not say. So it is tried with an empty file.
        private async Task<bool> AreOneAsync(string folder, string first, string second)
        {
            string mark = $"{SftpCopy.PartSuffix}.{RandomNumberGenerator.GetHexString(16, lowercase: true)}.";
            string made = place.Combine(folder, mark + first);
            try
            {
                await place.Make(made).ConfigureAwait(false);
                try
                {
                    return await place.Exists(place.Combine(folder, mark + second)).ConfigureAwait(false);
                }
                finally
                {
                    await place.Remove(made).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or ShellFilesException) && !IsLinkProblem(ex))
            {
                // Taken for one, which at worst gives a file a number that it did not need.
                return true;
            }
        }

        /// <summary>The first name with a number, as in "report (1).txt", that neither the job nor anything else has there.</summary>
        private async Task<string> FreeAsync(string folder, string name, GivenName taken, bool isFolder)
        {
            // What only starts with a dot has no extension.
            int dot = isFolder ? 0 : name.LastIndexOf('.');
            if (dot <= 0) dot = name.Length;

            while (true)
            {
                string free = $"{name[..dot]} ({++taken.Numbers}){name[dot..]}";
                if (!job.Names.ContainsKey((folder, GivenName.Folded(free))) && !await place.Exists(place.Combine(folder, free)).ConfigureAwait(false)) return free;
            }
        }
    }
}

/// <summary>A name in one of the folders a job fills, and what the job has given it to.</summary>
/// <param name="source">The path the file is read from, or null for a folder.</param>
internal sealed class GivenName(string name, string? source)
{
    public string Name { get; } = name;

    public string? Source { get; } = source;

    /// <summary>Other ways of writing it that were found to be the same file there.</summary>
    public IReadOnlyList<string> Same { get; set; } = [];

    /// <summary>A name much like this one that was found to be another file there.</summary>
    public GivenName? Next { get; set; }

    /// <summary>What the folders that wanted this name got, when it is a file that has it.</summary>
    public GivenName? Folder { get; set; }

    /// <summary>How many names with a number were made from this one.</summary>
    public int Numbers { get; set; }

    /// <summary>
    /// A name without everything that one or another file system overlooks: capitals, how an accent is written, characters
    /// that cannot be seen, and dots and spaces at the end. Two names that are the same like this could be one file, and
    /// it takes a look at the file system to tell. Any others are not.
    /// </summary>
    public static string Folded(string name)
    {
        try
        {
            // A browser has only the two forms that take accents apart and put them together.
            name = name.Normalize(OperatingSystem.IsBrowser() ? NormalizationForm.FormD : NormalizationForm.FormKD);
        }
        catch (ArgumentException)
        {
            // Half of a character that takes two, which Windows allows in a name.
        }

        string seen = string.Concat(name.Where(c => char.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)));
        return seen.ToUpperInvariant().Replace("\u00DF", "SS", StringComparison.Ordinal).Replace("\u1E9E", "SS", StringComparison.Ordinal).TrimEnd('.', ' ');
    }
}
