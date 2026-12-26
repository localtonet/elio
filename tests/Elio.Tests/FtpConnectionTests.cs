using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>Folders and files on an FTP server, with the habits that servers have.</summary>
public class FtpConnectionTests : TempDataDirectoryTest
{
    private const string Taken = "A file or folder with that name already exists.";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly DateTime Autumn = new(2026, 11, 5, 14, 30, 20, DateTimeKind.Utc);

    private static Task<FtpConnection> ConnectAsync(FtpServer server) => FtpConnection.ConnectAsync(server.Target, CancellationToken.None).WaitAsync(Patience);

    private static Task<List<RemoteEntry>> ListAsync(FileConnection connection, string folder) => connection.ListAsync(folder, CancellationToken.None).WaitAsync(Patience);

    private static async Task<RemoteEntry> EntryAsync(FileConnection connection, string path) =>
        (await ListAsync(connection, RemotePath.Parent(path))).Single(e => e.FullPath == path);

    private string Local(string name, byte[] content, DateTime? modified = null)
    {
        string path = Path.Combine(DataDirectory, name);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, modified ?? Autumn);
        return path;
    }

    private static byte[] Bytes(int count) => RandomNumberGenerator.GetBytes(count);

    /// <summary>The same folder on servers that say it in different ways.</summary>
    public static TheoryData<bool, bool> Kinds => new() { { true, false }, { true, true }, { false, false }, { false, true } };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AFolder_IsListedWithWhatIsHidden_AndLinksAreFollowed(bool knowsMlsd, bool encrypted)
    {
        using var server = new FtpServer { KnowsMlsd = knowsMlsd, Certificate = encrypted ? FtpServer.OwnCertificate : null };
        server.Put("/srv/notes ü.txt", "12345");
        server.Put("/srv/.hidden", "1");
        server.Put("/srv/www/index.html", "hello");
        server.Put("/srv/to folder", new FtpNode { LeadsTo = "/srv/www" });
        server.Put("/srv/to file", new FtpNode { LeadsTo = "www/index.html" });
        server.Put("/srv/to nothing", new FtpNode { LeadsTo = "/gone" });
        using FtpConnection connection = await ConnectAsync(server);

        List<RemoteEntry> entries = await ListAsync(connection, "/srv");

        Assert.Equal([".hidden", "notes ü.txt", "to file", "to folder", "to nothing", "www"], entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        RemoteEntry notes = entries.Single(e => e.Name == "notes ü.txt");
        Assert.Equal(("/srv/notes ü.txt", 5L, "rw-r--r--", false, false), (notes.FullPath, notes.Size, notes.Permissions, notes.IsDirectory, notes.IsSymbolicLink));
        Assert.Equal(knowsMlsd ? Autumn : Autumn.AddSeconds(-20), notes.ModifiedUtc);
        Assert.Equal(knowsMlsd ? TimeSpan.Zero : TimeSpan.FromMinutes(1), notes.TimeOff);

        Assert.Equal((true, true), (entries.Single(e => e.Name == "to folder").IsDirectory, entries.Single(e => e.Name == "to folder").IsSymbolicLink));
        Assert.Equal((false, true, 5L), (entries.Single(e => e.Name == "to file").IsDirectory, entries.Single(e => e.Name == "to file").IsSymbolicLink, entries.Single(e => e.Name == "to file").Size));
        Assert.False(entries.Single(e => e.Name == "to nothing").IsDirectory);
        Assert.Equal((true, false), (entries.Single(e => e.Name == "www").IsDirectory, entries.Single(e => e.Name == "www").IsSymbolicLink));

        // Into the folder behind the link, by the path it was listed under.
        Assert.Equal(["/srv/to folder/index.html"], (await ListAsync(connection, "/srv/to folder")).Select(e => e.FullPath));
        Assert.False(server.LeftWaiting);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AnEmptyFolder_IsEmpty_AndOneThatIsMissing_SaysSo(bool knowsMlsd, bool encrypted)
    {
        using var server = new FtpServer { KnowsMlsd = knowsMlsd, Certificate = encrypted ? FtpServer.OwnCertificate : null };
        server.Put("/empty", new FtpNode { IsDirectory = true });
        using FtpConnection connection = await ConnectAsync(server);

        Assert.Empty(await ListAsync(connection, "/empty"));
        FtpException missing = await Assert.ThrowsAsync<FtpException>(() => ListAsync(connection, "/gone"));
        Assert.Equal(("No such file or folder.", 550), (missing.Message, missing.Code));
        Assert.True(connection.IsConnected);
        Assert.Single(await ListAsync(connection, "/"));
    }

    [Theory]
    [InlineData("450 No files found.")]
    [InlineData("550 No files found")]
    public async Task AnEmptyFolder_IsEmpty_HoweverTheServerPutsIt(string says)
    {
        using var server = new FtpServer { KnowsMlsd = false, NothingToList = says };
        server.Put("/empty", new FtpNode { IsDirectory = true });
        using FtpConnection connection = await ConnectAsync(server);

        Assert.Empty(await ListAsync(connection, "/empty"));
        Assert.Single(await ListAsync(connection, "/"));
    }

    [Fact]
    public async Task AServerThatTakesTheOptionForAName_IsAskedWithoutIt()
    {
        using var server = new FtpServer { KnowsMlsd = false, KnowsAll = false };
        server.Put("/a.txt", "a");
        server.Put("/.hidden", "1");
        using FtpConnection connection = await ConnectAsync(server);

        Assert.Equal(["a.txt"], (await ListAsync(connection, "/")).Select(e => e.Name));
        Assert.Equal(["a.txt"], (await ListAsync(connection, "/")).Select(e => e.Name));

        // It is tried once, and not for every folder.
        Assert.Single(server.Commands, c => c == "LIST -a");
    }

    [Theory]
    [InlineData(180)]
    [InlineData(-330)]
    [InlineData(0)]
    public async Task TheClockOfTheServer_IsSeenThrough(int minutesAhead)
    {
        using var server = new FtpServer { KnowsMlsd = false, Ahead = TimeSpan.FromMinutes(minutesAhead) };
        server.Put("/a.txt", new FtpNode { ModifiedUtc = Autumn });
        server.Put("/b.txt", new FtpNode { ModifiedUtc = Autumn.AddDays(-2) });
        server.Put("/folder/c.txt", new FtpNode { ModifiedUtc = Autumn.AddDays(-3) });
        using FtpConnection connection = await ConnectAsync(server);

        List<RemoteEntry> entries = await ListAsync(connection, "/");

        DateTime minute = Autumn.AddSeconds(-20);
        Assert.Equal([minute, minute.AddDays(-2)], entries.Where(e => !e.IsDirectory).OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => e.ModifiedUtc));
        Assert.All(entries, e => Assert.Equal(minutesAhead == 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(61), e.TimeOff));

        // What was found out holds for the other folders, and nobody is asked again.
        Assert.Equal(minute.AddDays(-3), Assert.Single(await ListAsync(connection, "/folder")).ModifiedUtc);
        Assert.Single(server.Commands, c => c.StartsWith("MDTM ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerOnWindows_IsUnderstood()
    {
        using var server = new FtpServer
        {
            KnowsMlsd = false,
            KnowsAll = false,
            Lists = (name, node) => $"{node.ModifiedUtc.ToString("MM-dd-yy  hh:mmtt", CultureInfo.InvariantCulture)} {(node.IsDirectory ? "      <DIR>         " : node.Content.Length.ToString(CultureInfo.InvariantCulture).PadLeft(20))} {name}",
        };
        server.Put("/inetpub/wwwroot/web.config", "<configuration/>");
        server.Put("/read me.txt", "12345");
        using FtpConnection connection = await ConnectAsync(server);

        List<RemoteEntry> entries = [.. (await ListAsync(connection, "/")).OrderBy(e => e.Name, StringComparer.Ordinal)];

        Assert.Equal([("inetpub", true, 0L), ("read me.txt", false, 5L)], entries.Select(e => (e.Name, e.IsDirectory, e.Size)));
        Assert.Equal(Autumn.AddSeconds(-20), entries[1].ModifiedUtc);
        Assert.Equal("<configuration/>", Encoding.UTF8.GetString(await connection.ReadAsync("/inetpub/wwwroot/web.config", 1000, CancellationToken.None)));
    }

    [Fact]
    public async Task NamesInAnOldCharacterSet_AreReadAndAskedForAgain()
    {
        Encoding turkish = Charsets.Find("CP1254")!;
        using var server = new FtpServer { Charset = turkish, SaysUtf8 = false, KnowsMlsd = false };
        server.Put("/Öğrenci şifre.txt", "içerik");
        using FtpConnection connection = await FtpConnection.ConnectAsync(server.Aim(charset: turkish), CancellationToken.None).WaitAsync(Patience);

        RemoteEntry entry = Assert.Single(await ListAsync(connection, "/"));

        Assert.Equal("Öğrenci şifre.txt", entry.Name);
        Assert.Equal("içerik", Encoding.UTF8.GetString(await connection.ReadAsync(entry.FullPath, 1000, CancellationToken.None)));
        await Assert.ThrowsAsync<IOException>(() => connection.CreateDirectoryAsync("/日本", CancellationToken.None));
        Assert.Single(server.Names("/"));
    }

    // A greeting often comes from a file that somebody wrote long ago, whatever the names are in.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAServerSays_ShowsNothingAboutItsNames(bool saysUtf8)
    {
        using var server = new FtpServer { Greeting = "Hoş geldiniz, iyi günler", GreetsIn = Charsets.Find("CP1254"), SaysUtf8 = saysUtf8, KnowsMlsd = false };
        server.Put("/öğrenci 日本.txt", "içerik");
        using FtpConnection connection = await ConnectAsync(server);

        RemoteEntry entry = Assert.Single(await ListAsync(connection, "/"));
        Assert.Equal("öğrenci 日本.txt", entry.Name);
        await connection.RenameAsync(entry, "/şifre 日本.txt", CancellationToken.None).WaitAsync(Patience);
        await connection.UploadFileAsync(Local("a.bin", [1]), "/ğ é.bin", CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(["şifre 日本.txt", "ğ é.bin"], server.Names("/").OrderDescending(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ANewNameThatCannotBeSent_IsNotBegunWith()
    {
        Encoding turkish = Charsets.Find("CP1254")!;
        using var server = new FtpServer { Charset = turkish, SaysUtf8 = false, KnowsMlsd = false, InsistsOnTheNewName = true };
        server.Put("/a.txt", "a");
        FtpLogins logins = await FtpLogins.OpenAsync(server.Aim(charset: turkish), CancellationToken.None).WaitAsync(Patience);
        FtpLine line = await logins.TakeAsync(CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => line.RenameAsync("/a.txt", "/日本.txt", CancellationToken.None));

        Assert.True(line.IsReady);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("RNFR", StringComparison.Ordinal));
        logins.GiveBack(line);
        logins.Leave();
    }

    [Fact]
    public async Task ARenamingThatIsStoppedHalfway_LeavesNoLoginThatWaitsForTheRest()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new FtpServer
        {
            InsistsOnTheNewName = true,
            Before = command =>
            {
                if (!command.StartsWith("RNFR", StringComparison.Ordinal)) return Task.CompletedTask;
                asked.TrySetResult();
                return goOn.Task;
            },
        };
        server.Put("/a.txt", "a");
        FtpLogins logins = await FtpLogins.OpenAsync(server.Target, CancellationToken.None).WaitAsync(Patience);
        FtpLine line = await logins.TakeAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource();

        Task renaming = line.RenameAsync("/a.txt", "/b.txt", stop.Token);
        await asked.Task.WaitAsync(Patience);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renaming.WaitAsync(Patience));
        goOn.SetResult();

        Assert.False(await line.SettleAsync().WaitAsync(Patience));
        logins.GiveBack(line);
        FtpLine next = await logins.TakeAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.NotSame(line, next);
        Assert.True((await next.AskAsync("NOOP", CancellationToken.None).WaitAsync(Patience)).IsDone);
        logins.GiveBack(next);
        logins.Leave();
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task WhatIsAtAPath_IsFoundOut(bool knowsMlsd, bool knowsSize, bool measuresFolders)
    {
        using var server = new FtpServer { KnowsMlsd = knowsMlsd, KnowsSize = knowsSize, MeasuresFolders = measuresFolders };
        server.Put("/srv/a.txt", "12345");
        using FtpConnection connection = await ConnectAsync(server);

        (long Size, DateTime ModifiedUtc, bool IsDirectory)? file = await connection.StatAsync("/srv/a.txt", CancellationToken.None);
        Assert.Equal((5L, false), (file!.Value.Size, file.Value.IsDirectory));
        Assert.InRange(Autumn - file.Value.ModifiedUtc, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        Assert.True((await connection.StatAsync("/srv", CancellationToken.None))!.Value.IsDirectory);
        Assert.True((await connection.StatAsync("/srv/", CancellationToken.None))!.Value.IsDirectory);
        Assert.True((await connection.StatAsync("/", CancellationToken.None))!.Value.IsDirectory);
        Assert.Null(await connection.StatAsync("/srv/b.txt", CancellationToken.None));
        Assert.Null(await connection.StatAsync("/gone/b.txt", CancellationToken.None));
    }

    [Fact]
    public async Task FoldersAndFiles_AreMadeRenamedAndRemoved_AndNothingIsReplaced()
    {
        using var server = new FtpServer();
        server.Put("/srv/old.txt", "old");
        server.Put("/srv/other.txt", "other");
        using FtpConnection connection = await ConnectAsync(server);

        await connection.CreateDirectoryAsync("/srv/new", CancellationToken.None);
        await Assert.ThrowsAsync<FtpException>(() => connection.CreateDirectoryAsync("/srv/new", CancellationToken.None));
        await connection.CreateFileAsync("/srv/new/empty.txt", CancellationToken.None);
        Assert.Equal(string.Empty, server.TextOf("/srv/new/empty.txt"));
        Assert.Equal(Taken, (await Assert.ThrowsAsync<IOException>(() => connection.CreateFileAsync("/srv/old.txt", CancellationToken.None))).Message);
        Assert.Equal("old", server.TextOf("/srv/old.txt"));

        // This server would put one in the place of the other without a word.
        RemoteEntry old = await EntryAsync(connection, "/srv/old.txt");
        Assert.Equal(Taken, (await Assert.ThrowsAsync<IOException>(() => connection.RenameAsync(old, "/srv/other.txt", CancellationToken.None))).Message);
        await connection.RenameAsync(old, "/srv/Old.txt", CancellationToken.None);
        await connection.MoveAsync(await EntryAsync(connection, "/srv/Old.txt"), "/srv/new/Old.txt", CancellationToken.None);
        Assert.Equal(["empty.txt", "Old.txt"], server.Names("/srv/new").Order(StringComparer.OrdinalIgnoreCase));

        // A folder goes with everything in it, and of a link only the link.
        server.Put("/srv/new/deep/er/x.txt", "x");
        server.Put("/srv/new/link", new FtpNode { LeadsTo = "/keep" });
        server.Put("/keep/y.txt", "y");
        await connection.DeleteAsync(await EntryAsync(connection, "/srv/new"), CancellationToken.None);
        Assert.Equal(["other.txt"], server.Names("/srv"));
        Assert.Equal("y", server.TextOf("/keep/y.txt"));
    }

    [Fact]
    public async Task Permissions_AreSet_AndAFolderKeepsWhatItHasBesides()
    {
        using var server = new FtpServer();
        server.Put("/srv/run.sh", "x");
        server.Put("/srv/shared", new FtpNode { IsDirectory = true, Mode = 0b010_111_101_101 });
        using FtpConnection connection = await ConnectAsync(server);

        await connection.ChangeModeAsync(await EntryAsync(connection, "/srv/run.sh"), 0b111_101_000, CancellationToken.None);
        await connection.ChangeModeAsync(await EntryAsync(connection, "/srv/shared"), 0b111_111_000, CancellationToken.None);

        Assert.Equal((0b111_101_000, 0b010_111_111_000), (server["/srv/run.sh"]!.Mode, server["/srv/shared"]!.Mode));
    }

    [Fact]
    public async Task TheStartOfAFile_IsHadWithoutTheRest_AndTheLoginGoesOn()
    {
        using var server = new FtpServer { MostLogins = 1, Certificate = FtpServer.OwnCertificate };
        byte[] large = Bytes(20_000_000);
        server.Put("/large.bin", new FtpNode { Content = large });
        using FtpConnection connection = await ConnectAsync(server);

        for (int i = 0; i < 3; i++) Assert.Equal(large[..1000], await connection.ReadAsync("/large.bin", 1000, CancellationToken.None).WaitAsync(Patience));

        Assert.Single(await ListAsync(connection, "/"));
        Assert.Single(server.Commands, c => c == "PASS");
    }

    [Fact]
    public async Task AFileThatIsWritten_ReplacesTheOldOneWhenItIsThere_AndStaysAsPrivateAsThatWas()
    {
        using var server = new FtpServer();
        server.Put("/srv/keys", new FtpNode { Content = "old"u8.ToArray(), Mode = 0b110_000_000 });
        using FtpConnection connection = await ConnectAsync(server);

        await connection.WriteAsync("/srv/keys", "new keys"u8.ToArray(), CancellationToken.None);

        Assert.Equal(("new keys", 0b110_000_000), (server.TextOf("/srv/keys"), server["/srv/keys"]!.Mode));
        Assert.Equal(["keys"], server.Names("/srv"));

        // Nobody else could read any of it on its way: first an empty file, then its permissions, and only then what is in it.
        string[] commands = [.. server.Commands.Where(c => c.StartsWith("STOR", StringComparison.Ordinal) || c.StartsWith("SITE", StringComparison.Ordinal))];
        Assert.Equal(["STOR /srv/keys.eliopart", "SITE CHMOD 600 /srv/keys.eliopart", "STOR /srv/keys.eliopart", "SITE CHMOD 600 /srv/keys.eliopart"], commands);
    }

    [Theory]
    [InlineData("MFMT", false)]
    [InlineData("MDTM", false)]
    [InlineData("", false)]
    [InlineData("MFMT", true)]
    public async Task AFileThatIsSent_ArrivesWholeWithItsTime(string setsTimesWith, bool encrypted)
    {
        using var server = new FtpServer { SetsTimesWith = setsTimesWith, Certificate = encrypted ? FtpServer.OwnCertificate : null };
        server.Put("/srv", new FtpNode { IsDirectory = true });
        byte[] content = Bytes(700_000);
        using FtpConnection connection = await ConnectAsync(server);

        await connection.UploadFileAsync(Local("a.bin", content), "/srv/a ü.bin", CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, server["/srv/a ü.bin"]!.Content);
        Assert.Equal(["a ü.bin"], server.Names("/srv"));
        if (setsTimesWith.Length > 0) Assert.Equal(Autumn, server["/srv/a ü.bin"]!.ModifiedUtc);
    }

    // What each of these servers does not do is what is left to go wrong with a file that is sent under another name first.
    public static TheoryData<string> Difficult => ["renames nothing", "renames over nothing", "insists on the new name", "overwrites nothing", "deletes nothing", "forbids the name", "appends nothing", "reads nothing"];

    private static FtpServer Make(string difficulty) => difficulty switch
    {
        "renames nothing" => new FtpServer { Renames = false },
        "renames over nothing" => new FtpServer { RenamesOver = false },
        "insists on the new name" => new FtpServer { InsistsOnTheNewName = true },
        "overwrites nothing" => new FtpServer { Overwrites = false },
        "deletes nothing" => new FtpServer { Deletes = false },
        "forbids the name" => new FtpServer { Forbids = p => p.EndsWith(".eliopart", StringComparison.Ordinal) },
        "appends nothing" => new FtpServer { Appends = false },
        _ => new FtpServer { Reads = false },
    };

    [Theory]
    [MemberData(nameof(Difficult))]
    public async Task AServerThatDoesNotDoEverything_StillGetsTheFile(string difficulty)
    {
        foreach (int size in new[] { 10, 2_000_000 })
        {
            using FtpServer server = Make(difficulty);
            byte[] first = Bytes(size), second = Bytes(size + 1);
            server.Put("/srv", new FtpNode { IsDirectory = true });
            using FtpConnection connection = await ConnectAsync(server);

            await connection.UploadFileAsync(Local("a.bin", first), "/srv/a.bin", CancellationToken.None).WaitAsync(Patience);
            Assert.Equal(first, server["/srv/a.bin"]!.Content);
            await connection.UploadFileAsync(Local("a.bin", second), "/srv/a.bin", CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(second, server["/srv/a.bin"]!.Content);
            Assert.Equal(["a.bin"], server.Names("/srv"));
        }
    }

    [Fact]
    public async Task AServerThatRenamesNothing_IsNotSentALargeFileTwice()
    {
        using var server = new FtpServer { Renames = false };
        using FtpConnection connection = await ConnectAsync(server);
        long sent = 0;
        await using var source = new LocalFile(Local("a.bin", Bytes(3_000_000)));

        await connection.ReceiveAsync(source, "/a.bin", static _ => { }, n => sent += n, CancellationToken.None).WaitAsync(Patience);
        await connection.ReceiveAsync(source, "/b.bin", static _ => { }, n => sent += n, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(6_000_000, sent);
        Assert.Equal(["a.bin", "b.bin"], server.Names("/"));

        // The second one is not even tried under another name.
        Assert.Single(server.Commands, c => c.StartsWith("RNFR", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("the start of it", 600_000, true)]
    [InlineData("all of it", 1_500_000, true)]
    [InlineData("something else", 600_000, false)]
    [InlineData("more than there is", 1_600_000, false)]
    public async Task WhatAnEarlierAttemptLeftOnTheServer_IsGoneOnWithIfItFits(string left, int size, bool fits)
    {
        using var server = new FtpServer();
        byte[] content = Bytes(1_500_000);
        server.Put("/a.bin.eliopart", new FtpNode { Content = fits ? content[..size] : left == "something else" ? Bytes(size) : [.. content, .. Bytes(size - content.Length)] });
        using FtpConnection connection = await ConnectAsync(server);
        long position = -1, sent = 0;
        await using var source = new LocalFile(Local("a.bin", content));

        await connection.ReceiveAsync(source, "/a.bin", p => position = p, n => sent += n, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, server["/a.bin"]!.Content);
        Assert.Equal(["a.bin"], server.Names("/"));
        Assert.Equal(fits ? (size, content.Length - size) : (0, content.Length), (position, sent));
    }

    [Fact]
    public async Task ATransferThatBreaks_IsTakenUpWhereItEnded()
    {
        using var server = new FtpServer { Accident = (900_000, FtpAccident.LosesEverything) };
        byte[] content = Bytes(3_000_000);
        await using var source = new LocalFile(Local("a.bin", content));
        using (FtpConnection first = await ConnectAsync(server))
        {
            await Assert.ThrowsAsync<FtpLostException>(() => first.ReceiveAsync(source, "/a.bin", static _ => { }, static _ => { }, CancellationToken.None).WaitAsync(Patience));

            // Known at once, and told to everybody else who uses the connection a moment later.
            Assert.False(first.IsConnected);
            await Task.Delay(Timeout.Infinite, first.Lost).ContinueWith(static _ => { }).WaitAsync(Patience);
        }

        long sent = 0;
        using FtpConnection second = await ConnectAsync(server);
        await second.ReceiveAsync(source, "/a.bin", static _ => { }, n => sent += n, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, server["/a.bin"]!.Content);
        Assert.InRange(sent, 1, content.Length - 800_000);
        Assert.Contains("APPE /a.bin.eliopart", server.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFullServer_SaysSo_AndTheOldFileStays(bool encrypted)
    {
        using var server = new FtpServer { Accident = (300_000, FtpAccident.IsFull), Certificate = encrypted ? FtpServer.OwnCertificate : null };
        server.Put("/a.bin", "old");
        using FtpConnection connection = await ConnectAsync(server);

        FtpException full = await Assert.ThrowsAsync<FtpException>(() => connection.UploadFileAsync(Local("a.bin", Bytes(5_000_000)), "/a.bin", CancellationToken.None).WaitAsync(Patience));

        Assert.Equal(552, full.Code);
        Assert.Contains("Exceeded storage allocation", full.Message);
        Assert.Equal("old", server.TextOf("/a.bin"));

        // Nothing is wrong with the connection.
        Assert.True(connection.IsConnected);
        Assert.Equal(2, (await ListAsync(connection, "/")).Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFileThatIsSaved_ArrivesWholeWithItsTime(bool encrypted, bool closesAtOnce)
    {
        using var server = new FtpServer { Certificate = encrypted ? FtpServer.OwnCertificate : null, ClosesAtOnce = closesAtOnce };
        byte[] content = Bytes(700_000);
        server.Put("/srv/a.bin", new FtpNode { Content = content, ModifiedUtc = Autumn });
        server.Put("/srv/empty", new FtpNode());
        using FtpConnection connection = await ConnectAsync(server);
        string to = Path.Combine(DataDirectory, "a.bin"), empty = Path.Combine(DataDirectory, "empty");

        // The list said no more than the day, and the server is asked for the rest.
        await connection.DownloadFileAsync("/srv/a.bin", to, Autumn.Date, CancellationToken.None).WaitAsync(Patience);
        await connection.DownloadFileAsync("/srv/empty", empty, DateTime.MinValue, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, File.ReadAllBytes(to));
        Assert.Equal(Autumn, File.GetLastWriteTimeUtc(to));
        Assert.Equal(0, new FileInfo(empty).Length);
        Assert.Equal(["a.bin", "empty"], Directory.GetFiles(DataDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(server.LeftWaiting);
    }

    [Theory]
    [InlineData("the start of it", true, true)]
    [InlineData("something else", true, false)]
    [InlineData("the start of it", false, false)]
    public async Task WhatAnEarlierAttemptLeftHere_IsGoneOnWithIfItFits(string left, bool knowsRest, bool goesOn)
    {
        using var server = new FtpServer { KnowsRest = knowsRest };
        byte[] content = Bytes(1_500_000);
        server.Put("/a.bin", new FtpNode { Content = content });
        string to = Path.Combine(DataDirectory, "a.bin");
        File.WriteAllBytes(to + ".eliopart", left == "something else" ? Bytes(600_000) : content[..600_000]);
        using FtpConnection connection = await ConnectAsync(server);
        long position = -1, got = 0;

        await connection.DownloadAsync("/a.bin", to, DateTime.MinValue, p => position = p, n => got += n, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, File.ReadAllBytes(to));
        Assert.Equal(goesOn ? (600_000L, 900_000L) : (0L, 1_500_000L), (position, got));
        Assert.False(File.Exists(to + ".eliopart"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACopyFromOneServerToAnother_IsTakenUpWhereItEnded(bool knowsRest)
    {
        using FtpServer from = new() { KnowsRest = knowsRest }, to = new();
        byte[] content = Bytes(1_500_000);
        from.Put("/a.bin", new FtpNode { Content = content });
        to.Put("/a.bin.eliopart", new FtpNode { Content = content[..600_000] });
        using FtpConnection source = await ConnectAsync(from), target = await ConnectAsync(to);
        long sent = 0;

        await using (CopySource file = await source.OpenAsync("/a.bin", CancellationToken.None).WaitAsync(Patience))
            await target.ReceiveAsync(file, "/a.bin", static _ => { }, n => sent += n, CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(content, to["/a.bin"]!.Content);
        Assert.Equal(["a.bin"], to.Names("/"));
        Assert.Equal(900_000, sent);
    }

    [Fact]
    public async Task ADownloadThatIsStopped_LeavesTheLoginForTheNextThing()
    {
        using var server = new FtpServer { MostLogins = 1 };
        byte[] content = Bytes(30_000_000);
        server.Put("/a.bin", new FtpNode { Content = content });
        using FtpConnection connection = await ConnectAsync(server);
        using var stop = new CancellationTokenSource();
        string to = Path.Combine(DataDirectory, "a.bin");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.DownloadAsync("/a.bin", to, DateTime.MinValue, static _ => { }, _ => stop.Cancel(), stop.Token).WaitAsync(Patience));

        Assert.Single(await ListAsync(connection, "/"));
        await connection.DownloadFileAsync("/a.bin", to, DateTime.MinValue, CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(content, File.ReadAllBytes(to));
        Assert.Single(server.Commands, c => c == "PASS");
        Assert.True(connection.IsConnected);
    }

    [Fact]
    public async Task FilesAndFolders_AreCopiedOnTheServer_WithOneLogin()
    {
        using var server = new FtpServer { MostLogins = 1 };
        server.Put("/from/a.txt", new FtpNode { Content = "a"u8.ToArray(), Mode = 0b111_100_000 });
        server.Put("/from/deep/b.txt", "b");
        server.Put("/from/link", new FtpNode { LeadsTo = "/from" });
        using FtpConnection connection = await ConnectAsync(server);

        int skipped = await connection.CopyAsync(await EntryAsync(connection, "/from"), "/to", CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(1, skipped);
        Assert.Equal(("a", "b"), (server.TextOf("/to/a.txt"), server.TextOf("/to/deep/b.txt")));
        Assert.Equal((0b111_100_000, Autumn), (server["/to/a.txt"]!.Mode, server["/to/a.txt"]!.ModifiedUtc));
        await Assert.ThrowsAsync<IOException>(async () => await connection.CopyAsync(await EntryAsync(connection, "/from"), "/from/inside", CancellationToken.None));
    }

    [Theory]
    [InlineData("/a\r\nDELE /b")]
    [InlineData("/a\nDELE /b")]
    [InlineData("/a\0")]
    public async Task AName_IsNeverACommandOfItsOwn(string path)
    {
        using var server = new FtpServer();
        server.Put("/b", "b");
        using FtpConnection connection = await ConnectAsync(server);
        int before = server.Commands.Length;

        Assert.Equal("That name is not valid.", (await Assert.ThrowsAsync<IOException>(() => connection.CreateDirectoryAsync(path, CancellationToken.None))).Message);
        await Assert.ThrowsAsync<IOException>(() => connection.ReadAsync(path, 10, CancellationToken.None));

        Assert.DoesNotContain(server.Commands[before..], c => c.StartsWith("MKD", StringComparison.Ordinal) || c.StartsWith("DELE", StringComparison.Ordinal) || c.StartsWith("RETR", StringComparison.Ordinal));
        Assert.Equal("b", server.TextOf("/b"));
        Assert.True(connection.IsConnected);
    }

    [Fact]
    public async Task WhatIsWantedAtTheSameTime_GoesOverAFewLogins()
    {
        using var server = new FtpServer();
        for (int i = 0; i < 12; i++) server.Put($"/{i}.bin", new FtpNode { Content = Bytes(200_000) });
        using FtpConnection connection = await ConnectAsync(server);

        byte[][] all = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => connection.ReadAsync($"/{i}.bin", int.MaxValue, CancellationToken.None))).WaitAsync(Patience);

        for (int i = 0; i < 12; i++) Assert.Equal(server[$"/{i}.bin"]!.Content, all[i]);
        Assert.InRange(server.Commands.Count(c => c == "PASS"), 2, 3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AServerThatLetsInFewer_IsMadeDoWith(int logins)
    {
        using var server = new FtpServer { MostLogins = logins };
        for (int i = 0; i < 8; i++) server.Put($"/{i}.bin", new FtpNode { Content = Bytes(300_000) });
        using FtpConnection connection = await ConnectAsync(server);

        byte[][] all = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => connection.ReadAsync($"/{i}.bin", int.MaxValue, CancellationToken.None))).WaitAsync(Patience);

        for (int i = 0; i < 8; i++) Assert.Equal(server[$"/{i}.bin"]!.Content, all[i]);
        Assert.Equal(8, (await ListAsync(connection, "/")).Count);
        Assert.True(connection.IsConnected);
        Assert.Equal(logins, server.LoginCount);
    }

    [Fact]
    public async Task AServerThatHungUpMeanwhile_IsLoggedInToAgain_AndNobodyNotices()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server);
        Assert.Single(await ListAsync(connection, "/"));

        server.HangUp();
        for (int i = 0; i < 200 && server.LoginCount > 0; i++) await Task.Delay(10);

        Assert.Single(await ListAsync(connection, "/"));
        Assert.True(connection.IsConnected);
        Assert.Equal(2, server.Commands.Count(c => c == "PASS"));
    }

    [Fact]
    public async Task AServerThatIsGone_IsNoticedByEverybodyWhoUsesIt()
    {
        var server = new FtpServer();
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server);
        using FtpConnection other = connection.Again()!;
        server.Dispose();

        await Assert.ThrowsAnyAsync<Exception>(() => ListAsync(connection, "/"));

        await Task.Delay(Timeout.Infinite, other.Lost).ContinueWith(static _ => { }).WaitAsync(Patience);
        Assert.False(connection.IsConnected);
        Assert.False(other.IsConnected);
        Assert.Null(connection.Again());
    }

    [Fact]
    public async Task SeveralWhoShareTheLogins_AreEachClosedForThemselves()
    {
        using var server = new FtpServer { MostLogins = 1 };
        server.Put("/a.txt", "a");
        FtpConnection first = await ConnectAsync(server);
        FtpConnection second = first.Again()!;

        Assert.Single(await ListAsync(second, "/"));
        first.Dispose();
        first.Dispose();
        Assert.False(first.IsConnected);
        await Assert.ThrowsAnyAsync<Exception>(() => ListAsync(first, "/"));

        Assert.True(second.IsConnected);
        Assert.Single(await ListAsync(second, "/"));
        Assert.Single(server.Commands, c => c == "PASS");

        second.Dispose();
        for (int i = 0; i < 500 && server.LoginCount > 0; i++) await Task.Delay(10);
        Assert.Equal(0, server.LoginCount);
        Assert.Equal("QUIT", server.Commands[^1]);
        Assert.Null(second.Again());
    }

    [Fact]
    public async Task TheSecondOne_AsksNobodyAgain_AndAfterALossOnlyOneDoes()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");
        int asked = 0;
        var sharing = new FtpSharing(async cancellation =>
        {
            Interlocked.Increment(ref asked);
            await Task.Delay(50, cancellation);
            return await FtpConnection.ConnectAsync(server.Target, cancellation);
        });

        FtpConnection[] both = await Task.WhenAll(sharing.ConnectAsync(CancellationToken.None), sharing.ConnectAsync(CancellationToken.None)).WaitAsync(Patience);
        Assert.Equal(1, asked);
        Assert.NotSame(both[0], both[1]);
        foreach (FtpConnection one in both) Assert.Single(await ListAsync(one, "/"));

        both[0].Abandon();
        both[1].Abandon();
        for (int i = 0; i < 500 && server.LoginCount > 0; i++) await Task.Delay(10);

        FtpConnection[] again = await Task.WhenAll(sharing.ConnectAsync(CancellationToken.None), sharing.ConnectAsync(CancellationToken.None)).WaitAsync(Patience);
        Assert.Equal(2, asked);
        foreach (FtpConnection one in again)
        {
            Assert.Single(await ListAsync(one, "/"));
            one.Dispose();
        }
    }
}
