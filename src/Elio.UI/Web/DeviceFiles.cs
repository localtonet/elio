using System.IO.Compression;
using Avalonia.Platform.Storage;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// Files of the device a browser runs on. A browser gives a page no folder of its own to work in, so what is picked
/// or dropped is copied into the browser's memory and sent from there, and what is downloaded arrives there and is
/// then handed to the browser to save.
/// </summary>
internal static class DeviceFiles
{
    // A browser holds a file whole while it passes through, and has only so much memory for it.
    private const long Largest = 512L * 1024 * 1024;

    public static string Outgoing => Path.Combine(ElioPaths.DataDirectory, "device-out");

    public static string Incoming => Path.Combine(ElioPaths.DataDirectory, "device-in");

    private static bool IsPart(string file) => file.EndsWith(".eliopart", StringComparison.OrdinalIgnoreCase);

    /// <summary>The paths of dropped or picked files, as something that can be read by its path.</summary>
    /// <exception cref="IOException">One is too large, or could not be read.</exception>
    public static async Task<List<string>> PathsOfAsync(IEnumerable<IStorageItem> items)
    {
        var paths = new List<string>();
        foreach (IStorageItem item in items)
        {
            if (item.TryGetLocalPath() is string path)
            {
                paths.Add(path);
                continue;
            }

            if (item is not IStorageFile file) continue;

            // Each into a folder of its own, so that two of the same name keep it.
            string folder = Path.Combine(Outgoing, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string copy = Path.Combine(folder, Path.GetFileName(file.Name));
            await using (Stream source = await file.OpenReadAsync())
            await using (var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    if ((total += read) > Largest) throw new IOException(L.T("{0} is too large to be sent from a browser.", file.Name));
                    await target.WriteAsync(buffer.AsMemory(0, read));
                }
            }

            paths.Add(copy);
        }

        return paths;
    }

    /// <summary>Hands everything that has been downloaded to the browser, and lets go of it. A folder goes as a zip.</summary>
    public static void HandOver()
    {
        if (AppServices.SaveToDevice is not { } save || !Directory.Exists(Incoming)) return;

        // What did not come whole stays, so that downloading it again goes on from there.
        foreach (string file in Directory.GetFiles(Incoming).Where(f => !IsPart(f)))
        {
            save(Path.GetFileName(file), File.ReadAllBytes(file));
            File.Delete(file);
        }

        foreach (string folder in Directory.GetDirectories(Incoming))
        {
            if (Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(IsPart)) continue;

            var zip = new MemoryStream();
            ZipFile.CreateFromDirectory(folder, zip, CompressionLevel.Fastest, includeBaseDirectory: true);
            save(Path.GetFileName(folder) + ".zip", zip.ToArray());
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Lets go of the copies among what has been sent. What another transfer still reads stays.</summary>
    public static void Sent(IEnumerable<string> sources)
    {
        foreach (string source in sources)
            if (Path.GetDirectoryName(source) is { } folder && Path.GetDirectoryName(folder) == Outgoing && Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
    }
}
