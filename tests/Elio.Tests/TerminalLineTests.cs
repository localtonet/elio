using System.Globalization;
using System.Text;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>Which line each row of a terminal belongs to, and when that line came.</summary>
public sealed class TerminalLineTests : IAsyncDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private TerminalSession? _terminal;
    private int _columns, _rows;

    public async ValueTask DisposeAsync()
    {
        if (_terminal is not null) await _terminal.DisposeAsync();
    }

    private TerminalSession Open(int columns, int rows, int history = 10_000)
    {
        (_columns, _rows) = (columns, rows);
        return _terminal = new TerminalSession(new ScriptedTransport(), columns, rows, scrollbackLines: history) { Time = _clock };
    }

    private void Say(string text) => _terminal!.Feed(Encoding.UTF8.GetBytes(text));

    private void Wait(int seconds) => _clock.Now += TimeSpan.FromSeconds(seconds);

    // The rows on the screen with what is said beside each: its number, or nothing for one that continues, and the
    // seconds since the start.
    private List<(string Text, LineMark Mark)> Look()
    {
        var rows = new SortedDictionary<int, string>();
        var marks = new List<LineMark>();
        TerminalFrame frame = _terminal!.ReadFrame((y, cells) =>
        {
            var text = new StringBuilder();
            foreach (TerminalCell cell in cells) text.Append(cell.Codepoint == 0 ? ' ' : (char)cell.Codepoint);
            rows[y] = text.ToString().TrimEnd();
        }, FrameRead.All, marks)!.Value;
        if (marks.Count == 0) return [];
        Assert.Equal(frame.Rows, marks.Count);
        return rows.Values.Zip(marks).ToList();
    }

    // Every row there is, from the top of the history.
    private List<string> Everything()
    {
        var rows = new List<string>();
        _terminal!.Scroll(-100_000);
        while (true)
        {
            ScrollPosition at = _terminal.ScrollPosition;
            rows.RemoveRange((int)at.Offset, rows.Count - (int)at.Offset);
            rows.AddRange(Look().Select(r => r.Text));
            if (at.Offset + at.Visible >= at.Total) return rows;
            _terminal.Scroll((int)at.Visible);
        }
    }

    private string Beside(int rows) => string.Join('|', Look().Take(rows).Select(r => r.Mark.Continues ? "" : $"{r.Mark.Number}@{Seconds(r.Mark)}"));

    private static string Seconds(LineMark mark) =>
        mark.WrittenAt is DateTime at ? (at - new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc)).TotalSeconds.ToString(CultureInfo.InvariantCulture) : "?";

    [EngineFact]
    public void EachLine_HasItsNumber_AndTheTimeItWasLastWritten()
    {
        Open(20, 8);
        Assert.Equal("1@?|2@?", Beside(2));
        Say("$ ");
        Wait(5);
        Say("m");
        Say("ake\r\n");
        Wait(1);
        Say("one\r\ntwo\r\n");
        Wait(1);
        Say("a line that is longer than twenty characters\r\n$ ");
        Assert.Equal("1@5|2@6|3@6|4@7|||5@7", Beside(7));
    }

    [EngineFact]
    public void ALineBreakThatComesFirst_LeavesTheTimeOfWhatIsBeforeIt()
    {
        Open(20, 8);
        Say("\r\nfirst");
        Wait(1);
        Say("\r\nsecond");
        Wait(1);
        Say("\r\r\nthird");
        Wait(1);

        // Written over, as a progress bar does.
        Say("\rthird, done\r\n");
        Assert.Equal("1@?|2@0|3@1|4@3|5@3", Beside(5));
    }

    [EngineFact]
    public void ClearingTheHistory_StartsAt1Again()
    {
        Open(20, 4);
        for (int i = 1; i <= 10; i++) Say($"line {i}\r\n");
        Wait(1);
        Say("$ ");
        Assert.Equal("8@0|9@0|10@0|11@1", Beside(4));

        // Only the history: what is on the screen stays and is counted from the top.
        Say("\u001b[3J");
        Assert.Equal("1@0|2@0|3@0|4@1", Beside(4));
        Wait(1);
        Say("\r\nmore\r\n");
        Assert.Equal("2@0|3@0|4@1|5@2".Split('|')[1..], Beside(4).Split('|')[..3]);

        // What the command clear sends, with the next prompt in the same go.
        Say("\u001b[H\u001b[2J\u001b[3J$ ");
        Assert.Equal("1@2", Beside(1));

        // And everything, as reset does.
        for (int i = 1; i <= 10; i++) Say($"line {i}\r\n");
        Wait(1);
        Say("\u001bcfresh\r\n");
        Assert.Equal("1@3|2@3", Beside(2));
    }

    [EngineFact]
    public void WhereOnlyTheRowsAboveThePromptAreCleared_TheyAreOfNow()
    {
        Open(20, 4);
        for (int i = 1; i <= 10; i++) Say($"line {i}\r\n");
        Say("$ ");
        Wait(1);

        Say("\u001b[3;20H\u001b[1J\u001b[4;3H\u001b[3J");
        Assert.Equal(["", "", "", "$"], Look().Select(r => r.Text));
        Assert.Equal("1@1|2@1|3@1|4@1", Beside(4));
    }

    [EngineFact]
    public void AFullScreenProgram_HasNoLines_AndLeavesTheOthersAsTheyWere()
    {
        Open(20, 4);
        for (int i = 1; i <= 10; i++) Say($"line {i}\r\n");
        Say("$ vi\r\n");
        Wait(1);
        Say("\u001b[?1049h\u001b[H~\r\n~\r\n~\r\n~\r\n~\r\n~\r\n");
        Assert.Empty(Look());

        // It is resized in the middle of it, which breaks the lines of the shell anew.
        _terminal!.Resize(5, 6, 0, 0);
        Say("more\r\n");
        Assert.Empty(Look());
        _terminal.Resize(20, 4, 0, 0);
        Wait(1);
        Say("\u001b[?1049l$ ");
        Assert.Equal("9@0|10@0|11@0|12@2", Beside(4));
    }

    [EngineFact]
    public void ScrollingBack_ShowsTheSameNumbers()
    {
        Open(10, 5);
        for (int i = 1; i <= 2000; i++)
        {
            Say(i % 3 == 0 ? $"{i} is a longer line than fits\r\n" : $"{i}\r\n");
            if (i % 100 == 0) Wait(1);
        }

        _terminal!.Resize(9, 5, 0, 0);
        foreach (long row in new long[] { 3000, 1500, 1501, 0, 2999, 7 })
        {
            _terminal.ScrollToRow(row);
            Matches();
        }

        void Matches()
        {
            foreach (var (text, mark) in Look().Where(r => !r.Mark.Continues && r.Text.Length > 0))
            {
                int number = int.Parse(text.Split(' ')[0], CultureInfo.InvariantCulture);
                Assert.Equal(number, mark.Number);
                Assert.Equal(((number - 1) / 100).ToString(CultureInfo.InvariantCulture), Seconds(mark));
            }
        }
    }

    // Every line says which one it is and when it came. Whatever happens to the terminal, what stands beside it has to agree.
    [EngineTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void WhateverHappens_TheNumbersAndTimesAgree(int seed)
    {
        var random = new Random(seed);
        int history = random.Next(3) == 0 ? 100 : random.Next(100, 1500);
        Open(random.Next(8, 60), random.Next(2, 30), history);
        int line = 1, second = 0;
        var done = new List<string>();

        // When the size changes, the engine may keep empty rows under the last line. Those are lines like any other, so all
        // that come after have a higher number than they know of. How much higher is what can be seen above the first of them.
        var gaps = new List<(int From, long? Rows)> { (1, 0) };
        void Resize(int columns, int rows)
        {
            if (gaps[^1].From == line) gaps.RemoveAt(gaps.Count - 1);
            gaps.Add((line, null));
            _terminal!.Resize(_columns = columns, _rows = rows, 0, 0);
        }

        long EmptyRowsBefore(int number, long shown)
        {
            int gap = gaps.FindLastIndex(g => g.From <= number);
            if (gaps[gap].Rows is long known) return known;

            int measured = gaps.FindLastIndex(gap, g => g.Rows is not null);
            long rows = measured < 0 ? 0 : gaps[measured].Rows!.Value;
            List<string> all = Everything();
            for (int i = measured + 1; i <= gap; i++)
            {
                int row = all.FindIndex(t => t.StartsWith($"{gaps[i].From},", StringComparison.Ordinal)), above = row;
                if (row < 0)
                {
                    // So much was printed at once that it has left the history already, and there is nothing left to measure.
                    Assert.InRange(shown - number, rows, rows + (30 * (gap - measured)));
                    rows = shown - number;
                    break;
                }

                while (above > 0 && all[above - 1].Length == 0) above--;
                rows += row - above;
            }

            gaps[gap] = (gaps[gap].From, rows);
            return rows;
        }

        for (int step = 0; step < 400; step++)
        {
            switch (random.Next(12))
            {
                case 0:
                    Resize(random.Next(8, 60), random.Next(2, 30));
                    done.Add($"resize {_columns}x{_rows}");
                    break;
                case 1:
                    Resize(_columns, random.Next(2, 30));
                    done.Add($"rows {_rows}");
                    break;
                case 2:
                    Say("\u001b[?1049h\u001b[H" + string.Concat(Enumerable.Repeat("screen\r\n", random.Next(80))));
                    if (random.Next(2) == 0) Resize(random.Next(8, 60), _rows);
                    Assert.Empty(Look());
                    Say("\u001b[?1049l");
                    done.Add($"full screen, {_columns}x{_rows}");
                    break;
                case 3 when random.Next(8) == 0:
                    Say("\u001b[H\u001b[2J\u001b[3J");
                    line = 1;
                    gaps = [(1, 0)];
                    done.Add("clear");
                    break;
                case 4:
                    _terminal!.Scroll(random.Next(-40, 20));
                    done.Add("scroll");
                    break;
                case 5:
                    Wait(1);
                    second++;
                    break;
                default:
                    var text = new StringBuilder();
                    int count = random.Next(5) == 0 ? random.Next(3000) : random.Next(12);
                    for (int i = 0; i < count; i++)
                    {
                        text.Append(CultureInfo.InvariantCulture, $"{line++},{second}");
                        if (random.Next(4) == 0) text.Append(' ').Append('x', random.Next(150));
                        text.Append("\r\n");
                    }

                    // As it may come over a network, in pieces.
                    string all = text.ToString();
                    for (int at = 0; at < all.Length;)
                    {
                        int length = Math.Min(all.Length - at, random.Next(1, random.Next(2) == 0 ? 40 : 40_000));
                        Say(all.Substring(at, length));
                        at += length;
                    }

                    done.Add($"{count} lines");
                    break;
            }

            foreach (var (text, mark) in Look().Where(r => !r.Mark.Continues && r.Text.Contains(',')))
            {
                string[] said = text.Split(' ')[0].Split(',');
                int number = int.Parse(said[0], CultureInfo.InvariantCulture);
                Assert.True(mark.Number == number + EmptyRowsBefore(number, mark.Number) && said[1] == Seconds(mark),
                    $"Seed {seed}, history {history}, step {step}: \"{text}\" has {mark.Number}@{Seconds(mark)} beside it, after {string.Join(", ", done.TakeLast(12))}, gaps {string.Join(", ", gaps)}");
            }
        }
    }
}
