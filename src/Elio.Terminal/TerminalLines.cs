using Elio.Terminal.Native;

namespace Elio.Terminal;

/// <summary>What there is to say beside one row of the screen.</summary>
/// <param name="Number">Which line it is, counted from 1 since the terminal was opened or its history was last cleared.</param>
/// <param name="Continues">Whether the row goes on with a line that did not fit into the rows above it.</param>
/// <param name="WrittenAt">When the line was last written to, to the second, in UTC. Null for one that is older than the terminal, or was never written to.</param>
public readonly record struct LineMark(long Number, bool Continues, DateTime? WrittenAt);

// The part of a session that knows which line each row is and when it came.
//
// The engine counts rows, and what it counts changes: the oldest rows leave the history a page at a time, and every row
// is broken anew when the width changes. A line, which is what a program ended with a line break, stays what it is. So
// the count kept here is of lines, up to the place where the history ends and the screen begins. Rows above that place no
// longer change, which means that each is looked at once, when it gets there. The ones below it are looked at when asked.
public sealed partial class TerminalSession
{
    // How many rows are looked at in one go when somebody scrolls back to what has not been looked at.
    private const int LookBack = 512;

    // The engine throws away the oldest page of the history as a whole as soon as there are more rows than it was told to
    // keep. A page has room for about this many cells, and so for a great many rows of a narrow terminal.
    private const int CellsInPage = 47_000;

    // Stands for the time of a line that was there before this terminal was.
    private const long NobodyKnows = long.MinValue;

    /// <summary>What tells the time. Replaced in tests.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    // Rows are counted from the first one there ever was, or from the last time all of them were broken anew: _gone of
    // them have left the history, and the screen starts at _screenAt.
    private long _gone;
    private long _screenAt;

    // How many lines ended above the screen, and which rows above it go on in the next one, from _lookedAt on.
    private long _linesAbove;
    private long _lookedAt;
    private readonly List<long> _wrapped = [];

    // Follows the last row of the history. How far it has moved up is how many rows have left.
    private nint _lastAbove;
    private bool _hasLastAbove;
    private bool _lastAboveWraps;

    // From each of these lines on, that is when they were written, in seconds.
    private readonly List<(long Line, long Second)> _written = [];
    private long _cursorLine = 1;

    // What was written began by leaving the line the cursor was on, without a word more on it.
    private bool _leftLine;

    // The screen was erased, so whatever is on it now was written since.
    private bool _erased;

    // The width changed while a full-screen program was showing, so the rows of the shell's screen are to be counted again.
    private bool _countAgain;

    // How much has been given to the engine since rows were last counted. More than this at once could push rows through the
    // whole history before anyone has looked at them.
    private nuint _uncounted;
    private readonly nuint _countEvery;

    private readonly int _historyLines;
    private nuint _historyRows;

    /// <summary>
    /// Tells the engine how many rows to keep: as many as were asked for and a page more, so that those are still there
    /// when it has thrown one away.
    /// </summary>
    private unsafe void KeepHistory(int columns)
    {
        nuint rows = (nuint)(_historyLines + (CellsInPage / columns));
        if (rows == _historyRows) return;
        _historyRows = rows;
        Check(Ghostty.TerminalSet(_terminal, Ghostty.TerminalOptScrollbackMaxLines, &rows));
    }

    /// <summary>Output is about to be given to the engine. Called with the terminal held.</summary>
    private void BeforeOutput(ReadOnlySpan<byte> data)
    {
        // Some programs, and most devices on a serial port, send the line break first and the text after it. What they
        // wrote before is not of now because of that.
        if (_uncounted == 0) (_leftLine, _erased) = (data.TrimStart((byte)'\r').StartsWith((byte)'\n'), false);
        _erased = _erased || (data.Contains((byte)'\e') && (data.IndexOf("\e[2J"u8) >= 0 || data.IndexOf("\e[1J"u8) >= 0 || data.IndexOf("\e[H\e[J"u8) >= 0 || data.IndexOf("\ec"u8) >= 0));
    }

    /// <summary>Takes note of the rows that output added. Called with the terminal held, after every write.</summary>
    private void CountLines()
    {
        if (_uncounted == 0) return;

        _uncounted = 0;
        if (AlternateScreen) return;

        if (_countAgain) CountAgain();
        else Advance();

        long line = _linesAbove + 1 + LinesEnding(0, Value(Ghostty.TerminalDataCursorY), Ghostty.PointTagActive);
        NoteTime(_erased ? _linesAbove + 1 : Math.Min(line, _leftLine ? _cursorLine + 1 : _cursorLine));
        _cursorLine = line;
    }

    private unsafe void Advance()
    {
        long above = Rows(Ghostty.TerminalDataScrollbackRows);
        if (_hasLastAbove)
        {
            Ghostty.PointCoordinate last = default;

            // It can only have gone because the history was cleared. What is on the screen is counted from 1 again.
            if (Ghostty.TrackedGridRefPoint(_lastAbove, Ghostty.PointTagScreen, &last) != Ghostty.Success) ForgetLinesAbove();
            else _gone = _screenAt - 1 - last.Y;
        }

        if (_screenAt == _gone + above) return;

        _linesAbove += LinesEnding(_screenAt - _gone, above, Ghostty.PointTagScreen, _wrapped);
        _screenAt = _gone + above;
        FollowLastAbove(wraps: _wrapped.Count > 0 && _wrapped[^1] == _screenAt - 1);
        DropWhatIsGone();
    }

    private void ForgetLinesAbove()
    {
        int kept = Math.Max(0, WrittenBefore(_linesAbove + 1) - 1);
        _written.RemoveRange(0, Math.Min(kept, _written.Count));
        for (int i = 0; i < _written.Count; i++) _written[i] = (Math.Max(1, _written[i].Line - _linesAbove), _written[i].Second);
        _cursorLine = Math.Max(1, _cursorLine - _linesAbove);
        _wrapped.Clear();
        (_gone, _screenAt, _lookedAt, _linesAbove, _hasLastAbove) = (0, 0, 0, 0, false);
    }

    private unsafe void FollowLastAbove(bool wraps)
    {
        (_hasLastAbove, _lastAboveWraps) = (false, wraps);
        if (_screenAt == _gone) return;

        var point = new Ghostty.Point { Tag = Ghostty.PointTagScreen, X = 0, Y = (uint)(_screenAt - 1 - _gone) };
        if (_lastAbove != 0)
        {
            _hasLastAbove = Ghostty.TrackedGridRefSet(_lastAbove, _terminal, point) == Ghostty.Success;
            return;
        }

        fixed (nint* created = &_lastAbove) _hasLastAbove = Ghostty.TerminalGridRefTrack(_terminal, point, created) == Ghostty.Success;
    }

    // Now and then, so that what is moved up in the lists is worth it.
    private void DropWhatIsGone()
    {
        _lookedAt = Math.Max(_lookedAt, _gone);
        int rows = LowerBound(_wrapped, _gone);
        if (rows > 1024 && rows > _wrapped.Count / 2) _wrapped.RemoveRange(0, rows);

        // As many lines as there are rows, at most, are still in the history.
        int times = WrittenBefore(_linesAbove + 1 - (_screenAt - _gone)) - 1;
        if (times > 1024 && times > _written.Count / 2) _written.RemoveRange(0, times);
    }

    /// <summary>
    /// The rows were broken anew for another width, or moved between the history and the screen because its height changed.
    /// The row that was the last above the screen still belongs to the same line, and everything is counted from there.
    /// </summary>
    private unsafe void CountAgain()
    {
        _countAgain = false;
        long above = Rows(Ghostty.TerminalDataScrollbackRows);
        long known = -1;
        if (_hasLastAbove)
        {
            Ghostty.PointCoordinate last = default;
            if (Ghostty.TrackedGridRefPoint(_lastAbove, Ghostty.PointTagScreen, &last) == Ghostty.Success) known = last.Y;
            else ForgetLinesAbove();
        }

        // Lines that ended before the known row, and then those up to the screen, whichever comes first.
        long before = _linesAbove - (_hasLastAbove && !_lastAboveWraps ? 1 : 0);
        _linesAbove = above > known
            ? before + LinesEnding(Math.Max(known, 0), above, Ghostty.PointTagScreen)
            : before - LinesEnding(above, known, Ghostty.PointTagScreen);
        _wrapped.Clear();
        (_gone, _screenAt, _lookedAt) = (0, above, above);
        FollowLastAbove(wraps: above > 0 && Wraps(above - 1));
    }

    private void NoteTime(long from)
    {
        long second = _repeats ? NobodyKnows : Time.GetUtcNow().ToUnixTimeSeconds();
        while (_written.Count > 0 && _written[^1].Line >= from) _written.RemoveAt(_written.Count - 1);
        if (_written.Count == 0 || _written[^1].Second != second) _written.Add((from, second));
    }

    /// <summary>How many lines end in the rows from one to just before another.</summary>
    /// <param name="wrapped">Is given the other rows, which go on in the next one, counted as they are here.</param>
    /// <remarks>
    /// Asked for a row, the engine goes through its pages to find it, and a long history has thousands. The rows of one page
    /// follow each other though, and a reference names the page and the row in it, so only both ends of a stretch are asked for.
    /// </remarks>
    private unsafe long LinesEnding(long from, long to, int tag, List<long>? wrapped = null)
    {
        long lines = 0;
        while (from < to)
        {
            Ghostty.GridRef row = default, last = default;
            if (!RowAt(tag, from, &row)) break;

            // Where the last one is in a later page, that page starts as many rows before it as its place in there says.
            long end = Math.Min(to, from + (CellsInPage / _columns) + 1);
            while (RowAt(tag, end - 1, &last) && last.Node != row.Node && end - 1 - last.Y > from) end -= last.Y + 1;
            if (last.Node != row.Node) end = from + 1;
            for (; from < end; from++, row.Y++)
            {
                if (!Wraps(&row)) lines++;
                else wrapped?.Add(_gone + from);
            }
        }

        return lines;
    }

    private unsafe bool Wraps(long row, int tag = Ghostty.PointTagScreen)
    {
        Ghostty.GridRef reference = default;
        return RowAt(tag, row, &reference) && Wraps(&reference);
    }

    private unsafe long Rows(int data)
    {
        nuint rows = 0;
        return Ghostty.TerminalGet(_terminal, data, &rows) == Ghostty.Success ? (long)rows : 0;
    }

    private unsafe int Value(int data)
    {
        ushort value = 0;
        return Ghostty.TerminalGet(_terminal, data, &value) == Ghostty.Success ? value : 0;
    }

    private static int LowerBound(List<long> rows, long row)
    {
        int index = rows.BinarySearch(row);
        return index < 0 ? ~index : index;
    }

    /// <summary>How many of the notes are for this line or one before it. The last of them is the one that says when it was written.</summary>
    private int WrittenBefore(long line)
    {
        int low = 0, high = _written.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_written[middle].Line <= line) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    private DateTime? WrittenAt(long line) =>
        WrittenBefore(line) is > 0 and int count && _written[count - 1].Second is not NobodyKnows and long second
            ? DateTimeOffset.FromUnixTimeSeconds(second).UtcDateTime
            : null;

    /// <summary>The number of the line a row of the history belongs to. The row is counted as they are here, not as the engine does.</summary>
    private long LineAbove(long row)
    {
        if (row < _lookedAt)
        {
            long from = Math.Max(_gone, Math.Min(row, _lookedAt - LookBack));
            var found = new List<long>();
            LinesEnding(from - _gone, _lookedAt - _gone, Ghostty.PointTagScreen, found);
            _wrapped.InsertRange(0, found);
            _lookedAt = from;
        }

        int wrapped = _wrapped.Count - LowerBound(_wrapped, row);
        return _linesAbove + 1 - (_screenAt - row - wrapped);
    }

    /// <summary>
    /// Says for each row the screen shows now which line it is and when that was written. Nothing is said while a full-screen
    /// program is showing: what it draws are not lines. Called with the terminal held.
    /// </summary>
    private unsafe void ReadLineMarks(List<LineMark> into)
    {
        into.Clear();
        if (AlternateScreen || _countAgain) return;

        Ghostty.Scrollbar bar = default;
        if (Ghostty.TerminalGet(_terminal, Ghostty.TerminalDataScrollbar, &bar) != Ghostty.Success) return;

        long top = (long)bar.Offset + _gone;
        bool continues = bar.Offset > 0 && Wraps((long)bar.Offset - 1);
        long line = top < _screenAt ? LineAbove(top) : _linesAbove + 1 + LinesEnding(0, top - _screenAt, Ghostty.PointTagActive);
        DateTime? written = WrittenAt(line);
        for (int row = 0; row < (int)bar.Length; row++)
        {
            into.Add(new LineMark(line, continues, written));
            continues = Wraps(row, Ghostty.PointTagViewport);
            if (!continues) written = WrittenAt(++line);
        }
    }
}
