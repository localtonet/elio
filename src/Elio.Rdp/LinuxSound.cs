using System.Runtime.InteropServices;

namespace Elio.Rdp;

/// <summary>The sound of Linux, as far as it has to be asked about before the library uses it.</summary>
internal static partial class LinuxSound
{
    /// <summary>
    /// Whether it can be set up at all, for which its settings have to be readable. Where they are not, the library takes
    /// all of Elio down with it as soon as a desktop offers to play something. That there is nothing to play through is no
    /// such case: the desktop is just silent then.
    /// </summary>
    public static bool Works() => ReadSettings() >= 0;

    [LibraryImport("libasound.so.2", EntryPoint = "snd_config_update")]
    private static partial int ReadSettings();
}
