using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Tests;

/// <summary>
/// A real sshd to test against, named by ELIO_TEST_SSHD as host:port:user:password (the password may itself hold
/// colons). The workflow in .github/workflows/integration.yml starts one in a container and sets it.
/// </summary>
internal sealed record SshdTarget(string Host, int Port, string User, string Password)
{
    public const string Variable = "ELIO_TEST_SSHD";

    public static SshdTarget? FromEnvironment() => Parse(Environment.GetEnvironmentVariable(Variable));

    public static SshdTarget? Parse(string? named)
    {
        string[] parts = (named ?? string.Empty).Split(':', 4);
        return parts.Length == 4 && int.TryParse(parts[1], out int port) && parts[0].Length > 0 && parts[2].Length > 0
            ? new SshdTarget(parts[0], port, parts[2], parts[3])
            : null;
    }

    public SshEndpoint Endpoint(string? password = null) => new(Host, Port, User, password ?? Password);
}

/// <summary>Runs only when ELIO_TEST_SSHD names a server; skipped, and saying why, everywhere else.</summary>
internal sealed class SshdFactAttribute : FactAttribute
{
    public SshdFactAttribute()
    {
        if (SshdTarget.FromEnvironment() is null) Skip = $"Set {SshdTarget.Variable}=host:port:user:password to run this against a real sshd.";
    }
}

/// <summary>The same for a test that runs several times.</summary>
internal sealed class SshdTheoryAttribute : TheoryAttribute
{
    public SshdTheoryAttribute() => Skip = new SshdFactAttribute().Skip;
}

/// <summary>
/// Connecting, trusting and refusing host keys, running commands and moving files against a real OpenSSH server.
/// Opt-in: these never run unless ELIO_TEST_SSHD is set, so the ordinary test run touches no network.
/// </summary>
public sealed class SshdIntegrationTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    /// <summary>Trusts a server's key the first time, as the app does after asking, and holds it to that key afterwards.</summary>
    private static HostKeyPolicy Pinned(KnownHosts known) => (endpoint, key) => known.Check(endpoint.Host, endpoint.Port, key.Fingerprint) switch
    {
        HostKeyStatus.Trusted => true,
        HostKeyStatus.Unknown => Trust(known, endpoint, key),
        _ => false,
    };

    private static bool Trust(KnownHosts known, SshEndpoint endpoint, HostKeyInfo key)
    {
        known.Trust(endpoint.Host, endpoint.Port, key.Algorithm, key.Fingerprint);
        return true;
    }

    private static Task<SftpConnection> ConnectFilesAsync(KnownHosts known) =>
        SftpConnection.ConnectAsync([Target.Endpoint()], Pinned(known), CancellationToken.None).WaitAsync(Patience);

    // A folder of its own on the server for one test, removed afterwards.
    private static async Task<string> RemoteFolderAsync(SftpConnection connection)
    {
        string folder = RemotePath.Combine(connection.HomeDirectory, "elio-test-" + Guid.NewGuid().ToString("N"));
        await connection.CreateDirectoryAsync(folder, CancellationToken.None);
        return folder;
    }

    private static void RemoveRemote(SftpConnection connection, string folder)
    {
        foreach (var entry in connection.Client.ListDirectory(folder))
        {
            if (entry.Name is "." or "..") continue;
            if (entry.IsDirectory) RemoveRemote(connection, entry.FullName);
            else connection.Client.DeleteFile(entry.FullName);
        }

        connection.Client.DeleteDirectory(folder);
    }

    // Without this, a variable written wrongly would quietly skip every test below and the run would still pass.
    [Fact]
    public void Variable_WhenSet_IsUnderstood()
    {
        if (Environment.GetEnvironmentVariable(SshdTarget.Variable) is { Length: > 0 } value)
            Assert.True(SshdTarget.FromEnvironment() is not null, $"{SshdTarget.Variable} is set but is not host:port:user:password: {value.Split(':')[0]}:...");
    }

    [SshdFact]
    public async Task Connect_TrustsTheKeyOnFirstUseAndAcceptsItAfterwards()
    {
        var known = new KnownHosts();

        CommandResult first = await SshCommandRunner.RunAsync([Target.Endpoint()], "echo hello", Pinned(known), CancellationToken.None).WaitAsync(Patience);
        string? pinned = known.Fingerprint(Target.Host, Target.Port);
        CommandResult second = await SshCommandRunner.RunAsync([Target.Endpoint()], "echo again", Pinned(new KnownHosts()), CancellationToken.None).WaitAsync(Patience);

        Assert.True(first.Succeeded, first.Failure);
        Assert.Equal("hello\n", first.Output);
        Assert.StartsWith("SHA256:", pinned, StringComparison.Ordinal);
        Assert.True(second.Succeeded, second.Failure);
        Assert.Equal(pinned, new KnownHosts().Fingerprint(Target.Host, Target.Port));
    }

    [SshdFact]
    public async Task Connect_ToAServerWhoseKeyChanged_IsRefusedBeforeLoggingIn()
    {
        var known = new KnownHosts();
        known.Trust(Target.Host, Target.Port, "ssh-ed25519", "SHA256:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('='));
        string pinned = known.Fingerprint(Target.Host, Target.Port)!;

        HostKeyRejectedException refused = await Assert.ThrowsAsync<HostKeyRejectedException>(() => ConnectFilesAsync(known));
        CommandResult command = await SshCommandRunner.RunAsync([Target.Endpoint()], "touch should-not-exist", Pinned(known), CancellationToken.None).WaitAsync(Patience);

        Assert.NotEqual(pinned, refused.Key.Fingerprint);
        Assert.False(command.Succeeded);
        Assert.Null(command.ExitCode);

        // The key that was trusted stays trusted: a changed key is never taken over quietly.
        Assert.Equal(pinned, new KnownHosts().Fingerprint(Target.Host, Target.Port));
    }

    [SshdFact]
    public async Task Connect_WithTheWrongPassword_IsALoginRefusal()
    {
        var known = new KnownHosts();

        await Assert.ThrowsAsync<LoginRefusedException>(() =>
            SftpConnection.ConnectAsync([Target.Endpoint("not the password " + Guid.NewGuid())], Pinned(known), CancellationToken.None).WaitAsync(Patience));
    }

    [SshdFact]
    public async Task Command_GivesItsExitCodeAndBothOutputs()
    {
        CommandResult result = await SshCommandRunner.RunAsync([Target.Endpoint()], "echo out; echo err >&2; exit 3", Pinned(new KnownHosts()), CancellationToken.None).WaitAsync(Patience);

        Assert.Null(result.Failure);
        Assert.Equal((3, "out\n", "err\n"), (result.ExitCode, result.Output, result.Error));
    }

    [SshdFact]
    public async Task Shell_RunsWhatIsTyped()
    {
        await using SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, Pinned(new KnownHosts()), null, CancellationToken.None).WaitAsync(Patience);

        await shell.WriteAsync("echo marker-$((6*7))\n"u8.ToArray(), CancellationToken.None);

        var seen = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var limit = new CancellationTokenSource(Patience);
        while (!seen.ToString().Contains("marker-42", StringComparison.Ordinal))
        {
            int count = await shell.ReadAsync(buffer, limit.Token);
            Assert.NotEqual(0, count);
            seen.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }
    }

    // What a shell opened with this terminal type finds in TERM.
    private static async Task<string> TermOfShellAsync(string? terminalType)
    {
        await using SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, Pinned(new KnownHosts()), null, new SshShellOptions(TerminalType: terminalType), CancellationToken.None).WaitAsync(Patience);

        // The sum keeps the line as it was typed, which the shell shows too, from being taken for the answer.
        // And a shell with no history file writes none when it ends, so the server is left as it was found.
        await shell.WriteAsync("unset HISTFILE; echo \"term-$((6*7))=[$TERM]\"\n"u8.ToArray(), CancellationToken.None);

        var seen = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var limit = new CancellationTokenSource(Patience);
        while (true)
        {
            var answer = System.Text.RegularExpressions.Regex.Match(seen.ToString(), @"term-42=\[([^\]]*)\]");
            if (answer.Success) return answer.Groups[1].Value;

            int count = await shell.ReadAsync(buffer, limit.Token);
            Assert.NotEqual(0, count);
            seen.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }
    }

    [SshdFact]
    public async Task Shell_IsToldTheTerminalTypeItsServerNames_AndTheUsualOneOtherwise()
    {
        Assert.Equal("xterm-256color", await TermOfShellAsync(null));
        Assert.Equal("vt220", await TermOfShellAsync("vt220"));

        // What is not a terminal's name never reaches the server.
        Assert.Equal("xterm-256color", await TermOfShellAsync("vt220\nexport INJECTED=1"));
    }

    [SshdFact]
    public async Task MoshStartCommand_WithATerminalType_IsReadByTheLoginShellAsAShellToStartWithThatName()
    {
        // The server has no mosh-server. A function of that name stands in for it and does what mosh-server does
        // with the words after its own: it runs them. The words before are the seven it is always given.
        string command = "mosh-server() { shift 7; \"$@\" -c 'echo \"TERM=[$TERM]\"'; }; " + MoshTransport.StartCommandFor("vt220");

        CommandResult result = await SshCommandRunner.RunAsync([Target.Endpoint()], command, Pinned(new KnownHosts()), CancellationToken.None).WaitAsync(Patience);

        Assert.True(result.Succeeded, result.Failure ?? result.Error);
        Assert.Contains("TERM=[vt220]", result.Output, StringComparison.Ordinal);
    }

    [SshdFact]
    public async Task Sftp_UploadAndDownload_GiveBackTheSameBytes()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(DataDirectory, "upload.bin");
        byte[] content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        File.WriteAllBytes(local, content);
        try
        {
            string remote = RemotePath.Combine(folder, "upload.bin");
            long sent = 0;
            await SftpCopy.UploadAsync(connection.Client, local, remote, _ => { }, n => Interlocked.Add(ref sent, n), CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(content.Length, sent);
            Assert.False(connection.Client.Exists(remote + SftpCopy.PartSuffix));

            string back = Path.Combine(DataDirectory, "download.bin");
            await SftpCopy.DownloadAsync(connection.Client, remote, back, DateTime.UtcNow, _ => { }, _ => { }, CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(content, File.ReadAllBytes(back));
            Assert.False(File.Exists(back + SftpCopy.PartSuffix));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task Sftp_UploadLeftHalfDone_IsResumedAndAWrongLeftoverStartedOver()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(DataDirectory, "big.bin");
        byte[] content = RandomNumberGenerator.GetBytes(12 * 1024 * 1024);
        File.WriteAllBytes(local, content);
        string remote = RemotePath.Combine(folder, "big.bin");
        try
        {
            // What a broken upload leaves: the first 8 MB under the temporary name.
            using (var part = new MemoryStream(content, 0, 8 * 1024 * 1024)) connection.Client.UploadFile(part, remote + SftpCopy.PartSuffix);

            long resumedAt = -1;
            await SftpCopy.UploadAsync(connection.Client, local, remote, at => resumedAt = at, _ => { }, CancellationToken.None).WaitAsync(Patience);

            Assert.InRange(resumedAt, 1, 8 * 1024 * 1024);
            using (var check = new MemoryStream())
            {
                connection.Client.DownloadFile(remote, check);
                Assert.Equal(content, check.ToArray());
            }

            // A leftover that does not match the file is not built on.
            byte[] wrong = RandomNumberGenerator.GetBytes(8 * 1024 * 1024);
            using (var part = new MemoryStream(wrong)) connection.Client.UploadFile(part, remote + SftpCopy.PartSuffix);
            resumedAt = -1;
            await SftpCopy.UploadAsync(connection.Client, local, remote, at => resumedAt = at, _ => { }, CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(0, resumedAt);
            using (var check = new MemoryStream())
            {
                connection.Client.DownloadFile(remote, check);
                Assert.Equal(content, check.ToArray());
            }
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task Sftp_UnfinishedUpload_IsReadableByItsOwnerOnly_AndTheWholeFileKeepsItsPermissions()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        SftpClient client = connection.Client;
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(DataDirectory, "secret.conf");
        byte[] content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        File.WriteAllBytes(local, content);
        string remote = RemotePath.Combine(folder, "secret.conf");
        string part = remote + SftpCopy.PartSuffix;
        try
        {
            using (var before = new MemoryStream([1, 2, 3])) client.UploadFile(before, remote);
            client.ChangePermissions(remote, 640);

            // Looked at from the outside while the bytes arrive, as anybody else on the server could.
            Assert.Equal(600, await WhileItArrivesAsync(add => SftpCopy.UploadAsync(client, local, remote, _ => { }, add, CancellationToken.None)));
            Assert.Equal(640, ModeOf(client, remote));

            // Saving a file from the editor goes the same way.
            await SftpCopy.WriteBytesAsync(client, remote, content, CancellationToken.None).WaitAsync(Patience);
            Assert.Equal(640, ModeOf(client, remote));

            // What a version of Elio from before this left there is closed first, and gone on with.
            using (var left = new MemoryStream(content)) client.UploadFile(left, part);
            client.ChangePermissions(part, 666);
            Assert.Equal(600, await WhileItArrivesAsync(add => SftpCopy.UploadAsync(client, local, remote, _ => { }, add, CancellationToken.None)));
            Assert.Equal(640, ModeOf(client, remote));

            // A copy gets the permissions of the original, and is as closed while it is made.
            string copy = RemotePath.Combine(folder, "copy.conf");
            part = copy + SftpCopy.PartSuffix;
            Assert.Equal(600, await WhileItArrivesAsync(add => SftpCopy.CopyAsync(client, client, remote, copy, _ => { }, add, CancellationToken.None)));
            Assert.Equal(640, ModeOf(client, copy));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }

        Task<int> WhileItArrivesAsync(Func<Action<long>, Task> send) => ModeOnTheWayAsync(client, part, send);
    }

    // What the permissions of an unfinished file are while more of it arrives.
    private static async Task<int> ModeOnTheWayAsync(SftpClient client, string part, Func<Action<long>, Task> send)
    {
        int seen = -1;
        await send(_ =>
        {
            if (seen < 0) seen = ModeOf(client, part);
        }).WaitAsync(Patience);
        return seen;
    }

    [SshdFact]
    public async Task Sftp_NewFile_HasTheServersUsualPermissions_AlsoWhenMoreIsAddedToWhatAReplacementLeft()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        SftpClient client = connection.Client;
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(DataDirectory, "page.html");
        byte[] content = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
        File.WriteAllBytes(local, content);
        string remote = RemotePath.Combine(folder, "page.html"), any = RemotePath.Combine(folder, "any.html");
        try
        {
            await connection.CreateFileAsync(any, CancellationToken.None);
            int usual = ModeOf(client, any);

            // Nothing tells what a file saved from the editor should have when there was none.
            await SftpCopy.WriteBytesAsync(client, remote, content, CancellationToken.None).WaitAsync(Patience);
            Assert.Equal(usual, ModeOf(client, remote));

            // An upload that was to replace the file broke off, and the file was deleted before the next try.
            foreach (bool fromTheEditor in new[] { true, false })
            {
                client.DeleteFile(remote);
                using (var left = new MemoryStream(content, 0, 5 * 1024 * 1024)) client.UploadFile(left, remote + SftpCopy.PartSuffix);
                client.ChangePermissions(remote + SftpCopy.PartSuffix, 600);

                long start = 0;
                if (fromTheEditor) await SftpCopy.WriteBytesAsync(client, remote, content, CancellationToken.None).WaitAsync(Patience);
                else await SftpCopy.UploadAsync(client, local, remote, at => start = at, _ => { }, CancellationToken.None).WaitAsync(Patience);

                Assert.Equal(!fromTheEditor, start > 0);
                Assert.Equal(fromTheEditor || OperatingSystem.IsWindows() ? usual : LocalMode(), ModeOf(client, remote));
                Assert.Equal(content.Length, client.GetAttributes(remote).Size);
                Assert.Equal(["any.html", "page.html"], client.ListDirectory(folder).Select(f => f.Name).Where(n => n is not ("." or "..")).Order());
            }
        }
        finally
        {
            RemoveRemote(connection, folder);
        }

        // Away from Windows a new file takes them from the one here.
        int LocalMode() => OperatingSystem.IsWindows() ? -1 : int.Parse(Convert.ToString((int)File.GetUnixFileMode(local), 8), CultureInfo.InvariantCulture);
    }

    [SshdFact]
    public async Task Sftp_UploadToAWindowsServer_AsksForNoPermissionsWhileItArrives()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        SftpClient client = connection.Client;
        typeof(ConnectionInfo).GetProperty(nameof(ConnectionInfo.ServerVersion))!.SetValue(client.ConnectionInfo, "SSH-2.0-OpenSSH_for_Windows_9.5");
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(DataDirectory, "page.html");
        byte[] content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        File.WriteAllBytes(local, content);
        string remote = RemotePath.Combine(folder, "page.html"), part = remote + SftpCopy.PartSuffix;
        try
        {
            await connection.CreateFileAsync(remote, CancellationToken.None);
            int usual = ModeOf(client, remote);
            client.ChangePermissions(remote, 640);
            Assert.Equal(usual, await ModeOnTheWayAsync(client, part, add => SftpCopy.UploadAsync(client, local, remote, _ => { }, add, CancellationToken.None)));
            Assert.Equal(640, ModeOf(client, remote));

            // What is left there of an earlier try is not touched either.
            using (var left = new MemoryStream(content)) client.UploadFile(left, part);
            client.ChangePermissions(part, 660);
            Assert.Equal(660, await ModeOnTheWayAsync(client, part, add => SftpCopy.UploadAsync(client, local, remote, _ => { }, add, CancellationToken.None)));
            Assert.Equal(640, ModeOf(client, remote));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    // The permissions of a file on the server, as the digits of chmod.
    private static int ModeOf(SftpClient client, string path)
    {
        var attributes = client.GetAttributes(path);
        return (Digit(attributes.OwnerCanRead, attributes.OwnerCanWrite, attributes.OwnerCanExecute) * 100)
            + (Digit(attributes.GroupCanRead, attributes.GroupCanWrite, attributes.GroupCanExecute) * 10)
            + Digit(attributes.OthersCanRead, attributes.OthersCanWrite, attributes.OthersCanExecute);

        static int Digit(bool read, bool write, bool execute) => (read ? 4 : 0) + (write ? 2 : 0) + (execute ? 1 : 0);
    }

    [SshdFact]
    public async Task Sftp_DownloadLeftHalfDone_IsResumedAndAWrongLeftoverStartedOver()
    {
        using SftpConnection connection = await ConnectFilesAsync(new KnownHosts());
        string folder = await RemoteFolderAsync(connection);
        byte[] content = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        string remote = RemotePath.Combine(folder, "file.bin");
        using (var upload = new MemoryStream(content)) connection.Client.UploadFile(upload, remote);
        string local = Path.Combine(DataDirectory, "file.bin");
        try
        {
            File.WriteAllBytes(local + SftpCopy.PartSuffix, content[..(1024 * 1024)]);
            long resumedAt = -1;
            await SftpCopy.DownloadAsync(connection.Client, remote, local, DateTime.UtcNow, at => resumedAt = at, _ => { }, CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(1024 * 1024, resumedAt);
            Assert.Equal(content, File.ReadAllBytes(local));

            File.WriteAllBytes(local + SftpCopy.PartSuffix, RandomNumberGenerator.GetBytes(1024 * 1024));
            await SftpCopy.DownloadAsync(connection.Client, remote, local, DateTime.UtcNow, at => resumedAt = at, _ => { }, CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(0, resumedAt);
            Assert.Equal(content, File.ReadAllBytes(local));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    // ---- One file in a single call, which is what AI tools get through `elio --mcp` ----------------

    [SshdFact]
    public async Task FileTransfer_SendsAFileAndFetchesItBack_MakingTheFoldersItNeedsHere()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(LocalFiles, "send.bin");
        byte[] content = RandomNumberGenerator.GetBytes((2 * 1024 * 1024) + 5);
        File.WriteAllBytes(local, content);
        try
        {
            string remote = RemotePath.Combine(folder, "send.bin");
            FileTransferResult sent = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, remote, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(sent.Succeeded, sent.Failure);
            Assert.Equal((content.Length, remote), (sent.Bytes, sent.Path));
            Assert.False(connection.Client.Exists(remote + SftpCopy.PartSuffix));

            string back = Path.Combine(LocalFiles, "fetched", "deeper", "back.bin");
            FileTransferResult fetched = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], remote, back, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(fetched.Succeeded, fetched.Failure);
            Assert.Equal((content.Length, back), (fetched.Bytes, fetched.Path));
            Assert.Equal(content, File.ReadAllBytes(back));
            Assert.False(File.Exists(back + SftpCopy.PartSuffix));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task FileTransfer_LeavesAFileThatIsThereAloneUnlessToldToReplaceIt()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(LocalFiles, "new.txt");
        string remote = RemotePath.Combine(folder, "there.txt");
        File.WriteAllText(local, "new");
        connection.Client.WriteAllText(remote, "old");
        try
        {
            FileTransferResult refused = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, remote, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.False(refused.Succeeded);
            Assert.Contains("already exists", refused.Failure, StringComparison.Ordinal);
            Assert.Equal("old", connection.Client.ReadAllText(remote));

            FileTransferResult replaced = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, remote, overwrite: true, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(replaced.Succeeded, replaced.Failure);
            Assert.Equal("new", connection.Client.ReadAllText(remote));

            // The same at this end.
            string kept = Path.Combine(LocalFiles, "kept.txt");
            File.WriteAllText(kept, "mine");
            refused = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], remote, kept, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.False(refused.Succeeded);
            Assert.Contains("already exists", refused.Failure, StringComparison.Ordinal);
            Assert.Equal("mine", File.ReadAllText(kept));

            replaced = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], remote, kept, overwrite: true, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(replaced.Succeeded, replaced.Failure);
            Assert.Equal("new", File.ReadAllText(kept));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task FileTransfer_GivesAFileItsOwnNameInsideAFolder()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(LocalFiles, "named.txt");
        File.WriteAllText(local, "inside");
        try
        {
            // A folder given as it is, and one given with a slash after it.
            FileTransferResult first = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, folder, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);
            await connection.CreateDirectoryAsync(RemotePath.Combine(folder, "sub"), CancellationToken.None);
            FileTransferResult second = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, folder + "/sub/", overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(first.Succeeded, first.Failure);
            Assert.True(second.Succeeded, second.Failure);
            Assert.Equal(RemotePath.Combine(folder, "named.txt"), first.Path);
            Assert.Equal(RemotePath.Combine(RemotePath.Combine(folder, "sub"), "named.txt"), second.Path);
            Assert.Equal("inside", connection.Client.ReadAllText(second.Path));

            // And a fetch into a folder of this computer.
            string into = Path.Combine(LocalFiles, "into");
            Directory.CreateDirectory(into);
            FileTransferResult fetched = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], first.Path, into, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(fetched.Succeeded, fetched.Failure);
            Assert.Equal(Path.Combine(into, "named.txt"), fetched.Path);
            Assert.Equal("inside", File.ReadAllText(fetched.Path));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task FileTransfer_TakesTheTildeForTheHomeFolder()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(LocalFiles, "home.txt");
        File.WriteAllText(local, "at home");
        try
        {
            FileTransferResult sent = await SftpFileTransfer.UploadAsync([Target.Endpoint()], local, "~/" + RemotePath.NameOf(folder) + "/home.txt", overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(sent.Succeeded, sent.Failure);
            Assert.Equal(RemotePath.Combine(folder, "home.txt"), sent.Path);
            Assert.Equal("at home", connection.Client.ReadAllText(sent.Path));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task FileTransfer_OfAFolderOrOfNothing_SaysSoAndTouchesNothing()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string local = Path.Combine(LocalFiles, "never.txt");
        try
        {
            FileTransferResult folderFetch = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], folder, local, overwrite: true, Pinned(known), CancellationToken.None).WaitAsync(Patience);
            FileTransferResult missingFetch = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], RemotePath.Combine(folder, "nothing.txt"), local, overwrite: true, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.Contains("is a folder", folderFetch.Failure, StringComparison.Ordinal);
            Assert.Contains("not found", missingFetch.Failure, StringComparison.Ordinal);
            Assert.False(File.Exists(local));
            Assert.False(File.Exists(local + SftpCopy.PartSuffix));

            // A file cannot be sent over a folder that has its name.
            string named = Path.Combine(LocalFiles, "sub");
            File.WriteAllText(named, "a file");
            await connection.CreateDirectoryAsync(RemotePath.Combine(folder, "sub"), CancellationToken.None);
            FileTransferResult over = await SftpFileTransfer.UploadAsync([Target.Endpoint()], named, folder, overwrite: true, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.Contains("is a folder", over.Failure, StringComparison.Ordinal);
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    // The server says what its files are called, and a backslash in a name is nothing special there. On Windows it would be
    // the way out of the folder the file was meant for.
    [SshdFact]
    public async Task FileTransfer_OfAFileWhoseNameLeadsElsewhere_StaysInTheFolderThatWasNamed()
    {
        var known = new KnownHosts();
        using SftpConnection connection = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(connection);
        string remote = RemotePath.Combine(folder, @"..\..\up.txt");
        string into = Directory.CreateDirectory(Path.Combine(LocalFiles, "a", "b")).FullName;
        connection.Client.WriteAllText(remote, "hello");
        try
        {
            FileTransferResult fetched = await SftpFileTransfer.DownloadAsync([Target.Endpoint()], remote, into, overwrite: false, Pinned(known), CancellationToken.None).WaitAsync(Patience);

            Assert.True(fetched.Succeeded, fetched.Failure);
            Assert.Equal(Path.Combine(into, ".._.._up.txt"), fetched.Path);
            Assert.Equal([fetched.Path], Directory.GetFiles(LocalFiles, "*", SearchOption.AllDirectories));
        }
        finally
        {
            RemoveRemote(connection, folder);
        }
    }

    [SshdFact]
    public async Task TransferQueue_UploadsAFolderAndDownloadsItBack()
    {
        var known = new KnownHosts();
        using SftpConnection setup = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(setup);
        string source = Path.Combine(DataDirectory, "project");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "first file");
        File.WriteAllBytes(Path.Combine(source, "b.bin"), RandomNumberGenerator.GetBytes(300_000));
        try
        {
            await using var queue = new TransferQueue(async cancellation => await SftpConnection.ConnectAsync([Target.Endpoint()], Pinned(known), cancellation));

            TransferJob upload = queue.Upload([source], folder);
            await UntilFinishedAsync(upload);
            Assert.Equal(TransferState.Completed, upload.State);
            Assert.Equal(2, upload.DoneFiles);

            List<RemoteEntry> uploaded = await setup.ListAsync(folder, CancellationToken.None);
            string back = Path.Combine(DataDirectory, "back");
            TransferJob download = queue.Download(uploaded, back);
            await UntilFinishedAsync(download);

            Assert.Equal(TransferState.Completed, download.State);
            Assert.Equal("first file", File.ReadAllText(Path.Combine(back, "project", "a.txt")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(source, "b.bin")), File.ReadAllBytes(Path.Combine(back, "project", "b.bin")));
        }
        finally
        {
            RemoveRemote(setup, folder);
        }
    }

    // The results of a search lie in many folders and go into one, and this server tells capitals apart, which many a
    // computer does not. Every file here holds its own path, so that whatever is missing at the end has a name.
    [SshdFact]
    public async Task TransferQueue_FilesThatWantOneName_AllArriveWhereverTheyGo()
    {
        string[] apart = ["1/index.html", "2/index.html", "3/Index.html", "4/Docs/a", "5/docs/a", "5/docs/b"];

        // The last is what a broken transfer leaves, and the name the first of them is kept under until it is whole.
        string[] together = ["6/Makefile", "6/makefile", "6/Makefile.eliopart"];

        var known = new KnownHosts();
        using SftpConnection setup = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(setup);
        try
        {
            string Here(string path) => Path.Combine(DataDirectory, "from", Path.Combine(path.Split('/')));
            foreach (string path in new[] { "from", "from/1", "from/2", "from/3", "from/4", "from/4/Docs", "from/5", "from/5/docs", "from/6", "uploaded", "copied" })
                await setup.CreateDirectoryAsync(RemotePath.Combine(folder, path), CancellationToken.None);
            foreach (string path in apart.Concat(together)) setup.Client.WriteAllText($"{folder}/from/{path}", path);
            foreach (string path in apart)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Here(path))!);
                File.WriteAllText(Here(path), path);
            }

            var picked = new List<RemoteEntry>();
            for (int i = 1; i <= 6; i++) picked.AddRange(await setup.ListAsync($"{folder}/from/{i}", CancellationToken.None));

            async Task<FileConnection> ConnectAsync(CancellationToken cancellation) => await SftpConnection.ConnectAsync([Target.Endpoint()], Pinned(known), cancellation);
            await using var queue = new TransferQueue(ConnectAsync, ConnectAsync)
            {
                SameServer = true,
                ResolveConflict = static (_, path) => throw new InvalidOperationException($"Asked about {path}."),
            };

            string down = Path.Combine(DataDirectory, "down");
            TransferJob download = queue.Download(picked, down);
            await UntilFinishedAsync(download);
            Assert.Equal(apart.Concat(together).Order(StringComparer.Ordinal), Directory.EnumerateFiles(down, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order(StringComparer.Ordinal));

            TransferJob upload = queue.Upload([Here("1/index.html"), Here("2/index.html"), Here("3/Index.html"), Here("4/Docs"), Here("5/docs")], $"{folder}/uploaded");
            await UntilFinishedAsync(upload);
            Assert.Equal(apart, Contents($"{folder}/uploaded").Order(StringComparer.Ordinal));

            TransferJob copy = queue.Copy(picked, $"{folder}/copied");
            await UntilFinishedAsync(copy);
            Assert.Equal(apart.Concat(together).Order(StringComparer.Ordinal), Contents($"{folder}/copied").Order(StringComparer.Ordinal));

            Assert.Equal((picked.Count, 5, picked.Count), (download.Destinations.Count, upload.Destinations.Count, copy.Destinations.Count));
            Assert.All(upload.Destinations, path => Assert.True(setup.Client.Exists(path), path));
        }
        finally
        {
            RemoveRemote(setup, folder);
        }

        List<string> Contents(string path)
        {
            var found = new List<string>();
            foreach (var entry in setup.Client.ListDirectory(path).Where(e => e.Name is not ("." or "..")))
            {
                if (entry.IsDirectory) found.AddRange(Contents(entry.FullName));
                else found.Add(setup.Client.ReadAllText(entry.FullName));
            }

            return found;
        }
    }

    // In a large folder it takes a while to find out what there is to transfer, and some of it is counted by then.
    [SshdTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransferQueue_InterruptedWhileItLooksForTheFiles_BringsThemAllAfterwards(bool paused)
    {
        var known = new KnownHosts();
        using SftpConnection setup = await ConnectFilesAsync(known);
        string folder = await RemoteFolderAsync(setup);
        string here = Path.Combine(DataDirectory, "here");
        Directory.CreateDirectory(here);
        File.WriteAllText(Path.Combine(here, "b"), "older");
        try
        {
            foreach (string name in new[] { "a", "b" }) setup.Client.WriteAllText($"{folder}/{name}", name);
            List<RemoteEntry> files = [.. (await setup.ListAsync(folder, CancellationToken.None)).OrderBy(e => e.Name, StringComparer.Ordinal)];

            SftpConnection? connection = null;
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var queue = new TransferQueue(async cancellation => connection = await SftpConnection.ConnectAsync([Target.Endpoint()], Pinned(known), cancellation));

            // The question about the second file is only answered when it is asked once more.
            queue.ResolveConflict = (_, _) => asked.TrySetResult() ? new TaskCompletionSource<(ConflictChoice, bool)>().Task : Task.FromResult((ConflictChoice.Overwrite, false));

            TransferJob job = queue.Download(files, here);
            await asked.Task.WaitAsync(Patience);
            Assert.Equal((TransferState.Preparing, 1), (job.State, job.TotalFiles));
            if (paused)
            {
                queue.Pause(job);
                await UntilAsync(job, j => j.TotalFiles == 0);
                queue.Resume(job);
            }
            else
            {
                connection!.Abandon();
            }

            await UntilFinishedAsync(job);
            Assert.Equal(["a", "b"], Directory.EnumerateFiles(here).Select(File.ReadAllText).Order(StringComparer.Ordinal));
            Assert.Equal((2, 2), (job.DoneFiles, job.TotalFiles));
        }
        finally
        {
            RemoveRemote(setup, folder);
        }
    }

    private static async Task UntilFinishedAsync(TransferJob job)
    {
        await UntilAsync(job, static j => j.IsFinished);
        Assert.True(job.Errors.Count == 0, string.Join("; ", job.Errors));
    }

    private static async Task UntilAsync(TransferJob job, Func<TransferJob, bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition(job))
        {
            if (clock.Elapsed > Patience) Assert.Fail($"The transfer stayed {job.State}: {job.Note}");
            await Task.Delay(50);
        }
    }
}
