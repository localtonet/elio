using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Elio.Terminal;

/// <summary>
/// Reads the color schemes that other terminals keep in files, so that a theme made for one of them can be used
/// here: the themes of Ghostty and Kitty, iTerm2's .itermcolors, Windows Terminal's schemes and Alacritty's colors.
/// </summary>
/// <remarks>
/// Which of them a file is, is told from what is in it, as its name says little: a theme for Kitty and one for
/// Ghostty may both come with no ending at all. The file can be from anywhere, so nothing in it is trusted. What
/// cannot be read is left out rather than guessed at, nothing the file points to is fetched, and a file far longer
/// or more deeply nested than a color scheme is given up on.
/// </remarks>
public static class TerminalThemeFile
{
    // A color scheme is a few thousand characters, and a settings file that holds hundreds of them is still far
    // under this. Anything longer is some other file, and reading it would only cost time and memory.
    private const int LongestText = 1024 * 1024;

    // No color scheme is nested anywhere near this deep, and what reads XML and JSON keeps something for every level
    // it is inside of. It is the depth JSON is read to unless told otherwise.
    private const int DeepestNesting = 64;

    // Where a theme made for Kitty says what it is called. To Kitty it is a comment, but its list of themes reads it.
    private const string KittyName = "## name:";

    // The sixteen colors in the order a terminal numbers them, as Windows Terminal names them.
    private static readonly string[] WindowsTerminalColors =
    [
        "black", "red", "green", "yellow", "blue", "purple", "cyan", "white",
        "brightBlack", "brightRed", "brightGreen", "brightYellow", "brightBlue", "brightPurple", "brightCyan", "brightWhite",
    ];

    // The same sixteen as Alacritty names them, each with the heading it is found under.
    private static readonly string[] AlacrittyColors =
    [
        "colors.normal.black", "colors.normal.red", "colors.normal.green", "colors.normal.yellow",
        "colors.normal.blue", "colors.normal.magenta", "colors.normal.cyan", "colors.normal.white",
        "colors.bright.black", "colors.bright.red", "colors.bright.green", "colors.bright.yellow",
        "colors.bright.blue", "colors.bright.magenta", "colors.bright.cyan", "colors.bright.white",
    ];

    /// <summary>The themes a file holds, or none when it is not a color scheme this reader knows.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="name">What to call a theme that does not name itself: the file's name without its extension.</param>
    public static IReadOnlyList<TerminalTheme> Read(string text, string name)
    {
        if (text is null || text.Length > LongestText) return [];

        // Some programs put a mark at the very start of a file to say how it is encoded. It is part of no format, and
        // XML does not even allow a space before its first line.
        text = text.TrimStart('\uFEFF').TrimStart();
        if (text.Length == 0) return [];

        switch (text[0])
        {
            case '<':
                return One(ReadItermColors(text)?.ToTheme(name));

            // Windows Terminal's settings may begin with a comment, which nothing else that is read here starts with.
            case '{' or '/':
                return ReadWindowsTerminal(text, name);

            // The other three are lines of settings, and a file for one of them is not taken for another: Alacritty's
            // colors are found only under its own headings, a line of Ghostty's has an equals sign after the key, and
            // a line of Kitty's has none.
            default:
                return One(ReadAlacritty(text).ToTheme(name) ?? ReadGhostty(text)?.ToTheme(name) ?? ReadKitty(text).ToTheme(name));
        }
    }

    private static TerminalTheme[] One(TerminalTheme? theme) => theme is null ? [] : [theme];

    // Ghostty: "key = value", each on a line of its own, and the sixteen colors as lines of "palette = 4=#7aa2f7".
    private static Scheme? ReadGhostty(string text)
    {
        var scheme = new Scheme();
        foreach (ReadOnlySpan<char> whole in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = whole.Trim();
            if (line.IsEmpty || line[0] == '#') continue;

            // A heading in brackets is TOML, which also writes "key = value" but means other things by the keys: a
            // background under a heading may be that of a search match.
            if (line[0] == '[') return null;

            int equals = line.IndexOf('=');
            if (equals < 0) continue;

            // Ghostty takes a value in double quotes as the value without them.
            ReadOnlySpan<char> value = line[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];

            switch (line[..equals].Trim())
            {
                case "background":
                    scheme.Background = Color(value);
                    break;
                case "foreground":
                    scheme.Foreground = Color(value);
                    break;
                case "cursor-color":
                    scheme.Cursor = Color(value);
                    break;
                case "selection-background":
                    scheme.Selection = Color(value);
                    break;
                case "palette":
                    int split = value.IndexOf('=');
                    if (split > 0 && Index(value[..split]) is int index) scheme.Ansi[index] = Color(value[(split + 1)..]);
                    break;
            }
        }

        return scheme;
    }

    // Kitty: "key value", each on a line of its own, and the sixteen colors as color0 to color15. A cursor or a
    // selection of "none" is no color, as is everything else that is not one.
    private static Scheme ReadKitty(string text)
    {
        var scheme = new Scheme();
        foreach (ReadOnlySpan<char> whole in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = whole.Trim();
            if (line.IsEmpty) continue;

            if (line[0] == '#')
            {
                if (scheme.Name is null && line.StartsWith(KittyName, StringComparison.OrdinalIgnoreCase)) scheme.Name = line[KittyName.Length..].ToString();
                continue;
            }

            int space = line.IndexOfAny(' ', '\t');
            if (space < 0) continue;

            ReadOnlySpan<char> key = line[..space], value = line[space..];
            switch (key)
            {
                case "background":
                    scheme.Background = Color(value);
                    break;
                case "foreground":
                    scheme.Foreground = Color(value);
                    break;
                case "cursor":
                    scheme.Cursor = Color(value);
                    break;
                case "selection_background":
                    scheme.Selection = Color(value);
                    break;
                default:
                    const string Numbered = "color";
                    if (key.StartsWith(Numbered, StringComparison.Ordinal) && Index(key[Numbered.Length..]) is int index) scheme.Ansi[index] = Color(value);
                    break;
            }
        }

        return scheme;
    }

    // Alacritty: TOML. Its colors are text in quotes, each under a heading such as [colors.primary], so headings and
    // lines of key = "text" are all of TOML that is read here.
    private static Scheme ReadAlacritty(string text)
    {
        var scheme = new Scheme();
        ReadOnlySpan<char> table = default;
        foreach (ReadOnlySpan<char> whole in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = whole.Trim();
            if (line.IsEmpty || line[0] == '#') continue;

            if (line[0] == '[')
            {
                // A heading that is not understood, the [[double]] kind that starts a list among them, still ends the
                // table before it: the keys under it are not that table's.
                int close = line.IndexOf(']');
                table = close < 0 ? "[" : line[1..close].Trim();
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals < 0) continue;

            // A key may carry part of its heading, primary.background under [colors], so the two are read as one path.
            ReadOnlySpan<char> key = line[..equals].Trim();
            string path = table.IsEmpty ? key.ToString() : string.Concat(table, ".", key);
            uint? color = Color(Quoted(line[(equals + 1)..]));
            switch (path)
            {
                case "colors.primary.background":
                    scheme.Background = color;
                    break;
                case "colors.primary.foreground":
                    scheme.Foreground = color;
                    break;
                case "colors.cursor.cursor":
                    scheme.Cursor = color;
                    break;
                case "colors.selection.background":
                    scheme.Selection = color;
                    break;
                default:
                    int index = Array.IndexOf(AlacrittyColors, path);
                    if (index >= 0) scheme.Ansi[index] = color;
                    break;
            }
        }

        return scheme;
    }

    // The text of a TOML value in single or double quotes. What follows the closing quote is a comment.
    private static ReadOnlySpan<char> Quoted(ReadOnlySpan<char> value)
    {
        value = value.TrimStart();
        if (value.IsEmpty || value[0] is not ('"' or '\'')) return default;

        int length = value[1..].IndexOf(value[0]);
        return length < 0 ? default : value.Slice(1, length);
    }

    // Windows Terminal: JSON. A scheme somebody shares is one object, and the settings file keeps every scheme it
    // knows in a list called "schemes", between comments and with commas after the last items.
    private static IReadOnlyList<TerminalTheme> ReadWindowsTerminal(string text, string name)
    {
        try
        {
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = DeepestNesting };
            using JsonDocument document = JsonDocument.Parse(text, options);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];

            if (!root.TryGetProperty("schemes", out JsonElement schemes) || schemes.ValueKind != JsonValueKind.Array) return One(WindowsTerminalScheme(root).ToTheme(name));

            var themes = new List<TerminalTheme>();
            foreach (JsonElement item in schemes.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && WindowsTerminalScheme(item).ToTheme(name) is { } theme) themes.Add(theme);
            }

            return themes;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            // Not JSON, or text that is not valid UTF-16, or half of a character written as an escape. The last is
            // only found out when the text it is in is looked at, which may be while a name is searched for.
            return [];
        }
    }

    /// <summary>
    /// The themes as a file of Windows Terminal, the one of these formats that has room for several and in which each
    /// says what it is called. <see cref="Read"/> gives them back as they were.
    /// </summary>
    public static string Write(IEnumerable<TerminalTheme> themes)
    {
        using var file = new MemoryStream();
        using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteStartArray("schemes");
            foreach (TerminalTheme theme in themes)
            {
                json.WriteStartObject();
                json.WriteString("name", theme.Name);
                json.WriteString("background", Written(theme.Background));
                json.WriteString("foreground", Written(theme.Foreground));
                json.WriteString("cursorColor", Written(theme.Cursor));
                json.WriteString("selectionBackground", Written(theme.SelectionBackground));
                for (int i = 0; i < WindowsTerminalColors.Length; i++) json.WriteString(WindowsTerminalColors[i], Written(theme.Ansi[i]));
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(file.ToArray());
    }

    private static string Written(uint color) => "#" + color.ToString("X6", CultureInfo.InvariantCulture);

    private static Scheme WindowsTerminalScheme(JsonElement json)
    {
        var scheme = new Scheme
        {
            Name = Text(json, "name"),
            Background = Color(Text(json, "background")),
            Foreground = Color(Text(json, "foreground")),
            Cursor = Color(Text(json, "cursorColor")),
            Selection = Color(Text(json, "selectionBackground")),
        };

        for (int i = 0; i < WindowsTerminalColors.Length; i++) scheme.Ansi[i] = Color(Text(json, WindowsTerminalColors[i]));
        return scheme;
    }

    private static string? Text(JsonElement json, string property) =>
        json.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // iTerm2: a property list, which is XML. Its top dictionary has a dictionary of its own for every color, with the
    // red, green and blue in it as numbers from 0 to 1.
    private static Scheme? ReadItermColors(string text)
    {
        // The file names a document type at apple.com, and one from elsewhere may declare entities that unfold into
        // gigabytes or name files to read. None of that is wanted: the declaration is passed over unread, nothing is
        // fetched, and an entity is then a name that means nothing, which is an error like any other.
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };

        try
        {
            using XmlReader reader = XmlReader.Create(new StringReader(text), settings);
            var scheme = new Scheme();
            string? key = null;
            while (Next(reader))
            {
                if (reader.NodeType != XmlNodeType.Element) continue;

                switch (reader.Depth)
                {
                    // Some other XML, or a property list that is a list or a single value.
                    case 0 when reader.LocalName != "plist":
                    case 1 when reader.LocalName != "dict":
                        return null;
                    case 2 when reader.LocalName == "key":
                        key = ElementText(reader).Trim();
                        break;

                    // What follows a key is its value: a dictionary for a color, something else for another setting.
                    case 2:
                        SetItermColor(scheme, key, reader.LocalName == "dict" ? ItermColor(reader) : null);
                        key = null;
                        break;
                }
            }

            return scheme;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    // The next node of a property list, false at the end of it. The reader keeps something for every element it is
    // inside of, so a file that only goes deeper is refused the way the reader itself refuses what is not XML.
    private static bool Next(XmlReader reader)
    {
        if (!reader.Read()) return false;
        if (reader.Depth > DeepestNesting) throw new XmlException();

        return true;
    }

    private static void SetItermColor(Scheme scheme, string? key, uint? color)
    {
        const string Before = "Ansi ", After = " Color";
        switch (key)
        {
            case "Background Color":
                scheme.Background = color;
                break;
            case "Foreground Color":
                scheme.Foreground = color;
                break;
            case "Cursor Color":
                scheme.Cursor = color;
                break;
            case "Selection Color":
                scheme.Selection = color;
                break;

            // "Ansi 12 Color". The length is asked first because in "Ansi Color" the two ends share their space.
            case not null when key.Length > Before.Length + After.Length && key.StartsWith(Before, StringComparison.Ordinal) && key.EndsWith(After, StringComparison.Ordinal):
                if (Index(key.AsSpan(Before.Length..^After.Length)) is int index) scheme.Ansi[index] = color;
                break;
        }
    }

    // The color in the dictionary the reader is on, or null when one of its three parts is missing. It leaves the
    // reader on the dictionary's end.
    private static uint? ItermColor(XmlReader reader)
    {
        if (reader.IsEmptyElement) return null;

        int depth = reader.Depth;
        string? part = null;
        int? red = null, green = null, blue = null;
        while (Next(reader) && reader.Depth > depth)
        {
            // Only what is directly inside it is the color's own.
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1) continue;

            if (reader.LocalName == "key")
            {
                part = ElementText(reader).Trim();
                continue;
            }

            // Beside the three numbers the dictionary has others, and text that names the color space.
            int? level = reader.LocalName is "real" or "integer" ? Level(ElementText(reader)) : null;
            switch (part)
            {
                case "Red Component":
                    red = level;
                    break;
                case "Green Component":
                    green = level;
                    break;
                case "Blue Component":
                    blue = level;
                    break;
            }

            part = null;
        }

        return (red, green, blue) is (int r, int g, int b) ? (uint)((r << 16) | (g << 8) | b) : null;
    }

    // One part of a color, which iTerm2 writes as a number from 0 to 1 with a dot, as the 0 to 255 it is kept as.
    private static int? Level(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double level) && !double.IsNaN(level)
            ? (int)Math.Round(Math.Clamp(level, 0, 1) * 255, MidpointRounding.AwayFromZero)
            : null;

    // The text inside the element the reader is on. It leaves the reader on the element's end, so that whoever reads
    // on gets what comes after the element and not what is in it.
    private static string ElementText(XmlReader reader)
    {
        if (reader.IsEmptyElement) return string.Empty;

        int depth = reader.Depth;
        var text = new StringBuilder();
        while (Next(reader) && reader.Depth > depth)
        {
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) text.Append(reader.Value);
        }

        return text.ToString();
    }

    /// <summary>A color written as #rrggbb, rrggbb, 0xrrggbb or #rgb, in capitals or not. Null for anything else.</summary>
    private static uint? Color(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        bool hash = text.Length > 0 && text[0] == '#';
        ReadOnlySpan<char> digits = hash ? text[1..] : text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;

        // Three digits are a color only behind a #: without it "bad" and "fed" would be colors too.
        if (digits.Length != 6 && !(hash && digits.Length == 3)) return null;

        // Each digit is looked at here, because the framework's own reading of numbers lets more than digits through.
        uint color = 0;
        foreach (char c in digits)
        {
            if (!char.IsAsciiHexDigit(c)) return null;

            uint digit = (uint)(char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10);
            color = digits.Length == 3 ? (color << 8) | (digit * 0x11) : (color << 4) | digit;
        }

        return color;
    }

    // Which of the sixteen colors a number names. Null when it is not a number, or names one of the 240 colors after
    // them, which a theme here does not hold. The digits are looked at one by one here too, for the same reason.
    private static int? Index(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        if (text.IsEmpty) return null;

        int index = 0;
        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c)) return null;

            // Past fifteen it can only grow, so however many digits follow, it is never added up to more than 159.
            index = (index * 10) + (c - '0');
            if (index > 15) return null;
        }

        return index;
    }

    // The background moved three tenths of the way to the foreground, each of red, green and blue by itself. It is
    // worked out in whole numbers, a half going up, so that it comes out the same everywhere.
    private static uint Mix(uint background, uint foreground)
    {
        uint mixed = 0;
        for (int shift = 16; shift >= 0; shift -= 8)
        {
            uint from = (background >> shift) & 0xFF, to = (foreground >> shift) & 0xFF;
            mixed |= (((from * 7) + (to * 3) + 5) / 10) << shift;
        }

        return mixed;
    }

    // A name as Elio can keep it, or null when nothing is left of it. Elio's list of themes is a line for each, with
    // | between the parts, so a name with either in it would come back as another name or not at all.
    private static string? Title(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        char[] letters = name.ToCharArray();
        for (int i = 0; i < letters.Length; i++)
        {
            if (letters[i] is '|' or '\u2028' or '\u2029' || char.IsControl(letters[i])) letters[i] = ' ';
        }

        string title = new string(letters).Trim();
        return title.Length > 0 ? title : null;
    }

    /// <summary>What a file says about one color scheme. A color it does not give, or gives in a way that is not understood, is null.</summary>
    private sealed class Scheme
    {
        public readonly uint?[] Ansi = new uint?[16];
        public string? Name;
        public uint? Foreground;
        public uint? Background;
        public uint? Cursor;
        public uint? Selection;

        /// <summary>
        /// The theme, with what the file leaves out filled in. Null when it gives no background or no foreground: a
        /// file without those is not a color scheme, whatever else is in it.
        /// </summary>
        /// <param name="fileName">What to call the theme when the file does not say.</param>
        public TerminalTheme? ToTheme(string? fileName)
        {
            if (Background is not uint background || Foreground is not uint foreground) return null;

            var ansi = new uint[Ansi.Length];
            for (int i = 0; i < ansi.Length; i++) ansi[i] = Ansi[i] ?? TerminalTheme.Default.Ansi[i];

            // A terminal with no color for the cursor draws it in the color of the text. For a selection there is no
            // such custom, so it gets a color that stands out from the background and still lets the text be read.
            return new TerminalTheme(
                Title(Name) ?? Title(fileName) ?? "Imported",
                Foreground: foreground,
                Background: background,
                Cursor: Cursor ?? foreground,
                SelectionBackground: Selection ?? Mix(background, foreground),
                Ansi: ansi);
        }
    }
}
