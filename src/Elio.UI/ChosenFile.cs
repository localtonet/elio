using Avalonia.Platform.Storage;

namespace Elio.UI;

/// <summary>A file the user chose the place for, in the system's own window for saving.</summary>
internal static class ChosenFile
{
    /// <summary>
    /// Puts the content there. What was there before stays until the new file is complete, so that a disk that turns out to
    /// be full does not cost the backup or the list that was about to be replaced.
    /// </summary>
    public static async Task WriteAsync(IStorageFile file, byte[] content)
    {
        if (file.TryGetLocalPath() is string path)
        {
            await Task.Run(() => Write(path, content));
            return;
        }

        // A phone gives out the file alone, with no folder to write a second one into.
        await using Stream stream = await file.OpenWriteAsync();
        await stream.WriteAsync(content);
    }

    internal static void Write(string path, byte[] content)
    {
        // A link stays one, and the file it leads to is the one that is replaced.
        if (File.Exists(path)) path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

        string beside = $"{path}.{Guid.NewGuid():N}.part";
        FileStream stream;
        try
        {
            stream = new FileStream(beside, FileMode.CreateNew, FileAccess.Write);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // There are folders that take no new file while the one in question can be written.
            File.WriteAllBytes(path, content);
            return;
        }

        try
        {
            using (stream)
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            // Whoever could not read the old file cannot read the new one either.
            if (!OperatingSystem.IsWindows() && File.Exists(path)) File.SetUnixFileMode(beside, File.GetUnixFileMode(path));
            File.Move(beside, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Delete(beside);
            throw;
        }
    }
}
