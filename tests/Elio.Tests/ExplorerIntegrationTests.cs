using System.Runtime.InteropServices;
using Elio.Core;
using Elio.Desktop;
using Microsoft.Win32;

namespace Elio.Tests;

public sealed class ExplorerIntegrationTests
{
    private const string Program = @"C:\Program Files\Elio\elio.exe";
    private const string Folder = @"Software\Classes\Directory\shell\Elio.OpenHere";
    private const string Background = @"Software\Classes\Directory\Background\shell\Elio.OpenHere";
    private const string Drive = @"Software\Classes\Drive\shell\Elio.OpenHere";

    [WindowsFact]
    public void Explorer_OpensTheFolderInOneArgument_EvenForADriveRoot()
    {
        if (!OperatingSystem.IsWindows()) return;

        string path = @"Software\Elio.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey user = Registry.CurrentUser.CreateSubKey(path);
            var menu = new ExplorerIntegration(Program, user);
            Assert.False(menu.IsRegistered);
            using (RegistryKey? missing = user.OpenSubKey("Software")) Assert.Null(missing);

            menu.Register();
            menu.Register();
            Assert.True(menu.IsRegistered);

            foreach ((string key, string placeholder, string folder) in new[]
            {
                (Folder, "%1", @"D:\Work\测试 & notes (1)"),
                (Background, "%V", @"C:\Projects\it's 100% done"),
                (Drive, "%1", @"D:\"),
            })
            {
                using RegistryKey? verb = user.OpenSubKey(key);
                Assert.NotNull(verb);
                Assert.Equal(L.T("Open in Elio"), verb.GetValue(string.Empty));
                Assert.Equal($"\"{Program}\",0", verb.GetValue("Icon"));
                using RegistryKey? command = verb.OpenSubKey("command");
                Assert.NotNull(command);
                string line = Assert.IsType<string>(command.GetValue(string.Empty));
                string[] args = Arguments(line.Replace(placeholder, folder, StringComparison.Ordinal));
                Assert.Equal(Program, args[0]);
                LaunchRequest request = LaunchRequest.Parse(args[1..]);
                Assert.Equal(LaunchKind.LocalDirectory, request.Kind);
                Assert.Equal(folder, Path.TrimEndingDirectorySeparator(request.Name!));
            }

            menu.Unregister();
            menu.Unregister();
            Assert.False(menu.IsRegistered);
            foreach (string key in new[] { Folder, Background, Drive })
                using (RegistryKey? removed = user.OpenSubKey(key)) Assert.Null(removed);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    [WindowsFact]
    public void Explorer_LeavesAnotherProgramsCommandAlone()
    {
        if (!OperatingSystem.IsWindows()) return;

        string path = @"Software\Elio.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey user = Registry.CurrentUser.CreateSubKey(path);
            var menu = new ExplorerIntegration(Program, user);
            menu.Register();
            using (RegistryKey taken = user.CreateSubKey(Drive + @"\command")) taken.SetValue(string.Empty, "another program");
            menu.Unregister();
            Assert.False(menu.IsRegistered);
            Assert.Throws<IOException>(menu.Register);
            using RegistryKey? missing = user.OpenSubKey(Folder);
            Assert.Null(missing);
            using RegistryKey? other = user.OpenSubKey(Drive + @"\command");
            Assert.Equal("another program", other?.GetValue(string.Empty));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    // Ask Windows to split the command the way it will when Explorer runs it.
    private static string[] Arguments(string command)
    {
        nint values = CommandLineToArgvW(command, out int count);
        Assert.NotEqual(0, values);
        try
        {
            return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(values, i * nint.Size))!)];
        }
        finally
        {
            Marshal.FreeHGlobal(values);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string command, out int count);
}
