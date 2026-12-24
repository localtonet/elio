using System.Text;
using System.Text.Json;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// A server that does not speak UTF-8: its character set is named in the server entry, what it sends is read as
/// that set, and what is typed is written in it. The name can come from a server file someone else made and the
/// bytes come from the server, so both are tried here with what neither should ever send.
/// </summary>
public sealed class CharsetTests : TempDataDirectoryTest
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));

    private static ServerCharset Set(string name) => ServerCharset.For(name) ?? throw new Xunit.Sdk.XunitException($"{name} is not a character set that can be used.");

    // What a server's bytes are read as, when they arrive in these pieces.
    private static string Read(ServerCharset set, params byte[][] pieces)
    {
        var utf8 = new List<byte>();
        foreach (byte[] piece in pieces) utf8.AddRange(set.Read(piece));
        return StrictUtf8.GetString([.. utf8]);
    }

    public static TheoryData<string> ListedSets()
    {
        var names = new TheoryData<string>();
        foreach (string name in Charsets.Common.Skip(1)) names.Add(name);
        return names;
    }

    // ---- Names ------------------------------------------------------------------------------------

    [Fact]
    public void List_StartsWithUtf8_WhichIsStoredAsNothing()
    {
        Assert.Equal("UTF-8", Charsets.Common[0]);
        Assert.Null(Charsets.Find(Charsets.Common[0]));
        Assert.Null(Charsets.NameOf(Charsets.Common[0]));
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void ListedSet_IsKnownUnderTheNameItIsListedBy(string name)
    {
        Assert.NotNull(Charsets.Find(name));
        Assert.Equal(name, Charsets.NameOf(name));
        Assert.Equal(name, ServerCharset.For(name)?.Name);
    }

    [Fact]
    public void List_NamesEachSetOnce() =>
        Assert.Equal(Charsets.Common.Count - 1, Charsets.Common.Skip(1).Select(name => Charsets.Find(name)!.CodePage).Distinct().Count());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UTF-8")]
    [InlineData("utf-8")]
    [InlineData("cp65001")]
    [InlineData("ISO-8859-99")]
    [InlineData("ISO-8859-1x")]
    [InlineData("latin")]
    [InlineData("klingon")]
    [InlineData("ISO-8859-1; rm -rf ~")]
    [InlineData("ISO-8859-1\0")]
    [InlineData("../../etc/passwd")]
    [InlineData("cp0")]
    [InlineData("cp000")]
    [InlineData("cp99999")]
    [InlineData("cp-437")]
    public void NameThatIsNotASetOrIsUtf8_MeansUtf8(string? name)
    {
        Assert.Null(Charsets.Find(name));
        Assert.Null(Charsets.NameOf(name));
        Assert.Null(ServerCharset.For(name));
    }

    // Sets .NET knows that a terminal cannot be run in: they do not leave ASCII alone, or they switch alphabets
    // with escape sequences, which are the terminal's to read.
    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    [InlineData("utf-7")]
    [InlineData("IBM037")]
    [InlineData("IBM500")]
    [InlineData("cp037")]
    [InlineData("iso-2022-jp")]
    [InlineData("csISO2022JP")]
    [InlineData("iso-2022-kr")]
    [InlineData("hz-gb-2312")]
    public void SetThatDoesNotLeaveAsciiAlone_IsNotTaken(string name) =>
        Assert.Null(Charsets.Find(name));

    [Theory]
    [InlineData("latin1", "ISO-8859-1")]
    [InlineData("iso-8859-1", "ISO-8859-1")]
    [InlineData("  ISO-8859-2\r\n", "ISO-8859-2")]
    [InlineData("windows-1252", "Windows-1252")]
    [InlineData("cp1252", "Windows-1252")]
    [InlineData("CP1251", "Windows-1251")]
    [InlineData("koi8-r", "KOI8-R")]
    [InlineData("ibm437", "CP437")]
    [InlineData("cp437", "CP437")]
    [InlineData("IBM866", "CP866")]
    [InlineData("gb2312", "GBK")]
    [InlineData("CP936", "GBK")]
    [InlineData("sjis", "Shift_JIS")]
    [InlineData("cp932", "Shift_JIS")]
    [InlineData("CP950", "Big5")]
    [InlineData("x-euc-jp", "EUC-JP")]
    [InlineData("windows-874", "TIS-620")]
    [InlineData("us-ascii", "us-ascii")]
    [InlineData("cp949", "ks_c_5601-1987")]
    [InlineData("x-mac-cyrillic", "x-mac-cyrillic")]
    public void NameInAnotherSpelling_IsKeptUnderTheSetsOwnName(string given, string kept) =>
        Assert.Equal(kept, Charsets.NameOf(given));

    [Fact]
    public void Name_WhateverItIs_NeverThrowsAndIsKeptCleanOrNotAtAll()
    {
        var random = new Random(3);
        string[] starts = ["iso-8859-", "windows-125", "cp", "koi8-", "ibm", "x-", "utf-", "euc-", string.Empty];
        for (int round = 0; round < 20_000; round++)
        {
            char[] tail = new char[random.Next(0, 12)];
            for (int i = 0; i < tail.Length; i++)
                tail[i] = random.Next(5) == 0 ? (char)random.Next(char.MaxValue + 1) : "0123456789-_rujpkR"[random.Next(18)];
            string given = starts[random.Next(starts.Length)] + new string(tail);

            string? kept = Charsets.NameOf(given);

            // What is kept is a name of .NET's or of the list, so it is short, plain ASCII and names the same set.
            if (kept is null) continue;
            Assert.InRange(kept.Length, 1, Charsets.MaxNameLength);
            Assert.All(kept, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_', kept));
            Assert.Equal(Charsets.Find(given)!.CodePage, Charsets.Find(kept)!.CodePage);
        }
    }

    [Fact]
    public void NameLongerThanAnyRealOne_IsNotLookedUp() =>
        Assert.Null(Charsets.Find(new string(' ', 10) + "iso-8859-1" + new string('x', Charsets.MaxNameLength)));

    [Theory]
    [InlineData(HostKind.Ssh, false, true)]
    [InlineData(HostKind.Ssh, true, false)]
    [InlineData(HostKind.Telnet, false, true)]
    [InlineData(HostKind.Serial, false, true)]
    [InlineData(HostKind.Local, false, false)]
    [InlineData(HostKind.Rdp, false, false)]
    public void Set_IsForSshTelnetAndSerialLines_ButNotOverMosh(HostKind kind, bool overMosh, bool applies) =>
        Assert.Equal(applies, Charsets.AppliesTo(kind, overMosh));

    // ---- Server entries ---------------------------------------------------------------------------

    [Fact]
    public void ServerSavedBeforeThisExisted_SpeaksUtf8()
    {
        HostEntry? host = JsonSerializer.Deserialize("""{ "Name": "web", "Address": "web.example.com", "Port": 22 }""", CoreJsonContext.Default.HostEntry);

        Assert.NotNull(host);
        Assert.Null(host.Charset);
        Assert.Null(ServerCharset.For(host.Charset));
    }

    [Fact]
    public void Set_SurvivesBeingSavedAndCopied()
    {
        var host = new HostEntry { Name = "old", Address = "old.example.com", Charset = "KOI8-R" };

        HostEntry? read = JsonSerializer.Deserialize(JsonSerializer.Serialize(host, CoreJsonContext.Default.HostEntry), CoreJsonContext.Default.HostEntry);

        Assert.Equal("KOI8-R", read?.Charset);
        Assert.Equal("KOI8-R", HostCopy.Of(host).Charset);
    }

    [Fact]
    public void ServerFile_KeepsASetUnderItsOwnNameAndLeavesOutWhatIsNotOne()
    {
        string tooLong = new('x', 5000);
        string text = $$"""
            {
              "Hosts": [
                {"Name": "a", "Address": "a.example.com", "Charset": "KOI8-R"},
                {"Name": "b", "Address": "b.example.com", "Charset": "latin1"},
                {"Name": "c", "Address": "c.example.com", "Charset": "no such set"},
                {"Name": "d", "Address": "d.example.com", "Charset": "utf-16"},
                {"Name": "e", "Address": "e.example.com", "Charset": "{{tooLong}}"},
                {"Name": "f", "Address": "f.example.com", "Charset": "\u001b]0;owned\u0007"},
                {"Name": "g", "Address": "g.example.com", "Charset": null},
                {"Name": "h", "Address": "h.example.com"},
                {"Name": "i", "Address": "i.example.com", "Charset": "UTF-8"}
              ],
              "Groups": [],
              "Snippets": []
            }
            """;

        HostLibrary? read = LibraryFile.Read(text);

        Assert.NotNull(read);
        Assert.Equal(["KOI8-R", "ISO-8859-1", null, null, null, null, null, null, null], read.Hosts.Select(host => host.Charset));
    }

    [Fact]
    public void ServerFile_ThatOnlyNamesASet_DoesNotActOnItsOwn() =>
        Assert.False(LibraryFile.ActsOnItsOwn(new HostEntry { Name = "a", Address = "a.example.com", Charset = "KOI8-R" }));

    // ---- Reading what the server sends ------------------------------------------------------------

    [Theory]
    [InlineData("ISO-8859-1", "63 61 66 E9", "café")]
    [InlineData("ISO-8859-2", "A3 F3 64 BC", "Łódź")]
    [InlineData("ISO-8859-7", "D9 EC DD E3 E1", "Ωμέγα")]
    [InlineData("ISO-8859-9", "DD FE", "İş")]
    [InlineData("ISO-8859-15", "A4", "€")]
    [InlineData("Windows-1252", "80 93 68 69 94", "€“hi”")]
    [InlineData("Windows-1251", "CF F0 E8 E2 E5 F2", "Привет")]
    [InlineData("KOI8-R", "F0 D2 C9 D7 C5 D4", "Привет")]
    [InlineData("KOI8-U", "B7 A7", "Її")]
    [InlineData("CP866", "8F E0 A8 A2 A5 E2", "Привет")]
    [InlineData("CP437", "C9 CD BB", "╔═╗")]
    [InlineData("CP850", "82 8A", "éè")]
    [InlineData("TIS-620", "E4 B7 C2", "ไทย")]
    [InlineData("Shift_JIS", "93 FA 96 7B 8C EA", "日本語")]
    [InlineData("Shift_JIS", "83 5C", "ソ")]
    [InlineData("EUC-JP", "C6 FC CB DC B8 EC", "日本語")]
    [InlineData("GBK", "D6 D0 CE C4", "中文")]
    [InlineData("GB18030", "D6 D0 CE C4 95 32 82 36", "中文\U00020000")]
    [InlineData("Big5", "A4 A4 A4 E5", "中文")]
    [InlineData("EUC-KR", "C7 D1 B1 DB", "한글")]
    public void BytesOfTheSet_AreReadAsItsLetters_AndLettersAreWrittenAsItsBytes(string name, string hex, string text)
    {
        ServerCharset set = Set(name);

        Assert.Equal(text + "\n", Read(set, [.. Bytes(hex), (byte)'\n']));
        Assert.Equal(Bytes(hex), set.Write(text));
        Assert.Equal(Bytes(hex), set.Write(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData("Shift_JIS", "93 FA 96 7B 8C EA 83 5C", "日本語ソ")]
    [InlineData("EUC-JP", "C6 FC CB DC B8 EC 8E B1", "日本語ｱ")]
    [InlineData("GBK", "D6 D0 CE C4 81 40", "中文丂")]
    [InlineData("GB18030", "D6 D0 81 30 81 30 95 32 82 36 CE C4", "中\u0080\U00020000文")]
    [InlineData("Big5", "A4 A4 A4 E5 A4 40", "中文一")]
    [InlineData("EUC-KR", "C7 D1 B1 DB", "한글")]
    public void CharacterCutInTwoByTheNetwork_ComesOutWhole_WhereverTheCutFalls(string name, string hex, string text)
    {
        byte[] bytes = Bytes(hex);

        for (int cut = 0; cut <= bytes.Length; cut++)
            Assert.Equal(text, Read(Set(name), bytes[..cut], bytes[cut..]));

        // And when every byte arrives on its own.
        Assert.Equal(text, Read(Set(name), [.. bytes.Select(b => new[] { b })]));
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void Ascii_AndTheSequencesATerminalLivesOn_PassThroughEverySetUnchanged(string name)
    {
        ServerCharset set = Set(name);
        byte[] ascii = [.. Enumerable.Range(0, 128).Select(i => (byte)i)];
        byte[] sequences = "\u001b[1;31mred\u001b[0m\r\n\u001b]0;title\u0007\u001b]8;;http://example.com\u001b\\link\u001b]8;;\u001b\\\u001bP1$r0m\u001b\\\u001b(B\u001b(0\u000e\u000f~{~}\b\t"u8.ToArray();

        Assert.Equal(ascii, set.Read(ascii).ToArray());
        Assert.Equal(sequences, set.Read(sequences).ToArray());
        Assert.Equal(ascii, set.Write(Encoding.ASCII.GetString(ascii)));
        Assert.Equal(sequences, set.Write(sequences));

        // One byte to a read, which is how a slow line delivers them.
        Assert.Equal(Encoding.ASCII.GetString(sequences), Read(set, [.. sequences.Select(b => new[] { b })]));
    }

    // Half a character with nothing after it but the end of the line, and bytes no character begins with.
    [Theory]
    [InlineData("Shift_JIS", "81")]
    [InlineData("Shift_JIS", "E0")]
    [InlineData("EUC-JP", "A4")]
    [InlineData("EUC-JP", "8F")]
    [InlineData("EUC-JP", "8F B0")]
    [InlineData("EUC-KR", "C7")]
    [InlineData("GBK", "81")]
    [InlineData("GB18030", "81")]
    [InlineData("GB18030", "81 30 81")]
    [InlineData("GB18030", "95 32")]
    [InlineData("GB18030", "FF")]
    [InlineData("GB18030", "80 FF")]
    [InlineData("Big5", "A4")]
    public void BytesThatAreNoCharacter_BecomeTheReplacementCharacter_AndNeverSwallowTheControlCharacterAfterThem(string name, string broken)
    {
        // An escape sequence, a title that ends with a bell, a line break and the rest, each right behind them.
        foreach (string sequence in (string[])["\u001b[31m", "\u0007", "\r\n", "\n", "\u001b\\", "\u0018", "\0"])
        {
            byte[] bytes = [(byte)'a', .. Bytes(broken), .. Encoding.ASCII.GetBytes(sequence), (byte)'z'];

            foreach (string read in (string[])[Read(Set(name), bytes), Read(Set(name), [.. bytes.Select(b => new[] { b })])])
            {
                Assert.StartsWith("a\uFFFD", read, StringComparison.Ordinal);
                Assert.EndsWith(sequence + "z", read, StringComparison.Ordinal);

                // Between the two there is nothing but the mark for what could not be read. GB18030 may leave a
                // digit standing that was to be the second byte of four.
                Assert.All(read[1..^(sequence.Length + 1)], c => Assert.True(c == '\uFFFD' || (name == "GB18030" && char.IsAsciiDigit(c)), $"U+{(int)c:X4}"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void TextOfTheSet_ArrivingInPiecesOfAnySize_ComesOutAsItWasWritten(string name)
    {
        // Every character the set has, besides ASCII.
        Encoding encoding = Charsets.Find(name)!;
        var letters = new List<string>();
        for (int c = 0x80; c <= 0xFFFF; c++)
        {
            if (char.IsSurrogate((char)c)) continue;

            string letter = ((char)c).ToString();
            if (encoding.GetString(encoding.GetBytes(letter)) == letter) letters.Add(letter);
        }

        // GB18030 has all of Unicode, the characters that take two units of UTF-16 included.
        if (name == "GB18030") letters.AddRange(["\U00010000", "\U0001F600", "\U00020000", "\U0010FFFF"]);
        Assert.True(letters.Count >= 90, $"{name} has only {letters.Count} characters of its own.");

        var random = new Random(11);
        for (int round = 0; round < 300; round++)
        {
            var text = new StringBuilder();
            int length = random.Next(1, 80);
            for (int i = 0; i < length; i++)
            {
                text.Append(random.Next(6) switch
                {
                    0 => ((char)random.Next(0x20, 0x7F)).ToString(),
                    1 => "\u001b[1;3" + random.Next(8) + "m",
                    2 => "\r\n",
                    _ => letters[random.Next(letters.Count)],
                });
            }

            string written = text.ToString();
            byte[] bytes = Set(name).Write(written);

            Assert.Equal(written, Read(Set(name), bytes));
            Assert.Equal(written, Read(Set(name), [.. Fuzz.Pieces(random, bytes, 1 + random.Next(6))]));
        }
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void NoCharacterOfASet_HasAControlCharacterForItsSecondHalf(string name)
    {
        // What reading relies on when it lets every control character end the text in front of it: a first byte
        // and a control character together are never one character. Tried with the set's own decoder, whole.
        Encoding set = Charsets.Find(name)!;
        for (int first = 0x80; first <= 0xFF; first++)
        {
            for (int control = 0; control < 0x20; control++)
            {
                string read = set.GetString([(byte)first, (byte)control]);
                Assert.False(read.Length == 1 && read[0] != '\uFFFD', $"{name}: {first:X2} {control:X2} is U+{(int)read[0]:X4}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void BytesThatAreNotAscii_NeverBecomeAControlCharacterOrAnyOtherAscii(string name)
    {
        // A program that shows text it does not trust takes the escape characters out of it first. No other
        // bytes may be read as one, or as anything else the terminal or a shell acts on.
        ServerCharset set = Set(name);
        var random = new Random(17);
        for (int round = 0; round < 4000; round++)
        {
            byte[] bytes = new byte[random.Next(1, 9)];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)random.Next(0x80, 0x100);

            string read = Read(set, [.. bytes, (byte)'\n']);

            Assert.Equal('\n', read[^1]);
            Assert.All(read[..^1], c => Assert.True(c >= 0x80, $"{name}: {Convert.ToHexString(bytes)} gave U+{(int)c:X4}"));
        }
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void WhateverTheServerSends_IsReadWithoutThrowing_AndItsControlCharactersStayWhatAndWhereTheyAre(string name)
    {
        // The bytes that mean most to a decoder: the edges of the ranges first and second bytes come from.
        ReadOnlySpan<byte> edges = [0x00, 0x0A, 0x1B, 0x20, 0x30, 0x39, 0x40, 0x41, 0x5C, 0x7E, 0x7F, 0x80, 0x81, 0x8E, 0x8F, 0x90, 0xA0, 0xA1, 0xDF, 0xE0, 0xFC, 0xFD, 0xFE, 0xFF];
        var random = new Random(5);
        for (int round = 0; round < 400; round++)
        {
            byte[] bytes = round % 2 == 0 ? Fuzz.Garbage(random, 300) : Fuzz.Garbage(random, 300, edges);
            string controls = string.Concat(bytes.Where(b => b < 0x20).Select(b => (char)b));

            string whole = Read(Set(name), bytes);
            string cut = Read(Set(name), [.. Fuzz.Pieces(random, bytes, 1 + random.Next(8))]);

            // Not one swallowed by the bytes in front of it, and not one made of bytes that were none.
            Assert.Equal(controls, string.Concat(whole.Where(c => c < 0x20)));
            Assert.Equal(controls, string.Concat(cut.Where(c => c < 0x20)));

            // What is no text at all still reads the same however the network cut it. GB18030 is the one set
            // where .NET gives up on a broken four-byte character at a different byte when it came in two reads,
            // which shows as one digit more or less among the marks for what could not be read.
            if (name != "GB18030") Assert.Equal(whole, cut);
        }
    }

    [Fact]
    public void LongOutput_IsReadWhole()
    {
        // More than the buffers start with, and in one piece, the way a fast server fills a read.
        string text = string.Concat(Enumerable.Repeat("Привет, мир! \u001b[0m\r\n", 5000));
        byte[] bytes = Set("KOI8-R").Write(text);
        ServerCharset set = Set("KOI8-R");

        Assert.Equal(text, Read(set, bytes));
        Assert.Equal(text, Read(set, bytes));
    }

    // ---- Writing what is typed --------------------------------------------------------------------

    [Theory]
    [InlineData("ISO-8859-1", "€uro", "3F 75 72 6F")]
    [InlineData("ISO-8859-1", "日本", "3F 3F")]
    [InlineData("KOI8-R", "café", "63 61 66 3F")]
    [InlineData("Shift_JIS", "한", "3F")]
    public void LetterTheSetDoesNotHave_IsSentAsAQuestionMark(string name, string text, string hex) =>
        Assert.Equal(Bytes(hex), Set(name).Write(text));

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void CharacterOutsideTheSetsReach_IsSentAsQuestionMarksAndNothingElse(string name)
    {
        // One that takes two units of UTF-16, which only GB18030 of these sets can write.
        byte[] sent = Set(name).Write("a\U0001F600z");

        if (name == "GB18030") Assert.Equal(Bytes("61 94 39 FC 36 7A"), sent);
        else Assert.Contains(Convert.ToHexString(sent), (string[])["613F7A", "613F3F7A"]);
    }

    [Theory]
    [InlineData("CP437", "\u266A")]
    [InlineData("CP437", "\u25D9")]
    [InlineData("CP437", "\u263A")]
    [InlineData("CP850", "\u266A")]
    [InlineData("Windows-1252", "\uFF1B")]
    [InlineData("Windows-1252", "\uFF07")]
    [InlineData("ISO-8859-1", "\u2018")]
    [InlineData("Shift_JIS", "\u00A5")]
    [InlineData("Windows-1251", "\u0100")]
    public void LetterTheSetDoesNotHave_IsNeverSwappedForALookAlike(string name, string text)
    {
        // Left to themselves the code pages send a carriage return for the note, a line feed for the inverse
        // circle, a semicolon or a quote for their wide forms, and a backslash for the yen sign.
        Assert.Equal("?"u8.ToArray(), Set(name).Write(text));
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void NothingThatIsNotAscii_IsEverSentAsAscii(string name)
    {
        // Pasted text is checked before it is sent, as the characters it is made of. The check would be worth
        // nothing if writing them in the server's set turned one of them into a line break or a semicolon.
        ServerCharset set = Set(name);
        for (int c = 0x80; c <= 0xFFFF; c++)
        {
            if (char.IsSurrogate((char)c)) continue;

            byte[] sent = set.Write(((char)c).ToString());

            Assert.True(sent is [0x3F] || sent[0] >= 0x80, $"{name}: U+{c:X4} is sent as {Convert.ToHexString(sent)}");
        }
    }

    [Theory]
    [MemberData(nameof(ListedSets))]
    public void WhateverIsTyped_IsWrittenWithoutThrowing(string name)
    {
        ServerCharset set = Set(name);
        var random = new Random(23);
        for (int round = 0; round < 2000; round++)
        {
            // Halves of surrogate pairs on their own included, which a keyboard can deliver.
            char[] text = new char[random.Next(0, 20)];
            for (int i = 0; i < text.Length; i++) text[i] = (char)random.Next(char.MaxValue + 1);

            Assert.NotNull(set.Write(new string(text)));
            Assert.NotNull(set.Write(Fuzz.Garbage(random, 40)));
        }
    }

    // ---- Through a terminal -----------------------------------------------------------------------

    private static string Row(TerminalSession terminal, int row) => string.Concat(terminal.RowCells(row) ?? []).TrimEnd();

    // A wide character takes two cells, and the second reads as a space.
    private static string WideRow(TerminalSession terminal, int row) => Row(terminal, row).Replace(" ", string.Empty, StringComparison.Ordinal);

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Fuzz.Patience) Assert.Fail($"Never happened: {what}");
            await Task.Delay(5);
        }
    }

    [EngineFact]
    public async Task Terminal_ShowsWhatAServerInAnotherSetSends_CutAnywhere()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4) { Charset = "shift_jis" };
        byte[] bytes = [.. Bytes("93 FA 96 7B 8C EA"), .. "\r\n\u001b[1mok\u001b[0m"u8];

        foreach (byte value in bytes) terminal.Feed([value]);

        Assert.Equal("Shift_JIS", terminal.Charset);
        Assert.Equal("日本語", WideRow(terminal, 0));
        Assert.Equal("ok", Row(terminal, 1));
    }

    [EngineFact]
    public async Task Terminal_TakesNoByteOfASetForTheStartOfAControlSequence()
    {
        // In the old sets the bytes from 80 to 9F are control codes of their own, among them one that begins a
        // control sequence the way the escape character and a bracket do (9B), and ones that begin a title (9D)
        // and a string for the terminal (90). A program that shows text it does not trust takes the escape
        // character out and may know nothing of these. The terminal shows them as characters and acts on none.
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4) { Charset = "ISO-8859-1" };

        terminal.Feed([0x9B, .. "31mred"u8, 0x0D, 0x0A, 0x9D, .. "0;title"u8, 0x9C, .. "shown"u8, 0x0D, 0x0A, 0x90, .. "q"u8, 0x9C, .. "also"u8]);

        Assert.Contains("31mred", Row(terminal, 0), StringComparison.Ordinal);
        Assert.Contains("0;title", Row(terminal, 1), StringComparison.Ordinal);
        Assert.Contains("shown", Row(terminal, 1), StringComparison.Ordinal);
        Assert.Contains("also", Row(terminal, 2), StringComparison.Ordinal);
    }

    [EngineFact]
    public async Task Terminal_WithoutASet_ReadsAndWritesUtf8AsItAlwaysDid()
    {
        var transport = new ScriptedTransport();
        await using var terminal = new TerminalSession(transport, 40, 4);
        terminal.Start();

        // Cut in the middle of a character: the engine puts UTF-8 together itself.
        byte[] bytes = Encoding.UTF8.GetBytes("Привет");
        terminal.Feed(bytes.AsSpan(0, 3));
        terminal.Feed(bytes.AsSpan(3));
        terminal.SendText("Привет");

        Assert.Null(terminal.Charset);
        Assert.Equal("Привет", Row(terminal, 0));
        Assert.Equal(bytes, await transport.HeardAsync());
    }

    [EngineTheory]
    [InlineData("no such set")]
    [InlineData("utf-16")]
    [InlineData("")]
    public async Task Terminal_GivenANameThatIsNotASet_StaysWithUtf8(string name)
    {
        var transport = new ScriptedTransport();
        await using var terminal = new TerminalSession(transport, 40, 4) { Charset = name };
        terminal.Start();

        terminal.Feed(Encoding.UTF8.GetBytes("Привет"));
        terminal.SendText("Привет");

        Assert.Null(terminal.Charset);
        Assert.Equal("Привет", Row(terminal, 0));
        Assert.Equal(Encoding.UTF8.GetBytes("Привет"), await transport.HeardAsync());
    }

    [EngineFact]
    public async Task Terminal_SendsWhatIsTypedPastedAndPressedInTheServersSet()
    {
        var transport = new ScriptedTransport();
        await using var terminal = new TerminalSession(transport, 40, 4) { Charset = "KOI8-R" };
        terminal.Start();

        terminal.SendText("Привет");
        Assert.Equal(Bytes("F0 D2 C9 D7 C5 D4"), await transport.HeardAsync());

        terminal.Paste("Привет");
        Assert.Equal(Bytes("F0 D2 C9 D7 C5 D4"), await transport.HeardAsync());

        Assert.True(terminal.SendKey(TerminalKey.Unidentified, TerminalMods.None, 0, "\u0416"));
        Assert.Equal(Bytes("F6"), await transport.HeardAsync());

        // A program that asked to be told where pasted text begins and ends is still told so, around the same bytes.
        terminal.Feed("\u001b[?2004h"u8);
        terminal.Paste("Привет");
        byte[] bracketed = await transport.HeardAsync();
        Assert.Equal([.. "\u001b[200~"u8, .. Bytes("F0 D2 C9 D7 C5 D4"), .. "\u001b[201~"u8], bracketed);
    }

    [EngineFact]
    public async Task Terminal_SendsWhatIsNotTextAsItIs()
    {
        var transport = new ScriptedTransport();
        await using var terminal = new TerminalSession(transport, 40, 4) { Charset = "KOI8-R" };
        terminal.Start();

        // Bytes for a serial device, none of which is text in any set.
        byte[] raw = [0xFF, 0x00, 0x80, 0xC3, 0x28, 0xF0];
        terminal.SendBytes(raw);
        Assert.Equal(raw, await transport.HeardAsync());

        // The terminal's own answer to a program asking where the cursor is.
        terminal.Feed("\u001b[6n"u8);
        Assert.Equal("\u001b[1;1R"u8.ToArray(), await transport.HeardAsync());
    }

    [EngineFact]
    public async Task OutputLogAndRecording_HoldReadableUtf8()
    {
        string log = Path.Combine(DataDirectory, "output.log");
        string cast = Path.Combine(DataDirectory, "session.cast");
        await using (var terminal = new TerminalSession(new ScriptedTransport(), 40, 4) { Charset = "Windows-1251" })
        {
            terminal.ToggleLog(log);
            terminal.ToggleRecording(cast, null);

            // The second letter arrives in the next read.
            terminal.Feed(Bytes("CF F0 E8 E2"));
            terminal.Feed(Bytes("E5 F2 0D 0A"));

            terminal.ToggleLog(log);
            terminal.ToggleRecording(cast, null);
        }

        Assert.Contains("Привет", StrictUtf8.GetString(File.ReadAllBytes(log)), StringComparison.Ordinal);

        string printed = string.Concat(File.ReadLines(cast, StrictUtf8).Skip(1).Select(line => JsonDocument.Parse(line).RootElement[2].GetString()));
        Assert.Equal("Привет\r\n", printed);
    }

    [EngineFact]
    public async Task OutputRules_SeeTheLettersAndNotTheServersBytes()
    {
        var hits = new List<TriggerHit>();
        await using var terminal = new TerminalSession(new ScriptedTransport(), 40, 4) { Charset = "CP866" };
        terminal.Watcher = new OutputWatcher(["Пароль"]);
        terminal.Triggered += hits.Add;

        terminal.Feed([.. Set("CP866").Write("Пароль:"), (byte)'\n']);

        Assert.Single(hits);
    }

    private sealed class FileCatcher : IZmodemHost
    {
        public MemoryStream? File { get; private set; }

        public bool Complete { get; private set; }

        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Stream?> AcceptFileAsync(string name, long size, CancellationToken cancellation) => Task.FromResult<Stream?>(File = new MemoryStream());

        public void FinishFile(Stream file, bool complete) => Complete = complete;

        public Task<IReadOnlyList<string>> ChooseFilesAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<string>>([]);

        public void ShowProgress(string name, long done, long total)
        {
        }

        public void Finished(string? problem) => Done.TrySetResult(problem);
    }

    [EngineFact]
    public async Task FileTransfer_ThroughATerminalWithASet_ArrivesByteForByte()
    {
        // Every byte value many times over: whatever was read as text on the way would not come out the same.
        byte[] content = new byte[40_000];
        for (int i = 0; i < content.Length; i++) content[i] = (byte)((i * 7) + (i >> 8));

        var transport = new ScriptedTransport();
        var catcher = new FileCatcher();
        await using var terminal = new TerminalSession(transport, 40, 6) { Charset = "Shift_JIS", ZmodemHost = catcher };
        terminal.Start();

        transport.Say([.. Bytes("93 FA 96 7B 8C EA"), .. "\r\n"u8]);
        await EventuallyAsync(() => WideRow(terminal, 0) == "日本語", "the text before the transfer is shown");

        transport.Say(ZmodemWire.SendSession("notes.bin", content));
        Assert.Null(await catcher.Done.Task.WaitAsync(Fuzz.Patience));
        Assert.True(catcher.Complete);
        Assert.Equal(content, catcher.File!.ToArray());

        // And text is text again once the transfer is over.
        await EventuallyAsync(() => !terminal.ZmodemActive, "the transfer lets go of the connection");
        transport.Say([.. "\r\n"u8, .. Bytes("8C EA"), .. "\r\n"u8]);
        await EventuallyAsync(() => Enumerable.Range(0, 6).Any(row => WideRow(terminal, row) == "語"), "the text after the transfer is shown");
    }
}
