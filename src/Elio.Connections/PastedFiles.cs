using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Elio.Terminal;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>How far the files pasted into a terminal are on their way.</summary>
/// <param name="Name">The one being sent.</param>
/// <param name="Done">How many bytes have gone, of all of them together.</param>
/// <param name="Total">How many there are.</param>
public readonly record struct PasteProgress(string Name, long Done, long Total);

/// <summary>Pasted files once they are on the server.</summary>
/// <param name="Typed">Their paths there, written the way the server's shell reads them, with a space between them.</param>
/// <param name="Folder">The folder they are in.</param>
public sealed record PastedOnServer(string Typed, string Folder);

/// <summary>
/// Files pasted into a terminal on a server. The programs there can only open what is there, so the files are sent first
/// and what is typed are their paths on the server.
/// </summary>
/// <remarks>
/// Each paste gets a new folder of its own that only the user who is logged in can look into, with the server's other
/// temporary files where that is possible. Nothing on the server is written over, and unless everything arrives the folder
/// is taken away again.
/// </remarks>
public static class PastedFiles
{
    private const string FolderPrefix = "elio-";
    private const int LongestName = 80;
    private const int LongestExtension = 12;
    private const int OwnerOnlyFolder = 0b111_000_000;
    private const int OwnerOnlyFile = 0b110_000_000;

    // How long taking an unfinished folder away may keep the user waiting. On a connection that hangs it would take for ever.
    private static readonly TimeSpan RemovalPatience = TimeSpan.FromSeconds(10);

    // Letters that are not an ASCII letter with a mark on it, and so would be lost with the marks.
    private static readonly Dictionary<char, string> Written = new()
    {
        ['ı'] = "i", ['ø'] = "o", ['Ø'] = "O", ['ł'] = "l", ['Ł'] = "L", ['đ'] = "d", ['Đ'] = "D", ['ß'] = "ss", ['æ'] = "ae", ['Æ'] = "AE", ['œ'] = "oe", ['Œ'] = "OE", ['þ'] = "th", ['Þ'] = "Th",
    };

    /// <summary>
    /// What the files are called on the server: their own names in letters, digits, dots, dashes and underscores. Such a
    /// path means the same to every shell and to every program that looks for one in what is pasted into it, without quotes.
    /// </summary>
    public static IReadOnlyList<string> NamesFor(IEnumerable<string> names)
    {
        // A server can take two names that differ in the size of their letters for one.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string name in names)
        {
            string plain = Plain(name);
            string extension = Path.GetExtension(plain);
            string stem = plain[..^extension.Length];

            string free = plain;
            for (int i = 2; !taken.Add(free); i++) free = $"{stem}-{i.ToString(CultureInfo.InvariantCulture)}{extension}";
            result.Add(free);
        }

        return result;
    }

    private static string Plain(string name)
    {
        var text = new StringBuilder(name.Length);

        // A dot at the start would hide the file. Half of a character that takes two is allowed in a name on Windows, and
        // cannot be taken apart into a letter and its marks; neither half nor whole is there one that would stay.
        string shown = string.Concat(name.TrimStart('.').Select(c => char.IsSurrogate(c) ? ' ' : c));
        foreach (char c in shown.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_') text.Append(c);
            else if (Written.TryGetValue(c, out string? letters)) text.Append(letters);
            else if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) continue;

            // Whatever else there is between two words becomes one dash.
            else if (text.Length > 0 && text[^1] != '-') text.Append('-');
        }

        string plain = text.ToString();
        string extension = Path.GetExtension(plain);
        string stem = plain[..^extension.Length];
        extension = extension.TrimEnd('-');
        if (extension.Length is < 2 or > LongestExtension) (stem, extension) = (plain, string.Empty);

        stem = stem.Trim('-', '.');
        if (stem.Length > LongestName) stem = stem[..LongestName].TrimEnd('-', '.');
        return (stem.Length > 0 ? stem : "file") + extension;
    }

    private static string NewFolderName() => FolderPrefix + RandomNumberGenerator.GetHexString(8, lowercase: true);

    /// <summary>
    /// Whether files can go over a terminal's own connection. For that its server has to run commands beside the shell,
    /// and the login shell has to read them the way <c>sh</c> does. Windows does not, and neither does fish.
    /// </summary>
    /// <exception cref="IOException">The connection is gone.</exception>
    public static async Task<bool> TakesCommandsAsync(ShellConnection server, CancellationToken cancellation)
    {
        try
        {
            await server.OpenAsync(cancellation).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SshException && server.IsConnected)
        {
            return false;
        }
    }

    /// <summary>Sends files over a terminal's own connection.</summary>
    /// <param name="progress">Told as the bytes go, on a thread of its own.</param>
    public static async Task<PastedOnServer> SendAsync(ShellConnection server, IReadOnlyList<string> localPaths, Action<PasteProgress> progress, CancellationToken cancellation)
    {
        string folder = await server.CreatePrivateFolderAsync(NewFolderName(), cancellation).ConfigureAwait(false);
        try
        {
            var paths = new List<string>();
            await EachAsync(localPaths, progress, async (source, length, name, add) =>
            {
                string path = RemotePath.Combine(folder, name);
                await server.UploadAsync(source, length, path, add, [TransferThrottle.Uploads], cancellation, OwnerOnlyFile).ConfigureAwait(false);
                paths.Add(ShellQuote.Posix(path));
            }).ConfigureAwait(false);
            return new PastedOnServer(string.Join(' ', paths), folder);
        }
        catch
        {
            await RemoveAsync(token => server.DeleteAsync(folder, folderWithContents: true, token)).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Sends files over SFTP, for a server where <see cref="TakesCommandsAsync"/> says no and for a terminal that has no SSH
    /// connection of its own.
    /// </summary>
    /// <inheritdoc cref="SendAsync(ShellConnection, IReadOnlyList{string}, Action{PasteProgress}, CancellationToken)"/>
    public static async Task<PastedOnServer> SendAsync(SftpConnection server, IReadOnlyList<string> localPaths, Action<PasteProgress> progress, CancellationToken cancellation)
    {
        SftpClient client = server.Client;
        bool windows = IsWindowsPath(server.HomeDirectory);
        string folder = await MakeFolderAsync(server, windows, cancellation).ConfigureAwait(false);
        var sent = new List<string>();
        try
        {
            var paths = new List<string>();
            await EachAsync(localPaths, progress, async (source, length, name, add) =>
            {
                string path = RemotePath.Combine(folder, name);
                string typed = windows ? WindowsPath(path) : path;
                paths.Add((windows ? ShellQuote.Windows(typed) : ShellQuote.Posix(typed)) ?? throw new IOException(L.T("This path cannot be typed safely: {0}", typed)));

                sent.Add(path);
                await SftpCopy.WriteNewAsync(client, source.SafeFileHandle, length, path, add, [TransferThrottle.Uploads], cancellation).ConfigureAwait(false);
            }).ConfigureAwait(false);
            return new PastedOnServer(string.Join(' ', paths), windows ? WindowsPath(folder) : folder);
        }
        catch
        {
            await RemoveAsync(async token =>
            {
                foreach (string path in sent)
                {
                    try
                    {
                        await client.DeleteFileAsync(path, token).ConfigureAwait(false);
                    }
                    catch (SftpPathNotFoundException)
                    {
                        // It ended before the server had made the file.
                    }
                }

                await client.DeleteDirectoryAsync(folder, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            throw;
        }
    }

    // Opens the files one after the other and counts what has gone of all of them.
    private static async Task EachAsync(IReadOnlyList<string> localPaths, Action<PasteProgress> progress, Func<FileStream, long, string, Action<long>, Task> send)
    {
        IReadOnlyList<string> names = NamesFor(localPaths.Select(p => Path.GetFileName(p)));
        long total = localPaths.Sum(p => new FileInfo(p).Length);
        long done = 0;
        for (int i = 0; i < localPaths.Count; i++)
        {
            // The name shown is the one the user knows.
            string shown = Path.GetFileName(localPaths[i]);
            await using var source = new FileStream(localPaths[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            progress(new PasteProgress(shown, done, total));
            await send(source, source.Length, names[i], sent => progress(new PasteProgress(shown, Interlocked.Add(ref done, sent), total))).ConfigureAwait(false);
        }
    }

    // The folder is a new one with a name nobody could know before, so all that is in it is what was sent. Its being left
    // behind is not worth more words than why the files did not arrive.
    private static async Task RemoveAsync(Func<CancellationToken, Task> remove)
    {
        using var patience = new CancellationTokenSource(RemovalPatience);
        try
        {
            await remove(patience.Token).WaitAsync(patience.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SshException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            // The connection is gone, and with it the way to clean up.
        }
    }

    private static async Task<string> MakeFolderAsync(SftpConnection server, bool windows, CancellationToken cancellation)
    {
        string home = server.HomeDirectory;
        string name = NewFolderName();
        string folder = RemotePath.Combine(windows ? RemotePath.Combine(home, "AppData/Local/Temp") : "/tmp", name);
        try
        {
            await server.CreateDirectoryAsync(folder, cancellation).ConfigureAwait(false);
        }
        catch (SshException) when (server.IsConnected)
        {
            // There is no such folder for temporary files, or this user may not write to it.
            folder = RemotePath.Combine(home, name);
            await server.CreateDirectoryAsync(folder, cancellation).ConfigureAwait(false);
        }

        // What is below a user's own folder on Windows is closed to others as it is.
        if (windows) return folder;

        try
        {
            // Nothing is in it before this is done.
            await server.ChangeModeAsync(new RemoteEntry(name, folder, 0, DateTime.UnixEpoch, true, false, string.Empty), OwnerOnlyFolder, cancellation).ConfigureAwait(false);
            return folder;
        }
        catch
        {
            await RemoveAsync(token => server.Client.DeleteDirectoryAsync(folder, token)).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Whether a path is one of Windows as its SSH server writes it, such as <c>/C:/Users/me</c>.</summary>
    internal static bool IsWindowsPath(string path) => path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':';

    /// <summary>The same path as the programs there write it.</summary>
    internal static string WindowsPath(string path) => path[1..].Replace('/', '\\');
}
