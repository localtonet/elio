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
        Assert.Null(SftpFileTransfer.CheckLocalPath(Path.Combine(LocalFiles, "notes.txt")));

    [Theory]
    [InlineData(@"\\attacker\share\notes.txt")]
    [InlineData("//attacker/share/notes.txt")]
    public void CheckLocalPath_OnWindows_RefusesANetworkPath(string path)
    {
        // Elsewhere a path of two slashes is an ordinary one, only Windows would sign in to the computer it names.
        if (!OperatingSystem.IsWindows()) return;

        Assert.Contains("network path", SftpFileTransfer.CheckLocalPath(path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\??\UNC\attacker\share\notes.txt")]
    [InlineData(@"\??\C:\Users\me\notes.txt")]
    [InlineData("/??/UNC/attacker/share/notes.txt")]
    [InlineData(@"\Users\me\notes.txt")]
    [InlineData("C:notes.txt")]
    public void CheckLocalPath_OnWindows_TakesOnlyPathsThatStartOnADrive(string path)
    {
        // The first of them is a network path as Windows writes one for itself, and it signs in there all the same.
        if (!OperatingSystem.IsWindows()) return;

        Assert.Contains("has to be complete", SftpFileTransfer.CheckLocalPath(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileOfElioItself_IsRefusedBothWaysBeforeConnecting()
    {
        string settings = Path.Combine(DataDirectory, "settings.json");
        File.WriteAllText(settings, "{}");

        FileTransferResult sent = await SftpFileTransfer.UploadAsync([], settings, "/tmp/settings.json", overwrite: true, Anything, CancellationToken.None);
        FileTransferResult saved = await SftpFileTransfer.DownloadAsync([], "/tmp/settings.json", settings, overwrite: true, Anything, CancellationToken.None);

        Assert.Equal($"Elio's own data folder cannot be used: {settings}", sent.Failure);
        Assert.Equal($"Elio's own data folder cannot be used: {settings}", saved.Failure);
        Assert.Equal("{}", File.ReadAllText(settings));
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
        string missing = Path.Combine(LocalFiles, "missing.txt");

        FileTransferResult result = await SftpFileTransfer.UploadAsync([], missing, "/tmp/missing.txt", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal($"{missing} not found.", result.Failure);
    }

    [Fact]
    public async Task Upload_OfAFolder_IsRefusedBeforeConnecting()
    {
        FileTransferResult result = await SftpFileTransfer.UploadAsync([], LocalFiles, "/tmp/folder", overwrite: false, Anything, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("is a folder", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_ToAServerThatRefusesTheConnection_FailsInWords()
    {
        string local = Path.Combine(LocalFiles, "notes.txt");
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
        string local = Path.Combine(LocalFiles, "made", "hosts");

        FileTransferResult result = await SftpFileTransfer.DownloadAsync([Nowhere()], "/etc/hosts", local, overwrite: false, Anything, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Contains("refused", result.Failure, StringComparison.Ordinal);

        // Nothing was made for a file that never came, not even the folder it would have been in.
        Assert.False(Directory.Exists(Path.GetDirectoryName(local)));
    }
}
