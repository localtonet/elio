using System.Text;
using Elio.Connections;
using static Elio.Tests.ShellSshdIntegrationTests;

namespace Elio.Tests;

/// <summary>Which folder a terminal is in, asked of a real server beside its shell. Opt-in like <see cref="SshdIntegrationTests"/>.</summary>
public sealed class TerminalFolderSshdIntegrationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    private static Task<SshTransport> TerminalAsync(bool share = false) =>
        SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, (_, _) => true, null, new SshShellOptions(ShareConnection: share), CancellationToken.None).WaitAsync(Patience);

    private static Task<string?> FolderAsync(SshTransport terminal, string? known = null) =>
        terminal.Files.FolderOfTerminalAsync(known, CancellationToken.None).WaitAsync(Patience);

    // Types a line and waits until the shell has got to the end of it.
    private static async Task DoAsync(SshTransport terminal, string line)
    {
        await terminal.WriteAsync(Encoding.UTF8.GetBytes(line + "; echo do''ne\r"), CancellationToken.None);
        await UntilHeardAsync(terminal, "done");
    }

    private static async Task UntilHeardAsync(SshTransport terminal, string wanted)
    {
        var heard = new StringBuilder();
        byte[] buffer = new byte[4096];
        while (!heard.ToString().Contains(wanted, StringComparison.Ordinal))
        {
            int count = await terminal.ReadAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Patience);
            Assert.True(count > 0, "The shell ended: " + heard);
            heard.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }
    }

    private static async Task InOwnFolderAsync(Func<string, Task> test)
    {
        string folder = (await OutsideAsync("readlink -f \"$(mktemp -d)\"")).TrimEnd('\n');
        try
        {
            await test(folder);
        }
        finally
        {
            await OutsideAsync($"rm -rf -- '{folder}'");
        }
    }

    [SshdFact]
    public Task AShell_IsWhereItWent() => InOwnFolderAsync(async folder =>
    {
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, "true");
        Assert.Equal((await OutsideAsync("cd; pwd -P")).TrimEnd('\n'), await FolderAsync(terminal));

        string odd = folder + "/it's (a) \"folder\" é %41 ";
        await DoAsync(terminal, $"mkdir {PosixQuote.Single(odd)}; ln -s {PosixQuote.Single(odd)} {folder}/link; cd {folder}/link");
        Assert.Equal(odd, await FolderAsync(terminal));

        // Known by another name, it is still where it was thought to be.
        Assert.Equal(folder + "/link", await FolderAsync(terminal, folder + "/link"));
        Assert.Equal(odd, await FolderAsync(terminal, folder));
        Assert.Equal(odd, await FolderAsync(terminal, folder + "/no such folder"));

        await DoAsync(terminal, "cd /");
        Assert.Equal("/", await FolderAsync(terminal, folder));

        // One that has been removed is nowhere to go to.
        await DoAsync(terminal, $"mkdir {folder}/gone; cd {folder}/gone; rmdir {folder}/gone");
        Assert.Null(await FolderAsync(terminal, folder));
    });

    [SshdFact]
    public Task AProgramInFront_IsWhatCounts() => InOwnFolderAsync(async folder =>
    {
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, $"mkdir {folder}/a {folder}/b; cd {folder}/a");

        // A shell started from the first one goes its own way, and when it ends the first one is where it was. A line typed
        // before the first one has let go of the terminal would never end for the second, so that one says when it is there.
        await terminal.WriteAsync("sh -c 'echo re\"\"ady; exec sh'\r"u8.ToArray(), CancellationToken.None);
        await UntilHeardAsync(terminal, "ready");
        await DoAsync(terminal, $"cd {folder}/b");
        Assert.Equal(folder + "/b", await FolderAsync(terminal, folder + "/a"));
        await terminal.WriteAsync("exit\r"u8.ToArray(), CancellationToken.None);
        await DoAsync(terminal, "true");
        Assert.Equal(folder + "/a", await FolderAsync(terminal, folder + "/b"));

        await terminal.WriteAsync(Encoding.UTF8.GetBytes($"sh -c 'cd {folder}/b && echo re\"\"ady && sleep 100'\r"), CancellationToken.None);
        await UntilHeardAsync(terminal, "ready");
        Assert.Equal(folder + "/b", await FolderAsync(terminal, folder + "/a"));
    });

    [SshdFact]
    public Task InsideTmux_TheShellThatIsShownCounts() => InOwnFolderAsync(async folder =>
    {
        // Not every server these run against has it.
        if ((await OutsideAsync("command -v tmux || true")).Length == 0) return;

        string session = "elio-test-" + Guid.NewGuid().ToString("N")[..8];
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, $"mkdir {folder}/a \"{folder}/b é\"");
        await terminal.WriteAsync(Encoding.UTF8.GetBytes($"tmux new -s {session} -c {folder}/a\r"), CancellationToken.None);
        try
        {
            await UntilHeardAsync(terminal, "[" + session[..4]);
            Assert.Equal(folder + "/a", await FolderAsync(terminal));

            // Another window of it, in another folder, and then the first one again.
            await OutsideAsync($"tmux new-window -t {session} -c \"{folder}/b é\"");
            Assert.Equal(folder + "/b é", await FolderAsync(terminal, folder + "/a"));
            await OutsideAsync($"tmux last-window -t {session}");
            Assert.Equal(folder + "/a", await FolderAsync(terminal, folder + "/b é"));
        }
        finally
        {
            await OutsideAsync($"tmux kill-session -t {session}");
        }
    });

    [SshdFact]
    public async Task TwoTerminalsOnOneConnection_AreNotTakenForEachOther()
    {
        await using SshTransport first = await TerminalAsync(share: true);
        await DoAsync(first, "cd /tmp");
        Assert.Equal("/tmp", await FolderAsync(first));

        await using (SshTransport second = await TerminalAsync(share: true))
        {
            await DoAsync(second, "cd /");
            Assert.Null(await FolderAsync(first));
            Assert.Null(await FolderAsync(second));
        }
    }
}
