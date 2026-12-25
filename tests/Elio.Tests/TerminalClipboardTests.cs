using System.Text;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// Copying from the other side, through the real terminal engine: a program puts text on this computer's clipboard with
/// OSC 52, where that is allowed, and never finds out what is on it.
/// </summary>
public sealed class TerminalClipboardTests : IAsyncLifetime
{
    private readonly ScriptedTransport _transport = new();
    private readonly TerminalSession _terminal;
    private readonly List<string> _copied = [];

    public TerminalClipboardTests()
    {
        _terminal = new TerminalSession(_transport, 80, 24) { TakesClipboard = true };
        _terminal.ClipboardWritten += _copied.Add;
    }

    public Task InitializeAsync()
    {
        _terminal.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _terminal.DisposeAsync();

    private void Print(string text) => _terminal.Feed(Encoding.UTF8.GetBytes(text));

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>What the terminal answers when it is asked what it is, which it always answers: nothing else was said before it.</summary>
    private async Task<string> AnswerAsync(string question)
    {
        Print(question + "\u001b[c");
        var heard = new StringBuilder();
        while (!heard.ToString().Contains("\u001b[?62;", StringComparison.Ordinal) || heard[^1] != 'c')
            heard.Append(Encoding.UTF8.GetString(await _transport.HeardAsync()));
        return heard.ToString();
    }

    [EngineTheory]
    [InlineData("\u001b]52;c;{0}\u0007")]       // vim and Neovim, for the + register
    [InlineData("\u001b]52;p;{0}\u001b\\")]     // the same for the * register
    [InlineData("\u001b]52;;{0}\u0007")]        // tmux, which names no clipboard
    public void Osc52_BringsTheText(string sequence)
    {
        Print(string.Format(System.Globalization.CultureInfo.InvariantCulture, sequence, Base64("ls -la\n\u00e7 \u6f22 \U0001f600")));
        Assert.Equal(["ls -la\n\u00e7 \u6f22 \U0001f600"], _copied);
    }

    [EngineFact]
    public void AnythingAround_TheSequence_IsStillShown()
    {
        Print("before\u001b]52;c;" + Base64("copied") + "\u0007after");
        Assert.Equal(["copied"], _copied);
        Assert.Equal("beforeafter", string.Concat(_terminal.RowCells(0) ?? []).TrimEnd());
    }

    [EngineFact]
    public void ASequenceCutInTwo_ComesWhole()
    {
        string whole = "\u001b]52;c;" + Base64(new string('x', 100_000) + "end") + "\u001b\\";
        Print(whole[..70_000]);
        Assert.Empty(_copied);

        Print(whole[70_000..]);
        Assert.Equal(100_003, Assert.Single(_copied).Length);
    }

    [EngineFact]
    public void OfSeveralAtOnce_TheLastOneCounts()
    {
        Print("\u001b]52;p;" + Base64("first") + "\u0007\u001b]52;c;" + Base64("second") + "\u0007");
        Assert.Equal(["second"], _copied);
    }

    [EngineFact]
    public void AskingForAnEmptyClipboard_ChangesNothing()
    {
        Print("\u001b]52;c;\u0007");
        Print("\u001b]52;c;!\u0007");
        Assert.Empty(_copied);
    }

    [EngineFact]
    public async Task WhatIsOnTheClipboard_IsNeverTold()
    {
        // The engine answers what it is and nothing else, however the question about the clipboard is put.
        Assert.Equal("\u001b[?62;4;22;52c", await AnswerAsync("\u001b]52;c;?\u0007"));
        Assert.Equal("\u001b[?62;4;22;52c", await AnswerAsync("\u001b]52;p;?\u001b\\"));

        string kitty = await AnswerAsync("\u001b]5522;type=read;" + Base64("text/plain") + "\u001b\\");
        Assert.DoesNotContain("status=OK", kitty, StringComparison.Ordinal);
        Assert.DoesNotContain("status=DATA", kitty, StringComparison.Ordinal);
        Assert.Empty(_copied);
    }

    [EngineFact]
    public async Task KittysOwnSequence_BringsTextToo_AndIsAnswered()
    {
        string answer = await AnswerAsync(
            "\u001b]5522;type=write\u001b\\" +
            "\u001b]5522;type=wdata:mime=" + Base64("text/plain") + ";" + Base64("from kitten") + "\u001b\\" +
            "\u001b]5522;type=wdata\u001b\\");

        Assert.Equal(["from kitten"], _copied);
        Assert.Contains("type=write:status=DONE", answer, StringComparison.Ordinal);
    }

    [EngineFact]
    public async Task KittysOwnSequence_WithoutText_IsRefused()
    {
        string answer = await AnswerAsync(
            "\u001b]5522;type=write\u001b\\" +
            "\u001b]5522;type=wdata:mime=" + Base64("image/png") + ";" + Base64("not really") + "\u001b\\" +
            "\u001b]5522;type=wdata\u001b\\");

        Assert.Empty(_copied);
        Assert.DoesNotContain("DONE", answer, StringComparison.Ordinal);
    }

    [EngineFact]
    public async Task TurnedOff_NothingIsCopied_AndNoProgramIsToldItCould()
    {
        _terminal.TakesClipboard = false;
        Print("\u001b]52;c;" + Base64("copied") + "\u0007");
        Assert.Empty(_copied);
        Assert.Equal("\u001b[?62;4;22c", await AnswerAsync(string.Empty));

        _terminal.TakesClipboard = true;
        Assert.Equal("\u001b[?62;4;22;52c", await AnswerAsync(string.Empty));
    }

    [EngineFact]
    public async Task AServersOwnCharacterSet_IsReadInWhatIsCopied()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 80, 24) { TakesClipboard = true, Charset = "Windows-1254" };
        var copied = new List<string>();
        terminal.ClipboardWritten += copied.Add;

        // The first is the Turkish letters as that set writes them, the second a program that wrote UTF-8 all the same.
        terminal.Feed(Encoding.ASCII.GetBytes("\u001b]52;c;" + Convert.ToBase64String([0xFD, 0xFE, 0xF0]) + "\u0007"));
        terminal.Feed(Encoding.ASCII.GetBytes("\u001b]52;c;" + Base64("\u0131\u015f\u011f") + "\u0007"));
        Assert.Equal(["\u0131\u015f\u011f", "\u0131\u015f\u011f"], copied);
    }
}
