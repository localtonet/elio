using System.Runtime.InteropServices;
using Elio.Connections;
using Elio.Core;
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
            Assert.Null(LocalShells.FindMsys2Root(uninstall));

            msys.SetValue("InstallLocation", Path.Combine(folder.FullName, "removed"));
            Assert.Null(LocalShells.FindMsys2Root(uninstall));

            using RegistryKey current = uninstall.CreateSubKey(Guid.NewGuid().ToString("B"));
            current.SetValue("DisplayName", "MSYS2");
            current.SetValue("InstallLocation", folder.FullName);
            Assert.Equal(folder.FullName, LocalShells.FindMsys2Root(uninstall));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Msys2_OneBashOpensDifferentEnvironmentsWithStableIds()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("Elio MSYS2 ");
        try
        {
            string bash = Path.Combine(root.CreateSubdirectory(Path.Combine("usr", "bin")).FullName, "bash.exe");
            File.WriteAllBytes(bash, []);
            string command = $"\"{bash}\" --login -i";
            string definitions = root.CreateSubdirectory(Path.Combine("etc", "msystem.d")).FullName;
            foreach (string name in new[] { "MSYS", "UCRT64", "CLANG64", "CLANGARM64", "UNKNOWN" })
                File.WriteAllBytes(Path.Combine(definitions, name), []);
            File.WriteAllBytes(Path.Combine(root.FullName, "mingw64.exe"), []);

            HostEntry[] shells = [.. LocalShells.Msys2Shells(root.FullName, Architecture.X64)];
            Assert.Equal(["MSYS2 · UCRT64", "MSYS2 · MSYS", "MSYS2 · CLANG64"], shells.Select(shell => shell.Name));
            Assert.Equal(["UCRT64", "MSYS", "CLANG64"], shells.Select(shell => shell.Environment["MSYSTEM"]));
            Assert.All(shells, shell => Assert.Equal(command, shell.Address));
            Assert.Distinct(shells.Select(shell => shell.Id));
            Assert.Equal(StableId.From("elio-local-shell:" + command.ToLowerInvariant()), shells[1].Id);

            HostEntry[] arm = [.. LocalShells.Msys2Shells(root.FullName, Architecture.Arm64)];
            Assert.Contains(arm, shell => shell.Environment["MSYSTEM"] == "CLANGARM64");
            Assert.Equal(shells.Select(shell => shell.Id), arm.Take(3).Select(shell => shell.Id));

            foreach (HostEntry shell in shells)
            {
                shell.Environment["OTHER"] = "private";
                string[] fields = LocalShells.ForBrowser(shell);
                Assert.Equal([shell.Name, command, shell.Environment["MSYSTEM"]], fields);
                HostEntry copy = Assert.IsType<HostEntry>(LocalShells.FromServer(fields));
                Assert.Equal(shell.Id, copy.Id);
                Assert.Equal(shell.Environment["MSYSTEM"], copy.Environment["MSYSTEM"]);
            }
            Assert.Equal(shells[1].Id, LocalShells.FromServer(["MSYS2", command])?.Id);
            Assert.Null(LocalShells.FromServer(["MSYS2", command, "UNKNOWN"]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Msys2_OlderInstallationsUseTheLaunchersAndAlwaysOfferMsys()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string bash = Path.Combine(root.CreateSubdirectory(Path.Combine("usr", "bin")).FullName, "bash.exe");
            File.WriteAllBytes(bash, []);
            HostEntry basic = Assert.Single(LocalShells.Msys2Shells(root.FullName, Architecture.X64));
            Assert.Equal("MSYS", basic.Environment["MSYSTEM"]);

            foreach (string name in new[] { "mingw64", "mingw32", "clang32" })
                File.WriteAllBytes(Path.Combine(root.FullName, name + ".exe"), []);
            Assert.Equal(["MSYS", "MINGW64", "MINGW32", "CLANG32"],
                LocalShells.Msys2Shells(root.FullName, Architecture.X64).Select(shell => shell.Environment["MSYSTEM"]));
            Assert.Equal(["MSYS", "MINGW32", "CLANG32"],
                LocalShells.Msys2Shells(root.FullName, Architecture.X86).Select(shell => shell.Environment["MSYSTEM"]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
