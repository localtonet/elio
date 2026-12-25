using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// What was pasted into a terminal and is not yet a file that a program could open: a picture, or something a phone only
/// lets this app read. It is kept in a folder of Elio's own, and what is a week old goes when the next one comes.
/// </summary>
internal static class PastedLocally
{
    private static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    private static readonly object Naming = new();

    internal static string Folder => Path.Combine(ElioPaths.DataDirectory, "pasted");

    /// <summary>Saves a picture as a PNG.</summary>
    /// <returns>The whole path of the file.</returns>
    public static Task<string> SaveAsync(Bitmap picture)
    {
        string name = $"picture-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.png";

        // A picture of a large screen takes a while to be packed, and the window must not stand still meanwhile.
        return Task.Run(() => Write(name, file =>
        {
            picture.Save(file, PngBitmapEncoderOptions.Default);
            return Task.CompletedTask;
        }));
    }

    /// <summary>Copies something that has no path of its own here.</summary>
    /// <inheritdoc cref="SaveAsync(Bitmap)" path="/returns"/>
    public static async Task<string> SaveAsync(IStorageFile item)
    {
        await using Stream source = await item.OpenReadAsync();
        return await Write(LocalNames.Safe(item.Name), file => source.CopyToAsync(file));
    }

    private static async Task<string> Write(string name, Func<Stream, Task> write)
    {
        string path;
        FileStream file;

        // Two pastes in the same second must not end up in one file.
        lock (Naming)
        {
            PrivateFiles.CreateDirectory(Folder);
            RemoveOld();
            path = PaneZmodemHost.Unused(Path.Combine(Folder, name));
            file = PrivateFiles.Open(path, FileMode.CreateNew);
        }

        try
        {
            await using (file) await write(file);
        }
        catch
        {
            Remove(path);
            throw;
        }

        return path;
    }

    private static void RemoveOld()
    {
        DateTime oldest = DateTime.UtcNow - Kept;
        foreach (FileInfo file in new DirectoryInfo(Folder).EnumerateFiles().Where(f => f.LastWriteTimeUtc < oldest).ToList()) Remove(file.FullName);
    }

    /// <summary>Takes a file away again. One that is still open somewhere stays, and goes another time.</summary>
    public static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A program in a terminal may be reading it.
        }
    }
}
