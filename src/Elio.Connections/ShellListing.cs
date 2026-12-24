using System.Globalization;
using System.Text;
using Elio.Core;

namespace Elio.Connections;

/// <summary>What a folder holds, as a server's shell and its <c>ls</c> told it.</summary>
/// <param name="NotShown">
/// How many entries were left out because they could not be told for certain: a name with a line break in it, one that
/// is not valid UTF-8, or one that <c>ls</c> said nothing usable about. They are never guessed at.
/// </param>
/// <param name="Special">The names of what is neither a file, a folder nor a link: a device, a pipe or a socket.</param>
public sealed record ShellListing(IReadOnlyList<RemoteEntry> Entries, int NotShown, IReadOnlySet<string> Special)
{
    /// <summary>What to tell the user where something of a folder is missing, in a list of it or in a copy.</summary>
    public static string LeftOutText(int count) => L.T("{0} entries are left out, because their names cannot be told for certain.", count);
}

/// <summary>What one line of a long listing says, without the name.</summary>
/// <param name="Kind">The first character: <c>-</c> a file, <c>d</c> a folder, <c>l</c> a link, and so on.</param>
/// <param name="Mode">The nine characters after it, as printed.</param>
internal readonly record struct LsLine(char Kind, string Mode, long Size, DateTime ModifiedUtc)
{
    /// <summary>The nine permissions as <c>rwx</c> and <c>-</c> only, the way the rest of the app writes them.</summary>
    public string Permissions => string.Create(9, Mode, static (text, mode) =>
    {
        for (int i = 0; i < 9; i++)
            text[i] = mode[i] switch { 's' or 't' => 'x', 'S' or 'T' => '-', char c => c };
    });
}

/// <summary>
/// Reads the lines of the long listings that the <c>ls</c> programs of servers print. Everything here works on bytes a
/// server sent, so nothing is assumed about them: a line that is not exactly what a listing line looks like is not read,
/// and no input makes any of this throw.
/// </summary>
internal static class LsParser
{
    /// <summary>No file system allows a longer name than 255 bytes. Far above that, so that nothing real is ever cut off.</summary>
    internal const int LongestName = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>
    /// Reads one line: the kind and permissions, the number of links, the owner and the group as whatever one word each,
    /// the size, or a device's two numbers in its place, and the time in any of the four ways an <c>ls</c> writes it.
    /// </summary>
    /// <param name="now">The time now, which a date without a year is read against.</param>
    /// <param name="rest">What follows the single space after the time: the name as printed, and for a link what it points at.</param>
    public static bool TryParseLine(ReadOnlySpan<byte> line, DateTime now, out LsLine parsed, out ReadOnlySpan<byte> rest)
    {
        parsed = default;
        rest = default;
        int at = 0;

        ReadOnlySpan<byte> mode = Word(line, ref at);
        if (mode.Length is not (10 or 11) || !IsMode(mode)) return false;

        if (!IsNumber(Word(line, ref at))) return false;
        if (Word(line, ref at).IsEmpty || Word(line, ref at).IsEmpty) return false;

        char kind = (char)mode[0];
        ReadOnlySpan<byte> size = Word(line, ref at);
        long bytes = 0;
        if (size.Length > 1 && size[^1] == (byte)',')
        {
            // A device: its two numbers stand where the size would, the first with a comma after it.
            if (!IsNumber(Word(line, ref at))) return false;
        }
        else if (!TryNumber(size, out bytes))
        {
            // Some print a device as one word, such as 0x14.
            if (size.IsEmpty || kind is not ('c' or 'b')) return false;
        }

        if (!TryTime(line, ref at, now, out DateTime time)) return false;

        // Exactly one space, and what comes after it is the name, spaces at its start included.
        if (at >= line.Length - 1 || line[at] != (byte)' ') return false;

        parsed = new LsLine(kind, Encoding.ASCII.GetString(mode.Slice(1, 9)), bytes, time);
        rest = line[(at + 1)..];
        return true;
    }

    /// <summary>Bytes as a name: valid UTF-8 and not too long, or null. An invalid name could not be sent back as it is.</summary>
    public static string? Text(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty || name.Length > LongestName) return null;

        try
        {
            return StrictUtf8.GetString(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a name can be listed: one that could be handed back to the server as one name of this folder. A line break
    /// cannot be told from the end of a line in what the programs print, so such a name is left out everywhere.
    /// </summary>
    public static bool IsListable(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.AsSpan().IndexOfAny("/\0\n\r") < 0;

    /// <summary>
    /// A name as an <c>ls</c> that hides what it cannot print would show it at the most: every byte that is not plain
    /// ASCII, and every question mark, as a question mark. Two names that come out the same here cannot be told apart
    /// in such a listing; a name that comes out as only one name does can.
    /// </summary>
    public static string Masked(ReadOnlySpan<byte> name)
    {
        Span<char> masked = name.Length <= 512 ? stackalloc char[name.Length] : new char[name.Length];
        for (int i = 0; i < name.Length; i++) masked[i] = name[i] is >= 0x20 and <= 0x7e ? (char)name[i] : '?';
        return new string(masked);
    }

    private static ReadOnlySpan<byte> Word(ReadOnlySpan<byte> line, ref int at)
    {
        while (at < line.Length && line[at] == (byte)' ') at++;
        int start = at;
        while (at < line.Length && line[at] != (byte)' ') at++;
        return line[start..at];
    }

    private static bool IsMode(ReadOnlySpan<byte> mode)
    {
        // A letter for the kind, or a dash. A question mark is what GNU prints where it could not look at the file.
        byte kind = mode[0];
        if (kind != (byte)'-' && !char.IsAsciiLetter((char)kind)) return false;

        for (int i = 0; i < 9; i++)
        {
            byte c = mode[i + 1];
            bool fits = (i % 3) switch
            {
                0 => c is (byte)'r' or (byte)'-',
                1 => c is (byte)'w' or (byte)'-',
                _ => c is (byte)'x' or (byte)'-' || (i == 8 ? c is (byte)'t' or (byte)'T' : c is (byte)'s' or (byte)'S'),
            };
            if (!fits) return false;
        }

        // One more character says that there is an access list or the like: + . @
        return mode.Length == 10 || mode[10] is > 0x20 and < 0x7f;
    }

    private static bool IsNumber(ReadOnlySpan<byte> word) => TryNumber(word, out _);

    // Digits only: no sign, no space, and nothing that does not fit.
    private static bool TryNumber(ReadOnlySpan<byte> word, out long value) =>
        long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    // 2024-01-15 10:30:45.123456789 +0000 (GNU, BusyBox and toybox with --full-time; BusyBox has no fraction),
    // Jan 15 10:30:45 2024 (a BSD with -T), Jan 15 10:30 and Jan 15  2024 (POSIX: a recent file and an old one).
    private static bool TryTime(ReadOnlySpan<byte> line, ref int at, DateTime now, out DateTime time)
    {
        time = default;
        ReadOnlySpan<byte> first = Word(line, ref at);

        if (first.Length == 10 && first[4] == (byte)'-' && first[7] == (byte)'-')
        {
            if (!TryNumber(first[..4], out long year) || !TryNumber(first.Slice(5, 2), out long month) || !TryNumber(first.Slice(8, 2), out long day)) return false;
            if (!TryClock(Word(line, ref at), needSeconds: true, out int hour, out int minute, out int second, out long ticks)) return false;

            ReadOnlySpan<byte> zone = Word(line, ref at);
            if (zone.Length != 5 || zone[0] is not ((byte)'+' or (byte)'-') || !TryNumber(zone[1..3], out long zoneHours) || !TryNumber(zone[3..], out long zoneMinutes)) return false;
            if (!TryDate(year, month, day, hour, minute, second, out time)) return false;

            var offset = new TimeSpan((int)zoneHours, (int)zoneMinutes, 0);
            try
            {
                time = time.AddTicks(ticks) - (zone[0] == (byte)'-' ? -offset : offset);
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }

            return true;
        }

        int monthIndex = MonthOf(first);
        if (monthIndex < 0) return false;
        if (!TryNumber(Word(line, ref at), out long dayOfMonth)) return false;

        ReadOnlySpan<byte> third = Word(line, ref at);
        if (third.IndexOf((byte)':') < 0)
        {
            // An old file: the year, and no time of day.
            return third.Length == 4 && TryNumber(third, out long oldYear) && TryDate(oldYear, monthIndex + 1, dayOfMonth, 0, 0, 0, out time);
        }

        if (!TryClock(third, needSeconds: false, out int h, out int m, out int s, out _)) return false;

        if (third.Length > 5)
        {
            // With seconds the year follows, which is how a BSD writes the whole time.
            ReadOnlySpan<byte> yearWord = Word(line, ref at);
            return yearWord.Length == 4 && TryNumber(yearWord, out long fullYear) && TryDate(fullYear, monthIndex + 1, dayOfMonth, h, m, s, out time);
        }

        // No year is printed for the last six months. It is this year, unless that would be a day yet to come.
        for (int year = now.Year; year >= now.Year - 1 && year >= 1; year--)
        {
            if (TryDate(year, monthIndex + 1, dayOfMonth, h, m, 0, out time) && time <= now.AddDays(1)) return true;
        }

        return false;
    }

    private static bool TryClock(ReadOnlySpan<byte> word, bool needSeconds, out int hour, out int minute, out int second, out long ticks)
    {
        (hour, minute, second, ticks) = (0, 0, 0, 0);
        if (word.Length < 5 || word[2] != (byte)':' || !TryNumber(word[..2], out long h) || !TryNumber(word.Slice(3, 2), out long m)) return false;

        long s = 0;
        if (word.Length > 5)
        {
            if (word.Length < 8 || word[5] != (byte)':' || !TryNumber(word.Slice(6, 2), out s)) return false;

            if (word.Length > 8)
            {
                // A fraction of up to nine digits. A tick is a hundred nanoseconds, so the last two are dropped.
                ReadOnlySpan<byte> fraction = word[9..];
                if (word[8] != (byte)'.' || fraction.Length is 0 or > 9 || !TryNumber(fraction, out long value)) return false;
                for (int i = fraction.Length; i < 9; i++) value *= 10;
                ticks = value / 100;
            }
        }
        else if (needSeconds)
        {
            return false;
        }

        // A leap second is printed as 60, which a date here cannot hold.
        (hour, minute, second) = ((int)h, (int)m, (int)Math.Min(s, 59));
        return h < 24 && m < 60 && s <= 60;
    }

    private static bool TryDate(long year, long month, long day, int hour, int minute, int second, out DateTime time)
    {
        time = default;
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth((int)year, (int)month)) return false;

        time = new DateTime((int)year, (int)month, (int)day, hour, minute, second, DateTimeKind.Utc);
        return true;
    }

    private static int MonthOf(ReadOnlySpan<byte> word)
    {
        if (word.Length != 3) return -1;

        for (int i = 0; i < Months.Length; i++)
        {
            string month = Months[i];
            if (word[0] == month[0] && word[1] == month[1] && word[2] == month[2]) return i;
        }

        return -1;
    }
}

/// <summary>
/// Puts a folder's entries together from what a <see cref="ShellScripts.List"/> script printed, and from what
/// <see cref="ShellScripts.ListSome"/> scripts printed about the names that were left over.
/// </summary>
/// <remarks>
/// <para>
/// Which names there are is taken from the shell alone, which gives each exactly. A line of <c>ls</c> only adds the size,
/// the time and the permissions to a name, and only when it is certain which name it is about: the line says that name
/// byte for byte, with one space in front of it at the most, and no other line does; or, where the program hid what it
/// could not print, it is the only line that could stand for the only name that would be shown so. A line that fits no
/// name is not an entry, whatever it says: that is all a name with a line break and a made-up line after it comes to.
/// Whether something is a folder or a link is the shell's word as well, and a line that says otherwise is not used.
/// </para>
/// <para>
/// A name that no line could be given to is asked about once more, by itself, and is left out if that says nothing either.
/// </para>
/// </remarks>
internal sealed class LsFolder
{
    /// <summary>What a listing may hold at most. A folder with more is shown up to here, and the rest counts as not shown.</summary>
    internal const int MostEntries = 200_000;

    private static readonly byte[] Arrow = " -> "u8.ToArray();

    private readonly string _folder;
    private readonly DateTime _now;
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);
    private int _notShown;
    private bool _lineBreaks;

    private LsFolder(string folder, DateTime now)
    {
        _folder = folder;
        _now = now;
    }

    /// <summary>What <c>ls</c> exited with, or null where that did not arrive.</summary>
    public int? Status { get; private set; }

    /// <summary>Whether everything the script prints arrived, down to the last part.</summary>
    public bool Whole { get; private set; }

    /// <summary>The names that no line of the listing could be given to, to be asked about one at a time.</summary>
    public IReadOnlyList<string> Unresolved => _entries.Where(e => e.Own is null).Select(e => e.Name).ToList();

    /// <param name="output">What the script printed after its marker.</param>
    /// <param name="folder">The folder that was listed, for the paths of what is in it.</param>
    /// <param name="now">The time now, which a date without a year is read against.</param>
    public static LsFolder Read(ReadOnlySpan<byte> output, string folder, DateTime now)
    {
        var read = new LsFolder(folder, now);
        ReadOnlySpan<byte> listing = Part(ref output, out _);
        ReadOnlySpan<byte> exit = Part(ref output, out bool ended);
        read.Status = ended && int.TryParse(exit, NumberStyles.None, CultureInfo.InvariantCulture, out int status) ? status : null;

        while (true)
        {
            ReadOnlySpan<byte> name = Part(ref output, out ended);
            if (!ended) return read;
            if (name.IsEmpty) break;

            read.AddName(name);
        }

        ReadOnlySpan<byte> followed = Part(ref output, out ended);
        read.Whole = ended;
        read.Match(listing, followed: false);

        // A name with a line break in it can bring a made-up line about another name. That is found out by the real line,
        // which says the same name. Where one of the names has no line at all, this ls does not print names as they are,
        // and a made-up line may be the only one that says a name. None is believed then, and every name is asked about.
        if (read._lineBreaks && read._entries.Exists(e => e.Hits(followed: false) == 0))
        {
            foreach (Entry entry in read._entries) entry.Own = null;
            return read;
        }

        read.Match(followed, followed: true);
        return read;
    }

    /// <summary>Takes in what a <see cref="ShellScripts.ListSome"/> script printed about some of the <see cref="Unresolved"/> names.</summary>
    public void ReadRecords(ReadOnlySpan<byte> output)
    {
        while (!output.IsEmpty)
        {
            ReadOnlySpan<byte> head = Part(ref output, out bool ended);
            if (!ended || head.Length < 2) return;

            ReadOnlySpan<byte> line = Part(ref output, out ended);
            if (!ended) return;

            int end = line.IndexOf((byte)'\n');
            if (LsParser.Text(head[1..]) is not { } name || !_byName.TryGetValue(name, out Entry? entry)) continue;
            if (!LsParser.TryParseLine(end < 0 ? line : line[..end], _now, out LsLine parsed, out _)) continue;

            // Only what is still missing is taken, and only from a line that agrees with what the shell said the name is.
            if (head[0] == (byte)'o' && entry.Own is null && entry.IsOwn(parsed)) entry.Own = parsed;
            else if (head[0] == (byte)'l' && entry.Target is null && entry.IsTarget(parsed)) entry.Target = parsed;
        }
    }

    /// <summary>The listing as it stands. A name that still has no line is not shown.</summary>
    public ShellListing Finish()
    {
        var entries = new List<RemoteEntry>(_entries.Count);
        var special = new HashSet<string>(StringComparer.Ordinal);
        int notShown = _notShown;
        foreach (Entry entry in _entries)
        {
            if (entry.Own is not { } own)
            {
                notShown++;
                continue;
            }

            // A link shows the size and the time of what it points at, and stays as it was listed if it points at nothing.
            LsLine shown = entry.Target ?? own;
            entries.Add(new RemoteEntry(entry.Name, RemotePath.Combine(_folder, entry.Name), shown.Size, shown.ModifiedUtc, entry.IsFolder, entry.IsLink, own.Permissions));
            if (shown.Kind is not ('-' or 'd' or 'l')) special.Add(entry.Name);
        }

        return new ShellListing(entries, notShown, special);
    }

    // One name from the shell: a letter that says what it is, and the name. An "n" alone stands for a name with a line
    // break in it. Whatever cannot be a name of this folder is counted and left out.
    private void AddName(ReadOnlySpan<byte> record)
    {
        char type = (char)record[0];
        if (type == 'n') _lineBreaks = true;
        string? name = record.Length > 1 ? LsParser.Text(record[1..]) : null;
        if (type is not ('f' or 'd' or 'l' or 'L') || name is null || !LsParser.IsListable(name) || _entries.Count >= MostEntries)
        {
            _notShown++;
            return;
        }

        var entry = new Entry(name, record[1..].ToArray(), type);
        if (_byName.TryAdd(name, entry)) _entries.Add(entry);
        else _notShown++;
    }

    // Gives the lines of a listing to the names they are certainly about. In the followed listing a line is about what a
    // link points at, and only links are looked for.
    private void Match(ReadOnlySpan<byte> listing, bool followed)
    {
        if (_entries.Count == 0) return;

        // First the lines that say a name byte for byte.
        var lines = new List<(LsLine Line, int Start, int Length)>();
        int at = 0;
        while (at < listing.Length)
        {
            int end = listing[at..].IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = end < 0 ? listing[at..] : listing.Slice(at, end);
            if (LsParser.TryParseLine(line, _now, out LsLine parsed, out ReadOnlySpan<byte> rest) && !Give(parsed, rest, null, followed))
                lines.Add((parsed, at + line.Length - rest.Length, rest.Length));

            if (end < 0) break;
            at += end + 1;
        }

        // Then, for the names that no line said, the lines that could be hiding one of them, where that is only one.
        // A value of null marks a way of showing that several names share.
        var masks = new Dictionary<string, Entry?>(StringComparer.Ordinal);
        foreach (Entry entry in _entries)
        {
            if (entry.Hits(followed) != 0 || (followed && !entry.IsLink)) continue;

            string mask = LsParser.Masked(entry.Bytes);
            masks[mask] = masks.ContainsKey(mask) ? null : entry;
        }

        if (masks.Count > 0)
        {
            foreach ((LsLine line, int start, int length) in lines) Give(line, listing.Slice(start, length), masks, followed);
        }

        // A name that more than one line was given to has none: one of them is not what it seems.
        foreach (Entry entry in _entries) entry.Settle(followed);
    }

    // Gives a line to the name it is about, and says whether there was one. The ls of uutils, which Ubuntu has had since
    // 25.10, puts one more space in front of the names in a folder where one of them begins with a quotation mark. So a
    // name that is printed with a space in front may be that name or the one without the space.
    private bool Give(LsLine line, ReadOnlySpan<byte> rest, Dictionary<string, Entry?>? masks, bool followed)
    {
        Entry? printed = Find(line, rest, masks, followed);
        Entry? moved = rest[0] == (byte)' ' ? Find(line, rest[1..], masks, followed) : null;

        // Where there are files of both names, the line does not say which of them it is about.
        printed?.Hit(line, followed, certain: moved is null);
        moved?.Hit(line, followed, certain: printed is null);
        return printed is not null || moved is not null;
    }

    // The name a line is about, or null where that is not certain. Without masks the line has to say the name exactly.
    private Entry? Find(LsLine line, ReadOnlySpan<byte> rest, Dictionary<string, Entry?>? masks, bool followed)
    {
        if (followed) return line.Kind != 'l' && Named(rest, masks) is { IsLink: true } pointing && pointing.IsTarget(line) ? pointing : null;
        if (line.Kind != 'l') return Named(rest, masks) is { IsLink: false } plain && plain.IsOwn(line) ? plain : null;

        // The line of a link goes on with " -> " and what it points at, and either name may hold that too. The name is
        // the part before an arrow that is the name of a link here. Where that is true of more than one part, the line is not used.
        Entry? found = null;
        int arrow = rest.IndexOf(Arrow);
        if (arrow < 0) return Named(rest, masks) is { IsLink: true } bare ? bare : null;

        while (arrow >= 0)
        {
            if (Named(rest[..arrow], masks) is { IsLink: true } link && link != found)
            {
                if (found is not null) return null;
                found = link;
            }

            int next = rest[(arrow + 1)..].IndexOf(Arrow);
            arrow = next < 0 ? -1 : arrow + 1 + next;
        }

        return found;
    }

    private Entry? Named(ReadOnlySpan<byte> shown, Dictionary<string, Entry?>? masks)
    {
        if (masks is null) return LsParser.Text(shown) is { } name && _byName.TryGetValue(name, out Entry? exact) ? exact : null;
        return shown.Length is > 0 and <= LsParser.LongestName && masks.TryGetValue(LsParser.Masked(shown), out Entry? only) ? only : null;
    }

    // Everything up to the next NUL, which is taken off the front along with it.
    private static ReadOnlySpan<byte> Part(ref ReadOnlySpan<byte> text, out bool ended)
    {
        int nul = text.IndexOf((byte)0);
        ended = nul >= 0;
        ReadOnlySpan<byte> part = ended ? text[..nul] : text;
        text = ended ? text[(nul + 1)..] : default;
        return part;
    }

    /// <summary>One name of the folder, and what is known about it so far.</summary>
    /// <param name="type">What the shell said it is: <c>f</c>, <c>d</c> a folder, <c>l</c> a link, <c>L</c> a link to a folder.</param>
    private sealed class Entry(string name, byte[] bytes, char type)
    {
        private int _ownHits;
        private int _targetHits;

        public string Name { get; } = name;

        public byte[] Bytes { get; } = bytes;

        public bool IsLink { get; } = type is 'l' or 'L';

        public bool IsFolder { get; } = type is 'd' or 'L';

        /// <summary>The line about the entry itself.</summary>
        public LsLine? Own { get; set; }

        /// <summary>For a link, the line about what it points at.</summary>
        public LsLine? Target { get; set; }

        public bool IsOwn(LsLine line) => IsLink ? line.Kind == 'l' : line.Kind != 'l' && IsFolder == (line.Kind == 'd');

        public bool IsTarget(LsLine line) => IsLink && line.Kind != 'l' && IsFolder == (line.Kind == 'd');

        public int Hits(bool followed) => followed ? _targetHits : _ownHits;

        /// <summary>Takes in a line about this name. One that may as well be about another name counts as one too many.</summary>
        public void Hit(LsLine line, bool followed, bool certain)
        {
            int hits = certain ? 1 : 2;
            if (followed)
            {
                _targetHits += hits;
                Target = line;
            }
            else
            {
                _ownHits += hits;
                Own = line;
            }
        }

        public void Settle(bool followed)
        {
            if (followed && _targetHits != 1) Target = null;
            if (!followed && _ownHits != 1) Own = null;
        }
    }

    /// <summary>The one line a <see cref="ShellScripts.Stat"/> script printed, or null if it is not such a line.</summary>
    public static LsLine? ReadOne(ReadOnlySpan<byte> output, DateTime now)
    {
        int end = output.IndexOf((byte)'\n');
        return LsParser.TryParseLine(end < 0 ? output : output[..end], now, out LsLine parsed, out _) ? parsed : null;
    }
}
