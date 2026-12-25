using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Tests;

/// <summary>
/// Files through a real server's shell, as the user who logs in and as root through sudo. Opt-in like
/// <see cref="SshdIntegrationTests"/>, and the server has to let the user of ELIO_TEST_SSHD use sudo with that password.
/// Every test works in a folder of its own below that user's home, which it removes whatever came of it.
/// </summary>
public sealed class ShellSshdIntegrationTests : TempDataDirectoryTest
{
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    internal static SshdTarget Target => SshdTarget.FromEnvironment()!;

    // The key is trusted on first use: what that is worth is tested in SshdIntegrationTests.
    internal static Task<ShellConnection> ConnectAsync(ShellSudo? sudo, LsForm? form = null, int stretchBlocks = 256) =>
        ShellConnection.ConnectAsync([Target.Endpoint()], (_, _) => true, sudo, form, stretchBlocks, CancellationToken.None).WaitAsync(Patience);

    internal static ShellSudo Root()
    {
        var sudo = new ShellSudo("root");
        sudo.UsePassword(Target.Password);
        return sudo;
    }

    // Runs something as the login user in a session of its own, to see from outside what was done.
    internal static async Task<string> OutsideAsync(string command)
    {
        CommandResult result = await SshCommandRunner.RunAsync([Target.Endpoint()], command, (_, _) => true, CancellationToken.None).WaitAsync(Patience);
        Assert.True(result.ExitCode == 0, $"{command}: {result.Failure} {result.Error}");
        return result.Output;
    }

    /// <summary>A folder for one test, made by whoever the connection works as, and gone afterwards.</summary>
    internal static async Task InOwnFolderAsync(ShellConnection files, Func<string, Task> test)
    {
        using ShellConnection login = await ConnectAsync(null);
        string home = (await login.OpenAsync(CancellationToken.None).WaitAsync(Patience)).StartPath;
        string folder = RemotePath.Combine(home, "elio-shell-" + Guid.NewGuid().ToString("N"));
        await files.CreateDirectoryAsync(folder, CancellationToken.None).WaitAsync(Patience);
        try
        {
            await test(folder);
        }
        finally
        {
            // Through a connection of its own: the test may have broken the other one.
            using ShellConnection root = await ConnectAsync(Root());
            await root.DeleteAsync(folder, folderWithContents: true, CancellationToken.None).WaitAsync(Patience);
            Assert.Null(await root.StatAsync(folder, CancellationToken.None).WaitAsync(Patience));
        }
    }

    // What an upload keeps while it runs, wherever that is. It goes a moment after the connection does.
    internal static async Task NoTemporaryFilesAsync(ShellConnection files, string folder)
    {
        for (int attempt = 0; ; attempt++)
        {
            string left = await OutsideAsync("ls -A \"${TMPDIR:-/tmp}\" | grep -E '^(elio-upload|[.]eliopart)[.]' || true");
            ShellListing beside = await files.ListAsync(folder, CancellationToken.None).WaitAsync(Patience);
            if (left.Length == 0 && !beside.Entries.Any(e => e.Name.StartsWith(".eliopart", StringComparison.Ordinal))) return;

            Assert.True(attempt < 40, "Left behind: " + left + string.Join(", ", beside.Entries.Select(e => e.Name)));
            await Task.Delay(250);
        }
    }

    private static readonly string[] OddNames =
    [
        "-rf", "--", " spaces ", "it's", "'", "\"double\"", "$(touch pwned)", "`touch pwned`", "'; touch pwned; '", "a;touch pwned", "$HOME", "*", "%s", "x -> y",
        @"back\slash\", "tab\there", "esc\u001b[31m", "日本語 😀", "été", "ete\u0301", "...", ".hidden",
    ];

    // Everything a file source does, on names that would do something else if they were ever read as part of a command.
    private static async Task DoEverythingAsync(ShellConnection files, string folder)
    {
        CancellationToken none = CancellationToken.None;
        byte[] content = Encoding.UTF8.GetBytes("inside");
        for (int i = 0; i < OddNames.Length; i++)
        {
            string path = RemotePath.Combine(folder, OddNames[i]);
            if (i % 2 == 0) await files.CreateFileAsync(path, none);
            byte[] own = [.. content, .. new byte[i]];
            await files.WriteAsync(path, own, none);
            Assert.Equal(own, await files.ReadAsync(path, 1000, none));
            Assert.Equal("in", Encoding.UTF8.GetString(await files.ReadAsync(path, 2, none)));
        }

        // Taken names are left alone.
        await Assert.ThrowsAsync<IOException>(() => files.CreateFileAsync(RemotePath.Combine(folder, "-rf"), none));
        await Assert.ThrowsAsync<IOException>(() => files.CreateDirectoryAsync(RemotePath.Combine(folder, "-rf"), none));
        await Assert.ThrowsAsync<IOException>(() => files.MoveAsync(RemotePath.Combine(folder, "-rf"), RemotePath.Combine(folder, "it's"), none));

        ShellListing listing = await files.ListAsync(folder, none);
        Assert.Equal(0, listing.NotShown);
        Assert.Equal(OddNames.Order(StringComparer.Ordinal), listing.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        for (int i = 0; i < OddNames.Length; i++)
        {
            RemoteEntry entry = listing.Entries.Single(e => e.Name == OddNames[i]);
            Assert.Equal(content.Length + i, entry.Size);
            Assert.InRange(entry.ModifiedUtc, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));

            ShellStat? stat = await files.StatAsync(entry.FullPath, none);
            Assert.Equal((entry.Size, false), (stat!.Value.Size, stat.Value.IsDirectory));

            await files.ChangeModeAsync(entry.FullPath, 0b110_100_000, none);
            await files.MoveAsync(entry.FullPath, entry.FullPath + "'2", none);
        }

        listing = await files.ListAsync(folder, none);
        Assert.Equal(OddNames.Select(n => n + "'2").Order(StringComparer.Ordinal), listing.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.All(listing.Entries, e => Assert.Equal("rw-r-----", e.Permissions));

        // Folders of these names, one inside the other, and then everything again.
        string deep = folder;
        foreach (string name in OddNames.Take(12))
        {
            deep = RemotePath.Combine(deep, name);
            await files.CreateDirectoryAsync(deep, none);
        }

        await files.WriteAsync(RemotePath.Combine(deep, "x"), content, none);
        Assert.Equal("x", Assert.Single((await files.ListAsync(deep, none)).Entries).Name);
        await Assert.ThrowsAsync<IOException>(() => files.DeleteAsync(RemotePath.Combine(folder, OddNames[0]), folderWithContents: false, none));
        await files.DeleteAsync(RemotePath.Combine(folder, OddNames[0]), folderWithContents: true, none);
        foreach (string name in OddNames) await files.DeleteAsync(RemotePath.Combine(folder, name + "'2"), folderWithContents: false, none);

        listing = await files.ListAsync(folder, none);
        Assert.Empty(listing.Entries);
        Assert.Equal(0, listing.NotShown);
        await NoTemporaryFilesAsync(files, folder);
    }

    [SshdFact]
    public async Task AsTheLoginUser_EverythingWorksOnOddNames()
    {
        using ShellConnection files = await ConnectAsync(null);
        ShellFacts facts = await files.OpenAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(Target.User, facts.User);
        Assert.Null(files.SudoUser);
        await InOwnFolderAsync(files, folder => DoEverythingAsync(files, folder)).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task AsRoot_EverythingWorksOnOddNames_InAFolderTheLoginUserMayNotRead()
    {
        using ShellConnection files = await ConnectAsync(Root());
        ShellFacts facts = await files.OpenAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(("root", "/root"), (facts.User, facts.StartPath));

        await InOwnFolderAsync(files, async folder =>
        {
            await files.ChangeModeAsync(folder, 0b111_000_000, CancellationToken.None);
            using ShellConnection login = await ConnectAsync(null);
            await Assert.ThrowsAsync<IOException>(() => login.ListAsync(folder, CancellationToken.None).WaitAsync(Patience));

            await DoEverythingAsync(files, folder);
            Assert.StartsWith("drwx------ 0 0 ", await OutsideAsync($"ls -ldn {PosixQuote.Single(folder)} | awk '{{print $1, $3, $4, \"\"}}'"), StringComparison.Ordinal);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task NamesThatCannotBeTold_AreCountedAndLeftAlone()
    {
        using ShellConnection files = await ConnectAsync(null);
        await InOwnFolderAsync(files, async folder =>
        {
            // A line break with a made-up line after it, a carriage return, and bytes that are not UTF-8.
            string there = "cd " + PosixQuote.Single(folder) + " && ";
            await OutsideAsync(there + @"printf 1234567 > plain && printf x > ""$(printf 'fake\n-rw-r--r--    1 0        0              999 2024-01-02 03:04:05 +0000 plain')"" && printf x > ""$(printf 'cr\rx')"" && printf x > ""$(printf 'bad\377')""");
            await OutsideAsync(there + "mkdir folder outside && ln -s folder to-folder && ln -s nowhere to-nothing && ln -s 'plain -> x' 'a -> b' && printf x > outside/keep && ln -s \"$PWD/outside\" folder/link");

            foreach (LsForm? form in new[] { null, LsForm.FullTime, LsForm.Posix })
            {
                using ShellConnection asked = await ConnectAsync(null, form);
                ShellListing listing = await asked.ListAsync(folder, CancellationToken.None).WaitAsync(Patience);
                Assert.Equal(3, listing.NotShown);
                Assert.Equal(["a -> b", "folder", "outside", "plain", "to-folder", "to-nothing"], listing.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
                Assert.Equal(7, listing.Entries.Single(e => e.Name == "plain").Size);
                Assert.True(listing.Entries.Single(e => e.Name == "to-folder") is { IsDirectory: true, IsSymbolicLink: true });
                Assert.True(listing.Entries.Single(e => e.Name == "to-nothing") is { IsDirectory: false, IsSymbolicLink: true });
            }

            // No such name can be made or asked for either.
            foreach (string name in new[] { "a\nb", "a\rb", "a\0b", "a" + '\ud83d', "..", "." })
            {
                await Assert.ThrowsAsync<IOException>(() => files.CreateFileAsync(RemotePath.Combine(folder, name), CancellationToken.None));
                await Assert.ThrowsAsync<IOException>(() => files.DeleteAsync(RemotePath.Combine(folder, name), true, CancellationToken.None));
                await Assert.ThrowsAsync<IOException>(() => files.ListAsync(RemotePath.Combine(folder, name), CancellationToken.None));
            }

            // Deleting a folder takes the link in it and not what the link leads to.
            await files.DeleteAsync(RemotePath.Combine(folder, "folder"), folderWithContents: true, CancellationToken.None);
            Assert.Equal("keep\n", await OutsideAsync(there + "ls outside"));
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public Task AsTheLoginUser_ContentArrivesAsItWas() => ContentArrivesAsItWasAsync(null);

    [SshdFact]
    public Task AsRoot_ContentArrivesAsItWas() => ContentArrivesAsItWasAsync(Root());

    private static async Task ContentArrivesAsItWasAsync(ShellSudo? sudo)
    {
        // Read in stretches of three blocks, so that a stretch ends in the middle of this and one at its end.
        using ShellConnection files = await ConnectAsync(sudo, stretchBlocks: 3);
        await InOwnFolderAsync(files, async folder =>
        {
            byte[] everyByte = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            byte[] large = new byte[(5 * 1024 * 1024) + 12345];
            new Random(5).NextBytes(large);
            foreach (byte[] content in new[] { everyByte, [], [0], "\n"u8.ToArray(), new byte[ShellConnection.Block * 3], large })
            {
                string path = RemotePath.Combine(folder, "content " + content.Length);
                long sent = 0, received = 0;
                using (var source = new MemoryStream(content))
                    await files.UploadAsync(source, content.Length, path, n => Interlocked.Add(ref sent, n), null, CancellationToken.None);

                Assert.Equal(content.Length, sent);
                Assert.Equal(content.Length, (await files.StatAsync(path, CancellationToken.None))!.Value.Size);

                // Counted by the server as well, and read back.
                var target = new MemoryStream();
                ShellStat read = await files.DownloadAsync(path, target, n => received += n, null, CancellationToken.None);
                Assert.Equal((content.Length, content.Length), (received, read.Size));
                Assert.InRange(read.ModifiedUtc, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), Convert.ToHexString(SHA256.HashData(target.ToArray())));

                CommandResult hash = await files.RunCommandAsync("sha256sum < " + PosixQuote.Single(path), CancellationToken.None);
                Assert.StartsWith(Convert.ToHexString(SHA256.HashData(content)), hash.Output, StringComparison.OrdinalIgnoreCase);
            }

            // What the system makes up as it is read is listed as empty, and is not, or as longer than it is. The last one
            // has nothing in it at all.
            foreach (string path in new[] { "/proc/version", "/proc/kallsyms", "/sys/class/net/lo/mtu", "/sys/class/net/lo/ifalias" })
            {
                var made = new MemoryStream();
                await files.DownloadAsync(path, made, static _ => { }, null, CancellationToken.None);
                CommandResult hash = await files.RunCommandAsync("sha256sum < " + path, CancellationToken.None);
                Assert.Equal(!path.EndsWith("ifalias", StringComparison.Ordinal), made.Length > 0);
                Assert.StartsWith(Convert.ToHexString(SHA256.HashData(made.ToArray())), hash.Output, StringComparison.OrdinalIgnoreCase);
            }

            await NoTemporaryFilesAsync(files, folder);
        }).WaitAsync(Patience);
    }

    // Tells how much there is of what is written to it, each time there is more.
    private sealed class WatchedStream(Action<long> arrived) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            arrived(Length);
        }
    }

    // A file is read in stretches here, each by a command that opens it anew, and it is another one before the second or
    // while the last is on its way.
    [SshdTheory]
    [InlineData("mv same file")]
    [InlineData("mv longer file")]
    [InlineData("mv shorter file")]
    [InlineData("cat same > file")]
    [InlineData("cat longer > file")]
    [InlineData("cat shorter > file")]
    [InlineData("rm file && cp longer file")]
    [InlineData("rm file")]
    public async Task AFileThatBecomesAnotherOne_IsNeverPutTogetherFromBoth(string change)
    {
        using ShellConnection files = await ConnectAsync(null, stretchBlocks: 1);
        await InOwnFolderAsync(files, async folder =>
        {
            byte[] old = RandomNumberGenerator.GetBytes((ShellConnection.Block * 3) + 100);
            byte[] other = RandomNumberGenerator.GetBytes(ShellConnection.Block * 5);
            string path = RemotePath.Combine(folder, "file");
            foreach (int when in new[] { 1, old.Length })
            {
                await files.WriteAsync(RemotePath.Combine(folder, "same"), other[..old.Length], CancellationToken.None);
                await files.WriteAsync(RemotePath.Combine(folder, "longer"), other, CancellationToken.None);
                await files.WriteAsync(RemotePath.Combine(folder, "shorter"), other[..(ShellConnection.Block * 2)], CancellationToken.None);
                await files.WriteAsync(path, old, CancellationToken.None);

                bool changed = false;
                using var target = new WatchedStream(length =>
                {
                    if (changed || length < when) return;
                    changed = true;
                    OutsideAsync($"cd {PosixQuote.Single(folder)} && {change}").GetAwaiter().GetResult();
                });
                await Assert.ThrowsAsync<IOException>(() => files.DownloadAsync(path, target, static _ => { }, null, CancellationToken.None));
                Assert.True(changed);

                // Tried again, it is the new one.
                if (await files.StatAsync(path, CancellationToken.None) is not ShellStat stat) continue;
                using var again = new MemoryStream();
                Assert.Equal(stat, await files.DownloadAsync(path, again, static _ => { }, null, CancellationToken.None));
                Assert.Equal(other[..(int)stat.Size], again.ToArray());
            }
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task ALogThatGrowsAsFastAsItIsRead_EndsWithWhatItHadWhenItWasOpened()
    {
        using ShellConnection files = await ConnectAsync(null, stretchBlocks: 1);
        await InOwnFolderAsync(files, async folder =>
        {
            byte[] log = RandomNumberGenerator.GetBytes((ShellConnection.Block * 2) + 1234);
            string path = RemotePath.Combine(folder, "log");
            await files.WriteAsync(path, log, CancellationToken.None);
            await files.WriteAsync(RemotePath.Combine(folder, "more"), new byte[ShellConnection.Block * 2], CancellationToken.None);

            long seen = 0;
            using var target = new WatchedStream(length =>
            {
                if (length - seen < ShellConnection.Block / 2) return;
                seen = length;
                OutsideAsync($"cd {PosixQuote.Single(folder)} && cat more >> log").GetAwaiter().GetResult();
            });
            Assert.Equal(log.Length, (await files.DownloadAsync(path, target, static _ => { }, null, CancellationToken.None)).Size);
            Assert.Equal(log, target.ToArray());
            Assert.True((await files.StatAsync(path, CancellationToken.None))!.Value.Size > log.Length * 2);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task WritingAsRoot_KeepsTheOwnerAndPermissionsOfAFile()
    {
        using ShellConnection login = await ConnectAsync(null);
        using ShellConnection root = await ConnectAsync(Root());
        await InOwnFolderAsync(login, async folder =>
        {
            string theirs = RemotePath.Combine(folder, "theirs");
            string link = RemotePath.Combine(folder, "link");
            string nowhere = RemotePath.Combine(folder, "nowhere");
            await login.WriteAsync(theirs, "before"u8.ToArray(), CancellationToken.None);
            await login.ChangeModeAsync(theirs, 0b110_000_100, CancellationToken.None);
            await OutsideAsync($"ln -s theirs {PosixQuote.Single(link)} && ln -s made {PosixQuote.Single(nowhere)}");

            await root.WriteAsync(theirs, "after"u8.ToArray(), CancellationToken.None);
            await root.WriteAsync(link, "through the link"u8.ToArray(), CancellationToken.None);
            await root.WriteAsync(RemotePath.Combine(folder, "new"), "x"u8.ToArray(), CancellationToken.None);

            Assert.Equal("through the link", Encoding.UTF8.GetString(await login.ReadAsync(theirs, 100, CancellationToken.None)));
            string listed = await OutsideAsync($"cd {PosixQuote.Single(folder)} && ls -ln | awk 'NR > 1 {{print $1, $3, $4, $9}}' && id -u && id -g");
            string[] lines = listed.Split('\n');
            (string user, string group) = (lines[^3], lines[^2]);
            Assert.Contains($"-rw----r-- {user} {group} theirs", lines);
            Assert.Contains("-rw-r--r-- 0 0 new", lines);

            // A link that leads nowhere is not written through: as root, it could make a file anywhere.
            await Assert.ThrowsAsync<IOException>(() => root.WriteAsync(nowhere, "x"u8.ToArray(), CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => root.WriteAsync(RemotePath.Combine(folder, "no folder/new"), "x"u8.ToArray(), CancellationToken.None));
            Assert.Equal(["link", "new", "nowhere", "theirs"], (await login.ListAsync(folder, CancellationToken.None)).Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
            await NoTemporaryFilesAsync(login, folder);
        }).WaitAsync(Patience);
    }

    /// <summary>
    /// The SSH library has no type for a server without SFTP, only its words for it, and the files pane offers the shell
    /// by those words. So a real server says it here in both ways there are, and an SSH library that words it differently
    /// one day fails this.
    /// </summary>
    [SshdFact]
    public async Task AServerWithoutSftp_IsToldFromWhatTheSshLibrarySays()
    {
        using ShellConnection files = await ConnectAsync(null);
        await InOwnFolderAsync(files, async folder =>
        {
            string key = await OutsideAsync($"cd {PosixQuote.Single(folder)} && ssh-keygen -q -t ed25519 -N '' -f host && ssh-keygen -q -t ed25519 -N '' -f user && cat user");

            // One that knows of no SFTP, and one where the program meant to serve it is not there.
            foreach ((string sftp, string words) in new[] { ("# none", "Subsystem 'sftp' could not be executed."), ("Subsystem sftp /no/such/program", "Channel was closed.") })
            {
                string setup = $"HostKey {folder}/host\nAuthorizedKeysFile {folder}/user.pub\nStrictModes no\nUsePAM no\nPidFile none\n{sftp}\n";
                await files.WriteAsync(RemotePath.Combine(folder, "setup"), Encoding.UTF8.GetBytes(setup), CancellationToken.None);

                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Task serving = ServeOneAsync(listener, $"PATH=$PATH:/usr/sbin; exec \"$(command -v sshd || command -v sshd.pam)\" -i -e -f {PosixQuote.Single(folder + "/setup")}");
                var server = new SshEndpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Target.User, PrivateKeyText: key);
                var missing = await Assert.ThrowsAsync<SftpMissingException>(() => SftpConnection.ConnectAsync([server], (_, _) => true, CancellationToken.None));
                Assert.Equal(words, missing.InnerException!.Message);
                await serving;
            }
        }).WaitAsync(Patience);
    }

    // Joins the first connection to a port of this computer to a command on the server. With an sshd that talks over its
    // input and output, that is a server set up as a test wants it, for the one connection: it opens no port there, and
    // ends with the channel.
    private static async Task ServeOneAsync(TcpListener listener, string commandLine)
    {
        using TcpClient caller = await listener.AcceptTcpClientAsync();
        using var client = new SshClient(Target.Host, Target.Port, Target.User, Target.Password);
        await client.ConnectAsync(CancellationToken.None);
        using SshCommand command = client.CreateCommand(commandLine);
        Task running = command.ExecuteAsync();
        NetworkStream network = caller.GetStream();
        Task there = Task.Run(() =>
        {
            using Stream input = command.CreateInputStream();
            Join(network, input);
        });
        await Task.Run(() => Join(command.OutputStream, network));
        caller.Close();
        await there;
        await running;
    }

    private static void Join(Stream from, Stream to)
    {
        try
        {
            from.CopyTo(to);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // One end is gone, which is how it is over.
        }
    }

    // Gives its first half, and the rest once it is told to.
    private sealed class HeldStream(byte[] content, Task goOn) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position > 0) goOn.Wait(Patience);
            return base.Read(buffer, offset, Math.Min(count, (int)Length / 2));
        }
    }

    [SshdFact]
    public Task AsTheLoginUser_ANewFileArrivesWithItsPermissions() => ANewFileArrivesWithItsPermissionsAsync(null);

    [SshdFact]
    public Task AsRoot_ANewFileArrivesWithItsPermissions() => ANewFileArrivesWithItsPermissionsAsync(Root());

    private static async Task ANewFileArrivesWithItsPermissionsAsync(ShellSudo? sudo)
    {
        using ShellConnection files = await ConnectAsync(sudo);
        await InOwnFolderAsync(files, async folder =>
        {
            async Task<string> UploadAsync(string name, byte[] content, int? mode)
            {
                string path = RemotePath.Combine(folder, name);
                int before = files.Commands;
                using var source = new MemoryStream(content);
                await files.UploadAsync(source, content.Length, path, static _ => { }, null, CancellationToken.None, mode);

                // They go with the upload. Nothing is run after it that would set them.
                Assert.Equal(sudo is null ? 1 : content.Length == 0 ? 2 : 3, files.Commands - before);
                Assert.Equal(content, await files.ReadAsync(path, 1000, CancellationToken.None));
                return (await files.ListAsync(folder, CancellationToken.None)).Entries.Single(e => e.Name == name).Permissions;
            }

            byte[] text = "some text"u8.ToArray();
            Assert.Equal("rw-------", await UploadAsync("private", text, 0b110_000_000));
            Assert.Equal("rwxr-x--x", await UploadAsync("program", text, 0b111_101_001));
            Assert.Equal("rw-r-----", await UploadAsync("empty", [], 0b110_100_000));
            Assert.Equal("rw-r--r--", await UploadAsync("usual", text, null));

            // A file that is there keeps what it has, whatever comes with the new content.
            Assert.Equal("rw-r--r--", await UploadAsync("usual", "other text"u8.ToArray(), 0b110_000_000));
            Assert.Equal("rw-------", await UploadAsync("private", "other text"u8.ToArray(), 0b111_111_111));
            Assert.Equal("rw-------", await UploadAsync("private", [], null));

            // In the middle of the upload, nothing of it can be read by anybody else, and its name is not there yet.
            var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var held = new HeldStream(new byte[1000], goOn.Task);
            Task arriving = files.UploadAsync(held, 1000, RemotePath.Combine(folder, "held"), static _ => { }, null, CancellationToken.None, 0b110_100_100);
            string half = string.Empty;
            for (int attempt = 0; attempt < 100 && !half.Contains(" 500 ", StringComparison.Ordinal) && !half.Contains(" 501 ", StringComparison.Ordinal); attempt++)
            {
                await Task.Delay(50);
                half = (await files.RunCommandAsync($"cd {PosixQuote.Single(folder)} && ls -lnA . \"${{TMPDIR:-/tmp}}\" | grep -E ' ([.]eliopart|elio-upload)[.]'; ls -d held", CancellationToken.None)).Output;
            }

            Assert.All(half.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.StartsWith("-rw------- ", line, StringComparison.Ordinal));
            Assert.Contains(sudo is null ? " 500 " : " 501 ", half, StringComparison.Ordinal);
            goOn.SetResult();
            await arriving;
            Assert.Equal("rw-r--r--", (await files.ListAsync(folder, CancellationToken.None)).Entries.Single(e => e.Name == "held").Permissions);
            await NoTemporaryFilesAsync(files, folder);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public Task AsTheLoginUser_AnUploadThatEndsEarly_LeavesTheFileAndNothingElse() => AnUploadThatEndsEarlyAsync(null);

    [SshdFact]
    public Task AsRoot_AnUploadThatEndsEarly_LeavesTheFileAndNothingElse() => AnUploadThatEndsEarlyAsync(Root());

    private static async Task AnUploadThatEndsEarlyAsync(ShellSudo? sudo)
    {
        using ShellConnection files = await ConnectAsync(sudo);
        await InOwnFolderAsync(files, async folder =>
        {
            string path = RemotePath.Combine(folder, "file");
            await files.WriteAsync(path, "as it was"u8.ToArray(), CancellationToken.None);
            byte[] content = new byte[4 * 1024 * 1024];

            // Slow enough to be caught in the middle. "Some" comes once part of it is on its way.
            async Task Upload(ShellConnection through, TaskCompletionSource some, CancellationToken cancellation)
            {
                using var source = new MemoryStream(content);
                long sent = 0;
                await through.UploadAsync(source, content.Length, path, n =>
                {
                    if ((sent += n) > 200_000) some.TrySetResult();
                }, [new TransferThrottle { BytesPerSecond = 1024 * 1024 }], cancellation);
            }

            // Stopped by the user.
            using (var stop = new CancellationTokenSource())
            {
                var some = new TaskCompletionSource();
                Task stopped = Upload(files, some, stop.Token);
                await some.Task;
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
                await NoTemporaryFilesAsync(files, folder);
            }

            // The connection goes in the middle, as it does when this app is ended.
            using (ShellConnection doomed = await ConnectAsync(sudo is null ? null : Root()))
            {
                var some = new TaskCompletionSource();
                Task broken = Upload(doomed, some, CancellationToken.None);
                await some.Task;
                doomed.Dispose();
                await Assert.ThrowsAnyAsync<Exception>(() => broken);
                await NoTemporaryFilesAsync(files, folder);
            }

            // The file here got shorter while it was being sent.
            using (var source = new MemoryStream(new byte[1000]))
                await Assert.ThrowsAsync<IOException>(() => files.UploadAsync(source, 2000, path, static _ => { }, null, CancellationToken.None));

            await NoTemporaryFilesAsync(files, folder);
            Assert.Equal("as it was", Encoding.UTF8.GetString(await files.ReadAsync(path, 100, CancellationToken.None)));
            Assert.Equal("file", Assert.Single((await files.ListAsync(folder, CancellationToken.None)).Entries).Name);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task ThePassword_IsOnlySentWhenThereIsOne_AndAWrongOneOnce()
    {
        var sudo = new ShellSudo("root");
        using ShellConnection files = await ConnectAsync(sudo);
        async Task<ShellFailure> OpenAsync() => (await Assert.ThrowsAsync<ShellFilesException>(() => files.OpenAsync(CancellationToken.None).WaitAsync(Patience))).Kind;

        // Without a password it is only found out that one is needed, by a command that cannot ask for it.
        Assert.Equal(ShellFailure.SudoPasswordNeeded, await OpenAsync());
        Assert.Equal(1, files.Commands);

        string wrong = "wrong-" + Guid.NewGuid().ToString("N");
        sudo.UsePassword(wrong);
        Assert.Equal(ShellFailure.SudoPasswordWrong, await OpenAsync());
        Assert.Equal(2, files.Commands);

        // Whoever asks from here on is told the same without another word to the server.
        Assert.Equal(ShellFailure.SudoPasswordWrong, await OpenAsync());
        ShellFilesException refused = await Assert.ThrowsAsync<ShellFilesException>(() => files.ListAsync("/", CancellationToken.None).WaitAsync(Patience));
        Assert.Equal(ShellFailure.SudoPasswordWrong, refused.Kind);
        Assert.DoesNotContain(wrong, refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, files.Commands);

        sudo.UsePassword(Target.Password);
        Assert.Equal("root", (await files.OpenAsync(CancellationToken.None).WaitAsync(Patience)).User);
        Assert.Equal(3, files.Commands);
    }

    [SshdFact]
    public async Task APasswordThatWasSentWhenTheConnectionBroke_IsNotSentAgain()
    {
        var sudo = new ShellSudo("root");
        sudo.UsePassword("wrong-" + Guid.NewGuid().ToString("N"));
        using (ShellConnection doomed = await ConnectAsync(sudo))
        {
            Task opening = doomed.OpenAsync(CancellationToken.None);
            SpinWait.SpinUntil(() => doomed.Commands >= 2 || opening.IsCompleted, Patience);
            doomed.Dispose();
            await Assert.ThrowsAnyAsync<Exception>(() => opening.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        // Whether or not sudo got to say what it makes of it, the user is asked. Only the command that sends none was run.
        using ShellConnection files = await ConnectAsync(sudo);
        ShellFilesException asked = await Assert.ThrowsAsync<ShellFilesException>(() => files.OpenAsync(CancellationToken.None).WaitAsync(Patience));
        Assert.True(asked.Kind is ShellFailure.SudoPasswordNeeded or ShellFailure.SudoPasswordWrong, asked.ToString());
        Assert.Equal(1, files.Commands);

        sudo.UsePassword(Target.Password);
        Assert.Equal("root", (await files.OpenAsync(CancellationToken.None).WaitAsync(Patience)).User);
    }

    [SshdFact]
    public async Task AnotherUser_IsWorkedAs_AndOneThatIsNotThereIsSaid()
    {
        var nobody = new ShellSudo("nobody");
        nobody.UsePassword(Target.Password);
        using ShellConnection files = await ConnectAsync(nobody);
        Assert.Equal("nobody", (await files.OpenAsync(CancellationToken.None).WaitAsync(Patience)).User);
        await Assert.ThrowsAsync<IOException>(() => files.ListAsync("/root", CancellationToken.None).WaitAsync(Patience));

        // This user may not read the folder an upload is first kept in, and does not have to.
        string path = "/tmp/elio-shell-" + Guid.NewGuid().ToString("N");
        await files.WriteAsync(path, "x"u8.ToArray(), CancellationToken.None).WaitAsync(Patience);
        Assert.Equal("nobody\n", await OutsideAsync($"ls -l {PosixQuote.Single(path)} | awk '{{print $3}}'"));
        await files.DeleteAsync(path, false, CancellationToken.None).WaitAsync(Patience);

        var missing = new ShellSudo("no-such-user");
        missing.UsePassword(Target.Password);
        using ShellConnection none = await ConnectAsync(missing);
        Assert.Equal(ShellFailure.SudoUnknownUser, (await Assert.ThrowsAsync<ShellFilesException>(() => none.OpenAsync(CancellationToken.None).WaitAsync(Patience))).Kind);
    }

    [SshdFact]
    public async Task ClosingTheConnection_EndsWhatStillRunsOnIt()
    {
        ShellConnection files = await ConnectAsync(null);
        await files.OpenAsync(CancellationToken.None).WaitAsync(Patience);
        Task running = files.RunCommandAsync("sleep 5", CancellationToken.None);
        SpinWait.SpinUntil(() => files.Commands >= 2, Patience);
        files.Dispose();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<IOException>(() => running.WaitAsync(Patience));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() => files.ListAsync("/", CancellationToken.None).WaitAsync(Patience));
    }

    [SshdFact]
    public async Task ACommandThatEndsWhileItIsSentTo_DoesNotEndTheConnection()
    {
        // Anything sent on a channel after it was closed makes OpenSSH end the whole connection, and with it everything
        // else that runs over it. A command that ends by itself while its input is still on the way is where that can happen.
        using SshChain chain = await SshChain.OpenAsync([Target.Endpoint()], (_, _) => true, CancellationToken.None).WaitAsync(Patience);
        byte[] piece = new byte[100_000];
        await Parallel.ForEachAsync(Enumerable.Range(0, 300), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (i, cancellation) =>
        {
            using Renci.SshNet.SshCommand command = chain.Last.CreateCommand(i % 2 == 0 ? "exit 3" : "head -c 150000 > /dev/null; exit 3");
            Task done = command.ExecuteAsync(cancellation);
            await Task.Run(() =>
            {
                try
                {
                    using Stream input = command.CreateInputStream();
                    if (i % 2 == 0) input.Write(piece, 0, 1);
                    else for (int n = 0; n < 20 && !done.IsCompleted; n++) input.Write(piece, 0, piece.Length);
                    Thread.SpinWait(i * 500);
                }
                catch (InvalidOperationException)
                {
                    // It had ended before there was an input to speak of.
                }
            }, cancellation);
            await done;
            Assert.Equal(3, command.ExitStatus);
        }).WaitAsync(Patience);
        Assert.True(chain.Last.IsConnected);
    }

    [SshdFact]
    public async Task ACommandCancelledAsItEnds_DoesNotEndTheConnection()
    {
        // The same goes for the signal that a cancelled command is sent. The server says how a command ended right before it
        // closes the channel, so whoever cancels a moment after hearing that does so just as the channel is closed.
        using SshChain chain = await SshChain.OpenAsync([Target.Endpoint()], (_, _) => true, CancellationToken.None).WaitAsync(Patience);
        await Parallel.ForEachAsync(Enumerable.Range(0, 300), new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (i, _) =>
        {
            using Renci.SshNet.SshCommand command = chain.Last.CreateCommand("exit 3");
            Task done = command.ExecuteAsync(CancellationToken.None);
            while (command.ExitStatus is null && !done.IsCompleted) Thread.SpinWait(1);
            Thread.SpinWait(i * 10);
            command.CancelAsync();

            // Which of the two came first is left to chance.
            if (await Record.ExceptionAsync(() => done) is Exception ended) Assert.IsAssignableFrom<OperationCanceledException>(ended);
            Assert.Equal(3, command.ExitStatus);
        }).WaitAsync(Patience);

        // The server may not have come to the last signal yet. It has once it answers this.
        using Renci.SshNet.SshCommand another = chain.Last.CreateCommand("exit 4");
        await another.ExecuteAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(4, another.ExitStatus);
    }

    [SshdFact]
    public async Task ManyThingsAtOnce_AllGetDone()
    {
        using ShellConnection files = await ConnectAsync(Root());
        await InOwnFolderAsync(files, async folder =>
        {
            // More uploads than may wait at once, each of which needs a second command while its first one waits.
            Task[] uploads = Enumerable.Range(0, 8).Select(i => files.WriteAsync(RemotePath.Combine(folder, "file " + i), new byte[i * 1000], CancellationToken.None)).ToArray();
            Task[] listings = Enumerable.Range(0, 12).Select(_ => (Task)files.ListAsync("/etc", CancellationToken.None)).ToArray();
            await Task.WhenAll([.. uploads, .. listings]);

            ShellListing listing = await files.ListAsync(folder, CancellationToken.None);
            Assert.Equal(Enumerable.Range(0, 8).Select(i => i * 1000L), listing.Entries.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => e.Size));
            await NoTemporaryFilesAsync(files, folder);
        }).WaitAsync(Patience);
    }

    [SshdFact]
    public async Task ThePassword_IsLeftInNoFile()
    {
        using ShellConnection files = await ConnectAsync(Root());
        await InOwnFolderAsync(files, async folder =>
        {
            await files.WriteAsync(RemotePath.Combine(folder, "file"), "content"u8.ToArray(), CancellationToken.None);
            await files.WriteAsync(RemotePath.Combine(folder, "empty"), [], CancellationToken.None);
            Assert.Equal("content", Encoding.UTF8.GetString(await files.ReadAsync(RemotePath.Combine(folder, "file"), 100, CancellationToken.None)));
            Assert.Equal(1, (await files.RunCommandAsync("read line; echo \"got: $line\"; exit 1", CancellationToken.None)).ExitCode);

            // Looked for with every character in brackets: the search would otherwise put the password into a command
            // line itself, and sudo writes those down. The file proves that it finds what is there.
            string pattern = string.Concat(Target.Password.Select(c => c switch { '^' => @"\^", '\\' => @"[\\]", _ => $"[{c}]" }));
            await files.WriteAsync(RemotePath.Combine(folder, "proof"), Encoding.UTF8.GetBytes("before " + Target.Password + " after"), CancellationToken.None);
            string home = RemotePath.Parent(folder);
            CommandResult found = await files.RunCommandAsync($"grep -rl -- {PosixQuote.Single(pattern)} {PosixQuote.Single(home)} /tmp /var/tmp /var/log /root 2>/dev/null", CancellationToken.None);
            Assert.Equal(RemotePath.Combine(folder, "proof") + "\n", found.Output);
        }).WaitAsync(Patience);
    }
}
