using System.Text;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Writing a file the user chose a place for, over one that is there already in particular.</summary>
public sealed class ChosenFileTests : TempDataDirectoryTest
{
    private string Old(string name = "backup.elio-backup")
    {
        string path = Path.Combine(LocalFiles, name);
        File.WriteAllText(path, "an older and much longer backup");
        return path;
    }

    private static void Write(string path, string text) => ChosenFile.Write(path, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void AFile_IsWritten_AndLeavesNothingBesideIt()
    {
        string path = Path.Combine(LocalFiles, "new.elio-backup");

        Write(path, "new");
        Write(path, "newer");

        Assert.Equal("newer", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(LocalFiles));
    }

    [Fact]
    public void WhatCannotBeReplaced_StaysAsItWas()
    {
        // Windows does not let go of a file that is open. Elsewhere a folder of the same name is as good.
        if (OperatingSystem.IsWindows())
        {
            string path = Old();
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.ThrowsAny<Exception>(() => Write(path, "new"));
            }

            Assert.Equal("an older and much longer backup", File.ReadAllText(path));
            Assert.Equal([path], Directory.GetFiles(LocalFiles));
        }
        else
        {
            string folder = Path.Combine(LocalFiles, "folder");
            Directory.CreateDirectory(folder);

            Assert.ThrowsAny<Exception>(() => Write(folder, "new"));
            Assert.Empty(Directory.GetFiles(LocalFiles));
        }
    }

    [Fact]
    public void OnUnix_ALinkStaysOne_AndTheFileKeepsWhoMayReadIt()
    {
        if (OperatingSystem.IsWindows()) return;

        string path = Old("config");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string link = Path.Combine(LocalFiles, "link");
        File.CreateSymbolicLink(link, "config");

        Write(link, "new");

        Assert.Equal("config", new FileInfo(link).LinkTarget);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(2, Directory.GetFiles(LocalFiles).Length);
    }

    [Fact]
    public void OnUnix_AFolderThatTakesNoNewFile_IsNoReasonNotToWrite()
    {
        // Nothing is closed to root.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;

        string path = Old();
        File.SetUnixFileMode(LocalFiles, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Write(path, "new");
        }
        finally
        {
            File.SetUnixFileMode(LocalFiles, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal("new", File.ReadAllText(path));
    }
}
