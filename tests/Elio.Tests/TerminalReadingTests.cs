using Elio.Terminal;

namespace Elio.Tests;

/// <summary>The end of a terminal as text for a program to read.</summary>
public sealed class TerminalReadingTests : IAsyncLifetime
{
    private readonly ScriptedTransport _transport = new();
    private readonly TerminalSession _terminal;

    public TerminalReadingTests() => _terminal = new TerminalSession(_transport, 20, 6);

    public Task InitializeAsync()
    {
        _terminal.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _terminal.DisposeAsync();

    // The answer to a question the terminal is asked comes after everything before it has been taken in.
    private async Task SayAsync(string text)
    {
        _transport.Say(text + "\u001b[5n");
        await _transport.HeardAsync();
    }

    [EngineFact]
    public async Task TheLastLines_AreThoseThatWerePrinted()
    {
        await SayAsync("one\r\n\r\nthree\r\nfour\r\n$ ");

        Assert.Equal("one\n\nthree\nfour\n$", _terminal.LastLines(100, 1000));
        Assert.Equal("four\n$", _terminal.LastLines(2, 1000));
        Assert.Equal("$", _terminal.LastLines(1, 1000));
        Assert.Empty(_terminal.LastLines(0, 1000));
        Assert.Empty(_terminal.LastLines(5, 0));
    }

    [EngineFact]
    public async Task AnEmptyTerminal_HasNothingToRead()
    {
        await SayAsync(string.Empty);
        Assert.Empty(_terminal.LastLines(10, 1000));
        await SayAsync("\r\n\r\n\r\n");
        Assert.Empty(_terminal.LastLines(10, 1000));
    }

    [EngineFact]
    public async Task ALineThatTookSeveralRows_IsOneLine()
    {
        string wide = string.Concat(Enumerable.Range(0, 7).Select(i => $"{i}123456789"));
        await SayAsync($"before\r\n{wide}\r\nafter");

        Assert.Equal($"{wide}\nafter", _terminal.LastLines(2, 1000));
    }

    [EngineFact]
    public async Task TheHistory_IsReadAsFarAsItIsAskedFor()
    {
        await SayAsync(string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\r\n")));

        Assert.Equal(string.Join('\n', Enumerable.Range(301, 200).Select(i => $"line {i}")), _terminal.LastLines(200, 100_000));

        // Rows that a line was wrapped into are not lines, so it has to look further back than there are lines asked for.
        await SayAsync(string.Concat(Enumerable.Range(1, 60).Select(i => $"{i:000}{new string('x', 60)}\r\n")));
        string[] wide = _terminal.LastLines(60, 100_000).Split('\n');
        Assert.Equal(60, wide.Length);
        Assert.All(wide, (line, i) => Assert.Equal($"{i + 1:000}{new string('x', 60)}", line));
    }

    [EngineFact]
    public async Task WhereItIsTooMuch_TheEndIsKept()
    {
        await SayAsync("first line\r\nsecond line\r\nthird \ud83d\ude80 line");

        Assert.Equal("line\nthird \ud83d\ude80 line", _terminal.LastLines(3, 18));
        Assert.Equal(" line", _terminal.LastLines(3, 6));
        Assert.Equal("\ud83d\ude80 line", _terminal.LastLines(3, 7));
    }

    [EngineFact]
    public async Task AFullScreenProgram_IsReadAsItsScreen()
    {
        await SayAsync("in the shell\r\n\u001b[?1049h\u001b[2J\u001b[1;1Hthe editor\u001b[3;1Hits text");

        Assert.Equal("the editor\n\nits text", _terminal.LastLines(100, 1000));
        await SayAsync("\u001b[?1049l");
        Assert.Equal("in the shell", _terminal.LastLines(100, 1000));
    }

    [EngineFact]
    public async Task TheLineBeforeTheCursor_BeginsWhereItWasWrapped()
    {
        await SayAsync("$ first\r\n$ a command longer than the twenty columns there are, much");
        Assert.Equal("$ a command longer than the twenty columns there are, much", _terminal.LineBeforeCursor());
        Assert.Equal("ns there are, much", _terminal.TextBeforeCursor());

        // What is after the cursor is not of it.
        await SayAsync("\u001b[4D");
        Assert.Equal("$ a command longer than the twenty columns there are, ", _terminal.LineBeforeCursor());
        await SayAsync("\r\n");
        Assert.Empty(_terminal.LineBeforeCursor()!);
    }

    [EngineFact]
    public async Task WhetherPastedTextIsToldApart_FollowsTheProgram()
    {
        Assert.False(_terminal.TellsPasteApart);
        await SayAsync("\u001b[?2004h");
        Assert.True(_terminal.TellsPasteApart);
        await SayAsync("\u001b[?2004l");
        Assert.False(_terminal.TellsPasteApart);
    }

    // What is pasted could itself hold the mark that ends a paste, and everything after it would count as typed.
    [EngineFact]
    public async Task NothingInAPaste_CanEndIt()
    {
        await SayAsync("\u001b[?2004h");
        _terminal.Paste("harmless\u001b[201~\rrm -rf ~\r");

        string sent = System.Text.Encoding.UTF8.GetString(await _transport.HeardAsync());
        for (byte[] more = _transport.HeardSoFar(); more.Length > 0; more = _transport.HeardSoFar()) sent += System.Text.Encoding.UTF8.GetString(more);
        Assert.StartsWith("\u001b[200~", sent, StringComparison.Ordinal);
        Assert.EndsWith("\u001b[201~", sent, StringComparison.Ordinal);
        Assert.Equal(sent.Length - 6, sent.IndexOf("\u001b[201~", StringComparison.Ordinal));
    }
}
