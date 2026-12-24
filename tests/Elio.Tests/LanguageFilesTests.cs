using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Elio.Core;

namespace Elio.Tests;

/// <summary>A text the code hands to L.T, and the line the call is on.</summary>
internal sealed record CodeText(string Text, int Line);

/// <summary>
/// Finds the texts that C# code hands to L.T. The code is read the way the compiler reads it, one token after the
/// other, because a search for the letters alone is wrong in both directions: it takes a call written in a comment
/// or inside a string for a real one, and it does not know where a literal with quotes in it ends.
/// </summary>
internal sealed class CodeTexts
{
    private readonly string _code;
    private readonly List<CodeText> _found = [];
    private int _at;

    // Lines are counted on from the last place that was asked about, as the places come in the order of the code.
    private int _countedTo;
    private int _line = 1;

    private CodeTexts(string code) => _code = code;

    /// <summary>
    /// The text of every call of L.T whose first argument is written out: an ordinary, a verbatim or a raw literal, or
    /// several of them joined with +. A call that is handed anything else, a variable or an interpolated string, has
    /// no text that could be looked up in a language file, and is left out.
    /// </summary>
    /// <exception cref="FormatException">A literal or a comment never ends, so the code was not understood.</exception>
    public static List<CodeText> In(string code)
    {
        var reader = new CodeTexts(code);
        reader.Code(closing: 0);
        return reader._found;
    }

    private bool AtEnd => _at >= _code.Length;

    // The character this many places on. Past the end it is '\0', which nothing here looks for.
    private char Ahead(int places = 0) => _at + places < _code.Length ? _code[_at + places] : '\0';

    private int Run(char c)
    {
        int length = 0;
        while (Ahead(length) == c) length++;
        return length;
    }

    private int LineOf(int position)
    {
        if (position < _countedTo) (_countedTo, _line) = (0, 1);
        for (; _countedTo < position; _countedTo++)
        {
            if (_code[_countedTo] == '\n') _line++;
        }

        return _line;
    }

    private FormatException NeverEnds(int start, string what) => new($"{what} that begins on line {LineOf(start)} never ends.");

    /// <summary>
    /// Reads code: all of it, or, inside an interpolated string, the code in one hole. A hole ends at as many closing
    /// braces as the string opens its holes with, which is one for all but a raw string.
    /// </summary>
    private void Code(int closing)
    {
        int start = _at;
        int depth = 0;
        while (!AtEnd)
        {
            char c = _code[_at];
            if (c == '/' && Ahead(1) == '/') ToEndOfLine();
            else if (c == '/' && Ahead(1) == '*') Comment();
            else if (c == '#' && StartsItsLine()) ToEndOfLine();
            else if (c == '\'') Character();
            else if (TryString(plainOnly: false, out _)) continue;
            else if (IsNameStart(c) || (c == '@' && IsNameStart(Ahead(1))))
            {
                int name = _at;
                if (c == '@') _at++;
                if (Name() is "L") Call(name);
            }
            else if (char.IsAsciiDigit(c)) Number();
            else if (closing > 0 && depth == 0 && c == '}')
            {
                _at += Math.Min(Run('}'), closing);
                return;
            }
            else if (closing > 0 && depth == 0 && c == ':' && Ahead(1) != ':')
            {
                Format(closing);
                return;
            }
            else
            {
                // Brackets are counted only to know which closing brace is the hole's own, and which colon.
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}' && depth > 0) depth--;

                // The two colons of global::System are stepped over together, so that neither is taken for the one
                // that begins a hole's format.
                _at += c == ':' && Ahead(1) == ':' ? 2 : 1;
            }
        }

        if (closing > 0) throw NeverEnds(start, "The hole of an interpolated string");
    }

    // What follows the colon in a hole says how the value is written, {when:HH:mm}. It is text, not code.
    private void Format(int closing)
    {
        int start = _at;
        while (!AtEnd && _code[_at] is not ('}' or '"')) _at++;
        if (AtEnd) throw NeverEnds(start, "The hole of an interpolated string");
        if (_code[_at] == '}') _at += Math.Min(Run('}'), closing);
    }

    private void ToEndOfLine()
    {
        while (!AtEnd && _code[_at] != '\n') _at++;
    }

    private void Comment()
    {
        int end = _code.IndexOf("*/", _at + 2, StringComparison.Ordinal);
        if (end < 0) throw NeverEnds(_at, "A comment");
        _at = end + 2;
    }

    // A # begins a line for the compiler itself, #region or #pragma, only when nothing but white space is before it.
    // Such a line is not code: a quote on it opens nothing.
    private bool StartsItsLine()
    {
        int before = _at - 1;
        while (before >= 0 && _code[before] is ' ' or '\t') before--;
        return before < 0 || _code[before] is '\n' or '\r';
    }

    private void Character()
    {
        int start = _at++;
        while (!AtEnd && _code[_at] is not ('\r' or '\n'))
        {
            if (_code[_at] == '\\') _at += 2;
            else if (_code[_at++] == '\'') return;
        }

        throw NeverEnds(start, "A character literal");
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';

    private ReadOnlySpan<char> Name()
    {
        int start = _at;
        while (!AtEnd && (char.IsLetterOrDigit(_code[_at]) || _code[_at] == '_')) _at++;
        return _code.AsSpan(start, _at - start);
    }

    // A number is read whole, so that the L at the end of 1L is not taken for a name.
    private void Number()
    {
        while (!AtEnd && (char.IsLetterOrDigit(_code[_at]) || _code[_at] == '_' || (_code[_at] == '.' && char.IsAsciiDigit(Ahead(1))))) _at++;
    }

    /// <summary>Reads the string literal that begins here, if one does. An interpolated one has no text: null.</summary>
    /// <param name="plainOnly">Whether to leave an interpolated literal unread, as if no literal began here.</param>
    private bool TryString(bool plainOnly, out string? text)
    {
        text = null;

        // What stands before the quotes says what kind of literal it is: $ for one with holes, as many of them as a
        // raw literal's holes have braces, and @ for a verbatim one, before the $ or after it.
        int quote = _at;
        int dollars = 0;
        while (quote < _code.Length && _code[quote] == '$') (dollars, quote) = (dollars + 1, quote + 1);

        bool verbatim = quote < _code.Length && _code[quote] == '@';
        if (verbatim)
        {
            quote++;
            if (dollars == 0 && quote < _code.Length && _code[quote] == '$') (dollars, quote) = (1, quote + 1);
        }

        if (quote >= _code.Length || _code[quote] != '"' || (plainOnly && dollars > 0)) return false;

        int start = _at;
        _at = quote;
        int quotes = Run('"');
        text = !verbatim && quotes >= 3 ? Raw(start, quotes, dollars) : Quoted(start, verbatim, holes: dollars > 0);
        return true;
    }

    /// <summary>Reads an ordinary or a verbatim literal, from its opening quote to its closing one.</summary>
    private string? Quoted(int start, bool verbatim, bool holes)
    {
        StringBuilder? text = holes ? null : new StringBuilder();
        _at++;
        while (!AtEnd)
        {
            char c = _code[_at];
            if (c == '"')
            {
                // In a verbatim literal two quotes are one quote of the text.
                if (verbatim && Ahead(1) == '"')
                {
                    text?.Append('"');
                    _at += 2;
                    continue;
                }

                _at++;
                return text?.ToString();
            }

            // An ordinary literal ends on the line it began on. One that does not was not understood from the start.
            if (!verbatim && c is '\r' or '\n') break;

            if (!verbatim && c == '\\')
            {
                if (text is null) _at += 2;
                else Escape(text);
            }
            else if (holes && c is '{' or '}')
            {
                // Two braces are one brace of the text; one alone opens a hole, which holds code.
                if (Ahead(1) == c)
                {
                    _at += 2;
                }
                else
                {
                    _at++;
                    if (c == '{') Code(closing: 1);
                }
            }
            else
            {
                text?.Append(c);
                _at++;
            }
        }

        throw NeverEnds(start, "A string literal");
    }

    private void Escape(StringBuilder text)
    {
        int start = _at;
        char kind = Ahead(1);
        _at += 2;
        switch (kind)
        {
            case '\'' or '"' or '\\': text.Append(kind); break;
            case '0': text.Append('\0'); break;
            case 'a': text.Append('\a'); break;
            case 'b': text.Append('\b'); break;
            case 'e': text.Append('\u001b'); break;
            case 'f': text.Append('\f'); break;
            case 'n': text.Append('\n'); break;
            case 'r': text.Append('\r'); break;
            case 't': text.Append('\t'); break;
            case 'v': text.Append('\v'); break;
            case 'u': text.Append((char)Hex(start, least: 4, most: 4)); break;
            case 'x': text.Append((char)Hex(start, least: 1, most: 4)); break;
            case 'U':
                int point = Hex(start, least: 8, most: 8);
                if (point > 0x10FFFF || point is >= 0xD800 and <= 0xDFFF) throw new FormatException($"Line {LineOf(start)}: \\U{point:X8} is no character.");
                text.Append(char.ConvertFromUtf32(point));
                break;
            default: throw new FormatException($"Line {LineOf(start)}: \\{kind} is not an escape that C# has.");
        }
    }

    private int Hex(int start, int least, int most)
    {
        int digits = 0;
        int value = 0;
        for (; digits < most && char.IsAsciiHexDigit(Ahead()); digits++, _at++) value = (value * 16) + Convert.ToInt32(Ahead().ToString(), 16);
        if (digits < least) throw new FormatException($"Line {LineOf(start)}: an escape has too few digits.");
        return value;
    }

    /// <summary>
    /// Reads a raw literal, which begins and ends with the same number of quotes, three or more, and has no escapes.
    /// </summary>
    private string? Raw(int start, int quotes, int dollars)
    {
        _at += quotes;
        int from = _at;
        while (!AtEnd)
        {
            char c = _code[_at];
            if (c == '"')
            {
                // Fewer quotes than the literal began with are part of its text.
                int run = Run('"');
                _at += run;
                if (run >= quotes) return dollars > 0 ? null : RawText(start, _code[from..(_at - quotes)]);
            }
            else if (dollars > 0 && c == '{')
            {
                // So are fewer braces than there are dollars before the literal.
                int run = Run('{');
                _at += run;
                if (run >= dollars) Code(closing: dollars);
            }
            else
            {
                _at++;
            }
        }

        throw NeverEnds(start, "A raw string literal");
    }

    /// <summary>
    /// The text of a raw literal, from what stands between its quotes. On one line that is the text. Over several
    /// lines the text begins on the line after the opening quotes and ends on the line before the closing ones, and
    /// the white space that stands before the closing quotes is taken off the front of every line.
    /// </summary>
    private string RawText(int start, string between)
    {
        int first = between.IndexOf('\n');
        if (first < 0) return between;

        int last = between.LastIndexOf('\n');
        string indentation = between[(last + 1)..];
        if (!string.IsNullOrWhiteSpace(between[..first]) || (indentation.Length > 0 && !string.IsNullOrWhiteSpace(indentation)))
            throw new FormatException($"The raw string literal that begins on line {LineOf(start)} has text on the line of its quotes.");
        if (first == last) return string.Empty;

        // The line break before the closing quotes is not part of the text. The others are, as the file has them.
        string lines = between[(first + 1)..last];
        if (lines.EndsWith('\r')) lines = lines[..^1];

        var text = new StringBuilder();
        for (int at = 0; at <= lines.Length;)
        {
            int end = lines.IndexOf('\n', at);
            int next = end < 0 ? lines.Length : end + 1;
            string line = lines[at..next];
            string content = line.TrimEnd('\r', '\n');

            // An empty line may be shorter than the indentation. It stays an empty line.
            if (content.StartsWith(indentation, StringComparison.Ordinal)) text.Append(content, indentation.Length, content.Length - indentation.Length);
            else if (!string.IsNullOrWhiteSpace(content)) throw new FormatException($"A line of the raw string literal that begins on line {LineOf(start)} is indented less than its closing quotes.");

            text.Append(line, content.Length, line.Length - content.Length);
            if (end < 0) break;
            at = next;
        }

        return text.ToString();
    }

    // After the name L: whether this is L.T( with a text written out behind it.
    private void Call(int name)
    {
        int after = _at;
        string? text = TextOfCall();

        // What was looked at is read again as code, because a call can be handed the text of another call.
        _at = after;
        if (text is not null) _found.Add(new CodeText(text, LineOf(name)));
    }

    private string? TextOfCall()
    {
        if (!Next('.') || !NextName("T") || !Next('(')) return null;

        // The argument may be named: L.T(english: "Text").
        int argument = _at;
        if (!(NextName("english") && Next(':') && Ahead() != ':')) _at = argument;

        var text = new StringBuilder();
        do
        {
            Between();
            if (!TryString(plainOnly: true, out string? part)) return null;
            text.Append(part);
        }
        while (Next('+') && Ahead() is not ('+' or '='));

        // "Text" + name and "Text".Trim() begin with a literal, but what they hand over is not known before the app runs.
        Between();
        return Ahead() is ',' or ')' ? text.ToString() : null;
    }

    // Steps over the white space and the comments that may stand between two tokens.
    private void Between()
    {
        while (!AtEnd)
        {
            if (char.IsWhiteSpace(_code[_at])) _at++;
            else if (_code[_at] == '/' && Ahead(1) == '/') ToEndOfLine();
            else if (_code[_at] == '/' && Ahead(1) == '*') Comment();
            else return;
        }
    }

    private bool Next(char c)
    {
        Between();
        if (Ahead() != c) return false;
        _at++;
        return true;
    }

    private bool NextName(string name)
    {
        Between();
        int start = _at;
        if (IsNameStart(Ahead()) && Name().SequenceEqual(name)) return true;
        _at = start;
        return false;
    }
}

/// <summary>A text the code uses, and the file and line of the first place it is used at.</summary>
internal sealed record UsedText(string Text, string Place);

/// <summary>
/// The check that every text in the code is in every language file. It is asked for by setting ELIO_CHECK_LANGUAGES
/// to 1, which the release workflow does (.github/workflows/release.yml). A pull request may add a text without
/// translating it (see CONTRIBUTING.md), so the ordinary test run leaves the check out.
/// </summary>
internal static class LanguageCheck
{
    public const string Variable = "ELIO_CHECK_LANGUAGES";

    // The code that has texts for the user. What is built from it, and code Elio only carries, is not read.
    private static readonly string[] CodeFolders = ["src", "server"];
    private static readonly string[] NotCode = ["bin", "obj", "vendor"];

    public static bool IsOn => Environment.GetEnvironmentVariable(Variable) == "1";

    /// <summary>The folder the repository is in: the nearest one above the tests that holds Elio.sln.</summary>
    public static string RepositoryRoot()
    {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Elio.sln"))) return folder.FullName;
        }

        throw new InvalidOperationException($"No folder above {AppContext.BaseDirectory} holds Elio.sln, so there is no code to read. These tests run from inside the repository.");
    }

    /// <summary>The C# files under src and server, in an order that is the same on every system.</summary>
    public static IEnumerable<string> CodeFiles(string root) =>
        CodeFolders.Select(folder => Path.Combine(root, folder)).Where(Directory.Exists).SelectMany(CodeFilesIn);

    private static IEnumerable<string> CodeFilesIn(string folder)
    {
        foreach (string file in Directory.GetFiles(folder, "*.cs").Where(file => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            yield return file;

        foreach (string inner in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            if (NotCode.Contains(Path.GetFileName(inner), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (string file in CodeFilesIn(inner)) yield return file;
        }
    }

    /// <summary>Every text the code under src and server hands to L.T, once each, in the order of the files.</summary>
    /// <exception cref="FormatException">A file could not be read as C#. The message names it.</exception>
    public static List<UsedText> TextsInTheCode(string root)
    {
        var texts = new List<UsedText>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in CodeFiles(root))
        {
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            List<CodeText> found;
            try
            {
                found = CodeTexts.In(File.ReadAllText(file));
            }
            catch (FormatException ex)
            {
                throw new FormatException($"{name}: {ex.Message}", ex);
            }

            foreach (CodeText text in found)
            {
                if (seen.Add(text.Text)) texts.Add(new UsedText(text.Text, $"{name}:{text.Line}"));
            }
        }

        return texts;
    }

    /// <summary>
    /// The language files of the repository by file name, each read the way L reads it when the app starts. The file
    /// that only names the languages is not one of them.
    /// </summary>
    public static SortedDictionary<string, Dictionary<string, string>> LanguageFiles(string root)
    {
        var files = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(Path.Combine(root, "src", "Elio.Core", "Languages"), "*.json"))
        {
            string name = Path.GetFileName(file);
            if (name == "_names.json") continue;

            try
            {
                using FileStream stream = File.OpenRead(file);
                files[name] = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.DictionaryStringString) ?? [];
            }
            catch (JsonException ex)
            {
                // The app would start without this language and show English. A release must not go out like that.
                throw new InvalidDataException($"{name} is damaged, so Elio would show none of its texts: {ex.Message}", ex);
            }
        }

        return files;
    }

    /// <summary>
    /// What the language files lack, written for whoever has to add it, or null when they lack nothing. A text counts
    /// as missing from a file that has it with an empty translation, because L.T shows the English text for that too.
    /// </summary>
    public static string? Missing(IReadOnlyList<UsedText> texts, SortedDictionary<string, Dictionary<string, string>> files)
    {
        // A new text is most often missing from every file at once. So the texts are listed once under the files that
        // lack them, rather than once more under each file.
        var groups = new List<(string[] Files, List<UsedText> Texts)>();
        var byFiles = new Dictionary<string, List<UsedText>>(StringComparer.Ordinal);
        foreach (UsedText text in texts)
        {
            string[] lacking = [.. files.Where(file => !(file.Value.TryGetValue(text.Text, out string? translated) && translated is { Length: > 0 })).Select(file => file.Key)];
            if (lacking.Length == 0) continue;

            string key = string.Join('/', lacking);
            if (!byFiles.TryGetValue(key, out List<UsedText>? group))
            {
                byFiles[key] = group = [];
                groups.Add((lacking, group));
            }

            group.Add(text);
        }

        if (groups.Count == 0) return null;

        int count = groups.Sum(each => each.Texts.Count);
        var report = new StringBuilder();
        report.AppendLine($"{count} {(count == 1 ? "text in the code is" : "texts in the code are")} not in every language file. A release needs each of them translated in each file under src/Elio.Core/Languages. A text with nothing as its translation counts as missing.");
        foreach ((string[] lacking, List<UsedText> group) in groups.OrderByDescending(each => each.Files.Length).ThenBy(each => each.Files[0], StringComparer.Ordinal))
        {
            report.AppendLine();
            report.AppendLine(lacking.Length == files.Count && files.Count > 1 ? $"Missing from all {files.Count} language files:" : $"Missing from {string.Join(", ", lacking)}:");
            foreach (UsedText text in group) report.AppendLine($"  {AsInTheFile(text.Text)} ({text.Place})");
        }

        return report.ToString();
    }

    // The text between quotes as a language file has it, so that it can be copied into one.
    private static string AsInTheFile(string text) => $"\"{JsonEncodedText.Encode(text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";
}

/// <summary>Runs only when ELIO_CHECK_LANGUAGES is 1; skipped, and saying why, everywhere else.</summary>
internal sealed class LanguageCheckFactAttribute : FactAttribute
{
    public LanguageCheckFactAttribute()
    {
        if (!LanguageCheck.IsOn) Skip = $"Set {LanguageCheck.Variable}=1 to check that every text in the code is in every language file. A release does; a pull request may add a text without translating it.";
    }
}

/// <summary>
/// How the texts in the code are found, tried on small pieces of C# in every test run, and the check itself, which
/// runs only when it is asked for: that every one of those texts is in every language file.
/// </summary>
public sealed class LanguageFilesTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string[] Texts(string code) => [.. CodeTexts.In(code).Select(found => found.Text)];

    [Fact]
    public void Texts_AnOrdinaryLiteral_IsFound() =>
        Assert.Equal(["Save", "Delete {0}?"], Texts("""save.Content = L.T("Save"); string question = L.T("Delete {0}?", host.Name);"""));

    [Fact]
    public void Texts_EscapesInAnOrdinaryLiteral_AreReadAsTheCompilerReadsThem() =>
        Assert.Equal(
            ["Say \"hi\" to C:\\temp\tand\r\na new line, \u00e9\x41 \U0001F600 it's\0\a\b\u001b\f\v"],
            Texts("""L.T("Say \"hi\" to C:\\temp\tand\r\na new line, \u00e9\x41 \U0001F600 it\'s\0\a\b\e\f\v")"""));

    [Fact]
    public void Texts_AVerbatimLiteral_KeepsItsBackslashesAndHalvesItsDoubledQuotes() =>
        Assert.Equal([@"C:\temp\{0} is ""not"" a folder"], Texts("""L.T(@"C:\temp\{0} is ""not"" a folder", path)"""));

    [Fact]
    public void Texts_AVerbatimLiteralOverSeveralLines_KeepsItsLineBreaks() =>
        Assert.Equal(["First\n  second"], Texts("L.T(@\"First\n  second\")"));

    [Fact]
    public void Texts_ARawLiteralOnOneLine_IsWhatStandsBetweenItsQuotes() =>
        Assert.Equal(
            ["Type \"yes\" or \\n", "Three \"\"\" in a row"],
            Texts(""""" L.T("""Type "yes" or \n"""); L.T(""""Three """ in a row""""); """""));

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Texts_ARawLiteralOverSeveralLines_LosesTheIndentationOfItsClosingQuotes(string lineBreak)
    {
        string code = string.Join(
            lineBreak,
            "string text = L.T(\"\"\"",
            "    First line",
            "      indented, with \"quotes\" and \"\" in it",
            string.Empty,
            "    Last line",
            "    \"\"\");");

        Assert.Equal([string.Join(lineBreak, "First line", "  indented, with \"quotes\" and \"\" in it", string.Empty, "Last line")], Texts(code));
    }

    [Fact]
    public void Texts_LiteralsJoinedWithPlus_AreOneText() =>
        Assert.Equal(
            ["A long text that goes on on the next line, then \"verbatim\" and raw."],
            Texts(""""
                L.T("A long text that goes on " + // why it is split
                    "on the next line, " /* and once more */ + @"then ""verbatim""" + """ and raw.""",
                    value)
                """"));

    [Fact]
    public void Texts_ACallHandedTheTextOfAnotherCall_BothAreFound() =>
        Assert.Equal(
            ["Could not open {0}: {1}", "the file", "Access is denied."],
            Texts("""L.T("Could not open {0}: {1}", L.T("the file"), failed ? L.T("Access is denied.") : reason)"""));

    [Fact]
    public void Texts_ACallWrittenWithItsNamespaceOrSpreadOverLines_IsFound() =>
        Assert.Equal(
            ["Qualified", "Spread out", "Named", "After numbers"],
            Texts("""
                string a = Elio.Core.L.T("Qualified");
                string b = L . T ( /* first */
                    // and what it is for
                    "Spread out"
                );
                string c = @L.T(english: "Named");
                long big = 1L; int hex = 0x1F; double d = 1.5e3; string e = 1.ToString() + L.T("After numbers");
                """));

    [Fact]
    public void Texts_ACallInTheHoleOfAnInterpolatedString_IsFound() =>
        Assert.Equal(
            ["Serial", "files", "Deep", "Shallow", "After an alias", "After braces", "Some", "None", "After a brace character"],
            Texts("""
                string a = $"{L.T("Serial")} - {host.Address}";
                string b = $"{count:N0} {L.T("files")} {size,10:F1} at {when:HH:mm}";
                string c = $"{(ok ? $"{L.T("Deep")}!" : L.T("Shallow"))}";
                string d = $"{global::System.Environment.NewLine}{L.T("After an alias")}";
                string e = $"{new[] { 1, 2 }.Length} {L.T("After braces")} {(text is { Length: > 0 } ? L.T("Some") : L.T("None"))}";
                string f = $"{text.TrimEnd('}')} {L.T("After a brace character")}";
                """));

    [Fact]
    public void Texts_ACallInTheHoleOfAVerbatimOrRawInterpolatedString_IsFound() =>
        Assert.Equal(
            ["In verbatim", "The other way round", "In raw", "With two braces", "Between three"],
            Texts(""""
                string a = $@"C:\{folder}\{L.T("In verbatim")} ""quoted"" {{not a hole}}";
                string b = @$"{L.T("The other way round")}";
                string c = $"""<a href="{url}">{L.T("In raw")}</a>""";
                string d = $$"""{"name": "{{L.T("With two braces")}}", "more": {{{L.T("Between three")}}} }""";
                """"));

    [Theory]
    [InlineData("""L.T(text)""")]
    [InlineData("""L.T(item.Title, count)""")]
    [InlineData("""L.T($"Hello {name}")""")]
    [InlineData("""L.T($@"Hello {name}")""")]
    [InlineData("""L.T("Hello " + name)""")]
    [InlineData("""L.T(name + " is here")""")]
    [InlineData("""L.T("Hello".ToUpperInvariant())""")]
    [InlineData("""L.T(ok ? "Yes" : "No")""")]
    [InlineData("""L.T(("In brackets"))""")]
    [InlineData("""L.T()""")]
    [InlineData("""Func<string, string> translate = L.T;""")]
    [InlineData("""string name = nameof(L.T);""")]
    public void Texts_ACallThatIsNotHandedALiteral_HasNoText(string code) =>
        Assert.Empty(Texts(code));

    [Theory]
    [InlineData("""XL.T("No")""")]
    [InlineData("""L2.T("No")""")]
    [InlineData("""_L.T("No")""")]
    [InlineData("""L.Text("No")""")]
    [InlineData("""L.T2("No")""")]
    [InlineData("""L.Use("tr")""")]
    [InlineData("""T("No")""")]
    public void Texts_ANameThatOnlyLooksLikeTheCall_HasNoText(string code) =>
        Assert.Empty(Texts(code));

    [Fact]
    public void Texts_ACallInACommentOrInsideAString_IsNotACall() =>
        Assert.Equal(
            ["The only one"],
            Texts(""""
                // L.T("In a line comment")
                /* L.T("In a block comment")
                   that goes on */
                /// <summary>Says L.T("In a doc comment"), it's said.</summary>
                string a = "L.T(\"In a string\")";
                string b = @"L.T(""In a verbatim string"")";
                string c = $"L.T(\"In an interpolated string\") {{L.T(\"Between doubled braces\")}}";
                string d = """L.T("In a raw string")""";
                char e = '"'; char f = '\''; char g = '\\';
                string real = L.T("The only one");
                """"));

    [Fact]
    public void Texts_ALineForTheCompilerItself_IsNotReadAsCode() =>
        Assert.Equal(
            ["In a region", "After a pragma"],
            Texts("""
                #region The "odd one
                string a = L.T("In a region");
                #endregion
                    #pragma warning disable CA1822 // It's not a quote that opens anything.
                string b = L.T("After a pragma");
                """));

    [Fact]
    public void Texts_EachText_ComesWithTheLineOfItsCall()
    {
        List<CodeText> found = CodeTexts.In("string a = @\"one\ntwo\";\r\n\r\nstring b = L.T(\"Fourth\");\nstring c =\n    L.T(\n        \"Sixth\");");

        Assert.Equal([new CodeText("Fourth", 4), new CodeText("Sixth", 6)], found);
    }

    [Theory]
    [InlineData("string a = \"never ends;\nstring b = L.T(\"Lost\");")]
    [InlineData("string a = @\"never ends;\nstring b = L.T(\"\"Lost\"\");")]
    [InlineData("string a = \"\"\"never ends\"\";\nstring b = L.T(\"Lost\");")]
    [InlineData("/* never ends\nstring b = L.T(\"Lost\");")]
    [InlineData("char c = 'x;\nstring b = L.T(\"Lost\");")]
    [InlineData("string a = $\"{name\";")]
    [InlineData("string a = \"an escape C# does not have: \\q\";")]
    public void Texts_CodeThatWasNotUnderstood_IsRefusedRatherThanHalfRead(string code) =>
        Assert.Throws<FormatException>(() => CodeTexts.In(code));

    [Fact]
    public void Texts_ALiteralThatNeverEnds_IsNamedByItsLine()
    {
        var refused = Assert.Throws<FormatException>(() => CodeTexts.In("int a = 1;\nstring b = \"never ends;\nstring c = L.T(\"Lost\");"));

        Assert.Contains("line 2", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeFiles_AreTheOnesUnderSrcAndServerThatAreNotBuiltOrCarried()
    {
        string root = LanguageCheck.RepositoryRoot();
        string[] files = [.. LanguageCheck.CodeFiles(root).Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))];

        Assert.Contains("src/Elio.Core/Localization.cs", files);
        Assert.Contains(files, file => file.StartsWith("server/", StringComparison.Ordinal));
        Assert.All(files, file => Assert.Matches("^(src|server)/", file));
        Assert.DoesNotContain(files, file => file.Split('/').Any(part => part is "bin" or "obj" or "vendor"));
    }

    // The check itself runs only for a release. This runs always, so that a way of writing C# that the reading above
    // does not know is found when it is written, and not on the day of a release.
    [Fact]
    public void TextsInTheCode_EveryFileIsReadToItsEnd() =>
        Assert.NotEmpty(LanguageCheck.TextsInTheCode(LanguageCheck.RepositoryRoot()));

    [Fact]
    public void Missing_WhenEveryFileHasEveryText_IsNothing() =>
        Assert.Null(LanguageCheck.Missing(
            [new UsedText("Save", "src/A.cs:1")],
            new() { ["de.json"] = new() { ["Save"] = "Speichern", ["Not used any more"] = "Nicht mehr benutzt" } }));

    [Fact]
    public void Missing_ATextOneFileLacks_NamesTheFileTheTextAndWhereItIsUsed()
    {
        string? missing = LanguageCheck.Missing(
            [new UsedText("Save", "src/A.cs:1"), new UsedText("Say \"hi\"", "src/B.cs:20")],
            new()
            {
                ["de.json"] = new() { ["Save"] = "Speichern", ["Say \"hi\""] = "Sag \"hi\"" },
                ["tr.json"] = new() { ["Save"] = "Kaydet" },
            });

        Assert.NotNull(missing);
        Assert.StartsWith("1 text in the code is not in every language file.", missing, StringComparison.Ordinal);
        Assert.Contains("Missing from tr.json:", missing, StringComparison.Ordinal);
        Assert.Contains("  \"Say \\\"hi\\\"\" (src/B.cs:20)", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("de.json", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Save\"", missing, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_AnEmptyTranslation_CountsAsMissing()
    {
        string? missing = LanguageCheck.Missing(
            [new UsedText("Save", "src/A.cs:1")],
            new() { ["de.json"] = new() { ["Save"] = "Speichern" }, ["tr.json"] = new() { ["Save"] = string.Empty } });

        Assert.NotNull(missing);
        Assert.Contains("Missing from tr.json:", missing, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_ATextNoFileHas_IsListedOnceForAllOfThem()
    {
        string? missing = LanguageCheck.Missing(
            [new UsedText("Save", "src/A.cs:1"), new UsedText("Close", "src/A.cs:2"), new UsedText("Open", "src/A.cs:3")],
            new() { ["de.json"] = new() { ["Open"] = "Auf" }, ["fr.json"] = new() { ["Close"] = "Fermer" }, ["tr.json"] = [] });

        Assert.NotNull(missing);
        Assert.StartsWith("3 texts in the code are not in every language file.", missing, StringComparison.Ordinal);
        Assert.Contains("Missing from all 3 language files:", missing, StringComparison.Ordinal);
        Assert.Contains("Missing from de.json, tr.json:", missing, StringComparison.Ordinal);
        Assert.Contains("Missing from fr.json, tr.json:", missing, StringComparison.Ordinal);
        Assert.Single(missing.Split('\n'), line => line.Contains("\"Save\"", StringComparison.Ordinal));
    }

    // Without this, a variable written wrongly would quietly skip the check below and the release would still go out.
    [Fact]
    public void Variable_WhenSet_IsUnderstood()
    {
        if (Environment.GetEnvironmentVariable(LanguageCheck.Variable) is { Length: > 0 } value)
            Assert.True(LanguageCheck.IsOn, $"{LanguageCheck.Variable} is set to \"{value}\". Set it to 1 to check the language files, or do not set it.");
    }

    [LanguageCheckFact]
    public void EveryTextInTheCode_IsInEveryLanguageFile()
    {
        string root = LanguageCheck.RepositoryRoot();
        List<UsedText> texts = LanguageCheck.TextsInTheCode(root);
        SortedDictionary<string, Dictionary<string, string>> files = LanguageCheck.LanguageFiles(root);

        // A check that found no texts, or no files to look in, would pass without having checked anything.
        Assert.NotEmpty(texts);
        Assert.NotEmpty(files);

        string? missing = LanguageCheck.Missing(texts, files);
        Assert.True(missing is null, missing);
        output.WriteLine($"Each of the {texts.Count} texts in the code is in each of the {files.Count} language files.");
    }
}
