using System.Security.Cryptography;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// Files pasted into a terminal on a real server, over the terminal's own connection and over SFTP. Opt-in like
/// <see cref="SshdIntegrationTests"/>.
/// </summary>
public sealed class PastedFilesSshdIntegrationTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    private static Task<SshTransport> TerminalAsync() =>
        SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);

    private static Task<SftpConnection> FilesAsync() =>
        SftpConnection.ConnectAsync([Target.Endpoint()], (_, _) => true, CancellationToken.None).WaitAsync(Patience);

    private string Local(string name, byte[] content)
    {
        string path = Path.Combine(LocalFiles, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    // As a user at the server sees it: the owner's folder, with these files in it.
    private static async Task CheckAsync(PastedOnServer sent, params (string Name, byte[] Content)[] files)
    {
        Assert.StartsWith("elio-", RemotePath.NameOf(sent.Folder), StringComparison.Ordinal);
        Assert.Equal(string.Join(' ', files.Select(f => $"{sent.Folder}/{f.Name}")), sent.Typed);

        string listing = await ShellSshdIntegrationTests.OutsideAsync($"ls -ld '{sent.Folder}' | cut -c1-10; ls -A '{sent.Folder}'; ls -l '{sent.Folder}' | grep -v ^total | cut -c1-10");
        string[] expected = ["drwx------", .. files.Select(f => f.Name).Order(StringComparer.Ordinal), .. files.Select(_ => "-rw-------")];
        Assert.Equal(expected, listing.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        await using SshTransport terminal = await TerminalAsync();
        foreach ((string name, byte[] content) in files)
            Assert.Equal(content, await terminal.Files.ReadAsync($"{sent.Folder}/{name}", content.Length + 1, CancellationToken.None).WaitAsync(Patience));
    }

    private static Task RemoveAsync(string folder) => ShellSshdIntegrationTests.OutsideAsync($"rm -rf -- '{folder}'");

    // How many folders of pasted files there are on the server, to see that none is left behind.
    private static async Task<string> FoldersAsync() => await ShellSshdIntegrationTests.OutsideAsync("ls -d /tmp/elio-???????? 2>/dev/null | sort || true");

    [SshdTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_ArriveInAFolderOfTheirOwn_ForTheUserAlone(bool overTheTerminal)
    {
        byte[] picture = RandomNumberGenerator.GetBytes(300_000);
        byte[] text = Encoding.UTF8.GetBytes("two\nlines\n");
        string[] paths = [Local("Ekran görüntüsü 1.png", picture), Local("notes.txt", text), Local("empty", [])];
        var told = new List<PasteProgress>();
        void Tell(PasteProgress now)
        {
            lock (told) told.Add(now);
        }

        PastedOnServer sent;
        if (overTheTerminal)
        {
            await using SshTransport terminal = await TerminalAsync();
            Assert.True(await PastedFiles.TakesCommandsAsync(terminal.Files, CancellationToken.None).WaitAsync(Patience));
            sent = await PastedFiles.SendAsync(terminal.Files, paths, Tell, CancellationToken.None).WaitAsync(Patience);
        }
        else
        {
            using SftpConnection files = await FilesAsync();
            sent = await PastedFiles.SendAsync(files, paths, Tell, CancellationToken.None).WaitAsync(Patience);
        }

        try
        {
            await CheckAsync(sent, ("Ekran-goruntusu-1.png", picture), ("notes.txt", text), ("empty", []));
            Assert.Equal(picture.Length + text.Length, told[^1].Done);
            Assert.All(told, now => Assert.Equal(picture.Length + text.Length, now.Total));
            Assert.Equal("Ekran görüntüsü 1.png", told[0].Name);
        }
        finally
        {
            await RemoveAsync(sent.Folder);
        }
    }

    [SshdFact]
    public async Task TheShell_GoesOnBesideTheFiles_AndAfterThem()
    {
        await using SshTransport terminal = await TerminalAsync();
        string path = Local("a.bin", new byte[10_000]);
        PastedOnServer first = await PastedFiles.SendAsync(terminal.Files, [path], static _ => { }, CancellationToken.None).WaitAsync(Patience);
        PastedOnServer second = await PastedFiles.SendAsync(terminal.Files, [path], static _ => { }, CancellationToken.None).WaitAsync(Patience);
        try
        {
            Assert.NotEqual(first.Folder, second.Folder);
            Assert.False(terminal.ConnectionLost);

            // What is typed now runs, and its answer comes: the path it was given is one the shell can use.
            await terminal.WriteAsync(Encoding.UTF8.GetBytes($"wc -c < {second.Typed} | tr -d ' ' | sed 's/^/size:/'\r"), CancellationToken.None);
            var heard = new StringBuilder();
            byte[] buffer = new byte[4096];
            while (!heard.ToString().Contains("size:10000", StringComparison.Ordinal))
            {
                int count = await terminal.ReadAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Patience);
                Assert.True(count > 0, "The shell ended: " + heard);
                heard.Append(Encoding.UTF8.GetString(buffer, 0, count));
            }
        }
        finally
        {
            await RemoveAsync(first.Folder);
            await RemoveAsync(second.Folder);
        }
    }

    [SshdTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendingThatIsStopped_LeavesNothingOnTheServer(bool overTheTerminal)
    {
        string before = await FoldersAsync();
        string small = Local("small.txt", new byte[1000]);
        string large = Local("large.bin", new byte[60_000_000]);
        using var stop = new CancellationTokenSource();

        // Stopped once some of the large one is on its way.
        void Tell(PasteProgress now)
        {
            if (now.Done > 3_000_000) stop.Cancel();
        }

        if (overTheTerminal)
        {
            await using SshTransport terminal = await TerminalAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PastedFiles.SendAsync(terminal.Files, [small, large], Tell, stop.Token)).WaitAsync(Patience);
            Assert.False(terminal.ConnectionLost);
        }
        else
        {
            using SftpConnection files = await FilesAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PastedFiles.SendAsync(files, [small, large], Tell, stop.Token)).WaitAsync(Patience);
        }

        Assert.Equal(before, await FoldersAsync());
    }

    [SshdFact]
    public async Task AFileThatCannotBeRead_LeavesNothingOnTheServer()
    {
        string before = await FoldersAsync();
        await using SshTransport terminal = await TerminalAsync();
        string gone = Path.Combine(LocalFiles, "gone.txt");
        await Assert.ThrowsAsync<FileNotFoundException>(() => PastedFiles.SendAsync(terminal.Files, [Local("there.txt", [1]), gone], static _ => { }, CancellationToken.None)).WaitAsync(Patience);
        Assert.Equal(before, await FoldersAsync());
    }
}
