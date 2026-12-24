using System.Text;
using Elio.Core;

namespace Elio.Tests;

/// <summary>What happens to any file of servers that was written elsewhere, before a reader for its format sees it and after.</summary>
public sealed class ImportedFilesTests
{
    [Fact]
    public void TextOf_ReadsUtf8WithoutAMark()
    {
        Assert.Equal("Büro → Ankara", HostImport.TextOf(Encoding.UTF8.GetBytes("Büro → Ankara")));
    }

    [Fact]
    public void TextOf_LeavesTheUtf8MarkOut()
    {
        Assert.Equal("Büro", HostImport.TextOf([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Büro")]));
    }

    [Fact]
    public void TextOf_ReadsUtf16AsWindowsWritesARdpFile()
    {
        // The Remote Desktop client of Windows writes its files this way, with the mark in front.
        byte[] file = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("full address:s:büro.example.com\r\n")];

        Assert.Equal("full address:s:büro.example.com\r\n", HostImport.TextOf(file));
    }

    [Fact]
    public void TextOf_ReadsUtf16WithTheHighByteFirst()
    {
        Assert.Equal("Büro", HostImport.TextOf([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("Büro")]));
    }

    [Fact]
    public void TextOf_AnEmptyFileIsEmptyText()
    {
        Assert.Equal(string.Empty, HostImport.TextOf([]));
    }

    [Fact]
    public void TextOf_BytesThatAreNotUtf8AreReadInACodePageInsteadOfLeavingHoles()
    {
        // "Büro" as a program writes it that knows nothing of UTF-8: one byte for each letter.
        byte[] file = [(byte)'B', 0xFC, (byte)'r', (byte)'o'];

        string text = HostImport.TextOf(file);

        Assert.DoesNotContain('\uFFFD', text);

        // Which letter the byte becomes depends on the computer's own code page. Where every letter is one byte,
        // which is everywhere but East Asia, the letters around it stay where they were.
        Encoding? own = CodePagesEncodingProvider.Instance.GetEncoding(0);
        if (own is null || own.IsSingleByte)
        {
            Assert.Equal(4, text.Length);
            Assert.Equal('B', text[0]);
            Assert.EndsWith("ro", text, StringComparison.Ordinal);
        }

        // Without a code page of its own, Latin-1 is what the bytes are taken for, and there the letter is the right one.
        if (own is null) Assert.Equal("Büro", text);
    }

    [Theory]
    [InlineData(@"\\files.example.com\share\id_ed25519")]
    [InlineData("//files.example.com/share/id_ed25519")]
    [InlineData(@"\/files.example.com\share\id_ed25519")]
    [InlineData(@"  \\files.example.com\share\id_ed25519")]
    [InlineData(@"\\files.example.com@SSL@443\DavWWWRoot\id_ed25519")]
    [InlineData(@"\\?\UNC\files.example.com\share\id_ed25519")]
    [InlineData(@"\??\UNC\files.example.com\share\id_ed25519")]
    [InlineData(@" \??\UNC\files.example.com\share\id_ed25519")]
    public void IsOnAnotherComputer_IsTrueForAPathThatNamesAComputer(string path)
    {
        Assert.True(LibraryFile.IsOnAnotherComputer(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\")]
    [InlineData(@"C:\Users\ada\.ssh\id_ed25519")]
    [InlineData("/home/ada/.ssh/id_ed25519")]
    [InlineData("~/.ssh/id_ed25519")]
    [InlineData(@"keys\id_ed25519")]
    [InlineData(@"Z:\keys\id_ed25519")]
    public void IsOnAnotherComputer_IsFalseForAPathOnThisOne(string? path)
    {
        Assert.False(LibraryFile.IsOnAnotherComputer(path));
    }

    [Fact]
    public void LeaveOutKeysElsewhere_TakesOnlyTheKeysOnAnotherComputer()
    {
        var library = new HostLibrary();
        library.Hosts.Add(new HostEntry { Name = "far", Address = "far.example.com", KeyPath = @"\\files.example.com\share\id_ed25519" });
        library.Hosts.Add(new HostEntry { Name = "near", Address = "near.example.com", KeyPath = @"C:\Users\ada\.ssh\id_ed25519" });
        library.Hosts.Add(new HostEntry { Name = "none", Address = "none.example.com" });

        LibraryFile.LeaveOutKeysElsewhere(library);

        Assert.Null(library.Hosts[0].KeyPath);
        Assert.Equal("far.example.com", library.Hosts[0].Address);
        Assert.Equal(@"C:\Users\ada\.ssh\id_ed25519", library.Hosts[1].KeyPath);
        Assert.Null(library.Hosts[2].KeyPath);
    }

    [Fact]
    public void AServerFile_DoesNotBringAKeyOnAnotherComputer()
    {
        // Opening such a server would have Windows sign in to that computer as the person at the keyboard.
        var written = new HostLibrary();
        written.Hosts.Add(new HostEntry { Name = "far", Address = "far.example.com", User = "ada", KeyPath = @"\\files.example.com\share\id_ed25519" });
        written.Hosts.Add(new HostEntry { Name = "near", Address = "near.example.com", User = "ada", KeyPath = "/home/ada/.ssh/id_ed25519" });

        HostLibrary read = LibraryFile.Read(LibraryFile.Write(written))!;

        Assert.Equal(2, read.Hosts.Count);
        Assert.Null(read.Hosts.Single(host => host.Name == "far").KeyPath);
        Assert.Equal("/home/ada/.ssh/id_ed25519", read.Hosts.Single(host => host.Name == "near").KeyPath);
    }

    [Fact]
    public void AWinScpFile_ThatPlacesItsKeyOnAnotherComputer_LosesTheKeyAndKeepsTheSite()
    {
        // "%5C" is how WinSCP writes a backslash.
        const string File = """
            [Sessions\far]
            HostName=far.example.com
            UserName=ada
            PublicKeyFile=%5C%5Cfiles.example.com%5Cshare%5Ckey.ppk
            """;

        HostLibrary library = HostImport.FromWinScpIni(File);
        Assert.True(LibraryFile.IsOnAnotherComputer(Assert.Single(library.Hosts).KeyPath));

        LibraryFile.LeaveOutKeysElsewhere(library);

        HostEntry site = Assert.Single(library.Hosts);
        Assert.Null(site.KeyPath);
        Assert.Equal("far.example.com", site.Address);
    }
}
