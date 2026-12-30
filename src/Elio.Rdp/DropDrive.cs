namespace Elio.Rdp;

/// <summary>
/// The folder that a desktop sees as a drive of its own, for files dropped on it. Each session has one, which starts
/// empty and goes with it.
/// </summary>
internal static class DropDrive
{
    private static string All => Path.Combine(Path.GetTempPath(), "elio-drop");

    /// <returns>Null where none can be made. The desktop is worth having without it.</returns>
    public static string? Make()
    {
        try
        {
            // One that a session could not take along, such as after a crash, goes on a later day.
            if (Directory.Exists(All))
                foreach (string old in Directory.GetDirectories(All).Where(folder => Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddDays(-2)))
                    Remove(old);

            return Directory.CreateDirectory(Path.Combine(All, Guid.NewGuid().ToString("N"))).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Remove(string? folder)
    {
        if (folder is null) return;
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Something there is still open. It goes on a later day.
        }
    }
}
