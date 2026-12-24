using System.Globalization;

namespace Elio.Connections;

/// <summary>The load a server reports: how many processes were running or waiting to run, on average over the last 1, 5 and 15 minutes.</summary>
public readonly record struct LoadAverage(double One, double Five, double Fifteen);

/// <summary>
/// What a server's processors had done up to one moment, in the ticks its kernel counts them in: all of the time, and
/// the part of it spent with nothing to do. One reading says nothing by itself. How busy the processors are is what
/// two readings differ by, which is what <see cref="PercentSince"/> works out.
/// </summary>
public readonly record struct CpuReading(long Total, long Idle)
{
    /// <summary>
    /// The share of the time between an earlier reading and this one that the processors were busy, from 0 to 100.
    /// Null when the two cannot be compared: no time went by between them, or a counter went backwards, as it does
    /// when the server was restarted in between.
    /// </summary>
    public double? PercentSince(CpuReading earlier)
    {
        // Checked one by one before anything is subtracted, so that no pair of numbers can wrap around into a share
        // that looks real.
        if (earlier.Total < 0 || earlier.Idle < 0 || Total <= earlier.Total || Idle < earlier.Idle) return null;

        long total = Total - earlier.Total;
        long idle = Idle - earlier.Idle;
        return idle > total ? null : 100.0 * (total - idle) / total;
    }
}

/// <summary>How much of a server's memory, or of its disk, is in use.</summary>
/// <param name="Used">In bytes.</param>
/// <param name="Total">In bytes.</param>
/// <param name="Percent">
/// The share in use, from 0 to 100. For a disk this is the figure <c>df</c> prints, which leaves the room kept back
/// for root out of the sum, so it can be a little more than <paramref name="Used"/> out of <paramref name="Total"/>.
/// </param>
public readonly record struct Usage(long Used, long Total, double Percent);

/// <summary>
/// How a server is doing at one moment: its load, what its processors have done so far, its memory, the disk its root
/// is on, and how long it has been running. All of it is read with one command (<see cref="Command"/>), and whatever
/// the server did not say is null.
/// </summary>
/// <remarks>
/// Linux says all of it, BusyBox included. A Mac or a BSD has no <c>/proc</c>, so it says only its load, its disk and
/// how long it has been running. A server whose shell does not know the command says nothing at all, which is not
/// an error: there is then simply nothing to show.
/// </remarks>
public sealed record ServerStatus(LoadAverage? Load, CpuReading? Cpu, Usage? Memory, Usage? Disk, TimeSpan? Uptime)
{
    /// <summary>The most that is looked at of what a server answered, in characters. A real answer is half a kilobyte.</summary>
    public const int LongestAnswer = 1 << 20;

    // The longest line any of the programs prints is a hundred characters or so.
    private const int LongestLine = 512;

    // A line of df has six fields and the processors' line eleven. A name with spaces in it adds a few.
    private const int MostFields = 24;

    // More than this is not a load, an uptime or a size, whatever the server says: a million processes waiting, a
    // hundred years without a restart, and as many kilobytes as still fit in a number of bytes.
    private const double HighestLoad = 1_000_000;
    private const double LongestUptimeSeconds = 100 * 365.25 * 24 * 60 * 60;
    private const long MostKilobytes = long.MaxValue / 1024;

    /// <summary>
    /// The command line that makes a POSIX system print what <see cref="Parse"/> reads: one section for each thing
    /// asked, each under a line of its own that names it, and a last line that says the answer is whole.
    /// </summary>
    /// <remarks>
    /// <para>It is a constant. Nothing a server said and nothing a user typed is ever put into it.</para>
    /// <para>
    /// It goes in an SSH exec channel, where the shell that reads it first may be fish, csh or the Windows command
    /// prompt, so the script is handed to <c>sh</c> whole, in double quotes, and holds nothing that any of them reads
    /// inside double quotes: no dollar sign, no backslash, no backtick, no exclamation mark. Double and not single
    /// quotes because of Windows, whose command prompt knows only the double kind and would otherwise act on the
    /// redirections itself, writing to a file of its own choosing. A Windows server without an <c>sh</c> then only
    /// says that it does not know the command.
    /// </para>
    /// <para>
    /// <c>LC_ALL=C</c> makes <c>df</c> and <c>uptime</c> write their numbers and words the one way that is read
    /// here. Everything that only Linux has fails quietly elsewhere and leaves its section empty.
    /// </para>
    /// </remarks>
    public const string Command =
        "sh -c \"LC_ALL=C; export LC_ALL; "
        + "echo @system; uname -s 2>/dev/null; "
        + "echo @load; cat /proc/loadavg 2>/dev/null || uptime 2>/dev/null; "
        + "echo @cpu; head -n 1 /proc/stat 2>/dev/null; "
        + "echo @memory; grep -E '^(MemTotal|MemFree|MemAvailable|Buffers|Cached|SReclaimable|Shmem):' /proc/meminfo 2>/dev/null; "
        + "echo @disk; df -Pk / 2>/dev/null; "
        + "echo @uptime; cat /proc/uptime 2>/dev/null; "
        + "echo @end\"";

    private enum Section
    {
        None,
        System,
        Load,
        Cpu,
        Memory,
        Disk,
        Uptime,
        End,
    }

    /// <summary>
    /// Reads what <see cref="Command"/> printed. Null when there is nothing in it to go by: an empty answer, the
    /// complaint of a shell that does not know the command, or an answer that was cut off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The answer is whatever the server chose to send, and a server can send anything. So this never throws, looks at
    /// no more than <see cref="LongestAnswer"/> of it and passes over any line longer than a real one, and takes a
    /// number only when it is written as plain digits and can be what it claims to be: no size of zero, nothing in
    /// use beyond what there is, no share outside 0 to 100. A number with a sign, an exponent, a thousands separator
    /// or a comma for its point is passed over instead of being guessed at, and no culture of this computer has a say
    /// in how any of them is read.
    /// </para>
    /// <para>
    /// Only numbers come out of here. Nothing the server printed is kept or shown as text, so there is nothing in the
    /// result for a terminal or a window to act on.
    /// </para>
    /// </remarks>
    public static ServerStatus? Parse(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;

        ReadOnlySpan<char> text = output.AsSpan(0, Math.Min(output.Length, LongestAnswer));
        Section section = Section.None;
        bool whole = false;
        bool mac = false;
        LoadAverage? load = null;
        TimeSpan? uptime = null;
        TimeSpan? uptimeInWords = null;
        CpuReading? cpu = null;
        DiskLine? disk = null;
        var memory = new MemoryLines();

        foreach (ReadOnlySpan<char> untrimmed in text.EnumerateLines())
        {
            ReadOnlySpan<char> line = untrimmed.Trim();
            if (line.Length is 0 or > LongestLine) continue;

            if (line[0] == '@')
            {
                section = SectionNamed(line);
                if (section != Section.End) continue;

                whole = true;
                break;
            }

            switch (section)
            {
                case Section.System:
                    mac |= line.SequenceEqual("Darwin");
                    break;
                case Section.Load:
                    if (load is null && ReadLoad(line, out LoadAverage averages, out TimeSpan? inWords)) (load, uptimeInWords) = (averages, inWords);
                    break;
                case Section.Cpu:
                    cpu ??= ReadCpu(line);
                    break;
                case Section.Memory:
                    memory.Read(line);
                    break;
                case Section.Disk:
                    disk ??= ReadDisk(line);
                    break;
                case Section.Uptime:
                    uptime ??= ReadUptime(line);
                    break;
            }
        }

        // An answer without its last line was cut off somewhere, and the line it was cut in could be half a number.
        if (!whole) return null;

        Usage? memoryUse = memory.Use();
        Usage? diskUse = disk?.Use(mac);
        uptime ??= uptimeInWords;
        return load is null && cpu is null && memoryUse is null && diskUse is null && uptime is null
            ? null
            : new ServerStatus(load, cpu, memoryUse, diskUse, uptime);
    }

    private static Section SectionNamed(ReadOnlySpan<char> line) => line switch
    {
        "@system" => Section.System,
        "@load" => Section.Load,
        "@cpu" => Section.Cpu,
        "@memory" => Section.Memory,
        "@disk" => Section.Disk,
        "@uptime" => Section.Uptime,
        "@end" => Section.End,
        _ => Section.None,
    };

    /// <summary>
    /// The three averages, from Linux's own file ("0.32 0.13 0.04 1/562 349") or from what <c>uptime</c> says
    /// elsewhere ("... up 5 days, 2:44, 3 users, load averages: 1.52 1.68 1.75"), which also tells how long the
    /// system has been running.
    /// </summary>
    private static bool ReadLoad(ReadOnlySpan<char> line, out LoadAverage load, out TimeSpan? uptimeInWords)
    {
        (load, uptimeInWords) = (default, null);
        Span<Range> fields = stackalloc Range[MostFields];
        if (Fields(line, fields) is >= 3 and int count && Averages(line, fields[..count], out load)) return true;

        const string label = "load average";
        int at = line.IndexOf(label, StringComparison.Ordinal);
        if (at < 0) return false;

        // "load average:" on Linux and Solaris, "load averages:" on a Mac and the BSDs.
        ReadOnlySpan<char> numbers = line[(at + label.Length)..];
        if (numbers.StartsWith("s")) numbers = numbers[1..];
        if (!numbers.StartsWith(":")) return false;

        numbers = numbers[1..];
        int found = Fields(numbers, fields);
        if (found < 3 || !Averages(numbers, fields[..found], out load)) return false;

        uptimeInWords = ReadUptimeInWords(line[..at]);
        return true;
    }

    // The first three fields, each a number, with the comma some systems put after it.
    private static bool Averages(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields, out LoadAverage load)
    {
        load = default;
        Span<double> values = stackalloc double[3];
        for (int i = 0; i < values.Length; i++)
        {
            ReadOnlySpan<char> field = line[fields[i]];
            if (field.EndsWith(",")) field = field[..^1];
            if (!TryDecimal(field, out values[i]) || values[i] > HighestLoad) return false;
        }

        load = new LoadAverage(values[0], values[1], values[2]);
        return true;
    }

    /// <summary>
    /// How long the system has been up, from the part of <c>uptime</c>'s line between "up" and the number of users:
    /// "5 days, 2:44", "8 min", "1 day, 23 mins", "3 hrs", "12 day(s), 3:04".
    /// </summary>
    private static TimeSpan? ReadUptimeInWords(ReadOnlySpan<char> line)
    {
        const string up = " up ";
        int at = line.IndexOf(up, StringComparison.Ordinal);
        if (at < 0) return null;

        ReadOnlySpan<char> rest = line[(at + up.Length)..];
        Span<Range> fields = stackalloc Range[3];
        double seconds = 0;
        bool any = false;
        while (rest.Length > 0)
        {
            int comma = rest.IndexOf(',');
            ReadOnlySpan<char> piece = (comma < 0 ? rest : rest[..comma]).Trim();
            rest = comma < 0 ? [] : rest[(comma + 1)..];

            int colon = piece.IndexOf(':');
            if (colon > 0 && TryWhole(piece[..colon], 6, out long hours) && TryWhole(piece[(colon + 1)..], 2, out long minutes) && minutes < 60)
            {
                seconds += (hours * 3600) + (minutes * 60);
            }
            else if (piece.SplitAny(fields, " \t", StringSplitOptions.RemoveEmptyEntries) == 2 && TryWhole(piece[fields[0]], 6, out long amount) && SecondsIn(piece[fields[1]]) is int unit)
            {
                seconds += (double)amount * unit;
            }
            else
            {
                // "3 users", or anything else that is no longer a length of time.
                break;
            }

            any = true;
        }

        return any && seconds <= LongestUptimeSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static int? SecondsIn(ReadOnlySpan<char> unit) => unit switch
    {
        "day" or "days" or "day(s)" => 86400,
        "hr" or "hrs" or "hour" or "hours" => 3600,
        "min" or "mins" => 60,
        "sec" or "secs" => 1,
        _ => null,
    };

    /// <summary>
    /// The first line of <c>/proc/stat</c>: "cpu" and then the ticks spent in user programs, in ones made less urgent,
    /// in the kernel, idle, waiting for a disk, on interrupts of two kinds, and taken away by a host. Older kernels
    /// stop after the first four. Two more may follow, which are counted in the first two already.
    /// </summary>
    private static CpuReading? ReadCpu(ReadOnlySpan<char> line)
    {
        Span<Range> fields = stackalloc Range[MostFields];
        int count = Fields(line, fields);
        if (count < 5 || !line[fields[0]].SequenceEqual("cpu")) return null;

        long total = 0;
        long idle = 0;
        for (int i = 1; i < Math.Min(count, 9); i++)
        {
            // Eighteen digits at the most, so eight of them added up still fit.
            if (!TryWhole(line[fields[i]], 18, out long ticks)) return null;

            total += ticks;

            // Waiting for a disk is not work the processors do.
            if (i is 4 or 5) idle += ticks;
        }

        return new CpuReading(total, idle);
    }

    /// <summary>
    /// A line of <c>df -Pk</c>: the file system's name, its size, what is used and what is available, all three in
    /// kilobytes, the share in use, and where it is mounted. Read from the right, since a name may have spaces in it.
    /// The line of headings fails here by itself, having words where the numbers are.
    /// </summary>
    private static DiskLine? ReadDisk(ReadOnlySpan<char> line)
    {
        Span<Range> fields = stackalloc Range[MostFields];
        int count = Fields(line, fields);
        if (count < 6) return null;

        if (!TryKilobytes(line[fields[count - 5]], out long total) || total == 0) return null;
        if (!TryKilobytes(line[fields[count - 4]], out long used) || used > total) return null;
        if (!TryKilobytes(line[fields[count - 3]], out long available) || available > total) return null;

        // "7%". Some print "-" for a file system of no size, and that, or more than all of it, is no figure to show.
        ReadOnlySpan<char> share = line[fields[count - 2]];
        int percent = share.EndsWith("%") && TryWhole(share[..^1], 3, out long said) && said <= 100 ? (int)said : -1;
        return new DiskLine(total, used, available, percent);
    }

    /// <summary>The first number of <c>/proc/uptime</c>: seconds since the system started, as "505.80".</summary>
    private static TimeSpan? ReadUptime(ReadOnlySpan<char> line)
    {
        Span<Range> fields = stackalloc Range[MostFields];
        return Fields(line, fields) >= 1 && TryDecimal(line[fields[0]], out double seconds) && seconds <= LongestUptimeSeconds
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    // Splits a line at its spaces and tabs. Zero for a line with more fields than there is room for: such a line is
    // none of the ones read here, and its last field would be several run together.
    private static int Fields(ReadOnlySpan<char> line, Span<Range> into)
    {
        int count = line.SplitAny(into, " \t", StringSplitOptions.RemoveEmptyEntries);
        return count == into.Length ? 0 : count;
    }

    // Digits and nothing else, and few enough of them to fit. A server can print a number as long as it likes, and
    // one with a sign or a separator in it is not one of ours.
    private static bool TryWhole(ReadOnlySpan<char> text, int mostDigits, out long value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > mostDigits) return false;

        foreach (char c in text)
        {
            if (c is < '0' or > '9') return false;
            value = (value * 10) + (c - '0');
        }

        return true;
    }

    // A size in kilobytes that is still a number of bytes when multiplied out.
    private static bool TryKilobytes(ReadOnlySpan<char> text, out long value) => TryWhole(text, 18, out value) && value <= MostKilobytes;

    // "0.42" or "17": digits with at most one point among them. Checked by hand first, so that nothing gets as far as
    // the framework's own reading that it might read more generously, and read with the invariant culture, so that a
    // computer set to Turkish or German reads the point as a point.
    private static bool TryDecimal(ReadOnlySpan<char> text, out double value)
    {
        value = 0;
        if (text.Length is 0 or > 20) return false;

        bool point = false;
        int digits = 0;
        foreach (char c in text)
        {
            if (c is >= '0' and <= '9') digits++;
            else if (c == '.' && !point) point = true;
            else return false;
        }

        return digits > 0 && double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    /// <summary>The lines of <c>/proc/meminfo</c> that were asked for, each in kilobytes, or -1 for one that was not there.</summary>
    private struct MemoryLines()
    {
        private long _total = -1;
        private long _free = -1;
        private long _available = -1;
        private long _buffers = -1;
        private long _cached = -1;
        private long _reclaimable = -1;
        private long _shared = -1;

        /// <summary>Takes a line such as "MemTotal:       15744192 kB". The first of each name counts.</summary>
        public void Read(ReadOnlySpan<char> line)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) return;

            ReadOnlySpan<char> amount = line[(colon + 1)..];
            Span<Range> fields = stackalloc Range[3];
            if (amount.SplitAny(fields, " \t", StringSplitOptions.RemoveEmptyEntries) != 2 || !amount[fields[1]].SequenceEqual("kB")) return;
            if (!TryKilobytes(amount[fields[0]], out long kilobytes)) return;

            switch (line[..colon])
            {
                case "MemTotal": Keep(ref _total, kilobytes); break;
                case "MemFree": Keep(ref _free, kilobytes); break;
                case "MemAvailable": Keep(ref _available, kilobytes); break;
                case "Buffers": Keep(ref _buffers, kilobytes); break;
                case "Cached": Keep(ref _cached, kilobytes); break;
                case "SReclaimable": Keep(ref _reclaimable, kilobytes); break;
                case "Shmem": Keep(ref _shared, kilobytes); break;
            }
        }

        private static void Keep(ref long field, long kilobytes)
        {
            if (field < 0) field = kilobytes;
        }

        /// <summary>What is in use: all there is, less what the kernel says a program could still have.</summary>
        public readonly Usage? Use()
        {
            if (_total <= 0) return null;

            long available = _available;
            if (available < 0)
            {
                // A kernel older than 3.14 does not say what is available. It is close to what is free plus what the
                // kernel holds only until someone asks for it: its buffers, its copy of files, and the part of its
                // own tables it can let go of. Memory shared between programs is counted in the copy of files but
                // cannot be given back, so it comes off again. Each of these is small enough that their sum fits.
                if (_free < 0) return null;
                available = _free + Math.Max(0, _buffers) + Math.Max(0, _cached) + Math.Max(0, _reclaimable) - Math.Max(0, _shared);
            }

            if (available < 0 || available > _total) return null;

            long used = _total - available;
            return new Usage(used * 1024, _total * 1024, 100.0 * used / _total);
        }
    }

    /// <summary>What <c>df</c> said about the root file system, in kilobytes, with its own figure for the share in use, or -1 without one.</summary>
    private readonly record struct DiskLine(long Total, long Used, long Available, int Percent)
    {
        public Usage? Use(bool mac)
        {
            // On a Mac the root is one volume of several that share the disk, and what it calls used is only the
            // system's own small part: a disk that is nearly full would read as nearly empty. What is not available
            // is what is in use there, whichever volume has it.
            if (mac)
            {
                long taken = Total - Available;
                return new Usage(taken * 1024, Total * 1024, Math.Ceiling(100.0 * taken / Total));
            }

            if (Percent >= 0) return new Usage(Used * 1024, Total * 1024, Percent);

            // Worked out the way df does it, and rounded up as df rounds: out of what a user can have, not out of the
            // whole disk.
            long within = Used + Available;
            return within == 0 ? null : new Usage(Used * 1024, Total * 1024, Math.Ceiling(100.0 * Used / within));
        }
    }
}
