using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Elio.Core;
using Elio.UI;
using Microsoft.Win32;

namespace Elio.Desktop;

/// <summary>Adds a command to File Explorer for the current user, only when they ask for it in Settings.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ExplorerIntegration(string program, RegistryKey user) : ISystemRegistration
{
    public ExplorerIntegration(string program) : this(program, Registry.CurrentUser) { }

    // Explorer supplies the selected item as %1 and the folder behind a click on empty space as %V.
    private static readonly (string Key, string Folder)[] Menus =
    [
        (@"Software\Classes\Directory\shell\Elio.OpenHere", "%1"),
        (@"Software\Classes\Directory\Background\shell\Elio.OpenHere", "%V"),
        (@"Software\Classes\Drive\shell\Elio.OpenHere", "%1"),
    ];

    // For a drive root, the last backslash would escape the closing quote. The dot names the same folder.
    private string Command(string folder) => $"\"{program}\" --cwd \"{folder}\\.\"";

    private bool IsOurs(RegistryKey key, string folder)
    {
        using RegistryKey? command = key.OpenSubKey("command");
        return string.Equals(command?.GetValue(string.Empty) as string, Command(folder), StringComparison.OrdinalIgnoreCase);
    }

    public bool IsRegistered
    {
        get
        {
            try
            {
                // Even if one entry has been lost the user can still remove the others.
                foreach ((string path, string folder) in Menus)
                {
                    using RegistryKey? key = user.OpenSubKey(path);
                    if (key is not null && IsOurs(key, folder)) return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Settings can still open. If the user asks for a change the dialog will show any error.
            }

            return false;
        }
    }

    public void Register()
    {
        // Check all three before writing any. A portable copy can have its own entry already.
        foreach ((string path, string folder) in Menus)
        {
            using RegistryKey? key = user.OpenSubKey(path);
            if (key is not null && !IsOurs(key, folder)) throw new IOException(L.T("Another program already uses this menu item in File Explorer."));
        }

        foreach ((string path, string folder) in Menus)
        {
            using RegistryKey key = user.CreateSubKey(path);
            key.SetValue(string.Empty, L.T("Open in Elio"));
            key.SetValue("Icon", $"\"{program}\",0");
            key.SetValue("MultiSelectModel", "Single");
            using RegistryKey command = key.CreateSubKey("command");
            command.SetValue(string.Empty, Command(folder));
        }

        NotifyExplorer();
    }

    public void Unregister()
    {
        foreach ((string path, string folder) in Menus)
        {
            using RegistryKey? key = user.OpenSubKey(path);
            if (key is not null && IsOurs(key, folder)) user.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }

        NotifyExplorer();
    }

    private void NotifyExplorer()
    {
        const int AssociationsChanged = 0x08000000;
        if (user == Registry.CurrentUser) SHChangeNotify(AssociationsChanged, 0, 0, 0);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
