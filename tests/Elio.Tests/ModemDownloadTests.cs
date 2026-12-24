using System.Text;
using Elio.Terminal;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Where the files go that arrive with Xmodem and Ymodem. The name comes from the other side, so this is where it has to
/// end up inside the folder the user agreed to, and where nothing that is already there may be lost.
/// </summary>
public sealed class ModemDownloadTests : TempDataDirectoryTest
{
    private readonly ModemDownload _download = new();

    private string Folder => Path.Combine(DataDirectory, "outer", "downloads");

    private void Receive(string name, string content, bool complete = true, DateTimeOffset? modified = null) => Fill(_download.Into(Folder, name, modified), content, complete);

    private void Fill(Stream file, string content, bool complete = true)
    {
        file.Write(Encoding.UTF8.GetBytes(content));
        _download.Finish(file, complete);
    }

    /// <summary>Everything there is in the folder and around it, as paths from outside it.</summary>
    private List<string> Everything() =>
        Directory.EnumerateFileSystemEntries(DataDirectory, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(DataDirectory, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();

    [Theory]
    [MemberData(nameof(XmodemTests.HostileNames), MemberType = typeof(XmodemTests))]
    [InlineData("COM\u00B9")]
    [InlineData("lpt\u00B3.txt")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("CON .txt")]
    [InlineData("NUL  .a.b")]
    [InlineData("C:")]
    [InlineData("::$DATA")]
    [InlineData("\\\\.\\COM1")]
    [InlineData("\\\\?\\C:\\evil")]
    public void HostileName_BecomesOneFileInTheFolder_OrNone(string hostile)
    {
        // As the transfer cleans it, and as it came: this must hold whichever of the two it is given. A name that turns the
        // reading direction around is not tried as it came: virus scanners know the trick and take the file away.
        foreach (string name in (string[])(hostile.Contains('\u202E') ? [YmodemFile.CleanName(hostile)] : [YmodemFile.CleanName(hostile), hostile]))
        {
            TestData.Delete(Path.Combine(DataDirectory, "outer"));
            try
            {
                Receive(name, "10 bytes..");
            }
            catch (IOException)
            {
                // Refused: a name that is a device here, or one the file system does not take. No file is what is left then.
                Assert.Equal(["outer", "outer/downloads"], Everything());
                continue;
            }

            string only = Assert.Single(Directory.GetFileSystemEntries(Folder));
            Assert.Equal(3, Everything().Count);
            Assert.Equal("10 bytes..", File.ReadAllText(only));
        }
    }

    [Fact]
    public void NameThatIsTaken_GetsANumber_AndWhatWasThereStays()
    {
        Receive("a.bin", "first");
        Receive("a.bin", "second");
        Receive("a.bin", "third");

        Assert.Equal("first", File.ReadAllText(Path.Combine(Folder, "a.bin")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(Folder, "a (1).bin")));
        Assert.Equal("third", File.ReadAllText(Path.Combine(Folder, "a (2).bin")));
    }

    [Fact]
    public void FileThatDidNotArriveWhole_IsTakenAwayAgain()
    {
        Receive("a.bin", "whole");
        Receive("a.bin", "hal", complete: false);

        Assert.Equal(["outer", "outer/downloads", "outer/downloads/a.bin"], Everything());
    }

    [Fact]
    public void FileThatCannotBeClosed_IsNotKeptAsWhole()
    {
        // What a full disk does to the last of a file: it is only written out as the file is closed.
        Stream file = _download.Into(Folder, "a.bin", null);

        Assert.Throws<IOException>(() => _download.Finish(new FailsToClose(file), complete: true));
        Assert.Equal(["outer", "outer/downloads"], Everything());
    }

    private sealed class FailsToClose(Stream inner) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            throw new IOException("There is not enough space on the disk.");
        }
    }

    [Fact]
    public void File_IsGivenTheTimeTheOtherSideNamed_IfItCanBeOne()
    {
        var time = new DateTimeOffset(2020, 2, 29, 12, 30, 0, TimeSpan.Zero);
        Receive("dated.txt", "x", modified: time);
        Receive("later.txt", "x", modified: DateTimeOffset.MaxValue);
        Receive("early.txt", "x", modified: DateTimeOffset.MinValue);

        Assert.Equal(time.UtcDateTime, File.GetLastWriteTimeUtc(Path.Combine(Folder, "dated.txt")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(Folder, "later.txt")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(Folder, "early.txt")));
    }

    [Fact]
    public void ChosenPlace_KeepsWhatIsThere_UntilTheNewFileIsWhole()
    {
        string place = Path.Combine(DataDirectory, "firmware.bin");
        File.WriteAllText(place, "the old one");
        File.WriteAllText(place + ".eliopart", "of another transfer");

        Stream file = _download.At(place);
        file.Write("the ne"u8);
        file.Flush();
        Assert.Equal("the old one", File.ReadAllText(place));
        _download.Finish(file, complete: false);
        Assert.Equal("the old one", File.ReadAllText(place));

        Fill(_download.At(place), "the new one");
        Assert.Equal("the new one", File.ReadAllText(place));
        Assert.Equal(["firmware.bin", "firmware.bin.eliopart"], Everything());
        Assert.Equal("of another transfer", File.ReadAllText(place + ".eliopart"));
    }

    [Fact]
    public void ChosenPlace_ThatCannotBeHad_LeavesTheWholeFileBesideIt_AndSaysWhere()
    {
        // A folder of that name has come to be there since the user chose it.
        string place = Path.Combine(DataDirectory, "firmware.bin");
        Stream file = _download.At(place);
        Directory.CreateDirectory(place);

        IOException problem = Assert.Throws<IOException>(() => Fill(file, "new"));
        string kept = Assert.Single(Directory.GetFiles(DataDirectory));
        Assert.Equal("new", File.ReadAllText(kept));
        Assert.Contains(place + ",", problem.Message, StringComparison.Ordinal);
        Assert.Contains($"saved as {kept} instead", problem.Message, StringComparison.Ordinal);

        // One that is not whole is of no use to anybody.
        File.Delete(kept);
        Fill(_download.At(place), "ne", complete: false);
        Assert.Equal(["firmware.bin"], Everything());
    }

    [Fact]
    public void ChosenPlace_WhoseFileIsOpenInAnotherProgram_KeepsIt_AndTheNewOneGetsANumber()
    {
        // Elsewhere an open file can be replaced.
        if (!OperatingSystem.IsWindows()) return;

        string place = Path.Combine(DataDirectory, "firmware.bin"), beside = Path.Combine(DataDirectory, "firmware (1).bin");
        File.WriteAllText(place, "the old one");
        using (new FileStream(place, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            IOException problem = Assert.Throws<IOException>(() => Fill(_download.At(place), "the new one"));
            Assert.Contains($"saved as {beside} instead", problem.Message, StringComparison.Ordinal);
        }

        Assert.Equal(["firmware (1).bin", "firmware.bin"], Everything());
        Assert.Equal("the old one", File.ReadAllText(place));
        Assert.Equal("the new one", File.ReadAllText(beside));
    }

    [Fact]
    public async Task Transfer_OfAFileWithAHostileName_EndsInTheFolder()
    {
        // The whole way, from the sender's announcement to the disk.
        var host = new FolderHost(Folder);
        ModemTransfer sender = null!, receiver = null!;
        byte[] content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("0123456789", 300)));
        var file = new ModemFile("..\\../..\\evil.bin", content.Length, null, _ => Task.FromResult<Stream>(new MemoryStream(content)));
        sender = ModemTransfer.Sending(ModemProtocol.Ymodem, [file], async (data, cancellation) => await receiver.ReceiveAsync(data.ToArray(), cancellation), new FolderHost(Folder));
        receiver = ModemTransfer.Receiving(ModemProtocol.Ymodem, async (data, cancellation) => await sender.ReceiveAsync(data.ToArray(), cancellation), host);

        await Task.WhenAll(sender.RunAsync(), receiver.RunAsync()).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(host.Problem);
        string only = Assert.Single(Directory.GetFiles(Folder));
        Assert.Equal(content, await File.ReadAllBytesAsync(only));
        Assert.Equal(3, Everything().Count);
    }

    private sealed class FolderHost(string folder) : IModemHost
    {
        private readonly ModemDownload _download = new();

        public string? Problem { get; private set; }

        public Task<Stream?> AcceptFileAsync(string name, long size, DateTimeOffset? modified, CancellationToken cancellation) => Task.FromResult<Stream?>(_download.Into(folder, name, modified));

        public void FinishFile(Stream file, bool complete) => _download.Finish(file, complete);

        public void ShowProgress(string name, long done, long total)
        {
        }

        public void Finished(string? problem) => Problem = problem;
    }
}
