using System.Collections.Concurrent;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// A shell that was left running shows what it had printed when a new window picks it up. That is there to be seen, and
/// nothing in it happens a second time.
/// </summary>
public sealed class RepeatedOutputTests : IAsyncLifetime
{
    // A bell, a notification, a text to copy, a command that ended, two questions and a word that is watched for.
    private const string Everything =
        "\u0007\u001b]9;the build is done\u0007\u001b]52;c;b2xkIHRleHQ=\u0007\u001b]133;C\u0007\u001b]133;D;0\u0007\u001b[6n\u001b[c[sudo] password:\r\n";

    private readonly ScriptedTransport _transport = new();
    private readonly TerminalSession _terminal;
    private readonly ConcurrentQueue<string> _happened = [];

    public RepeatedOutputTests()
    {
        _terminal = new TerminalSession(_transport, 40, 5) { TakesClipboard = true, Watcher = new OutputWatcher(["password:"]) };
        _terminal.Bell += () => _happened.Enqueue("bell");
        _terminal.Notified += (_, body) => _happened.Enqueue(body);
        _terminal.ClipboardWritten += _happened.Enqueue;
        _terminal.CommandFinished += _ => _happened.Enqueue("finished");
        _terminal.Triggered += _ => _happened.Enqueue("trigger");
    }

    public Task InitializeAsync()
    {
        _terminal.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _terminal.DisposeAsync();

    private string Row(int row) => string.Concat(_terminal.RowCells(row) ?? []).TrimEnd();

    private async Task<LineMark> UntilShownAsync(string line)
    {
        for (int row = 0; ; row = (row + 1) % 5)
        {
            if (Row(row) == line)
            {
                var marks = new List<LineMark>();
                _terminal.ReadFrame((_, _) => { }, FrameRead.All, marks);
                return marks[row];
            }

            if (row == 4) await Task.Delay(10).WaitAsync(Fuzz.Patience);
        }
    }

    [EngineFact]
    public async Task WhatIsShownAgain_IsSeen_AndNothingElse()
    {
        _transport.SayAgain(Everything);
        _transport.SayAgain("before\r\n");
        LineMark before = await UntilShownAsync("before");

        Assert.Equal("[sudo] password:", Row(0));
        Assert.Empty(_happened);
        Assert.Empty(_transport.HeardSoFar());
        Assert.Equal((2, null), (before.Number, before.WrittenAt));

        _transport.Say(Everything);
        _transport.Say("now\r\n");
        LineMark now = await UntilShownAsync("now");

        Assert.Equal(["bell", "finished", "old text", "the build is done", "trigger"], _happened.Order(StringComparer.Ordinal));
        Assert.NotEmpty(await _transport.HeardAsync());
        Assert.Equal(4, now.Number);
        Assert.InRange(now.WrittenAt!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.Null((await UntilShownAsync("before")).WrittenAt);
    }

    // The first live output often goes on where the last old one stopped, in the middle of the prompt's line.
    [EngineFact]
    public async Task ALineThatIsWrittenOn_IsOfNow()
    {
        _transport.SayAgain("old\r\n$ ");
        await UntilShownAsync("$");
        _transport.Say("ls");

        Assert.NotNull((await UntilShownAsync("$ ls")).WrittenAt);
        Assert.Null((await UntilShownAsync("old")).WrittenAt);
    }

    // What a program asked the terminal to do is still so. Only what it wanted to know is not told again.
    [EngineFact]
    public async Task WhatAProgramHadSet_IsSetAgain()
    {
        _transport.SayAgain("\u001b[?2004h\u001b[?1hrunning\r\n");
        await UntilShownAsync("running");

        _terminal.Paste("text");
        Assert.Equal("\u001b[200~text\u001b[201~"u8.ToArray(), await _transport.HeardAsync());
    }
}
