using Elio.Terminal;
using SkiaSharp;

namespace Elio.UI.Terminal;

/// <summary>The strip to the left of a terminal that says when each line was written, which one it is, or both.</summary>
/// <remarks>Smaller than the text and fainter, so that it does not pass for a part of it.</remarks>
internal sealed class LineGutter : IDisposable
{
    private const float TextSize = 0.85f;
    private const byte Alpha = 0x80;
    private const int TimeLength = 8;

    // Room for numbers this long. The strip does not grow with them, which would make the terminal narrower under a program
    // that is running in it. Longer ones are drawn narrower.
    private const int Digits = 6;

    private readonly TerminalFonts _fonts;
    private readonly bool _times, _numbers;
    private readonly SKFont _font, _narrow;
    private readonly ushort[] _digits = new ushort[10];
    private readonly ushort _colon;
    private readonly float _advance, _timesFrom, _numbersTo;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly SKTextBlobBuilder _builder = new();

    // Drawn on one thread and pointed at on another.
    private volatile LineMark[] _drawn = [];

    public LineGutter(TerminalFonts fonts, bool times, bool numbers)
    {
        (_fonts, _times, _numbers) = (fonts, times, numbers);
        _font = fonts.Smaller(TextSize);
        _narrow = fonts.Smaller(TextSize);
        for (int i = 0; i < _digits.Length; i++) _digits[i] = _font.GetGlyph('0' + i);
        _colon = _font.GetGlyph(':');
        _advance = _font.MeasureText("0");

        float left = _advance / 2;
        _timesFrom = left;
        if (times) left += TimeLength * _advance;
        if (times && numbers) left += _advance * 1.5f;
        if (numbers) left += Digits * _advance;
        _numbersTo = left;

        // On whole pixels, as the cells beside it are.
        Width = MathF.Ceiling((left + _advance) * (float)fonts.Scale) / (float)fonts.Scale;
    }

    public float Width { get; }

    /// <summary>When the line was written that stood on a row the last time this was drawn. Null for none.</summary>
    public DateTime? WrittenAt(int row) => _drawn is LineMark[] drawn && row < drawn.Length ? drawn[row].WrittenAt : null;

    /// <param name="marks">One for each row, from the top.</param>
    /// <param name="rows">How many of the rows have something to stand beside.</param>
    /// <param name="color">The color of the terminal's text.</param>
    public void Draw(SKCanvas canvas, IReadOnlyList<LineMark> marks, int rows, uint color)
    {
        rows = Math.Min(rows, marks.Count);
        _drawn = [.. marks.Take(rows)];
        bool any = false;
        long longest = 0;
        for (int row = 0; row < rows; row++)
        {
            LineMark mark = marks[row];
            if (mark.Continues) continue;

            longest = Math.Max(longest, mark.Number);
            if (!_times || mark.WrittenAt is not DateTime written) continue;

            DateTime at = written.ToLocalTime();
            SKPositionedRunBuffer time = _builder.AllocatePositionedRun(_font, TimeLength);
            Span<ushort> glyphs = time.Glyphs;
            Span<SKPoint> places = time.Positions;
            for (int i = 0; i < TimeLength; i++) places[i] = new SKPoint(_timesFrom + (i * _advance), Baseline(row));
            Two(glyphs, at.Hour);
            glyphs[2] = _colon;
            Two(glyphs[3..], at.Minute);
            glyphs[5] = _colon;
            Two(glyphs[6..], at.Second);
            any = true;
        }

        if (_numbers && longest > 0)
        {
            int length = LengthOf(longest);
            float squeeze = Math.Min(1, (float)Digits / length);
            _narrow.ScaleX = squeeze;
            for (int row = 0; row < rows; row++)
            {
                if (marks[row].Continues) continue;

                long number = marks[row].Number;
                int digits = LengthOf(number);
                SKPositionedRunBuffer run = _builder.AllocatePositionedRun(_narrow, digits);
                for (int i = 1; i <= digits; i++, number /= 10)
                {
                    run.Glyphs[digits - i] = _digits[number % 10];
                    run.Positions[digits - i] = new SKPoint(_numbersTo - (i * _advance * squeeze), Baseline(row));
                }

                any = true;
            }
        }

        if (!any) return;

        using SKTextBlob? text = _builder.Build();
        if (text is null) return;
        _paint.Color = new SKColor((byte)(color >> 16), (byte)(color >> 8), (byte)color, Alpha);
        canvas.DrawText(text, 0, 0, _paint);
    }

    private float Baseline(int row) => (row * _fonts.CellHeight) + _fonts.Baseline;

    private void Two(Span<ushort> glyphs, int number) => (glyphs[0], glyphs[1]) = (_digits[number / 10], _digits[number % 10]);

    private static int LengthOf(long number)
    {
        int length = 1;
        while ((number /= 10) > 0) length++;
        return length;
    }

    public void Dispose()
    {
        _builder.Dispose();
        _paint.Dispose();
        _narrow.Dispose();
        _font.Dispose();
    }
}
