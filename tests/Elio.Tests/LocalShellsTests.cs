using Elio.Connections;
using Microsoft.Win32;

namespace Elio.Tests;

public sealed class LocalShellsTests
{
    [Fact]
    public void Msys2_UsesTheRegisteredFolderOnlyWhenBashIsThere()
    {
        if (!OperatingSystem.IsWindows()) return;

        string path = @"Software\Elio.Tests." + Guid.NewGuid().ToString("N");
        DirectoryInfo folder = Directory.CreateTempSubdirectory("Elio MSYS2 ");
        try
        {
            // Give the test its own uninstall list. Another product can ship Bash in the same layout.
            using RegistryKey uninstall = Registry.CurrentUser.CreateSubKey(path);
            using RegistryKey other = uninstall.CreateSubKey("Other");
            other.SetValue("DisplayName", "MSYS2 tools");
            other.SetValue("InstallLocation", folder.FullName);
            string bin = folder.CreateSubdirectory(@"usr\bin").FullName;
            string bash = Path.Combine(bin, "bash.exe");
            File.WriteAllBytes(bash, []);

            using RegistryKey msys = uninstall.CreateSubKey(Guid.NewGuid().ToString("B"));
            msys.SetValue("DisplayName", "MSYS2");
            Assert.Null(LocalShells.FindMsys2Bash(uninstall));

            msys.SetValue("InstallLocation", Path.Combine(folder.FullName, "removed"));
            Assert.Null(LocalShells.FindMsys2Bash(uninstall));

            using RegistryKey current = uninstall.CreateSubKey(Guid.NewGuid().ToString("B"));
            current.SetValue("DisplayName", "MSYS2");
            current.SetValue("InstallLocation", folder.FullName);
            Assert.Equal(bash, LocalShells.FindMsys2Bash(uninstall));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            folder.Delete(recursive: true);
        }
    }
}
