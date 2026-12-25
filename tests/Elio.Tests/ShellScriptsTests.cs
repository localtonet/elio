using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// The scripts of a shell file source, run by this computer's own shell and tools: GNU's on Linux, a BSD's on macOS. On
/// Windows there is no such shell and nothing is run. <see cref="ShellSshdIntegrationTests"/> runs them over SSH, where
/// the shell is BusyBox's.
/// </summary>
public sealed class ShellScriptsTests : IDisposable
{
    private readonly string _folder = Path.Combine(TestData.Root, "scripts-" + Guid.NewGuid().ToString("N"));

    public ShellScriptsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        TestData.Delete(_folder);
        GC.SuppressFinalize(this);
    }

    [UnsupportedOSPlatformGuard("windows")]
    private static bool HasShell => !OperatingSystem.IsWindows() && File.Exists("/bin/sh");

    // Everything here would make a file named pwned if it were ever read as a command, or be taken for an option.
    private static readonly string[] HostileNames =
    [
        "plain", "-rf", "--", "-", " spaces ", "it's", "'", "''", "\"double\"", "$(touch pwned)", "`touch pwned`", "'; touch pwned; '", "\"; touch pwned; \"",
        "a;touch pwned", "a&&touch pwned", "a|touch pwned", "$HOME", "${1}", "*", "?", "[a-z]", "~", "!!", "#", "%s%n", "x -> y", "...", "..a",
        @"back\slash\", @"\n", @"\0", "tab\there", "esc\u001b[31m", "日本語 😀", "{a,b}", "a=b", "if=a",
    ];

    private sealed record Ran(int Exit, byte[] Output, string Error)
    {
        /// <summary>What a script printed after its marker, which has to be there.</summary>
        public byte[] Said
        {
            get
            {
                byte[] marker = Encoding.ASCII.GetBytes("\n" + ShellScripts.Marker + "\n");
                int at = Output.AsSpan().IndexOf(marker);
                Assert.True(at >= 0, "The script did not run: " + Error);
                return Output[(at + marker.Length)..];
            }
        }
    }

    private Process Start(string commandLine)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = _folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(commandLine);
        return Process.Start(start)!;
    }

    private Ran Run(string commandLine, byte[]? input = null)
    {
        using Process process = Start(commandLine);
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        Task reading = process.StandardOutput.BaseStream.CopyToAsync(output);
        try
        {
            if (input is not null) process.StandardInput.BaseStream.Write(input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The script ended without taking it all, which is what some of these are about.
        }

        process.WaitForExit();
        reading.Wait();
        return new Ran(process.ExitCode, output.ToArray(), error.Result);
    }

    private Ran Do(string script, params string[] arguments) => Run(ShellCommandLine.Plain(script, arguments));

    // What comes of reading a file: the lines about it from before and after it was opened, and the content.
    private (string Before, string After, byte[] Content) Read(LsForm form, string path, string block, string skip, string count)
    {
        Ran ran = Do(ShellScripts.Read(form), path, block, skip, count);
        Assert.True(ran.Exit == 0, path + ": " + ran.Error);
        byte[] said = ran.Said;
        int first = Array.IndexOf(said, (byte)0);
        int second = Array.IndexOf(said, (byte)0, first + 1);
        return (Encoding.UTF8.GetString(said, 0, first), Encoding.UTF8.GetString(said, first + 1, second - first - 1), said[(second + 1)..]);
    }

    private const string Beside = ".eliopart.0123456789abcdef";

    private static string Writing(string path, long length, string mode = "") =>
        ShellCommandLine.Plain(length == 0 ? ShellScripts.WriteEmpty : ShellScripts.Write, path, RemotePath.Parent(path), ShellCommandLine.Number(length), Beside, mode);

    private Ran Write(string path, byte[] data, long? length = null) => Run(Writing(path, length ?? data.Length), data);

    private string[] Names(string folder) => Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray();

    // The forms this computer's ls can be asked in, as the probe finds them out.
    private List<LsForm> Forms()
    {
        string said = Encoding.UTF8.GetString(Do(ShellScripts.Probe(), "sample").Said);
        Assert.Contains("echo=sample\0", said, StringComparison.Ordinal);
        var forms = new List<LsForm>();
        foreach (LsForm form in LsForm.All)
        {
            string line = said.Split('\0').Single(f => f.StartsWith(form.Id + "=", StringComparison.Ordinal))[(form.Id.Length + 1)..];
            if (LsParser.TryParseLine(Encoding.UTF8.GetBytes(line), DateTime.UtcNow, out LsLine read, out ReadOnlySpan<byte> name) && read.Kind == 'd' && name.SequenceEqual("/"u8)) forms.Add(form);
        }

        Assert.Contains(LsForm.Posix, forms);
        Assert.True(forms.Count > 1, "Only the plainest listing works here.");
        return forms;
    }

    private ShellListing List(string folder, LsForm form)
    {
        LsFolder read = LsFolder.Read(Do(ShellScripts.List(form), folder).Said, folder, DateTime.UtcNow);
        Assert.True(read.Whole);
        if (read.Unresolved.Count > 0) read.ReadRecords(Do(ShellScripts.ListSome(form), [folder, .. read.Unresolved]).Said);
        return read.Finish();
    }

    [Fact]
    public void HostileNames_AreNamesAndNothingElse()
    {
        if (!HasShell) return;

        LsForm form = Forms()[0];
        string box = Path.Combine(_folder, "box");
        Assert.Equal(0, Do(ShellScripts.MakeFolder, box).Exit);
        byte[] content = Encoding.UTF8.GetBytes("inside");
        foreach (string name in HostileNames)
        {
            string path = RemotePath.Combine(box, name);
            string other = RemotePath.Combine(box, name + "'2");
            Assert.Equal(0, Do(ShellScripts.MakeFile, path).Exit);
            Assert.Equal([name], Names(box));
            Assert.Equal(ShellExit.NameTaken, Do(ShellScripts.MakeFile, path).Exit);
            Assert.Equal(ShellExit.NameTaken, Do(ShellScripts.MakeFolder, path).Exit);

            Ran wrote = Write(path, content);
            Assert.True(wrote.Exit == 0, name + ": " + wrote.Error);
            Assert.Equal(content, File.ReadAllBytes(path));
            Assert.Equal(content, Read(form, path, "65536", "0", "1").Content);

            ShellListing listing = List(box, form);
            Assert.Equal(0, listing.NotShown);
            RemoteEntry entry = Assert.Single(listing.Entries);
            Assert.Equal((name, path, content.Length, false, false), (entry.Name, entry.FullPath, (int)entry.Size, entry.IsDirectory, entry.IsSymbolicLink));
            LsLine? line = LsFolder.ReadOne(Do(ShellScripts.Stat(form), path).Said, DateTime.UtcNow);
            Assert.Equal(content.Length, line!.Value.Size);

            Assert.Equal(0, Do(ShellScripts.ChangeMode, "640", path).Exit);
            Assert.Equal((UnixFileMode)0b110_100_000, File.GetUnixFileMode(path));
            Assert.Equal(0, Do(ShellScripts.Move, path, other).Exit);
            Assert.Equal([name + "'2"], Names(box));
            Assert.Equal(0, Do(ShellScripts.DeleteFile, other).Exit);

            // The same name for a folder with something in it.
            Assert.Equal(0, Do(ShellScripts.MakeFolder, path).Exit);
            Assert.Equal(0, Write(RemotePath.Combine(path, name), content).Exit);
            Assert.NotEqual(0, Do(ShellScripts.DeleteFile, path).Exit);
            Assert.Equal(0, Do(ShellScripts.DeleteFolder, path).Exit);
            Assert.Empty(Names(box));
        }

        Assert.Equal(["box"], Names(_folder));
    }

    [Fact]
    public void AFolderFullOfHostileNames_IsListedWhole()
    {
        if (!HasShell) return;

        string box = Path.Combine(_folder, "box");
        Directory.CreateDirectory(box);
        for (int i = 0; i < HostileNames.Length; i++) File.WriteAllBytes(Path.Combine(box, HostileNames[i]), new byte[i]);

        // A name that brings a line of its own with it, about a file that is there, and one that is not.
        const string Line = "-rw-r--r-- 1 0 0 999999 2024-01-02 03:04:05.000000000 +0000 ";
        File.WriteAllText(Path.Combine(box, "x\n" + Line + "plain"), string.Empty);
        File.WriteAllText(Path.Combine(box, "x\n" + Line + "made up"), string.Empty);
        Directory.CreateDirectory(Path.Combine(box, "folder"));
        File.CreateSymbolicLink(Path.Combine(box, "to folder"), "folder");
        File.CreateSymbolicLink(Path.Combine(box, "to nothing"), "nowhere");
        File.CreateSymbolicLink(Path.Combine(box, "a -> b"), "plain -> x");

        foreach (LsForm form in Forms())
        {
            ShellListing listing = List(box, form);
            Assert.Equal(2, listing.NotShown);
            Assert.Equal(HostileNames.Concat(["folder", "to folder", "to nothing", "a -> b"]).Order(StringComparer.Ordinal), listing.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
            for (int i = 0; i < HostileNames.Length; i++) Assert.Equal(i, listing.Entries.Single(e => e.Name == HostileNames[i]).Size);

            Assert.True(listing.Entries.Single(e => e.Name == "folder") is { IsDirectory: true, IsSymbolicLink: false });
            Assert.True(listing.Entries.Single(e => e.Name == "to folder") is { IsDirectory: true, IsSymbolicLink: true });
            Assert.True(listing.Entries.Single(e => e.Name == "to nothing") is { IsDirectory: false, IsSymbolicLink: true });
            Assert.True(listing.Entries.Single(e => e.Name == "a -> b") is { IsDirectory: false, IsSymbolicLink: true });
            Assert.All(listing.Entries, e => Assert.InRange(e.ModifiedUtc, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1)));
        }
    }

    [Fact]
    public void AFolderForPastedFiles_IsNewAndNobodyElses()
    {
        if (!HasShell) return;

        // One that is there already, whoever made it, is not used: the next place is.
        string name = "elio-test-" + Guid.NewGuid().ToString("N")[..8];
        string temporary = Path.Combine(_folder, "with a space"), home = Path.Combine(_folder, "home");
        Directory.CreateDirectory(temporary);
        Directory.CreateDirectory(home);
        string Made(string where) => Encoding.UTF8.GetString(Run($"umask 000; TMPDIR='{where}' HOME='{home}' " + ShellCommandLine.Plain(ShellScripts.MakePrivateFolder, name)).Said).TrimEnd('\0');

        try
        {
            Assert.Equal("/tmp/" + name, Made(temporary + "/"));
            Assert.Equal(temporary + "/" + name, Made(temporary + "/"));
            Assert.Equal(home + "/" + name, Made(temporary));
            foreach (string made in (string[])["/tmp/" + name, Path.Combine(temporary, name), Path.Combine(home, name)])
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(made) & (UnixFileMode)0b111_111_111);

            // With nowhere left it says so, and neither a path that is not whole nor one that leads out of it is tried.
            Ran nowhere = Run($"cd '{temporary}'; TMPDIR='{home}/../home' HOME=. " + ShellCommandLine.Plain(ShellScripts.MakePrivateFolder, name));
            Assert.Equal(ShellExit.NoTemporaryFile, nowhere.Exit);
            Assert.Empty(nowhere.Said);
        }
        finally
        {
            Directory.Delete("/tmp/" + name);
        }
    }

    [Fact]
    public void AFolderForPastedFiles_IsNotMadeThroughALink()
    {
        if (!HasShell) return;

        string name = "elio-test-" + Guid.NewGuid().ToString("N")[..8];
        string elsewhere = Path.Combine(_folder, "elsewhere"), home = Path.Combine(_folder, "home");
        Directory.CreateDirectory(home);
        File.CreateSymbolicLink("/tmp/" + name, elsewhere);
        try
        {
            string made = Encoding.UTF8.GetString(Run($"unset TMPDIR; HOME='{home}' " + ShellCommandLine.Plain(ShellScripts.MakePrivateFolder, name)).Said).TrimEnd('\0');
            Assert.Equal(home + "/" + name, made);
            Assert.False(Directory.Exists(elsewhere));
        }
        finally
        {
            File.Delete("/tmp/" + name);
        }
    }

    [Fact]
    public void ListingAndReading_SayWhatIsWrong()
    {
        if (!HasShell) return;

        string file = Path.Combine(_folder, "file");
        File.WriteAllText(file, "x");
        Assert.Equal(ShellExit.NotThere, Do(ShellScripts.List(LsForm.Posix), Path.Combine(_folder, "gone")).Exit);
        Assert.Equal(ShellExit.NotAFolder, Do(ShellScripts.List(LsForm.Posix), file).Exit);
        Assert.Equal(ShellExit.NotThere, Do(ShellScripts.Stat(LsForm.Posix), Path.Combine(_folder, "gone")).Exit);
        Assert.Equal(ShellExit.NotThere, Do(ShellScripts.Read(LsForm.Posix), Path.Combine(_folder, "gone"), "1024", "0", "1").Exit);

        // A folder, and a device that would never end.
        Assert.Equal(ShellExit.NotAFile, Do(ShellScripts.Read(LsForm.Posix), _folder, "1024", "0", "1").Exit);
        Assert.Equal(ShellExit.NotAFile, Do(ShellScripts.Read(LsForm.Posix), "/dev/zero", "1024", "0", "1").Exit);
    }

    [Fact]
    public void Reading_SkipsWholeBlocks()
    {
        if (!HasShell) return;

        byte[] content = new byte[10_000];
        new Random(7).NextBytes(content);
        string file = Path.Combine(_folder, "file");
        File.WriteAllBytes(file, content);
        Assert.Equal(content[..1024], Read(LsForm.Posix, file, "1024", "0", "1").Content);
        Assert.Equal(content[2048..5120], Read(LsForm.Posix, file, "1024", "2", "3").Content);
        Assert.Equal(content[9216..], Read(LsForm.Posix, file, "1024", "9", "3").Content);
        Assert.Empty(Read(LsForm.Posix, file, "1024", "10", "3").Content);

        // One that is said to be empty comes whole, whatever was asked for. Here it is, and that is all of it.
        File.WriteAllBytes(file, []);
        Assert.Empty(Read(LsForm.Posix, file, "1024", "0", "1").Content);
        const string MadeUp = "/proc/version";
        if (File.Exists(MadeUp)) Assert.Equal(File.ReadAllBytes(MadeUp), Read(LsForm.Posix, MadeUp, "1", "0", "1").Content);
    }

    [Fact]
    public void Reading_SaysWhichFileItWas()
    {
        if (!HasShell) return;

        string file = Path.Combine(_folder, "file");
        string link = Path.Combine(_folder, "link");
        File.CreateSymbolicLink(link, "file");
        foreach (LsForm form in Forms())
        {
            // The number of the file, which stays when something is added to it and when it is written over.
            string Number(int size)
            {
                (string before, string after, _) = Read(form, link, "1024", "0", "1");
                Assert.Equal(before, after);
                string[] parts = after.TrimStart(' ').Split(' ', 2);
                Assert.True(ulong.TryParse(parts[0], out ulong number) && number > 0, after);
                LsLine? line = LsFolder.ReadOne(Encoding.UTF8.GetBytes(parts[1].TrimStart(' ')), DateTime.UtcNow);
                Assert.Equal(('-', (long)size), (line!.Value.Kind, line.Value.Size));
                return parts[0];
            }

            File.WriteAllText(file, "one");
            string number = Number(3);
            File.AppendAllText(file, " and more");
            Assert.Equal(number, Number(12));
            File.WriteAllText(file, "two");
            Assert.Equal(number, Number(3));

            // Another one that takes its name has another.
            File.WriteAllText(file + ".new", "one");
            File.Move(file + ".new", file, overwrite: true);
            Assert.NotEqual(number, Number(3));
        }
    }

    [Fact]
    public void DeletingAFolder_DoesNotFollowLinksOutOfIt()
    {
        if (!HasShell) return;

        string outside = Path.Combine(_folder, "outside");
        string box = Path.Combine(_folder, "box");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(box, "deeper"));
        File.WriteAllText(Path.Combine(outside, "keep"), "x");
        File.CreateSymbolicLink(Path.Combine(box, "to folder"), outside);
        File.CreateSymbolicLink(Path.Combine(box, "deeper", "to file"), Path.Combine(outside, "keep"));
        string link = Path.Combine(_folder, "link");
        File.CreateSymbolicLink(link, outside);

        Assert.Equal(0, Do(ShellScripts.DeleteFolder, box).Exit);

        // A link that took the place of a folder since it was listed goes as a link.
        Assert.Equal(0, Do(ShellScripts.DeleteFolder, link).Exit);
        Assert.Equal(["outside"], Names(_folder));
        Assert.Equal(["keep"], Names(outside));
    }

    [Fact]
    public void ChangingAFolder_KeepsTheBitsThatAreNotShown()
    {
        if (!HasShell) return;

        string box = Path.Combine(_folder, "box");
        Directory.CreateDirectory(box);
        File.SetUnixFileMode(box, UnixFileMode.SetGroup | UnixFileMode.StickyBit | (UnixFileMode)0b111_111_111);
        Assert.Equal(0, Do(ShellScripts.ChangeMode, "750", box).Exit);
        Assert.Equal(UnixFileMode.SetGroup | UnixFileMode.StickyBit | (UnixFileMode)0b111_101_000, File.GetUnixFileMode(box));
    }

    [Fact]
    public void Writing_KeepsWhatAFileIs_AndLeavesNothingBehind()
    {
        if (!HasShell) return;

        byte[] content = Enumerable.Range(0, 256 * 40).Select(i => (byte)i).ToArray();
        string box = Path.Combine(_folder, "box");
        Directory.CreateDirectory(box);
        string file = Path.Combine(box, "file");
        File.WriteAllText(file, "a longer text than nothing");
        File.SetUnixFileMode(file, (UnixFileMode)0b111_000_001);
        string link = Path.Combine(box, "link");
        File.CreateSymbolicLink(link, "file");

        // Through a link, into the file it points at, which stays the file it is.
        Assert.Equal(0, Write(link, content).Exit);
        Assert.Equal(content, File.ReadAllBytes(file));
        Assert.Equal((UnixFileMode)0b111_000_001, File.GetUnixFileMode(file));
        Assert.Equal("file", new FileInfo(link).LinkTarget);

        // A new file has the permissions new files have here.
        string fresh = Path.Combine(box, "fresh");
        Assert.Equal(0, Run("umask 027; " + Writing(fresh, 3), "abc"u8.ToArray()).Exit);
        Assert.Equal((UnixFileMode)0b110_100_000, File.GetUnixFileMode(fresh));

        // Where the folder may not be written to, a file in it still can. Root may write everywhere, and is let off.
        File.SetUnixFileMode(box, (UnixFileMode)0b101_101_101);
        Assert.Equal(0, Write(file, "short"u8.ToArray()).Exit);
        Assert.Equal("short", File.ReadAllText(file));
        File.SetUnixFileMode(box, (UnixFileMode)0b111_101_101);

        // No bytes at all is a file too.
        Assert.Equal(0, Write(file, []).Exit);
        Assert.Equal(0, Write(Path.Combine(box, "empty"), []).Exit);
        Assert.Equal(0, new FileInfo(file).Length);
        Assert.Equal(["empty", "file", "fresh", "link"], Names(box));
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), Beside)));
    }

    // The two ways a file is put in place, each with what it is given on its input: by the login user, and by sudo. The
    // second gets the content as its output, opened for reading. Here that is its input, so that a test can hold it back.
    private static (string CommandLine, byte[] Input) Putting(bool bySudo, string path, byte[] content, string mode) => bySudo
        ? (ShellCommandLine.Plain(ShellScripts.Install, path, mode) + " 1<&0", [(byte)'x', .. content])
        : (Writing(path, content.Length, mode), content);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewFile_GetsThePermissionsItIsGiven_AndAFileThatIsThereKeepsItsOwn(bool bySudo)
    {
        if (!HasShell) return;

        string path = Path.Combine(_folder, "file");
        void Put(string umask, byte[] content, string mode, int expected)
        {
            (string commandLine, byte[] input) = Putting(bySudo, path, content, mode);
            Ran ran = Run($"umask {umask}; {commandLine}", input);
            Assert.True(ran.Exit == 0, $"{umask} {mode}: {ran.Error}");
            Assert.Equal((UnixFileMode)expected, File.GetUnixFileMode(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
            Assert.Equal(content, File.ReadAllBytes(path));
            Assert.Equal(["file"], Names(_folder));
        }

        foreach (byte[] content in new[] { "abc"u8.ToArray(), [] })
        {
            // Whatever a new file would have there otherwise: everything, or nothing for anybody else.
            foreach (string umask in new[] { "000", "077" })
            {
                foreach ((string mode, int expected) in new[] { ("600", 0b110_000_000), ("644", 0b110_100_100), ("751", 0b111_101_001), ("400", 0b100_000_000), ("000", 0) })
                {
                    Put(umask, content, mode, expected);
                    File.Delete(path);
                }
            }

            // Where none are given, it is as if nothing had ever been said about them.
            Put("022", content, string.Empty, 0b110_100_100);
            File.Delete(path);
            Put("027", content, string.Empty, 0b110_100_000);

            foreach (string mode in new[] { "600", "777", string.Empty })
            {
                File.SetUnixFileMode(path, (UnixFileMode)0b110_000_100);
                Put("022", content, mode, 0b110_000_100);
            }

            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewFileWithPermissionsOfItsOwn_IsNobodyElsesWhileItArrives(bool bySudo)
    {
        if (!HasShell) return;

        byte[] content = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        foreach ((string mode, int meanwhile, int then) in new[] { ("644", 0b110_000_000, 0b110_100_100), ("600", 0b110_000_000, 0b110_000_000), (string.Empty, 0b110_100_100, 0b110_100_100) })
        {
            string path = Path.Combine(_folder, "file" + mode);
            string arriving = bySudo ? path : Path.Combine(_folder, Beside);
            (string commandLine, byte[] input) = Putting(bySudo, path, content, mode);
            using Process process = Start("umask 022; " + commandLine);
            process.StandardInput.BaseStream.Write(input.AsSpan(0, 500));
            process.StandardInput.BaseStream.Flush();
            Assert.True(SpinWait.SpinUntil(() => File.Exists(arriving) && new FileInfo(arriving).Length > 100, 10_000));
            Assert.Equal((UnixFileMode)meanwhile, File.GetUnixFileMode(arriving));
            Assert.Equal(bySudo, File.Exists(path));

            process.StandardInput.BaseStream.Write(input.AsSpan(500));
            process.StandardInput.Close();
            Assert.True(process.WaitForExit(10_000));
            Assert.Equal(0, process.ExitCode);
            Assert.Equal((UnixFileMode)then, File.GetUnixFileMode(path));
            Assert.Equal(content, File.ReadAllBytes(path));
        }

        Assert.Equal(["file", "file600", "file644"], Names(_folder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewFileThatDoesNotGetItsPermissions_DoesNotStay(bool bySudo)
    {
        if (!HasShell) return;

        string path = Path.Combine(_folder, "file");
        (string commandLine, byte[] input) = Putting(bySudo, path, "abc"u8.ToArray(), "9");
        Assert.Equal(ShellExit.NotWritten, Run(commandLine, input).Exit);
        Assert.Empty(Names(_folder));

        // One that is there is not asked to take them, so nothing is wrong with it.
        File.WriteAllText(path, "as it was");
        Assert.Equal(0, Run(commandLine, input).Exit);
        Assert.Equal("abc", File.ReadAllText(path));
    }

    [Fact]
    public void Writing_TouchesNothing_UnlessEverythingArrived()
    {
        if (!HasShell) return;

        string file = Path.Combine(_folder, "file");
        File.WriteAllText(file, "as it was");
        Assert.Equal(ShellExit.WrongSize, Write(file, "short"u8.ToArray(), 6).Exit);
        Assert.Equal(ShellExit.WrongSize, Write(file, "longer"u8.ToArray(), 5).Exit);
        Assert.Equal(ShellExit.WrongSize, Write(Path.Combine(_folder, "new"), "short"u8.ToArray(), 6).Exit);
        Assert.Equal("as it was", File.ReadAllText(file));

        Directory.CreateDirectory(Path.Combine(_folder, "folder"));
        File.CreateSymbolicLink(Path.Combine(_folder, "nowhere"), Path.Combine(_folder, "made"));
        Assert.Equal(ShellExit.FolderInTheWay, Write(Path.Combine(_folder, "folder"), "x"u8.ToArray()).Exit);
        Assert.Equal(ShellExit.NotARegularFile, Write(Path.Combine(_folder, "nowhere"), "x"u8.ToArray()).Exit);
        Assert.Equal(ShellExit.NotARegularFile, Write("/dev/null", "x"u8.ToArray()).Exit);
        Assert.Equal(["file", "folder", "nowhere"], Names(_folder));

        // A temporary file is only ever a new one. Something that has its name is neither written to nor removed.
        File.CreateSymbolicLink(Path.Combine(_folder, Beside), file);
        Assert.NotEqual(0, Write(Path.Combine(_folder, "new"), "xx"u8.ToArray()).Exit);
        Assert.Equal("as it was", File.ReadAllText(file));
        Assert.Equal([Beside, "file", "folder", "nowhere"], Names(_folder));
    }

    // Where the file here got shorter while it was being sent, the input ends and the script is told to stop, one right
    // after the other. So it can be told at any moment of its end, or of its beginning. No two times are the same, which is
    // why there are this many.
    [Fact]
    public async Task Writing_LeavesNothingBehind_WheneverItIsToldToStop()
    {
        // A server tells the script and what it started all at once, which takes a group of processes of their own.
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/setsid")) return;

        const string Uploads = """
            i=0
            while [ $i -lt 100 ]; do
              i=$((i+1))
              head -c 1000 /dev/zero | setsid sh -c "$1" sh "$2/file" "$2" 2000 ".eliopart.$3.$i" "" >/dev/null 2>&1 &
              sleep 0.00$((i % 10))$((i / 10 % 10))
              kill -TERM -$! 2>/dev/null
              wait
            done
            """;
        File.WriteAllText(Path.Combine(_folder, "file"), "as it was");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(run => Task.Run(() =>
            Run(ShellCommandLine.Plain(Uploads.ReplaceLineEndings("\n"), ShellScripts.Write, _folder, ShellCommandLine.Number(run))))));

        Assert.Equal(["file"], Names(_folder));
        Assert.Equal("as it was", File.ReadAllText(Path.Combine(_folder, "file")));
    }

    // Starts the script that keeps a temporary file, and waits for the name it says.
    private (Process Keeper, string Path) Keep()
    {
        Process keeper = Start($"TMPDIR='{_folder}'; export TMPDIR; " + ShellCommandLine.Plain(ShellScripts.Keep));
        var said = new List<byte>();
        for (int next = keeper.StandardOutput.BaseStream.ReadByte(); next > 0; next = keeper.StandardOutput.BaseStream.ReadByte()) said.Add((byte)next);
        string text = Encoding.UTF8.GetString([.. said]);
        string path = text[(text.IndexOf(ShellScripts.Marker, StringComparison.Ordinal) + ShellScripts.Marker.Length + 1)..];
        Assert.True(ShellConnection.IsReceivedFile(path), path);
        return (keeper, path);
    }

    [Fact]
    public void AReceivedFile_IsPrivate_AndGoesWhenTheConnectionDoes()
    {
        if (!HasShell) return;

        (Process keeper, string path) = Keep();
        using (keeper)
        {
            Assert.Equal(_folder, Path.GetDirectoryName(path));
            Assert.Equal((UnixFileMode)0b110_000_000, File.GetUnixFileMode(path));
            Assert.Equal(0, Run(ShellCommandLine.Plain(ShellScripts.Fill, path, "4"), "abc"u8.ToArray()).Exit);
            Assert.Equal("xabc", File.ReadAllText(path));
            Assert.Equal((UnixFileMode)0b110_000_000, File.GetUnixFileMode(path));

            // What ends the input is all the same: this app being done with it, or being gone.
            keeper.StandardInput.Close();
            Assert.True(keeper.WaitForExit(10_000));
            Assert.Equal(0, keeper.ExitCode);
            Assert.Empty(Names(_folder));
        }

        // Filling a file that is gone makes no new one, and one that did not arrive whole does not stay either.
        Assert.Equal(ShellExit.NoTemporaryFile, Run(ShellCommandLine.Plain(ShellScripts.Fill, path, "4"), "abc"u8.ToArray()).Exit);
        (keeper, path) = Keep();
        using (keeper)
        {
            Assert.Equal(ShellExit.WrongSize, Run(ShellCommandLine.Plain(ShellScripts.Fill, path, "5"), "abc"u8.ToArray()).Exit);
            Assert.Empty(Names(_folder));
            keeper.StandardInput.Close();
            Assert.True(keeper.WaitForExit(10_000));
        }

        Assert.Empty(Names(_folder));
    }

    [Fact]
    public void PuttingAFileInPlace_CopiesFromTheOpenFileOnly()
    {
        if (!HasShell) return;

        string received = Path.Combine(_folder, "received");
        byte[] content = Enumerable.Range(0, 256 * 40).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(received, [(byte)'x', .. content]);
        Ran Install(string target, string output) => Run(ShellCommandLine.Plain(ShellScripts.Install, target, string.Empty) + output);
        string opened = " 1< " + PosixQuote.Single(received);

        string file = Path.Combine(_folder, "file");
        File.WriteAllText(file, "as it was");
        File.SetUnixFileMode(file, (UnixFileMode)0b110_000_001);

        // sudo that records what commands print gives them a pipe in place of the file. That is noticed before the target is touched.
        Assert.Equal(ShellExit.NotHandedOver, Install(file, string.Empty).Exit);
        Assert.Equal(ShellExit.NotHandedOver, Install(Path.Combine(_folder, "new"), string.Empty).Exit);
        Assert.Equal("as it was", File.ReadAllText(file));

        Ran installed = Install(file, opened);
        Assert.Equal(0, installed.Exit);
        Assert.Contains("\n" + ShellScripts.Marker + "\n", installed.Error, StringComparison.Ordinal);
        Assert.Equal(content, File.ReadAllBytes(file));
        Assert.Equal((UnixFileMode)0b110_000_001, File.GetUnixFileMode(file));

        Assert.Equal(0, Install(Path.Combine(_folder, "$(touch pwned)"), opened).Exit);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_folder, "$(touch pwned)")));

        // Nothing is made where a link to nothing says.
        Directory.CreateDirectory(Path.Combine(_folder, "folder"));
        File.CreateSymbolicLink(Path.Combine(_folder, "nowhere"), Path.Combine(_folder, "made"));
        Assert.Equal(ShellExit.FolderInTheWay, Install(Path.Combine(_folder, "folder"), opened).Exit);
        Assert.Equal(ShellExit.NotARegularFile, Install(Path.Combine(_folder, "nowhere"), opened).Exit);
        Assert.NotEqual(0, Install(Path.Combine(_folder, "no such folder", "new"), opened).Exit);
        Assert.Equal(["$(touch pwned)", "file", "folder", "nowhere", "received"], Names(_folder));
    }

    [Fact]
    public void ACommandFromElsewhere_RunsAsItIs()
    {
        if (!HasShell) return;

        string box = Path.Combine(_folder, "it's $(touch pwned)");
        Directory.CreateDirectory(box);
        File.WriteAllText(Path.Combine(box, "a"), "x");
        string command = CopyCommand.Build(Path.Combine(box, "a"), Path.Combine(box, "b"));
        Assert.Equal(0, Do(ShellScripts.Around(command)).Exit);
        Assert.Equal(["a", "b"], Names(box));
        Assert.Equal(["it's $(touch pwned)"], Names(_folder));
    }
}
