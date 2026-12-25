using System.Globalization;
using System.Text.RegularExpressions;

namespace Elio.Connections;

/// <summary>
/// Reads the list an FTP server gives of a folder. The newer way has a form that is laid down. The older one is meant to be
/// read by people, and every server has it as its system lists files: most like <c>ls -l</c>, those on Windows like
/// <c>dir</c>.
/// </summary>
internal static partial class FtpListing
{
    // The time of day is not known either way, so noon is what is least far off. A list says what day it was where the
    // server is, which can be most of a day away from here.
    private static readonly TimeSpan DayOnly = TimeSpan.FromHours(26);
    private static readonly TimeSpan MinuteOnly = TimeSpan.FromMinutes(1);

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    [GeneratedRegex(@"^(?<kind>[a-zA-Z-])(?<mode>[-rwxsStTlL]{9})[+.@]?\s+(?<rest>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Unix();

    [GeneratedRegex(
        @"^(?<a>\d{1,4})(?<between>[-/.])(?<b>\d{1,2})\k<between>(?<c>\d{1,4})\s+(?<hour>\d{1,2}):(?<minute>\d{2})(:\d{2})?\s*((?<half>[AaPp])[Mm]?)?\s+(<(?<what>[A-Za-z]+)>|(?<size>\d[\d.,]*))\s+(?<name>\S.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Dos();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    /// <summary>One line of the newer kind: <c>type=file;size=12;modify=20260131120000; name</c>. Null for what is no file or folder of the list.</summary>
    /// <param name="path">What the line is about, where that is known, whatever name it gives.</param>
    public static RemoteEntry? ReadFacts(string line, string folder, string? path = null)
    {
        // The name begins after the first space, and has all others.
        int space = line.IndexOf(' ');
        if (space < 0) return null;

        string name = path is null ? line[(space + 1)..] : RemotePath.NameOf(path);
        if (path is null && IsNoName(name)) return null;

        bool isDirectory = false, isLink = false;
        long size = 0;
        DateTime modified = DateTime.MinValue;
        string permissions = string.Empty;
        int special = 0;
        foreach (string fact in line[..space].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = fact.IndexOf('=');
            if (equals < 0) return null;

            string value = fact[(equals + 1)..];
            switch (fact[..equals].ToLowerInvariant())
            {
                case "type":
                    string type = value.ToLowerInvariant();
                    if (path is null && type is "cdir" or "pdir") return null;
                    isDirectory = type is "dir" or "cdir" or "pdir";
                    isLink = type.StartsWith("os.unix=slink", StringComparison.Ordinal) || type.StartsWith("os.unix=symlink", StringComparison.Ordinal);
                    break;
                case "size":
                    _ = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size);
                    break;
                case "modify":
                    modified = TimeOf(value) ?? DateTime.MinValue;
                    break;
                case "unix.mode":
                    if (value.Length is >= 3 and <= 7 && value.All(c => c is >= '0' and <= '7'))
                    {
                        int mode = Convert.ToInt32(value, 8);
                        (permissions, special) = (TextOf(mode), (mode >> 9) & 7);
                    }

                    break;
            }
        }

        return new RemoteEntry(name, path ?? RemotePath.Combine(folder, name), size, modified, isDirectory, isLink, permissions) { Special = special };
    }

    /// <summary>A time as the newer commands have it, always in UTC: <c>20260131120000</c>, with parts of a second or without.</summary>
    public static DateTime? TimeOf(string text)
    {
        text = text.Trim();
        return text.Length >= 14 && DateTime.TryParseExact(text[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime time)
            ? time
            : null;
    }

    /// <summary>
    /// The lines of the older kind. Their times are those of a clock where the server is, given here as if they were UTC.
    /// Null if there is something in it that nobody can read, and nothing that can.
    /// </summary>
    /// <param name="now">The time now, which tells the year of a time that comes without one.</param>
    public static List<RemoteEntry>? Read(IEnumerable<string> lines, string folder, DateTime now)
    {
        var entries = new List<RemoteEntry>();
        bool strange = false;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("total ", StringComparison.OrdinalIgnoreCase)) continue;

            RemoteEntry? entry = ReadUnix(line, folder, now) ?? ReadDos(line, folder) ?? ReadEplf(line, folder);
            if (entry is null) strange = true;
            else if (!IsNoName(entry.Name)) entries.Add(entry);
            else strange |= entry.Name is not ("." or "..");
        }

        return entries.Count == 0 && strange ? null : entries;
    }

    /// <summary>
    /// What is no name of something in the folder. One that leads elsewhere is not taken from any server.
    /// </summary>
    private static bool IsNoName(string name) => name is "" or "." or ".." || name.Contains('/');

    /// <summary>The permissions in a line that is about one file, whatever else it says. Empty where there are none.</summary>
    public static string PermissionsIn(string line) =>
        Unix().Match(line) is { Success: true } match && match.Groups["kind"].Value == "-" ? PermissionsOf(match.Groups["mode"].Value).Permissions : string.Empty;

    // "-rw-r--r--   1 owner group   1234 Jan 31 12:00 name". Who owns it can be missing, or be several words, so what counts
    // is where a number is followed by a date.
    private static RemoteEntry? ReadUnix(string line, string folder, DateTime now)
    {
        if (Unix().Match(line) is not { Success: true } match) return null;

        int start = match.Groups["rest"].Index;
        Match[] words = [.. Word().Matches(line, start).Cast<Match>()];
        for (int i = 0; i < words.Length - 2; i++)
        {
            if (!long.TryParse(words[i].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long size)) continue;
            if (DateAt(words, i + 1, now) is not var (modified, off, next)) continue;

            // One space, and the name. More of them are its own, or make up for a short date.
            int at = words[next - 1].Index + words[next - 1].Length + 1;
            if (at >= line.Length) continue;
            string name = line[at..];
            if (name.TrimStart(' ') is { Length: > 0 } trimmed) name = trimmed;

            char kind = match.Groups["kind"].Value[0];
            if (kind == 'l' && name.IndexOf(" -> ", StringComparison.Ordinal) is > 0 and var arrow) name = name[..arrow];
            (string permissions, int special) = PermissionsOf(match.Groups["mode"].Value);
            return new RemoteEntry(name, RemotePath.Combine(folder, name), kind == 'd' ? 0 : size, modified, kind == 'd', kind == 'l', permissions) { TimeOff = off, Special = special };
        }

        return null;
    }

    // What day and time stands there, how exact it is, and the first word after it.
    private static (DateTime Modified, TimeSpan Off, int Next)? DateAt(Match[] words, int at, DateTime now)
    {
        string WordAt(int i) => i < words.Length ? words[i].Value : string.Empty;

        // 2026-01-31 12:00:00.000 +0100, or a part of that.
        string first = WordAt(at);
        if (DateTime.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day))
        {
            if (ClockOf(WordAt(at + 1)) is not { } clock) return (Utc(day.AddHours(12)), DayOnly, at + 1);

            bool zone = WordAt(at + 2) is [('+' or '-'), _, _, _, _] shift && shift[1..].All(char.IsAsciiDigit);
            return (Utc(day + clock.Time), clock.Off, zone ? at + 3 : at + 2);
        }

        // Jan 31 12:00 or Jan 31 2025, and in some countries 31. Jan 12:00.
        string second = WordAt(at + 1);
        bool dayFirst = first.Length > 0 && char.IsAsciiDigit(first[0]);
        string month = (dayFirst ? second : first).TrimEnd('.', ',');
        if (!int.TryParse((dayFirst ? first : second).TrimEnd('.', ','), NumberStyles.None, CultureInfo.InvariantCulture, out int date) || date is < 1 or > 31) return null;
        if (month.Length == 0 || !month.All(char.IsLetter)) return null;

        string third = WordAt(at + 2);
        int year = 0;
        (TimeSpan Time, TimeSpan Off)? time = ClockOf(third);
        if (time is null && (third.Length != 4 || !int.TryParse(third, NumberStyles.None, CultureInfo.InvariantCulture, out year))) return null;

        // A month in a language that is not known here still shows where the name begins.
        int number = Array.FindIndex(Months, m => month.StartsWith(m, StringComparison.OrdinalIgnoreCase)) + 1;
        if (number == 0) return (DateTime.MinValue, TimeSpan.Zero, at + 3);

        if (time is not { } known) return year is > 0 && date <= DateTime.DaysInMonth(year, number) ? (Utc(new DateTime(year, number, date, 12, 0, 0)), DayOnly, at + 3) : (DateTime.MinValue, TimeSpan.Zero, at + 3);

        // Without a year it is the last time there was such a day. The clock there may be ahead of this one.
        for (year = now.Year + 1; year >= now.Year - 4; year--)
        {
            if (year is < 1 or > 9999 || date > DateTime.DaysInMonth(year, number)) continue;
            DateTime then = new DateTime(year, number, date) + known.Time;
            if (then <= now.AddDays(1)) return (Utc(then), known.Off, at + 3);
        }

        return (DateTime.MinValue, TimeSpan.Zero, at + 3);
    }

    // 12:00, 12:00:30, or 12:00:30.123456789.
    private static (TimeSpan Time, TimeSpan Off)? ClockOf(string text)
    {
        string[] parts = text.Split('.')[0].Split(':');
        if (parts.Length is not (2 or 3) || parts.Any(p => p.Length is 0 or > 2 || !p.All(char.IsAsciiDigit))) return null;

        int[] numbers = [.. parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture))];
        if (numbers[0] > 23 || numbers[1] > 59 || numbers.ElementAtOrDefault(2) > 60) return null;
        return (new TimeSpan(numbers[0], numbers[1], Math.Min(numbers.ElementAtOrDefault(2), 59)), parts.Length == 3 ? TimeSpan.Zero : MinuteOnly);
    }

    // "01-31-26  03:15PM       <DIR>          name", or a size in place of <DIR>.
    private static RemoteEntry? ReadDos(string line, string folder)
    {
        if (Dos().Match(line) is not { Success: true } match) return null;

        int Number(string group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        int a = Number("a"), b = Number("b"), c = Number("c");

        // Servers on Windows write the month first, unless they were told otherwise. With dots between them it is the day.
        (int year, int month, int day) = match.Groups["a"].Length == 4 ? (a, b, c)
            : match.Groups["between"].Value == "." || a > 12 ? (c, b, a)
            : (c, a, b);
        if (year < 100) year += year < 70 ? 2000 : 1900;

        int hour = Number("hour");
        if (match.Groups["half"] is { Success: true } half) hour = (hour % 12) + (char.ToLowerInvariant(half.Value[0]) == 'p' ? 12 : 0);
        bool real = year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) && hour < 24 && Number("minute") < 60;
        DateTime modified = real ? Utc(new DateTime(year, month, day, hour, Number("minute"), 0)) : DateTime.MinValue;

        string name = match.Groups["name"].Value;
        string what = match.Groups["what"].Value;
        bool isLink = what.StartsWith("SYMLINK", StringComparison.OrdinalIgnoreCase) || what.Equals("JUNCTION", StringComparison.OrdinalIgnoreCase);
        if (isLink && name.EndsWith(']') && name.LastIndexOf(" [", StringComparison.Ordinal) is > 0 and var target) name = name[..target];

        _ = long.TryParse(string.Concat(match.Groups["size"].Value.Where(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out long size);
        return new RemoteEntry(name, RemotePath.Combine(folder, name), size, modified, what.Length > 0 && !isLink, isLink, string.Empty) { TimeOff = real ? MinuteOnly : TimeSpan.Zero };
    }

    // "+i8388621.29609,m824255902,/,\tname": facts with commas between them, a tab, and the name.
    private static RemoteEntry? ReadEplf(string line, string folder)
    {
        int tab = line.IndexOf('\t');
        if (line[0] != '+' || tab < 0) return null;

        string name = line[(tab + 1)..];
        string[] facts = line[1..tab].Split(',');
        long NumberOf(char kind) => facts.FirstOrDefault(f => f.Length > 1 && f[0] == kind) is string fact && long.TryParse(fact.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? number : 0;
        long seconds = NumberOf('m');
        DateTime modified = seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.MinValue;
        return new RemoteEntry(name, RemotePath.Combine(folder, name), NumberOf('s'), modified, facts.Contains("/"), false, string.Empty);
    }

    // The letters s and t stand in the place of an x, and are capitals where there is none.
    private static (string Permissions, int Special) PermissionsOf(string mode)
    {
        int special = 0;
        for (int i = 2; i < 9; i += 3)
            if (mode[i] is not ('x' or '-' or 'r' or 'w')) special |= 4 >> (i / 3);
        return (string.Concat(mode.Select(c => c is 's' or 't' ? 'x' : c is 'S' or 'T' or 'l' or 'L' ? '-' : c)), special);
    }

    private static string TextOf(int mode) =>
        string.Create(9, mode, static (text, bits) =>
        {
            for (int i = 0; i < 9; i++) text[i] = (bits & (0b100_000_000 >> i)) != 0 ? "rwx"[i % 3] : '-';
        });

    private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);
}
