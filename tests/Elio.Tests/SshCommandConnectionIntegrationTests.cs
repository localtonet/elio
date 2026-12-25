using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// Commands one after the other over a connection that stays open, against a real server. Opt-in, as
/// <see cref="SshdIntegrationTests"/> says.
/// </summary>
public sealed class SshCommandConnectionIntegrationTests
{
    private const int Most = 1000;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    private static Task<SshCommandConnection> ConnectAsync() => SshCommandConnection.ConnectAsync([Target.Endpoint()], (_, _) => true, CancellationToken.None).WaitAsync(Patience);

    private static async Task<CommandResult> RunAsync(SshCommandConnection connection, string command) =>
        await connection.RunAsync(command, Most, CancellationToken.None).WaitAsync(Patience) ?? throw new IOException("The command was not started.");

    [SshdFact]
    public async Task SeveralCommands_RunOverOneConnection()
    {
        using SshCommandConnection connection = await ConnectAsync();

        CommandResult first = await RunAsync(connection, "echo \"$SSH_CONNECTION\"; echo wrong >&2; exit 3");
        CommandResult second = await RunAsync(connection, "echo \"$SSH_CONNECTION\"");

        Assert.Equal((3, "wrong\n", null), (first.ExitCode, first.Error, first.Failure));
        Assert.NotEmpty(first.Output.Trim());
        Assert.Equal(first.Output, second.Output);
        Assert.Equal(0, second.ExitCode);
    }

    [SshdFact]
    public async Task OfALongOutput_TheBeginningIsKept()
    {
        using SshCommandConnection connection = await ConnectAsync();

        CommandResult result = await RunAsync(connection, "head -c 300000 /dev/zero | tr '\\0' 'x'; head -c 5000 /dev/zero | tr '\\0' 'e' >&2");

        Assert.Equal(new string('x', Most) + "\n[299000 more bytes not shown]", result.Output);
        Assert.Equal(new string('e', Most) + "\n[4000 more bytes not shown]", result.Error);
        Assert.Equal(0, result.ExitCode);
    }

    [SshdFact]
    public async Task ACommandThatIsGivenUpOn_TellsWhatItPrinted_AndTheNextOneRuns()
    {
        using SshCommandConnection connection = await ConnectAsync();
        using var cancel = new CancellationTokenSource();
        string mark = "/tmp/elio-command-" + Guid.NewGuid().ToString("N");

        Task<CommandResult?> running = connection.RunAsync($"echo begun; touch {mark}; sleep 60", Most, cancel.Token);
        while ((await RunAsync(connection, $"test -e {mark}")).ExitCode != 0) await Task.Delay(50);
        await cancel.CancelAsync();
        CommandStoppedException stopped = await Assert.ThrowsAsync<CommandStoppedException>(() => running.WaitAsync(Patience));

        Assert.Equal("begun\n", stopped.Output);
        Assert.Equal("on\n", (await RunAsync(connection, $"rm {mark}; echo on")).Output);
    }

    // So that a command that is meant for a server as it is saved now does not go to the one it was.
    [SshdFact]
    public async Task ItKnowsWhereItLeads()
    {
        using SshCommandConnection connection = await ConnectAsync();
        SshEndpoint there = Target.Endpoint();

        Assert.True(connection.IsAlong([there]));
        Assert.True(connection.IsAlong([there with { Password = "another" }]));
        Assert.False(connection.IsAlong([there with { User = "root" }]));
        Assert.False(connection.IsAlong([there with { Port = there.Port + 1 }]));
        Assert.False(connection.IsAlong([there, there]));
    }

    [SshdFact]
    public async Task OnceItIsGone_NothingIsRun()
    {
        SshCommandConnection connection = await ConnectAsync();
        Assert.True(connection.IsConnected);

        connection.Dispose();

        Assert.False(connection.IsConnected);
        Assert.Null(await connection.RunAsync("echo never", Most, CancellationToken.None).WaitAsync(Patience));
    }

    [SshdFact]
    public async Task BesideATerminal_TheShellKnowsNothingOfIt()
    {
        await using SshTransport terminal = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);
        await terminal.WriteAsync("cd /usr; echo re\"\"ady\r"u8.ToArray(), CancellationToken.None);
        var seen = new System.Text.StringBuilder();
        byte[] buffer = new byte[4096];
        async Task UntilAsync(string text)
        {
            while (!seen.ToString().Contains(text, StringComparison.Ordinal)) seen.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, await terminal.ReadAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Patience)));
        }

        await UntilAsync("ready");
        CommandResult? result = await terminal.RunCommandAsync("pwd; echo beside", Most, CancellationToken.None).WaitAsync(Patience);
        await terminal.WriteAsync("echo do\"\"ne in $PWD\r"u8.ToArray(), CancellationToken.None);
        await UntilAsync("done in /usr");

        // A shell of its own starts in the home folder, wherever the terminal's is.
        Assert.EndsWith("beside\n", result!.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("/usr\n", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("beside", seen.ToString(), StringComparison.Ordinal);
        Assert.True(terminal.IsAlong([Target.Endpoint()]));
    }
}
