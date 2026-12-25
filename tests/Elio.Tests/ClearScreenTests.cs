using System.Text;
using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// Emptying a terminal's screen and history. A shell at its prompt draws that again when it is asked to, and a program that
/// is running is not to notice anything.
/// </summary>
public sealed class ClearScreenTests : IAsyncDisposable
{
    private const int Rows = 8;

    private ScriptedTransport _transport = new();
    private TerminalSession? _terminal;

    public async ValueTask DisposeAsync()
    {
        if (_terminal is not null) await _terminal.DisposeAsync();
    }

    private TerminalSession Open(bool keepsScreen = false)
    {
        _transport = new ScriptedTransport { KeepsScreen = keepsScreen };
        _terminal = new TerminalSession(_transport, 30, Rows);
        _terminal.Start();
        return _terminal;
    }

    // What has been sent up to now. The answer to a question the terminal is asked comes after everything before it.
    private async Task<string> SentAsync()
    {
        const string Answer = "\u001b[0n";
        _transport.Say("\u001b[5n");
        string sent = string.Empty;
        while (!sent.EndsWith(Answer, StringComparison.Ordinal)) sent += Encoding.UTF8.GetString(await _transport.HeardAsync());
        return sent[..^Answer.Length];
    }

    private async Task SayAsync(string text)
    {
        _transport.Say(text);
        Assert.Empty(await SentAsync());
    }

    private static string Lines(int count) => string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\r\n"));

    private string Row(int row) => string.Concat(_terminal!.RowCells(row) ?? []).TrimEnd();

    private long History => _terminal!.ScrollPosition.Total - _terminal.ScrollPosition.Visible;

    // Nothing in the history, and nothing on the screen but this one row.
    private void HoldsOnly(int row, string text)
    {
        Assert.Equal(0, History);
        Assert.Equal(Enumerable.Range(0, Rows).Select(y => y == row ? text : string.Empty), Enumerable.Range(0, Rows).Select(Row));
    }

    [EngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShellAtItsPrompt_IsAskedToDrawItAgain(bool keepsScreen)
    {
        TerminalSession terminal = Open(keepsScreen);
        await SayAsync(Lines(30) + "$ mak");
        Assert.True(History > 0);

        terminal.Clear();

        HoldsOnly(0, string.Empty);
        Assert.Equal("\f", await SentAsync());
        await SayAsync("$ mak");
        HoldsOnly(0, "$ mak");
    }

    /// <summary>It left the key unread. The shell found it when the program had ended, and cleared away the last things it had said.</summary>
    [EngineTheory]
    [InlineData(false, 0)]
    [InlineData(true, Rows - 1)]
    public async Task AProgramThatIsRunning_IsSentNothing_AndGoesOnInItsRow(bool keepsScreen, int row)
    {
        TerminalSession terminal = Open(keepsScreen);
        await SayAsync("$ ping example.com\r\n" + Lines(30));

        terminal.Clear();

        HoldsOnly(0, string.Empty);
        Assert.Empty(await SentAsync());
        await SayAsync("line 31");
        HoldsOnly(row, "line 31");
    }

    [EngineTheory]
    [InlineData(false, 0)]
    [InlineData(true, Rows - 1)]
    public async Task WhereTheShellMarksItsPrompt_AHalfWrittenLineIsNotTakenForOne(bool keepsScreen, int row)
    {
        const string Prompt = "\u001b]133;A\a$ \u001b]133;B\a";
        TerminalSession terminal = Open(keepsScreen);
        await SayAsync(Prompt + "build\r\n\u001b]133;C\a" + Lines(30) + "12 % done");

        terminal.Clear();

        HoldsOnly(row, "12 % done");
        Assert.Empty(await SentAsync());

        // Back at the prompt, the shell is asked.
        await SayAsync(", all done\r\n\u001b]133;D\a" + Prompt);
        terminal.Clear();
        HoldsOnly(0, string.Empty);
        Assert.Equal("\f", await SentAsync());
    }

    [EngineFact]
    public async Task ARowInTheMiddle_StaysWithWhatIsBelowIt()
    {
        TerminalSession terminal = Open(keepsScreen: true);
        await SayAsync("above\r\nthe prompt\r\nbelow\u001b[2;5H");
        terminal.Clear(null);
        Assert.Equal(["", "the prompt", "below"], [Row(0), Row(1), Row(2)]);
        await SayAsync("-");
        Assert.Equal("the -rompt", Row(1));

        terminal = Open();
        await SayAsync("above\r\nthe prompt\r\nbelow\u001b[2;5H");
        terminal.Clear(null);
        Assert.Equal(["the prompt", "below", ""], [Row(0), Row(1), Row(2)]);
        await SayAsync("-");
        Assert.Equal("the -rompt", Row(0));
    }

    [EngineFact]
    public async Task AFullScreenProgram_IsOnlyAskedToDrawAnew()
    {
        TerminalSession terminal = Open();
        await SayAsync(Lines(30) + "$ vi\r\n\u001b[?1049h\u001b[2J\u001b[1;1Hthe editor\u001b[3;1Hits text");

        terminal.Clear();

        // It would not know that it has to draw what it did not change itself.
        Assert.Equal(["the editor", "", "its text"], [Row(0), Row(1), Row(2)]);
        Assert.Equal("\f", await SentAsync());

        // And what was there before it comes back when it ends.
        await SayAsync("\u001b[?1049l");
        Assert.Equal("$ vi", Row(Rows - 2));
        Assert.True(History > 0);
    }

    [Fact]
    public async Task WhetherAScreenIsKeptInBetween_IsHandedOn()
    {
        foreach (bool keeps in new[] { true, false })
        {
            var inner = new ScriptedTransport { KeepsScreen = keeps };
            Assert.Equal(keeps, new TmuxGatewayTransport(inner).KeepsScreen);
            await using var shared = new SharedTransport(inner, 80, 24);
            Assert.Equal(keeps, shared.KeepsScreen);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\me>", "")]
    [InlineData(@"C:\Users\me>dir /s", "dir /s")]
    [InlineData(@"C:\>echo a > b", "echo a > b")]
    [InlineData(@"d:\two words (x86)>cls", "cls")]
    [InlineData(@"me@SERVER C:\Users\me>dir", "dir")]
    [InlineData(@"(venv) C:\work>python", "python")]
    [InlineData(@"PS C:\Users\me> dir", null)]
    [InlineData(@"(venv) PS C:\Users\me> dir", null)]
    [InlineData(@"C:\Users\me", null)]
    [InlineData(" Directory of C:\\Users", null)]
    [InlineData("me@server:~$ cat < in > out", null)]
    [InlineData(">>> ", null)]
    [InlineData("", null)]
    public void ThePromptOfCmd_IsKnownByItsFolder(string line, string? typed) => Assert.Equal(typed, CmdPrompt.LineAfter(line));
}
