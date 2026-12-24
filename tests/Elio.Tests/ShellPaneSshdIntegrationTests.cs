using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.UI.Files;
using static Elio.Tests.ShellSshdIntegrationTests;

namespace Elio.Tests;

/// <summary>
/// What a files pane does with a real server's shell: its source, as the panel, the preview and the editor use it, and its
/// transfers. The connection below it is tested in <see cref="ShellSshdIntegrationTests"/>, whose folders these work in too.
/// </summary>
public sealed class ShellPaneSshdIntegrationTests : TempDataDirectoryTest
{
    private static readonly CancellationToken None = CancellationToken.None;

    // Names a file can have on Windows as well, since these go to this computer and back.
    private static readonly string[] Names = ["-rf", "it's", "$(touch pwned)", "`touch pwned`", "a;touch pwned", "$HOME", "%s", " space", "日本語 😀", ".hidden", "plain.txt"];

    private static ShellFileSource Source(ShellSudo? sudo) => new(async cancellation =>
    {
        ShellConnection connection = await ConnectAsync(sudo);
        await connection.OpenAsync(cancellation);
        return connection;
    });

    [SshdFact]
    public Task AsTheLoginUser_ThePaneAndItsEditorWork() => ThePaneAndItsEditorWorkAsync(null);

    [SshdFact]
    public Task AsRoot_ThePaneAndItsEditorWork() => ThePaneAndItsEditorWorkAsync(Root());

    private static async Task ThePaneAndItsEditorWorkAsync(ShellSudo? sudo)
    {
        using ShellConnection outside = await ConnectAsync(sudo);
        using ShellFileSource pane = Source(sudo);
        Assert.Equal((await outside.OpenAsync(None)).StartPath, await pane.GetStartPathAsync(None).WaitAsync(Patience));

        await InOwnFolderAsync(outside, async folder =>
        {
            string At(string name) => pane.Combine(folder, name);
            async Task<FileRow> RowAsync(string name) => (await pane.ListAsync(folder, None)).Single(r => r.Name == name);
            async Task<string> TextAsync(string path) => Encoding.UTF8.GetString(await pane.ReadAsync(path, 1000, None));

            // A file is made, opened in the editor, saved and saved again.
            await pane.CreateFolderAsync(At("it's; a folder"), None);
            await pane.CreateFileAsync(At("$(touch pwned)"), None);
            Assert.Equal(0, (await pane.StatAsync(At("$(touch pwned)"), None))!.Value.Size);
            foreach (string text in new[] { "needle in a haystack\n", "shorter needle\n" })
            {
                await pane.WriteAsync(At("$(touch pwned)"), Encoding.UTF8.GetBytes(text), None);
                Assert.Equal(text, await TextAsync(At("$(touch pwned)")));
                Assert.Equal(text.Length, (await pane.StatAsync(At("$(touch pwned)"), None))!.Value.Size);
            }

            // Renamed, moved into the folder, and copied out again under two names.
            await pane.RenameAsync(await RowAsync("$(touch pwned)"), "-n `x`", None);
            FileRow into = await RowAsync("it's; a folder");
            await pane.MoveAsync(await RowAsync("-n `x`"), pane.Combine(into.Path, "-n `x`"), None);
            FileRow moved = Assert.Single(await pane.ListAsync(into.Path, None));
            Assert.Equal(0, await pane.CopyAsync(moved, At("copy"), None));
            Assert.Equal(0, await pane.CopyAsync(into, At("folder copy"), None));
            Assert.Equal("shorter needle\n", await TextAsync(At("copy")));
            Assert.Equal("shorter needle\n", await TextAsync(pane.Combine(At("folder copy"), "-n `x`")));

            // A name that was taken since the list was read is not copied over or into, and a link is left out.
            await Assert.ThrowsAsync<IOException>(() => pane.CopyAsync(moved, At("copy"), None));
            await Assert.ThrowsAsync<IOException>(() => pane.CopyAsync(into, At("folder copy"), None));
            await outside.RunCommandAsync($"cd {PosixQuote.Single(folder)} && ln -s 'folder copy' link && printf x > \"$(printf 'two\\nlines')\"", None);
            Assert.Equal(1, await pane.CopyAsync(await RowAsync("link"), At("link copy"), None));
            Assert.Null(await pane.StatAsync(At("link copy"), None));

            // What cannot be shown is said of the folder it is in, and of no other.
            Assert.Equal(ShellListing.LeftOutText(1), pane.NoteOn(folder));
            Assert.Null(pane.NoteOn(into.Path));

            // Searched, packed and unpacked by the server, as the same user.
            ContentSearchResult found = await pane.SearchContentAsync(folder, "NEEDLE", ignoreCase: true, regex: false, 100, None);
            Assert.Equal(["-n `x`", "-n `x`", "copy"], found.Rows.Select(r => r.Name).Order(StringComparer.Ordinal));
            await pane.CompressAsync(folder, ["it's; a folder", "copy"], "packed.tar.gz", ArchiveKind.TarGz, None);
            await pane.CreateFolderAsync(At("unpacked"), None);
            await pane.ExtractAsync(await RowAsync("packed.tar.gz"), At("unpacked"), None);
            Assert.Equal("shorter needle\n", await TextAsync(pane.Combine(At("unpacked"), "it's; a folder/-n `x`")));

            // Permissions, of one file and of a folder with all that is in it.
            await pane.ChangeModeAsync(await RowAsync("copy"), 0b110_100_000, None);
            Assert.Equal("rw-r-----", (await RowAsync("copy")).Permissions);
            Assert.Empty((await pane.ChangeModeTreeAsync(await RowAsync("unpacked"), 0b111_000_000, None))!);
            Assert.All(await pane.ListAsync(At("unpacked"), None), r => Assert.Equal("rwx------", r.Permissions));

            // A link to a folder goes and the folder stays. Then everything else that can be named goes.
            await pane.DeleteAsync(await RowAsync("link"), None);
            Assert.Single(await pane.ListAsync(At("folder copy"), None));
            foreach (FileRow row in await pane.ListAsync(folder, None)) await pane.DeleteAsync(row, None);
            Assert.Empty(await pane.ListAsync(folder, None));
            await NoTemporaryFilesAsync(outside, folder);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task APasswordSudoNoLongerTakes_IsAskedForAnew()
    {
        int connected = 0;
        ShellSudo sudo = Root();
        using var pane = new ShellFileSource(async cancellation =>
        {
            connected++;
            ShellConnection connection = await ConnectAsync(sudo);
            await connection.OpenAsync(cancellation);
            return connection;
        });
        Assert.NotEmpty(await pane.ListAsync("/", None).WaitAsync(Patience));

        // As if it had been changed on the server. The list that finds out fails, and the next one connects, which is where the user is asked.
        sudo.UsePassword("wrong-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(ShellFailure.SudoPasswordWrong, (await Assert.ThrowsAsync<ShellFilesException>(() => pane.ListAsync("/", None).WaitAsync(Patience))).Kind);
        Assert.Equal(1, connected);
        sudo.UsePassword(Target.Password);
        Assert.NotEmpty(await pane.ListAsync("/", None).WaitAsync(Patience));
        Assert.Equal(2, connected);
    }

    private static TransferQueue Queue(ShellSudo? sudo, List<ShellConnection>? made = null, long bytesPerSecond = 0) => TransferQueue.ThroughShell(
        async cancellation =>
        {
            ShellConnection connection = await ConnectAsync(sudo);
            made?.Add(connection);
            await connection.OpenAsync(cancellation);
            return connection;
        },
        new TransferThrottle { BytesPerSecond = bytesPerSecond },
        new TransferThrottle { BytesPerSecond = bytesPerSecond });

    private static async Task<TransferJob> DoneAsync(TransferJob job, TransferState expected = TransferState.Completed)
    {
        await ShellTransferQueueTests.UntilAsync(job, j => j.IsFinished);
        Assert.True(job.State == expected, $"{job.State}: {string.Join(" | ", job.Errors)}");
        return job;
    }

    private string Here(params string[] names) => Path.Combine([DataDirectory, .. names]);

    // A folder with every odd name in it, twice over, files of several sizes and one folder that is empty.
    private string MakeFolder()
    {
        var random = new Random(11);
        Directory.CreateDirectory(Here("sent", "$(id) folder", "empty"));
        for (int i = 0; i < Names.Length; i++)
        {
            byte[] content = new byte[i * i * 9973];
            random.NextBytes(content);
            File.WriteAllBytes(Here("sent", Names[i]), content);
            File.WriteAllBytes(Here("sent", "$(id) folder", Names[i]), content[..(content.Length / 2)]);
        }

        return Here("sent");
    }

    private static Dictionary<string, string> Contents(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    [SshdFact]
    public Task AsTheLoginUser_AFolderGoesUpAndComesBackTheSame() => AFolderGoesUpAndComesBackAsync(null);

    [SshdFact]
    public Task AsRoot_AFolderGoesUpAndComesBackTheSame() => AFolderGoesUpAndComesBackAsync(Root());

    private async Task AFolderGoesUpAndComesBackAsync(ShellSudo? sudo)
    {
        string sent = MakeFolder();
        long bytes = Contents(sent).Values.Sum(v => v.Length / 2);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(sent, "plain.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using ShellConnection files = await ConnectAsync(sudo);
        await InOwnFolderAsync(files, async folder =>
        {
            await files.ChangeModeAsync(folder, 0b111_000_000, None);
            await using TransferQueue queue = Queue(sudo);
            TransferJob up = await DoneAsync(queue.Upload([sent, Path.Combine(sent, "plain.txt")], folder));
            Assert.Equal((bytes + new FileInfo(Path.Combine(sent, "plain.txt")).Length, (Names.Length * 2) + 1), (up.DoneBytes, up.DoneFiles));
            Assert.Equal((up.TotalBytes, up.TotalFiles), (up.DoneBytes, up.DoneFiles));
            Assert.Equal(["plain.txt", "sent"], (await files.ListAsync(folder, None)).Entries.Select(e => e.Name).Order(StringComparer.Ordinal));

            // A file takes its permissions with it, except from Windows, which has none of this kind.
            Assert.Equal(OperatingSystem.IsWindows() ? "rw-r--r--" : "rw-------", (await files.ListAsync(folder, None)).Entries.Single(e => e.Name == "plain.txt").Permissions);

            TransferJob down = await DoneAsync(queue.Download((await files.ListAsync(folder, None)).Entries, Here("back")));
            Assert.Equal((up.DoneBytes, up.DoneFiles), (down.DoneBytes, down.DoneFiles));
            Assert.Equal(Contents(sent), Contents(Here("back", "sent")));
            Assert.True(Directory.Exists(Here("back", "sent", "$(id) folder", "empty")));
            Assert.InRange(File.GetLastWriteTimeUtc(Here("back", "plain.txt")), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));
            Assert.DoesNotContain(Directory.EnumerateFiles(Here("back"), "*", SearchOption.AllDirectories), f => f.EndsWith(".eliopart", StringComparison.Ordinal));

            // What was read by way of sudo is for nobody else on this computer.
            if (!OperatingSystem.IsWindows() && sudo is not null) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Here("back", "plain.txt")));
            await NoTemporaryFilesAsync(files, folder);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task FilesThatAreThere_AreAskedAbout_AndOnlyReplacedWhenThatIsTheAnswer()
    {
        using ShellConnection files = await ConnectAsync(null);
        await InOwnFolderAsync(files, async folder =>
        {
            Directory.CreateDirectory(Here("one"));
            foreach (string name in new[] { "keep", "replace" })
            {
                await files.WriteAsync(RemotePath.Combine(folder, name), "there"u8.ToArray(), None);
                File.WriteAllText(Here("one", name), "here before");
            }

            await files.ChangeModeAsync(RemotePath.Combine(folder, "replace"), 0b110_000_100, None);
            var asked = new List<string>();
            await using TransferQueue queue = Queue(null);
            queue.ResolveConflict = (_, path) =>
            {
                lock (asked) asked.Add(path);
                return Task.FromResult((path.EndsWith("keep", StringComparison.Ordinal) ? ConflictChoice.Skip : ConflictChoice.Overwrite, false));
            };

            await DoneAsync(queue.Upload([Here("one", "keep"), Here("one", "replace")], folder));
            Assert.Equal([RemotePath.Combine(folder, "keep"), RemotePath.Combine(folder, "replace")], asked);
            Assert.Equal("there", Encoding.UTF8.GetString(await files.ReadAsync(RemotePath.Combine(folder, "keep"), 100, None)));
            Assert.Equal("here before", Encoding.UTF8.GetString(await files.ReadAsync(RemotePath.Combine(folder, "replace"), 100, None)));
            Assert.Equal("rw----r--", (await files.ListAsync(folder, None)).Entries.Single(e => e.Name == "replace").Permissions);

            asked.Clear();
            await files.WriteAsync(RemotePath.Combine(folder, "replace"), "there again"u8.ToArray(), None);
            await DoneAsync(queue.Download((await files.ListAsync(folder, None)).Entries, Here("one")));
            Assert.Equal([Here("one", "keep"), Here("one", "replace")], asked.Order(StringComparer.Ordinal));
            Assert.Equal(("here before", "there again"), (File.ReadAllText(Here("one", "keep")), File.ReadAllText(Here("one", "replace"))));
        }).WaitAsync(Patience);
    }

    // The results of a search lie in many folders and go into one, and this server tells capitals apart, which many a
    // computer does not. Every file here holds its own path, so that whatever is missing at the end has a name.
    [SshdFact]
    public async Task FilesThatWantOneName_AllArriveWhereverTheyGo()
    {
        string[] apart = ["1/index.html", "2/index.html", "3/Index.html", "4/Docs/a", "5/docs/a", "5/docs/b"];
        string[] together = ["6/Makefile", "6/makefile"];
        using ShellConnection files = await ConnectAsync(null);
        await InOwnFolderAsync(files, async folder =>
        {
            await files.RunCommandAsync($"cd {PosixQuote.Single(folder)} && mkdir -p 1 2 3 4/Docs 5/docs 6 up && for f in {string.Join(' ', apart.Concat(together))}; do printf %s \"$f\" > \"$f\"; done", None);
            foreach (string path in apart)
            {
                string here = Here(["from", .. path.Split('/')]);
                Directory.CreateDirectory(Path.GetDirectoryName(here)!);
                File.WriteAllText(here, path);
            }

            await using TransferQueue queue = Queue(null);
            queue.ResolveConflict = static (_, path) => throw new InvalidOperationException($"Asked about {path}.");
            var picked = new List<RemoteEntry>();
            for (int i = 1; i <= 6; i++) picked.AddRange((await files.ListAsync(RemotePath.Combine(folder, $"{i}"), None)).Entries);

            await DoneAsync(queue.Download(picked, Here("down")));
            Assert.Equal(apart.Concat(together), Directory.EnumerateFiles(Here("down"), "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order(StringComparer.Ordinal));

            await DoneAsync(queue.Upload([Here("from", "1", "index.html"), Here("from", "2", "index.html"), Here("from", "3", "Index.html"), Here("from", "4", "Docs"), Here("from", "5", "docs")], RemotePath.Combine(folder, "up")));
            CommandResult arrived = await files.RunCommandAsync($"cd {PosixQuote.Single(folder)}/up && for f in * */*; do if [ -f \"$f\" ]; then cat \"$f\"; echo; fi; done; ls -A | grep eliopart", None);
            Assert.Equal(apart, arrived.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task ADownloadOfAFileThatIsReplaced_SaysSo_AndTriedAgainItBringsTheNewOne()
    {
        byte[] old = RandomNumberGenerator.GetBytes(2 * 1024 * 1024), other = RandomNumberGenerator.GetBytes((1024 * 1024) + 1);
        using ShellConnection files = await ConnectAsync(null);
        await InOwnFolderAsync(files, async folder =>
        {
            string there = RemotePath.Combine(folder, "file");
            await files.WriteAsync(there, old, None);
            IReadOnlyList<RemoteEntry> listed = (await files.ListAsync(folder, None)).Entries;
            await files.WriteAsync(there + ".new", other, None);

            // So slow that it would take minutes, by many commands, until the file is another one.
            await using TransferQueue queue = Queue(null, bytesPerSecond: 16 * 1024);
            TransferJob job = queue.Download(listed, Here("got"));
            await ShellTransferQueueTests.UntilAsync(job, j => j.DoneBytes > 0);
            await files.RunCommandAsync($"cd {PosixQuote.Single(folder)} && mv -f file.new file", None);
            queue.DownloadLimit.BytesPerSecond = 0;
            await DoneAsync(job, TransferState.CompletedWithErrors);
            Assert.Equal([there + ": The file changed while it was being sent."], job.Errors);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Here("got")));

            // The job still has the size and the time of the file that is gone.
            queue.Retry(job);
            Assert.Equal(other.Length, (await DoneAsync(job)).DoneBytes);
            Assert.Equal(other, File.ReadAllBytes(Here("got", "file")));
            Assert.Equal((await files.StatAsync(there, None))!.Value.ModifiedUtc, File.GetLastWriteTimeUtc(Here("got", "file")));
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task WhatCannotBeMoved_IsSaid_AndTheRestStillGoes()
    {
        using ShellConnection root = await ConnectAsync(Root());
        await InOwnFolderAsync(root, async folder =>
        {
            // For the login user: a folder and a file that are root's own, a pipe, a name of two lines, and a way round in a circle.
            await root.RunCommandAsync($"cd {PosixQuote.Single(folder)} && mkdir all all/shut && printf open > all/open && printf shut > all/closed && printf x > all/shut/in && chmod 700 all/shut && chmod 600 all/closed && mkfifo all/pipe && ln -s . all/round && ln -s open all/link && printf x > \"$(printf 'all/two\\nlines')\"", None);

            using ShellConnection login = await ConnectAsync(null);
            await using TransferQueue queue = Queue(null);
            TransferJob down = await DoneAsync(queue.Download((await login.ListAsync(folder, None)).Entries, Here("got")), TransferState.CompletedWithErrors);
            Assert.Equal(["link", "open"], Directory.EnumerateFileSystemEntries(Here("got", "all"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal("open", File.ReadAllText(Here("got", "all", "link")));
            Assert.Equal(["all", "closed", "pipe", "shut"], down.Errors.Select(e => RemotePath.NameOf(e[..e.IndexOf(": ", StringComparison.Ordinal)])).Order(StringComparer.Ordinal));
            Assert.Equal((down.TotalFiles - 1, down.DoneBytes), (down.DoneFiles, 2L * "open".Length));

            // Going up, a folder in the place of a file and a place that may not be written to.
            await root.RunCommandAsync($"cd {PosixQuote.Single(folder)} && mkdir up up/taken up/shut && chmod 777 up && chmod 755 up/shut", None);
            Directory.CreateDirectory(Here("up", "shut"));
            foreach (string name in new[] { "taken", "fine", Path.Combine("shut", "in") }) File.WriteAllText(Here("up", name), name);
            TransferJob up = await DoneAsync(queue.Upload([Here("up")], folder), TransferState.CompletedWithErrors);
            Assert.Equal(["in", "taken"], up.Errors.Select(e => Path.GetFileName(e[..e.IndexOf(": ", StringComparison.Ordinal)])).Order(StringComparer.Ordinal));
            Assert.Equal((1, (long)"fine".Length), (up.DoneFiles, up.DoneBytes));
            Assert.Equal(["fine", "shut", "taken"], (await login.ListAsync(RemotePath.Combine(folder, "up"), None)).Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public Task AsTheLoginUser_ATransferThatIsStopped_LeavesNothing_AndCanBeTriedAgain() => ATransferThatIsStoppedAsync(null);

    [SshdFact]
    public Task AsRoot_ATransferThatIsStopped_LeavesNothing_AndCanBeTriedAgain() => ATransferThatIsStoppedAsync(Root());

    private async Task ATransferThatIsStoppedAsync(ShellSudo? sudo)
    {
        byte[] content = new byte[3 * 1024 * 1024];
        new Random(3).NextBytes(content);
        Directory.CreateDirectory(Here("got"));
        File.WriteAllBytes(Here("large"), content);
        File.WriteAllText(Here("got", "large"), "as it was here");

        using ShellConnection files = await ConnectAsync(sudo);
        await InOwnFolderAsync(files, async folder =>
        {
            string there = RemotePath.Combine(folder, "large");
            await files.WriteAsync(there, "as it was there"u8.ToArray(), None);

            async Task NothingHappenedAsync()
            {
                Assert.Equal("as it was here", File.ReadAllText(Here("got", "large")));
                Assert.Equal("large", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(Here("got")))));
                Assert.Equal("as it was there", Encoding.UTF8.GetString(await files.ReadAsync(there, 100, None)));
                await NoTemporaryFilesAsync(files, folder);
            }

            // Slow enough to be caught in the middle.
            var made = new List<ShellConnection>();
            await using TransferQueue queue = Queue(sudo, made, bytesPerSecond: 512 * 1024);
            TransferJob up = queue.Upload([Here("large")], folder);
            await ShellTransferQueueTests.UntilAsync(up, j => j.DoneBytes > 300_000);
            queue.Cancel(up);
            Assert.Equal(TransferState.Canceled, up.State);
            await NothingHappenedAsync();

            // The connection breaks. That ends the job, which says so, instead of beginning the file again and again.
            TransferJob broken = queue.Upload([Here("large")], folder);
            await ShellTransferQueueTests.UntilAsync(broken, j => j.DoneBytes > 300_000);
            made[^1].Dispose();
            await DoneAsync(broken, TransferState.Failed);
            Assert.Single(broken.Errors);
            await NothingHappenedAsync();

            // Downloads are of what is there: first something large enough to be stopped.
            await files.WriteAsync(there + ".source", content, None);
            RemoteEntry source = (await files.ListAsync(folder, None)).Entries.Single(e => e.Name == "large.source") with { Name = "large" };
            TransferJob down = queue.Download([source], Here("got"));
            await ShellTransferQueueTests.UntilAsync(down, j => j.DoneBytes > 300_000);
            queue.Cancel(down);
            for (int i = 0; i < 100 && Directory.EnumerateFiles(Here("got")).Count() > 1; i++) await Task.Delay(50);
            await NothingHappenedAsync();

            // Tried again without a limit, all three arrive.
            queue.UploadLimit.BytesPerSecond = queue.DownloadLimit.BytesPerSecond = 0;
            queue.Retry(down);
            Assert.Equal(content.Length, (await DoneAsync(down)).DoneBytes);
            Assert.Equal(Convert.ToHexString(content), Convert.ToHexString(File.ReadAllBytes(Here("got", "large"))));
            queue.Retry(up);
            queue.Retry(broken);
            await DoneAsync(up);
            await DoneAsync(broken);
            Assert.Equal(content, await files.ReadAsync(there, content.Length + 1, None));
            await NoTemporaryFilesAsync(files, folder);
        }).WaitAsync(Patience);
    }
}
