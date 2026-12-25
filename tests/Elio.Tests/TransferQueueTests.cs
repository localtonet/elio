using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// The transfer queue without a server: what it does when connecting fails, and the names it gives files a server
/// chose. Moving real files is in <see cref="SshdIntegrationTests"/>, against a real server.
/// </summary>
public sealed class TransferQueueTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly SshEndpoint Nowhere = new("sftp.example.invalid", 22, "deploy");

    private static async Task<TransferJob> UntilAsync(TransferQueue queue, TransferJob job, Func<TransferJob, bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition(job))
        {
            if (clock.Elapsed > Patience) Assert.Fail($"The job stayed {job.State}.");
            await Task.Delay(10);
        }

        return job;
    }

    // Waits for ever, until the queue gives up on it.
    private static async Task<FileConnection> NeverConnectsAsync(CancellationToken cancellation)
    {
        await Task.Delay(Timeout.Infinite, cancellation);
        throw new InvalidOperationException("Unreachable.");
    }

    public static TheoryData<Exception> LoginProblems =>
    [
        new LoginRefusedException(Nowhere, "Permission denied (publickey)."),
        new HostKeyRejectedException(Nowhere, new HostKeyInfo("ssh-ed25519", "SHA256:x")),
        new KeyPassphraseNeededException(Nowhere, "The key needs its passphrase."),
    ];

    [Theory]
    [MemberData(nameof(LoginProblems))]
    public async Task Login_ThatNeedsTheUser_FailsTheJobsOnceInsteadOfRetrying(Exception problem)
    {
        int attempts = 0;
        await using var queue = new TransferQueue(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromException<FileConnection>(problem);
        });

        TransferJob job = queue.Upload([Path.Combine(TestData.Root, "nothing.txt")], "/srv");
        await UntilAsync(queue, job, j => j.IsFinished);
        await Task.Delay(300);

        Assert.Equal(TransferState.Failed, job.State);
        Assert.Equal(problem.Message, Assert.Single(job.Errors));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Connection_ThatCannotBeMade_IsTriedAgainAndSaysSo()
    {
        int attempts = 0;
        await using var queue = new TransferQueue(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromException<FileConnection>(new System.Net.Sockets.SocketException(10061));
        });

        TransferJob job = queue.Download([new RemoteEntry("a.txt", "/srv/a.txt", 3, DateTime.UtcNow, false, false, "rw-r--r--")], Path.Combine(TestData.Root, "downloads"));
        await UntilAsync(queue, job, j => j.Note is not null);

        Assert.False(job.IsFinished);
        Assert.True(attempts >= 1);
    }

    [Fact]
    public async Task Retry_AfterAFailure_TriesAgainFromTheTop()
    {
        int attempts = 0;
        await using var queue = new TransferQueue(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromException<FileConnection>(new LoginRefusedException(Nowhere, "no"));
        });
        TransferJob job = queue.Upload([Path.Combine(TestData.Root, "nothing.txt")], "/srv");
        await UntilAsync(queue, job, j => j.State == TransferState.Failed);

        queue.Retry(job);
        await UntilAsync(queue, job, _ => Volatile.Read(ref attempts) == 2);
        await UntilAsync(queue, job, j => j.State == TransferState.Failed);

        Assert.Single(job.Errors);
    }

    [Fact]
    public async Task Upload_OfAFileThatIsNamedTwice_SendsItOnce()
    {
        await using var queue = new TransferQueue(NeverConnectsAsync);
        string notes = Path.Combine(TestData.Root, "notes.txt"), other = Path.Combine(TestData.Root, "other.txt");

        Assert.Equal([notes, other], queue.Upload([notes, notes, other, notes], "/srv").LocalSources);
        Assert.Equal("notes.txt", queue.Upload([notes, notes], "/srv").Title);
    }

    [Fact]
    public async Task Cancel_OfAJobWaitingToConnect_EndsItAndRemoveFinishedForgetsIt()
    {
        await using var queue = new TransferQueue(NeverConnectsAsync);
        TransferJob job = queue.Upload([Path.Combine(TestData.Root, "nothing.txt")], "/srv");

        queue.Cancel(job);
        queue.Pause(job);
        queue.Resume(job);

        Assert.Equal(TransferState.Canceled, job.State);
        queue.RemoveFinished();
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public async Task Copy_OnAQueueForOneServer_IsRefused()
    {
        await using var queue = new TransferQueue(NeverConnectsAsync);

        Assert.Throws<InvalidOperationException>(() => queue.Copy([new RemoteEntry("a", "/a", 1, DateTime.UtcNow, false, false, "")], "/b"));
    }

    // ---- Names that several files of a job want ---------------------------------------------------

    // The files and folders of a disk that takes two names for one if they differ in capitals only, or does not.
    private sealed class Disk(bool overlooksCapitals)
    {
        public HashSet<string> Holds { get; } = new(overlooksCapitals ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public int Tries { get; private set; }

        public TransferQueue.Place Place => new(RemotePath.Combine, ExistsAsync, ExistsAsync, MakeAsync, RemoveAsync);

        private Task<bool> ExistsAsync(string path) => Task.FromResult(Holds.Contains(path));

        private Task MakeAsync(string path)
        {
            Tries++;
            Assert.True(Holds.Add(path));
            return Task.CompletedTask;
        }

        private Task RemoveAsync(string path)
        {
            Assert.True(Holds.Remove(path));
            return Task.CompletedTask;
        }
    }

    /// <summary>Plans a job that brings each of these files, given by its path, into the folder "/to".</summary>
    private static async Task<IEnumerable<string?>> PlannedAsync(TransferQueue queue, TransferJob job, Disk disk, params string[] sources)
    {
        var names = new TransferQueue.Naming(queue, job, disk.Place, CancellationToken.None);
        var planned = new List<string?>();
        foreach (string source in sources) planned.Add(await names.FileAsync("/to", RemotePath.NameOf(source), source));
        return planned.Select(path => path is null ? null : RemotePath.NameOf(path));
    }

    [Theory]
    [InlineData(true, "Index (3).html", "readme (1)")]
    [InlineData(false, "Index.html", "readme")]
    public async Task Names_ThatSeveralFilesWant_GoToTheFirst_AndTheOthersGetANumberWithoutAQuestion(bool overlooksCapitals, string index, string readme)
    {
        var disk = new Disk(overlooksCapitals);
        await using var queue = new TransferQueue(NeverConnectsAsync) { ResolveConflict = (_, path) => throw new InvalidOperationException($"Asked about {path}.") };
        TransferJob job = queue.Upload(["anything"], "/to", whenExists: null);
        string[] sources = ["/a/index.html", "/b/index.html", "/c/index.html", "/d/Index.html", "/a/README", "/b/readme", "/a/.profile", "/b/.profile", "/e/index (1).html", "/f/a.tar.gz", "/g/a.tar.gz"];
        string[] expected = ["index.html", "index (1).html", "index (2).html", index, "README", readme, ".profile", ".profile (1)", "index (1) (1).html", "a.tar.gz", "a.tar (1).gz"];

        Assert.Equal(expected, await PlannedAsync(queue, job, disk, sources));

        // What was made to find out about capitals is gone, and nothing was tried twice.
        Assert.Empty(disk.Holds);
        Assert.Equal(2, disk.Tries);

        // Planned once more, in another order and with some of it there, everything keeps its name.
        disk.Holds.UnionWith(["/to/index (2).html", "/to/a.tar.gz"]);
        queue.ResolveConflict = static (_, _) => Task.FromResult((ConflictChoice.Overwrite, true));
        Assert.Equal(expected.Reverse(), await PlannedAsync(queue, job, disk, [.. sources.Reverse()]));
    }

    [Theory]
    [InlineData(ConflictChoice.Overwrite)]
    [InlineData(ConflictChoice.Skip)]
    public async Task ANameThatIsTakenThereAlready_IsAskedAboutOnce_AndOnlyOneFileReplacesWhatHasIt(ConflictChoice answer)
    {
        var disk = new Disk(overlooksCapitals: true);
        disk.Holds.UnionWith(["/to/INDEX.html", "/to/index (1).html"]);
        var asked = new List<string>();
        await using var queue = new TransferQueue(NeverConnectsAsync)
        {
            ResolveConflict = (_, path) =>
            {
                asked.Add(path);
                return Task.FromResult((answer, true));
            },
        };
        TransferJob job = queue.Upload(["anything"], "/to");

        IEnumerable<string?> planned = await PlannedAsync(queue, job, disk, "/a/index.html", "/b/index.html", "/c/index.html");

        Assert.Equal(["/to/index.html"], asked);
        string?[] expected = answer == ConflictChoice.Overwrite ? ["index.html", "index (2).html", "index (3).html"] : [null, null, null];
        Assert.Equal(expected, planned);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Folders_OfOneName_AreFilledAsOne_AndNeverTakeThePlaceOfAFile(bool overlooksCapitals)
    {
        var disk = new Disk(overlooksCapitals);
        await using var queue = new TransferQueue(NeverConnectsAsync);
        TransferJob job = queue.Upload(["anything"], "/to");

        // Twice, since a job that is tried again is planned again.
        for (int time = 0; time < 2; time++)
        {
            var names = new TransferQueue.Naming(queue, job, disk.Place, CancellationToken.None);
            string other = overlooksCapitals ? "/to/docs" : "/to/Docs";
            Assert.Equal(("/to/docs", "/to/docs", other), (await names.FolderAsync("/to", "docs"), await names.FolderAsync("/to", "docs"), await names.FolderAsync("/to", "Docs")));
            Assert.Equal(("/to/docs/a", "/to/docs/a (1)"), (await names.FileAsync("/to/docs", "a", "/1/docs/a"), await names.FileAsync("/to/docs", "a", "/2/docs/a")));
            Assert.Equal("/to/docs (1)", await names.FileAsync("/to", "docs", "/3/docs"));
            Assert.Equal("/to/v1.2", await names.FileAsync("/to", "v1.2", "/3/v1.2"));
            Assert.Equal(("/to/v1.2 (1)", "/to/v1.2 (1)"), (await names.FolderAsync("/to", "v1.2"), await names.FolderAsync("/to", "v1.2")));
        }
    }

    // It cannot be tried in a folder that may not be written to. A number too many is better than a file too few.
    [Fact]
    public async Task Names_ThatCouldBeOneFile_AreTakenForOneWhereItCannotBeFoundOut()
    {
        await using var queue = new TransferQueue(NeverConnectsAsync);
        TransferJob job = queue.Upload(["anything"], "/to");
        var closed = new Disk(overlooksCapitals: false).Place with { Make = static _ => throw new UnauthorizedAccessException() };
        var names = new TransferQueue.Naming(queue, job, closed, CancellationToken.None);

        Assert.Equal(("/to/a", "/to/A (1)", "/to/b"), (await names.FileAsync("/to", "a", "/1/a"), await names.FileAsync("/to", "A", "/2/A"), await names.FileAsync("/to", "b", "/3/b")));
    }

    [Theory]
    [InlineData("Makefile", "makefile", true)]
    [InlineData("caf\u00e9.txt", "cafe\u0301.TXT", true)]
    [InlineData("stra\u00dfe", "STRASSE", true)]
    [InlineData("STRA\u1e9eE", "stra\u00dfe", true)]
    [InlineData("\u03bf\u03b4\u03cc\u03c2", "\u039f\u0394\u039f\u03a3", true)]
    [InlineData("report", "report. .", true)]
    [InlineData("re\u200dport", "report", true)]
    [InlineData("half \ud83d.txt", "HALF \ud83d.txt", true)]
    [InlineData("report", "report.txt", false)]
    [InlineData("a b", "ab", false)]
    [InlineData("a-b", "a_b", false)]
    [InlineData("\u05d0", "\u05d1", false)]
    public void Names_ThatOneFileSystemOrAnotherTakesForTheSame_AreKnownToBePossiblyOne(string one, string other, bool possiblyOne) =>
        Assert.Equal(possiblyOne, GivenName.Folded(one) == GivenName.Folded(other));

    [Fact]
    public async Task AnUnfinishedFile_IsNotKeptUnderTheNameOfAnotherFileOfTheJob()
    {
        await using var queue = new TransferQueue(NeverConnectsAsync);
        TransferJob job = queue.Upload(["anything"], "/to");
        Assert.Equal("/to/a.eliopart", job.PartOf("/to/a"));

        // What a broken transfer left is copied like any other file.
        job.AddLeftover("/to/A.eliopart");
        Assert.Equal("/to/a.eliopart~", job.PartOf("/to/a"));
        Assert.Equal("/to/A.eliopart.eliopart", job.PartOf("/to/A.eliopart"));
        Assert.Equal("/to/b.eliopart", job.PartOf("/to/b"));
    }

    // ---- Names a server chose -------------------------------------------------------------------

    [Theory]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("../../.ssh/authorized_keys", ".._.._.ssh_authorized_keys")]
    [InlineData("..", "_")]
    [InlineData(".", "_")]
    [InlineData("", "_")]
    [InlineData("a/b\\c", "a_b_c")]
    [InlineData("bell\u0007\nname", "bell__name")]
    [InlineData("clear\u009b2J", "clear_2J")]
    // Shown as "invoiceexe.pdf" where the character is obeyed.
    [InlineData("invoice\u202efdp.exe", "invoice_fdp.exe")]
    [InlineData("\u2067notes\u2069.txt", "_notes_.txt")]
    // Pictures of the screen are named like this in Hebrew, with two marks in front that are harmless.
    [InlineData("\u200f\u200f\u05dc\u05db\u05d9\u05d3\u05d4.png", "\u200f\u200f\u05dc\u05db\u05d9\u05d3\u05d4.png")]
    public void LocalName_FromTheServer_StaysInsideTheFolder(string name, string expected) =>
        Assert.Equal(expected, LocalNames.Safe(name));

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1.log", "_COM1.log")]
    [InlineData("COM1 .txt", "_COM1 .txt")]
    [InlineData("com\u00b9.txt", "_com\u00b9.txt")]
    [InlineData("LPT\u00b3", "_LPT\u00b3")]
    [InlineData("conin$", "_conin$")]
    [InlineData("COM10.log", "COM10.log")]
    [InlineData("report.   ", "report")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    public void LocalName_ThatWindowsWouldMisread_IsMadeSafeThere(string name, string onWindows) =>
        Assert.Equal(OperatingSystem.IsWindows() ? onWindows : name, LocalNames.Safe(name));

    [Fact]
    public void LocalName_OfAnything_NeverLeadsOutOfTheFolder()
    {
        string folder = Path.GetFullPath(Path.Combine(TestData.Root, "downloads"));
        var random = new Random(2718);
        for (int round = 0; round < 20_000; round++)
        {
            const string Alphabet = "./\\:*?<>|\"\0\u0001 aZ.~";
            string name = new([.. Enumerable.Range(0, random.Next(12)).Select(_ => Alphabet[random.Next(Alphabet.Length)])]);

            string safe = LocalNames.Safe(name);
            string path = Path.GetFullPath(Path.Combine(folder, safe));

            Assert.True(safe.Length > 0 && safe is not ("." or ".."), $"\"{name}\" became \"{safe}\"");
            Assert.Equal(folder, Path.GetDirectoryName(path));
            Assert.DoesNotContain('\0', safe);
        }
    }
}
