using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>The transfer queue with FTP servers: whole folders, transfers that break, and servers that let one user in only once.</summary>
public class FtpTransferTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static byte[] Bytes(int count) => RandomNumberGenerator.GetBytes(count);

    private static FtpSharing Share(FtpServer server) => new(cancellation => FtpConnection.ConnectAsync(server.Target, cancellation));

    private static TransferQueue Queue(FtpSharing server) => new(async cancellation => await server.ConnectAsync(cancellation));

    private static async Task<TransferJob> UntilFinishedAsync(TransferJob job)
    {
        long limit = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        while (!job.IsFinished)
        {
            Assert.True(Environment.TickCount64 < limit, $"The transfer never ended: {job.State}, {job.DoneBytes} of {job.TotalBytes} bytes, {job.Note}");
            await Task.Delay(10);
        }

        return job;
    }

    private static async Task CompletedAsync(TransferJob job)
    {
        await UntilFinishedAsync(job);
        Assert.Equal((TransferState.Completed, string.Empty), (job.State, string.Join("; ", job.Errors)));
        Assert.Equal((job.TotalBytes, job.TotalFiles), (job.DoneBytes, job.DoneFiles));
    }

    // A folder with a few files, one of them in a folder inside, and what is in them by their path.
    private Dictionary<string, byte[]> MakeFolder(string name, int large = 900_000)
    {
        var files = new Dictionary<string, byte[]> { ["a.txt"] = "first"u8.ToArray(), ["empty"] = [], ["deep/er/b ü.bin"] = Bytes(large), ["deep/c.bin"] = Bytes(300_000) };
        foreach ((string path, byte[] content) in files)
        {
            string full = Path.Combine([DataDirectory, name, .. path.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
        }

        return files;
    }

    [Theory]
    [InlineData(false, 100, true)]
    [InlineData(true, 100, true)]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, true)]
    public async Task AWholeFolder_GoesThereAndComesBack(bool encrypted, int mostLogins, bool knowsMlsd)
    {
        using var server = new FtpServer { Certificate = encrypted ? FtpServer.OwnCertificate : null, MostLogins = mostLogins, KnowsMlsd = knowsMlsd };
        Dictionary<string, byte[]> files = MakeFolder("project");
        FtpSharing sharing = Share(server);
        using FtpConnection browser = await sharing.ConnectAsync(CancellationToken.None);
        await using TransferQueue queue = Queue(sharing);

        await CompletedAsync(queue.Upload([Path.Combine(DataDirectory, "project")], "/"));
        foreach ((string path, byte[] content) in files) Assert.Equal(content, server["/project/" + path]!.Content);

        List<RemoteEntry> there = await browser.ListAsync("/", CancellationToken.None).WaitAsync(Patience);
        await CompletedAsync(queue.Download(there, Path.Combine(DataDirectory, "back")));
        foreach ((string path, byte[] content) in files) Assert.Equal(content, File.ReadAllBytes(Path.Combine([DataDirectory, "back", "project", .. path.Split('/')])));

        // Two for the files and one to look around, or what the server lets in.
        Assert.InRange(server.LoginCount, 1, Math.Min(mostLogins, 3));
        Assert.False(server.LeftWaiting);
    }

    // The connection stays open for a while after a transfer, in case there is another one. That holds nobody up.
    [Fact]
    public async Task AQueueWithNothingToDo_ClosesAtOnce()
    {
        using var server = new FtpServer();
        string here = Path.Combine(DataDirectory, "a.txt");
        File.WriteAllText(here, "a");
        TransferQueue queue = Queue(Share(server));
        await CompletedAsync(queue.Upload([here], "/"));
        Assert.Equal(1, server.LoginCount);

        await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        for (int i = 0; i < 300 && server.LoginCount > 0; i++) await Task.Delay(10);
        Assert.Equal(0, server.LoginCount);
    }

    [Fact]
    public async Task LookingAround_GoesOnWhileFilesAreOnTheirWay()
    {
        using var server = new FtpServer();
        server.Put("/large.bin", new FtpNode { Content = Bytes(4_000_000) });
        FtpSharing sharing = Share(server);
        using FtpConnection browser = await sharing.ConnectAsync(CancellationToken.None);
        var slow = new TransferThrottle { BytesPerSecond = 2_000_000 };
        await using var queue = new TransferQueue(async cancellation => await sharing.ConnectAsync(cancellation)) { DownloadLimit = slow };
        TransferJob job = queue.Download(await browser.ListAsync("/", CancellationToken.None), Path.Combine(DataDirectory, "back"));
        while (job.DoneBytes == 0) await Task.Delay(5);

        for (int i = 0; i < 5; i++) Assert.Single(await browser.ListAsync("/", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.False(job.IsFinished);
        slow.BytesPerSecond = 0;
        await CompletedAsync(job);
    }

    [Theory]
    [InlineData(TransferKind.Upload, true)]
    [InlineData(TransferKind.Upload, false)]
    [InlineData(TransferKind.Download, true)]
    [InlineData(TransferKind.Download, false)]
    public async Task ATransferThatBreaks_IsTakenUpByItself(TransferKind kind, bool everythingIsLost)
    {
        using var server = new FtpServer { Accident = (1_200_000, everythingIsLost ? FtpAccident.LosesEverything : FtpAccident.LosesTheFile), Certificate = FtpServer.OwnCertificate };
        byte[] content = Bytes(4_000_000);
        await using TransferQueue queue = Queue(Share(server));
        string here = Path.Combine(DataDirectory, "a.bin");
        TransferJob job;
        if (kind == TransferKind.Upload)
        {
            File.WriteAllBytes(here, content);
            job = queue.Upload([here], "/");
        }
        else
        {
            server.Put("/a.bin", new FtpNode { Content = content });
            job = queue.Download([new RemoteEntry("a.bin", "/a.bin", content.Length, DateTime.UtcNow, false, false, "")], DataDirectory);
        }

        await CompletedAsync(job);

        Assert.Equal(content, kind == TransferKind.Upload ? server["/a.bin"]!.Content : File.ReadAllBytes(here));
        Assert.Null(server.Accident);

        // The second time only the rest went over it.
        Assert.Contains(server.Commands, c => c.StartsWith(kind == TransferKind.Upload ? "APPE" : "REST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFileTheServerWillNotTake_IsAnErrorOfThatFile_AndTheOthersArrive()
    {
        using var server = new FtpServer { Forbids = p => p.Contains("secret", StringComparison.Ordinal) };
        string[] files = [.. new[] { "a.txt", "secret.txt", "z.txt" }.Select(n => Path.Combine(DataDirectory, n))];
        foreach (string file in files) File.WriteAllText(file, file);
        await using TransferQueue queue = Queue(Share(server));

        TransferJob job = await UntilFinishedAsync(queue.Upload(files, "/"));

        Assert.Equal(TransferState.CompletedWithErrors, job.State);
        Assert.Contains("553", Assert.Single(job.Errors));
        Assert.Equal(["a.txt", "z.txt"], server.Names("/"));
    }

    [Fact]
    public async Task AFileThatIsThere_IsAskedAbout()
    {
        using var server = new FtpServer();
        server.Put("/keep.txt", "old");
        server.Put("/replace.txt", "old");
        string[] files = [.. new[] { "keep.txt", "replace.txt" }.Select(n => Path.Combine(DataDirectory, n))];
        foreach (string file in files) File.WriteAllText(file, "new");
        await using var queue = new TransferQueue(async cancellation => await Share(server).ConnectAsync(cancellation))
        {
            ResolveConflict = (_, path) => Task.FromResult((path == "/keep.txt" ? ConflictChoice.Skip : ConflictChoice.Overwrite, false)),
        };

        await UntilFinishedAsync(queue.Upload(files, "/"));

        Assert.Equal(("old", "new"), (server.TextOf("/keep.txt"), server.TextOf("/replace.txt")));
        Assert.Equal(2, server.Names("/").Length);
    }

    [Fact]
    public async Task ATransferThatIsCancelled_LeavesNothingBehind()
    {
        using var server = new FtpServer();
        string here = Path.Combine(DataDirectory, "a.bin");
        File.WriteAllBytes(here, Bytes(5_000_000));
        var slow = new TransferThrottle { BytesPerSecond = 1_000_000 };
        FtpSharing sharing = Share(server);
        await using var queue = new TransferQueue(async cancellation => await sharing.ConnectAsync(cancellation)) { UploadLimit = slow };
        TransferJob job = queue.Upload([here], "/");
        while (job.DoneBytes == 0) await Task.Delay(5);
        Assert.Equal(["a.bin.eliopart"], server.Names("/"));

        queue.Cancel(job);

        long limit = Environment.TickCount64 + 20_000;
        while (server.Names("/").Length > 0 && Environment.TickCount64 < limit) await Task.Delay(10);
        Assert.Empty(server.Names("/"));
        Assert.Equal(TransferState.Canceled, job.State);
    }

    [Fact]
    public async Task ALoginThatIsRefused_EndsTheTransferAtOnce_AndAServerThatIsFullIsTriedAgain()
    {
        using var server = new FtpServer();
        string here = Path.Combine(DataDirectory, "a.txt");
        File.WriteAllText(here, "a");
        await using (var refused = new TransferQueue(async cancellation => await FtpConnection.ConnectAsync(server.Aim(password: "wrong"), cancellation)))
        {
            TransferJob job = await UntilFinishedAsync(refused.Upload([here], "/"));
            Assert.Equal(TransferState.Failed, job.State);
            Assert.Contains("530", Assert.Single(job.Errors));
        }

        using var full = new FtpServer { MostLogins = 1 };
        FtpConnection somebody = await FtpConnection.ConnectAsync(full.Target, CancellationToken.None);
        await using TransferQueue queue = Queue(Share(full));
        TransferJob waiting = queue.Upload([here], "/");
        long limit = Environment.TickCount64 + 20_000;
        while (waiting.Note is null && Environment.TickCount64 < limit) await Task.Delay(10);
        Assert.Contains("too many connected users", waiting.Note);

        somebody.Dispose();
        await CompletedAsync(waiting);
        Assert.Equal("a", full.TextOf("/a.txt"));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, false)]
    public async Task FilesGoFromOneServerToTheOther_AndTheOtherWayAtTheSameTime(int mostLogins, bool encrypted)
    {
        using var first = new FtpServer { MostLogins = mostLogins, Certificate = encrypted ? FtpServer.OwnCertificate : null };
        using var second = new FtpServer { MostLogins = mostLogins, KnowsMlsd = false };
        var there = new Dictionary<string, byte[]>();
        for (int i = 0; i < 4; i++)
        {
            there[$"/out/{i}.bin"] = first.Put($"/out/{i}.bin", new FtpNode { Content = Bytes(1_500_000), Mode = 0b111_100_100 }).Content;
            there[$"/in/{i}.bin"] = second.Put($"/in/{i}.bin", new FtpNode { Content = Bytes(1_500_000) }).Content;
        }

        FtpSharing one = Share(first), two = Share(second);
        using FtpConnection browseFirst = await one.ConnectAsync(CancellationToken.None), browseSecond = await two.ConnectAsync(CancellationToken.None);
        await using var queue = new TransferQueue(async cancellation => await one.ConnectAsync(cancellation), async cancellation => await two.ConnectAsync(cancellation));

        // Listed before either begins, or what is just arriving on the second server would be sent back with the rest.
        List<RemoteEntry> ofFirst = await browseFirst.ListAsync("/", CancellationToken.None), ofSecond = await browseSecond.ListAsync("/", CancellationToken.None);
        TransferJob outward = queue.Copy(ofFirst, "/");
        TransferJob inward = queue.Copy(ofSecond, "/", TransferServer.Second);
        await CompletedAsync(outward);
        await CompletedAsync(inward);

        foreach ((string path, byte[] content) in there) Assert.Equal(content, (path.StartsWith("/out", StringComparison.Ordinal) ? second : first)[path]!.Content);
        Assert.Equal(new DateTime(2026, 11, 5, 14, 30, 20, DateTimeKind.Utc), second["/out/0.bin"]!.ModifiedUtc);
    }

    [Fact]
    public async Task ACopyBetweenServersThatBreaks_IsTakenUpWhereItEnded()
    {
        using var first = new FtpServer { Accident = (2_000_000, FtpAccident.LosesEverything) };
        using var second = new FtpServer();
        byte[] content = Bytes(6_000_000);
        first.Put("/a.bin", new FtpNode { Content = content });
        FtpSharing one = Share(first), two = Share(second);
        await using var queue = new TransferQueue(async cancellation => await one.ConnectAsync(cancellation), async cancellation => await two.ConnectAsync(cancellation));

        await CompletedAsync(queue.Copy([new RemoteEntry("a.bin", "/a.bin", content.Length, DateTime.UtcNow, false, false, "rw-r--r--")], "/"));

        Assert.Equal(content, second["/a.bin"]!.Content);
        Assert.Contains("APPE /a.bin.eliopart", second.Commands);
    }
}
