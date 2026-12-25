using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Elio.UI.Terminal;

/// <summary>The fonts and cell size for one display scale and text size. Glyph lookups only happen on the render thread.</summary>
internal sealed class TerminalFonts
{
    private const int MaxCachedLigatures = 4096;

    // Bundled so the terminal looks the same everywhere. System fonts also differ in how they
    // render: Cascadia Mono, a variable font, comes out bold through Skia on Windows.
    private const string Family = "JetBrains Mono";
    private static readonly SKTypeface[] Typefaces = [Load("Regular"), Load("Bold"), Load("Italic"), Load("BoldItalic")];
    private static readonly SKFontStyle[] Styles = [SKFontStyle.Normal, SKFontStyle.Bold, SKFontStyle.Italic, SKFontStyle.BoldItalic];

    // The weight from which a typeface counts as bold, and how far a regular one is slanted to stand in for an italic.
    private const int BoldWeight = 600;
    private const float SyntheticSlant = -0.2f;

    private static readonly Dictionary<(double, double, string), TerminalFonts> Cache = [];
    private static readonly Dictionary<string, SKTypeface[]?> Families = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<Task<IReadOnlyList<string>>> FixedPitch = new(() => Task.Run(FindFixedPitchFamilies));

    private readonly float _size;
    private readonly SKFont[] _styles = new SKFont[4];

    // The bundled font at the same size, asked first for a character the user's own font does not have. Null when
    // the bundled font is the one in use.
    private readonly SKFont[]? _bundled;
    private readonly Dictionary<ulong, (SKFont Font, ushort Glyph)> _glyphs = [];
    private readonly Dictionary<string, SKFont> _fallbacks = [];
    private readonly Dictionary<(string, SKFont), (ushort[], SKPoint[])> _clusters = [];
    private readonly Dictionary<(string, SKFont), ushort[]?> _ligatures = [];
    private readonly Dictionary<SKTypeface, SKShaper> _shapers = [];

    public float CellWidth { get; }
    public float CellHeight { get; }
    public float Baseline { get; }
    public float UnderlineOffset { get; }
    public double Scale { get; }

    /// <param name="family">A font installed on this computer, by name. Null or a name nothing answers to is the bundled font.</param>
    public static TerminalFonts For(double scale, double size, string? family = null)
    {
        SKTypeface[] typefaces = TypefacesOf(family);
        string key = ReferenceEquals(typefaces, Typefaces) ? string.Empty : family!.Trim();
        lock (Cache)
        {
            if (!Cache.TryGetValue((scale, size, key), out TerminalFonts? fonts)) Cache[(scale, size, key)] = fonts = new TerminalFonts(scale, (float)size, typefaces);
            return fonts;
        }
    }

    /// <summary>
    /// The installed fonts whose characters are all one width, which is what a terminal's grid needs, in the order of
    /// their names. The bundled font is not among them unless it is installed as well.
    /// </summary>
    /// <remarks>
    /// Asked of the system once, and in the background, since it means opening every installed font. That can take
    /// many seconds on a busy computer.
    /// </remarks>
    public static Task<IReadOnlyList<string>> FixedPitchFamiliesAsync() => FixedPitch.Value;

    private static IReadOnlyList<string> FindFixedPitchFamilies()
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string family in SKFontManager.Default.FontFamilies)
        {
            // Names that start with a dot or an at sign are the system's own, or the sideways forms of East Asian fonts.
            if (family.Length == 0 || family[0] is '.' or '@') continue;

            try
            {
                using SKTypeface? typeface = SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal);
                if (typeface is { IsFixedPitch: true }) found.Add(family);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A font file the system lists and cannot open is one font less to choose from.
            }
        }

        return [.. found];
    }

    private static SKTypeface[] TypefacesOf(string? family)
    {
        string name = family?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Equals(Family, StringComparison.OrdinalIgnoreCase)) return Typefaces;

        lock (Families)
        {
            if (!Families.TryGetValue(name, out SKTypeface[]? known)) Families[name] = known = Match(name);
            return known ?? Typefaces;
        }
    }

    private static SKTypeface[]? Match(string family)
    {
        SKTypeface? regular = SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal);

        // Asked for a font it does not have, a system answers with one it does. That is not what was chosen.
        if (regular is null || !regular.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase))
        {
            regular?.Dispose();
            return null;
        }

        var typefaces = new SKTypeface[4];
        typefaces[0] = regular;
        for (int i = 1; i < typefaces.Length; i++)
        {
            SKTypeface? styled = SKFontManager.Default.MatchFamily(family, Styles[i]);
            typefaces[i] = styled is not null && styled.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase) ? styled : regular;
        }

        return typefaces;
    }

    private TerminalFonts(double scale, float size, SKTypeface[] typefaces)
    {
        Scale = scale;
        _size = size;
        for (int i = 0; i < _styles.Length; i++) _styles[i] = Styled(new SKFont(typefaces[i], _size), bold: (i & 1) != 0, italic: (i & 2) != 0);
        if (!ReferenceEquals(typefaces, Typefaces))
        {
            _bundled = new SKFont[4];
            for (int i = 0; i < _bundled.Length; i++) _bundled[i] = Configure(new SKFont(Typefaces[i], _size));
        }

        // The grid is rounded to whole device pixels, otherwise neighbouring cells drift apart.
        SKFont regular = _styles[0];
        regular.GetFontMetrics(out SKFontMetrics metrics);
        float deviceScale = (float)scale;
        CellWidth = MathF.Round(regular.MeasureText("M") * deviceScale) / deviceScale;
        CellHeight = MathF.Ceiling((metrics.Descent - metrics.Ascent) * deviceScale) / deviceScale;
        Baseline = MathF.Round(-metrics.Ascent * deviceScale) / deviceScale;
        UnderlineOffset = Math.Max(metrics.UnderlinePosition ?? 2, 1);
    }

    private static SKTypeface Load(string style)
    {
        using Stream stream = typeof(TerminalFonts).Assembly.GetManifestResourceStream($"Elio.UI.Fonts.JetBrainsMono-{style}.ttf")!;
        return SKTypeface.FromStream(stream);
    }

    // A family without a bold or an italic of its own answers with its regular face. Bold and italic text would
    // then look like the rest, so the missing style is drawn from the regular one.
    private static SKFont Styled(SKFont font, bool bold, bool italic)
    {
        if (bold && font.Typeface.FontWeight < BoldWeight) font.Embolden = true;
        if (italic && font.Typeface.FontSlant == SKFontStyleSlant.Upright) font.SkewX = SyntheticSlant;
        return Configure(font);
    }

    private static SKFont Configure(SKFont font)
    {
        font.Edging = SKFontEdging.Antialias;
        font.Hinting = SKFontHinting.Slight;
        font.Subpixel = true;
        return font;
    }

    /// <summary>The regular font at a part of its size, for what stands beside the text. Whoever asks for it disposes it.</summary>
    public SKFont Smaller(float part) => Configure(new SKFont(_styles[0].Typeface, _size * part));

    public SKFont Style(bool bold, bool italic) => _styles[(bold ? 1 : 0) + (italic ? 2 : 0)];

    public (SKFont Font, ushort Glyph) Resolve(uint codepoint, bool bold, bool italic)
    {
        ulong key = codepoint | (bold ? 1UL << 32 : 0) | (italic ? 1UL << 33 : 0);
        if (_glyphs.TryGetValue(key, out var found)) return found;

        SKFont font = Style(bold, italic);
        ushort glyph = font.GetGlyph((int)codepoint);

        // Box drawing and the like are in the bundled font, made to meet from cell to cell, which a font picked by
        // the system for the one character would not.
        if (glyph == 0 && _bundled?[(bold ? 1 : 0) + (italic ? 2 : 0)] is SKFont bundled && bundled.GetGlyph((int)codepoint) is var own && own != 0) (font, glyph) = (bundled, own);
        if (glyph == 0)
        {
            SKFont? fallback = Fallback(codepoint, bold, italic);
            if (fallback is not null && fallback.GetGlyph((int)codepoint) is var other && other != 0) (font, glyph) = (fallback, other);
        }

        return _glyphs[key] = (font, glyph);
    }

    private SKShaper Shaper(SKFont font)
    {
        if (!_shapers.TryGetValue(font.Typeface, out SKShaper? shaper)) _shapers[font.Typeface] = shaper = new SKShaper(font.Typeface);
        return shaper;
    }

    /// <summary>Places a character made of several code points, such as a letter with a combining accent.</summary>
    public (ushort[] Glyphs, SKPoint[] Positions) Shape(string cluster, SKFont font)
    {
        var key = (cluster, font);
        if (_clusters.TryGetValue(key, out var shaped)) return shaped;

        SKShaper.Result result = Shaper(font).Shape(cluster, 0, 0, font);
        return _clusters[key] = (result.Codepoints.Select(c => (ushort)c).ToArray(), result.Points);
    }

    /// <summary>
    /// Swaps in ligature glyphs for a run of cells. The font keeps one glyph per cell, so the grid is unaffected.
    /// </summary>
    public void ApplyLigatures(string text, SKFont font, Span<ushort> glyphs)
    {
        var key = (text, font);
        if (!_ligatures.TryGetValue(key, out ushort[]? shaped))
        {
            if (_ligatures.Count >= MaxCachedLigatures) _ligatures.Clear();

            uint[] output = Shaper(font).Shape(text, 0, 0, font).Codepoints;
            shaped = output.Length == text.Length ? output.Select(c => (ushort)c).ToArray() : null;
            _ligatures[key] = shaped;
        }

        shaped?.CopyTo(glyphs);
    }

    private SKFont? Fallback(uint codepoint, bool bold, bool italic)
    {
        var style = (bold, italic) switch
        {
            (true, true) => SKFontStyle.BoldItalic,
            (true, false) => SKFontStyle.Bold,
            (false, true) => SKFontStyle.Italic,
            _ => SKFontStyle.Normal,
        };

        SKTypeface? typeface = SKFontManager.Default.MatchCharacter(_styles[0].Typeface.FamilyName, style, null, (int)codepoint);
        if (typeface is null) return null;

        string name = $"{typeface.FamilyName}/{typeface.FontWeight}/{typeface.FontSlant}";
        if (!_fallbacks.TryGetValue(name, out SKFont? font)) _fallbacks[name] = font = Configure(new SKFont(typeface, _size));
        return font;
    }
}
