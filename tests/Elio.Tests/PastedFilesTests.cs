using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>What files pasted into a terminal are called on the server, and how the paths of files are written for a shell.</summary>
public sealed class PastedFilesTests
{
    [Theory]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("archive.tar.gz", "archive.tar.gz")]
    [InlineData("Ekran görüntüsü 2026-12-25 101010.png", "Ekran-goruntusu-2026-12-25-101010.png")]
    [InlineData("Işık ĞÜŞİÖÇ.jpg", "Isik-GUSIOC.jpg")]
    [InlineData("Straße æøå łódź.pdf", "Strasse-aeoa-lodz.pdf")]
    [InlineData("My File (1).txt", "My-File-1.txt")]
    [InlineData("a  -  b.txt", "a-b.txt")]
    [InlineData("日本語.png", "file.png")]
    [InlineData("日本語 v2.png", "v2.png")]
    [InlineData("😀 party.gif", "party.gif")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData("-rf", "rf")]
    [InlineData("$(touch pwned).sh", "touch-pwned.sh")]
    [InlineData("it's \"quoted\"; rm -rf ~.txt", "it-s-quoted-rm-rf.txt")]
    [InlineData("a\nb\u001b[31m.txt", "a-b-31m.txt")]
    [InlineData("half \ud83d of one.txt", "half-of-one.txt")]
    [InlineData("name.with a long ending", "name.with-a-long-ending")]
    [InlineData("trailing.", "trailing")]
    [InlineData("x.日本", "x")]
    public void ANameOnTheServer_IsPlainWhateverItWas(string name, string expected) =>
        Assert.Equal(expected, Assert.Single(PastedFiles.NamesFor([name])));

    [Fact]
    public void NoTwoFiles_GetTheSameName() =>
        Assert.Equal(["a.png", "a-2.png", "A-3.PNG", "file", "file-2", "b.tar.gz", "b.tar-2.gz"], PastedFiles.NamesFor(["a.png", "ä.png", "A.PNG", "日", "本", "b.tar.gz", "B.tar.gz"]).Select((n, i) => i == 6 ? n.ToLowerInvariant() : n));

    [Fact]
    public void ALongName_IsCutAndKeepsItsEnding()
    {
        string name = Assert.Single(PastedFiles.NamesFor([new string('x', 300) + ".jpeg"]));
        Assert.Equal(new string('x', 80) + ".jpeg", name);
    }

    [Theory]
    [InlineData("/C:/Users/me", true)]
    [InlineData("/home/me", false)]
    [InlineData("/", false)]
    [InlineData("/c", false)]
    [InlineData("C:/Users/me", false)]
    public void AServerOfWindows_IsKnownByItsPaths(string home, bool windows) => Assert.Equal(windows, PastedFiles.IsWindowsPath(home));

    [Fact]
    public void APathOnWindows_IsWrittenAsItsProgramsWriteIt() =>
        Assert.Equal(@"C:\Users\me\AppData\Local\Temp\elio-1\a.png", PastedFiles.WindowsPath("/C:/Users/me/AppData/Local/Temp/elio-1/a.png"));

    [Theory]
    [InlineData(@"C:\Users\me\a.png", "/mnt/c/Users/me/a.png")]
    [InlineData(@"D:\My files\it's.txt", @"'/mnt/d/My files/it'\''s.txt'")]
    [InlineData("C:/Users/me/a.png", "/mnt/c/Users/me/a.png")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\a.txt", "/home/me/a.txt")]
    [InlineData(@"\\wsl$\Ubuntu-24.04\home\me\my file.txt", "'/home/me/my file.txt'")]
    [InlineData(@"\\server\share\a.txt", null)]
    [InlineData(@"\\wsl.localhost\Ubuntu", null)]
    [InlineData("C:", null)]
    [InlineData("", null)]
    public void AShellInsideWsl_GetsThePathThatFileHasInThere(string path, string? expected) => Assert.Equal(expected, ShellQuote.Wsl(path));
}
