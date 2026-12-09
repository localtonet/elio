using System.Net;
using System.Net.Sockets;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// Sending and fetching one file in a single call, for a caller with nobody to ask. What is checked here is what it refuses
/// and how it says so, none of which needs a server: the path of servers is empty or leads to a port nothing listens on, so
/// a call that tried to connect where it should not have would fail the test. Moving real bytes is in SshdIntegrationTests.
/// </summary>
public sealed class SftpFileTransferTests : TempDataDirectoryTest
{
    private static readonly HostKeyPolicy Anything = (_, _) => true;

    // A port on this computer that nothing listens on: the connection is refused at once, and nothing leaves the machine.
    private static SshEndpoint Nowhere()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new SshEndpoint("127.0.0.1", port, "user", "password");
    }

    [Theory]
    [InlineData("~", "/home/me", "/home/me")]
    [InlineData("~/notes.txt", "/home/me", "/home/me/notes.txt")]
    [InlineData("~/a/b", "/home/me/", "/home/me/a/b")]
    [InlineData("/etc/hosts", "/home/me", "/etc/hosts")]
    [InlineData("notes.txt", "/home/me", "notes.txt")]
    [InlineData("~other/x", "/home/me", "~other/x")]
    [InlineData("x~/y", "/home/me", "x~/y")]
    public void Expand_TakesTheTildeForTheHomeFolderOnlyAtTheStart(string given, string home, string expected) =>
        Assert.Equal(expected, SftpFileTransfer.Expand(given, home));

    [Theory]
    [InlineData("")]
    [InlineData("notes.txt")]
    [InlineData("sub/notes.txt")]
    [InlineData("../notes.txt")]
    [InlineData("~/notes.txt")]
    public void CheckLocalPath_RefusesAPathThatIsNotComplete(string path) =>
        Assert.Contains("has to be complete", SftpFileTransfer.CheckLocalPath(path), StringComparison.Ordinal);

    [Fact]
    public void CheckLocalPath_TakesACompletePath() =>
        Assert.Null(SftpFileTransfer.CheckLocalPath(Path.Combine(DataDirectory, "notes.txt")));

    [Theory]
    [InlineData(@"\\attacker\share\notes.txt")]
    [InlineData("//attacker/share/notes.txt")]
    public void CheckLocalPath_OnWindows_RefusesANetworkPath(string path)
    {
        // Elsewhere a path of two slashes is an ordinary one, only Windows would sign in to the computer it names.
        if (!OperatingSystem.IsWindows()) return;

        Assert.Contains("network path", SftpFileTransfer.CheckLocalPath(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_OfARelativePath_FailsBeforeConnecting()
    {
        FileTransferResult result = await SftpFileTransfer.UploadAsync([], "notes.txt", "/tmp/notes.txt", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("has to be complete", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_OfAFileThatIsNotThere_SaysSoBeforeConnecting()
    {
        string missing = Path.Combine(DataDirectory, "missing.txt");

        FileTransferResult result = await SftpFileTransfer.UploadAsync([], missing, "/tmp/missing.txt", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal($"{missing} not found.", result.Failure);
    }

    [Fact]
    public async Task Upload_OfAFolder_IsRefusedBeforeConnecting()
    {
        FileTransferResult result = await SftpFileTransfer.UploadAsync([], DataDirectory, "/tmp/folder", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("is a folder", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_ToAServerThatRefusesTheConnection_FailsInWords()
    {
        string local = Path.Combine(DataDirectory, "notes.txt");
        File.WriteAllText(local, "hello");

        FileTransferResult result = await SftpFileTransfer.UploadAsync([Nowhere()], local, "/tmp/notes.txt", overwrite: false, Anything, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Bytes);
        Assert.Contains("refused", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_ToARelativePath_FailsBeforeConnecting()
    {
        FileTransferResult result = await SftpFileTransfer.DownloadAsync([], "/etc/hosts", "hosts", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("has to be complete", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_FromAServerThatRefusesTheConnection_FailsInWordsAndLeavesNothingBehind()
    {
        string local = Path.Combine(DataDirectory, "made", "hosts");

        FileTransferResult result = await SftpFileTransfer.DownloadAsync([Nowhere()], "/etc/hosts", local, overwrite: false, Anything, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Contains("refused", result.Failure, StringComparison.Ordinal);

        // Nothing was made for a file that never came, not even the folder it would have been in.
        Assert.False(Directory.Exists(Path.GetDirectoryName(local)));
    }
}
