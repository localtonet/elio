using System.Globalization;
using System.Text;
using Elio.Connections;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Reading what a server says about how it is doing. The answers below are written out the way each system prints
/// them: the two from Alpine and the one from Windows with Git's shell were taken from real ones, the others follow
/// what those systems print.
/// </summary>
public sealed class ServerStatusTests
{
    private const long Kilobyte = 1024;

    // What the command prints, section by section, with the line that says the answer is whole.
    private static string Answer(string system, string load, string cpu, string memory, string disk, string uptime) =>
        $"@system\n{system}\n@load\n{load}\n@cpu\n{cpu}\n@memory\n{memory}\n@disk\n{disk}\n@uptime\n{uptime}\n@end\n";

    private const string DiskHeadings = "Filesystem     1024-blocks     Used Available Capacity Mounted on\n";

    private const string LinuxMemory =
        "MemTotal:        8131912 kB\n" +
        "MemFree:          420216 kB\n" +
        "MemAvailable:    4881148 kB\n" +
        "Buffers:          234840 kB\n" +
        "Cached:          4319072 kB\n" +
        "Shmem:            105732 kB\n" +
        "SReclaimable:     288760 kB";

    private static readonly string Linux = Answer(
        "Linux",
        "0.42 0.36 0.30 2/417 51234",
        "cpu  1027428 5312 331548 44215816 28744 0 9140 1204 0 0",
        LinuxMemory,
        DiskHeadings + "/dev/sda1         81106868 46930340  34160144      58% /",
        "455221.36 3521894.12");

    // Taken from the Alpine container the opt-in tests run against, as it answers. Its shell and its grep are
    // BusyBox's. Its df, head, cat and uname are GNU's, which that image brings as well.
    private static readonly string Alpine = Answer(
        "Linux",
        "0.10 0.09 0.06 1/555 616",
        "cpu  1337 0 1763 7061910 922 0 399 0 0 0",
        "MemTotal:       15744192 kB\n" +
        "MemFree:        14613476 kB\n" +
        "MemAvailable:   14914064 kB\n" +
        "Buffers:           10780 kB\n" +
        "Cached:           488912 kB\n" +
        "Shmem:             27420 kB\n" +
        "SReclaimable:      23232 kB",
        DiskHeadings + "overlay         1055762868 64086172 937973224       7% /",
        "2208.81 70619.29");

    // Taken from the same container with every program the command calls asked of BusyBox by name, which is all a
    // router or a small container has. BusyBox's df sets its line out in its own way.
    private static readonly string BusyBox = Answer(
        "Linux",
        "0.10 0.23 0.39 1/683 3899",
        "cpu  29416 0 13462 16355775 33498 0 4969 0 0 0",
        "MemTotal:       15744192 kB\n" +
        "MemFree:        14439316 kB\n" +
        "MemAvailable:   14731780 kB\n" +
        "Buffers:           10628 kB\n" +
        "Cached:           474472 kB\n" +
        "Shmem:             27628 kB\n" +
        "SReclaimable:      36584 kB",
        "Filesystem           1024-blocks    Used Available Capacity Mounted on\noverlay              1055762868  68323680 933735716   7% /",
        "5138.02 163557.82");

    private static readonly string Mac = Answer(
        "Darwin",
        "14:25  up 5 days,  2:44, 3 users, load averages: 1.52 1.68 1.75",
        string.Empty,
        string.Empty,
        "Filesystem     1024-blocks      Used Available Capacity  Mounted on\n/dev/disk3s1s1   482797652  10405540 215471868     5%    /",
        string.Empty);

    private static readonly string FreeBsd = Answer(
        "FreeBSD",
        " 2:25PM  up 12 days,  3:04, 2 users, load averages: 0.25, 0.30, 0.28",
        string.Empty,
        string.Empty,
        "Filesystem  1024-blocks    Used Available Capacity  Mounted on\n/dev/ada0p2    20307196 5262008  13420616    28%    /",
        string.Empty);

    private static void In(CultureInfo culture, Action test)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            test();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Parse_Linux_GivesEverything()
    {
        ServerStatus status = ServerStatus.Parse(Linux)!;

        Assert.Equal(new LoadAverage(0.42, 0.36, 0.30), status.Load);
        Assert.Equal(new CpuReading(Total: 45619192, Idle: 44244560), status.Cpu);
        Assert.Equal(3250764 * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(8131912 * Kilobyte, status.Memory.Value.Total);
        Assert.Equal(100.0 * 3250764 / 8131912, status.Memory.Value.Percent, 9);
        Assert.Equal(new Usage(46930340 * Kilobyte, 81106868 * Kilobyte, 58), status.Disk);
        Assert.Equal(TimeSpan.FromSeconds(455221.36), status.Uptime);
    }

    [Fact]
    public void Parse_Alpine_GivesEverything()
    {
        ServerStatus status = ServerStatus.Parse(Alpine)!;

        Assert.Equal(new LoadAverage(0.10, 0.09, 0.06), status.Load);
        Assert.Equal(new CpuReading(Total: 7066331, Idle: 7062832), status.Cpu);
        Assert.Equal((15744192 - 14914064) * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(15744192 * Kilobyte, status.Memory.Value.Total);
        Assert.Equal(new Usage(64086172 * Kilobyte, 1055762868 * Kilobyte, 7), status.Disk);
        Assert.Equal(TimeSpan.FromSeconds(2208.81), status.Uptime);
    }

    [Fact]
    public void Parse_BusyBox_GivesEverything()
    {
        ServerStatus status = ServerStatus.Parse(BusyBox)!;

        Assert.Equal(new LoadAverage(0.10, 0.23, 0.39), status.Load);
        Assert.Equal(new CpuReading(Total: 16437120, Idle: 16389273), status.Cpu);
        Assert.Equal((15744192 - 14731780) * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(15744192 * Kilobyte, status.Memory.Value.Total);
        Assert.Equal(new Usage(68323680 * Kilobyte, 1055762868 * Kilobyte, 7), status.Disk);
        Assert.Equal(TimeSpan.FromSeconds(5138.02), status.Uptime);
    }

    [Fact]
    public void Parse_WithWindowsLineEndings_ReadsTheSame() =>
        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(Linux.Replace("\n", "\r\n")));

    [Fact]
    public void Parse_AKernelWithoutMemAvailable_WorksOutWhatIsInUse()
    {
        // Linux 2.6.32, as on CentOS 6: nothing says what is available, and the processors' line is one number shorter.
        string answer = Answer(
            "Linux",
            "0.08 0.03 0.01 1/153 2901",
            "cpu  2255 34 2290 22625563 6290 127 456 0 0",
            "MemTotal:        3924672 kB\n" +
            "MemFree:          187204 kB\n" +
            "Buffers:          310264 kB\n" +
            "Cached:          2205708 kB\n" +
            "Shmem:             10328 kB\n" +
            "SReclaimable:     214512 kB",
            DiskHeadings + "/dev/mapper/vg-root  17938864 3212840  13808100      19% /",
            "226338.74 225988.12");

        ServerStatus status = ServerStatus.Parse(answer)!;

        // All of it, less what is free, the buffers, the file cache and the slab that can be let go, plus shared memory.
        Assert.Equal(1017312 * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(3924672 * Kilobyte, status.Memory.Value.Total);
        Assert.Equal(new CpuReading(Total: 2255 + 34 + 2290 + 22625563 + 6290 + 127 + 456, Idle: 22625563 + 6290), status.Cpu);
    }

    [Fact]
    public void Parse_AVeryOldKernel_MakesDoWithTheFourLinesItHas()
    {
        // Linux 2.4: four numbers for the processors, and neither the slab nor shared memory in /proc/meminfo.
        string answer = Answer(
            "Linux",
            "0.00 0.02 0.00 1/42 1877",
            "cpu  2255 34 2290 22625563",
            "MemTotal:      1035244 kB\nMemFree:        125140 kB\nBuffers:         93512 kB\nCached:         566620 kB",
            DiskHeadings + "/dev/hda1              7850996   1912412   5539772      26% /",
            "88012.44 87234.90");

        ServerStatus status = ServerStatus.Parse(answer)!;

        Assert.Equal(249972 * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(new CpuReading(Total: 2255 + 34 + 2290 + 22625563, Idle: 22625563), status.Cpu);
    }

    [Fact]
    public void Parse_AContainerWithATinyRoot_KeepsSmallNumbersSmall()
    {
        // A read-only root of a few megabytes that is full by design, and memory as the container is allowed it.
        string answer = Answer(
            "Linux",
            "0.00 0.00 0.00 1/12 44",
            "cpu  18 0 31 90452 3 0 1 0 0 0",
            "MemTotal:         262144 kB\nMemFree:          201052 kB\nMemAvailable:     201052 kB\nBuffers:               0 kB\nCached:            48204 kB\nShmem:                 0 kB\nSReclaimable:          0 kB",
            DiskHeadings + "/dev/root                 3840      3840         0     100% /",
            "905.04 904.11");

        ServerStatus status = ServerStatus.Parse(answer)!;

        Assert.Equal(new LoadAverage(0, 0, 0), status.Load);
        Assert.Equal(new Usage(3840 * Kilobyte, 3840 * Kilobyte, 100), status.Disk);
        Assert.Equal(61092 * Kilobyte, status.Memory!.Value.Used);
    }

    [Fact]
    public void Parse_ARootOfNoSize_HasNoDiskToShow()
    {
        string answer = Answer("Linux", "0.00 0.00 0.00 1/12 44", string.Empty, string.Empty, DiskHeadings + "rootfs                       0         0         0       - /", string.Empty);

        ServerStatus status = ServerStatus.Parse(answer)!;

        Assert.Null(status.Disk);
        Assert.NotNull(status.Load);
    }

    [Fact]
    public void Parse_ADiskLineWithoutAShare_WorksItOutAsDfWould()
    {
        // 12 of the 1024 that a user can have is a little over one in a hundred, and df rounds up.
        string answer = Answer("Linux", string.Empty, string.Empty, string.Empty, DiskHeadings + "tmpfs 2048 12 1012 - /", string.Empty);

        Assert.Equal(new Usage(12 * Kilobyte, 2048 * Kilobyte, 2), ServerStatus.Parse(answer)!.Disk);
    }

    [Fact]
    public void Parse_AFileSystemNameWithSpaces_IsReadFromTheRight()
    {
        // What Git for Windows prints for its root.
        string answer = Answer("MINGW64_NT-10.0-26100", string.Empty, string.Empty, string.Empty, DiskHeadings + "C:/Program Files/Git  998483964 411211084 587272880      42% /", string.Empty);

        Assert.Equal(new Usage(411211084 * Kilobyte, 998483964 * Kilobyte, 42), ServerStatus.Parse(answer)!.Disk);
    }

    [Fact]
    public void Parse_AWindowsComputerWhoseShellAnswers_GivesWhatThatShellSays()
    {
        // Taken from a Windows computer with Git for Windows. Its sh answers for a /proc that Windows does not have:
        // the processors' line stops after its first four numbers, and nothing says how much memory is available.
        string answer = Answer(
            "MINGW64_NT-10.0-26300",
            "6.42 6.42 6.42 1/6",
            "cpu 76162143 0 19846078 945760595",
            "MemTotal:       32280924 kB\nMemFree:        10182124 kB",
            "Filesystem           1024-blocks      Used Available Capacity Mounted on\nC:/Program Files/Git   998984700 847524920 151459780      85% /",
            "32555.15 29555.08");

        ServerStatus status = ServerStatus.Parse(answer)!;

        Assert.Equal(new LoadAverage(6.42, 6.42, 6.42), status.Load);
        Assert.Equal(new CpuReading(Total: 1041768816, Idle: 945760595), status.Cpu);
        Assert.Equal((32280924 - 10182124) * Kilobyte, status.Memory!.Value.Used);
        Assert.Equal(32280924 * Kilobyte, status.Memory.Value.Total);
        Assert.Equal(new Usage(847524920 * Kilobyte, 998984700 * Kilobyte, 85), status.Disk);
        Assert.Equal(TimeSpan.FromSeconds(32555.15), status.Uptime);
    }

    [Fact]
    public void Parse_AMac_GivesLoadDiskAndUptime_AndLeavesTheRestUnknown()
    {
        ServerStatus status = ServerStatus.Parse(Mac)!;

        Assert.Equal(new LoadAverage(1.52, 1.68, 1.75), status.Load);
        Assert.Null(status.Cpu);
        Assert.Null(status.Memory);
        Assert.Equal(new TimeSpan(5, 2, 44, 0), status.Uptime);

        // The root volume calls only the system's own part used. What is in use on the disk it shares is everything
        // that is not available, and that is what a nearly full Mac must not hide.
        Assert.Equal(new Usage((482797652 - 215471868) * Kilobyte, 482797652 * Kilobyte, 56), status.Disk);
    }

    [Fact]
    public void Parse_FreeBsd_GivesLoadDiskAndUptime_AndLeavesTheRestUnknown()
    {
        ServerStatus status = ServerStatus.Parse(FreeBsd)!;

        Assert.Equal(new LoadAverage(0.25, 0.30, 0.28), status.Load);
        Assert.Null(status.Cpu);
        Assert.Null(status.Memory);
        Assert.Equal(new Usage(5262008 * Kilobyte, 20307196 * Kilobyte, 28), status.Disk);
        Assert.Equal(new TimeSpan(12, 3, 4, 0), status.Uptime);
    }

    [Theory]
    [InlineData(" 15:07:54 up 8 min,  0 users,  load average: 0.32, 0.13, 0.04", 480)]
    [InlineData(" 15:07:54 up 8 min,  load average: 0.32, 0.13, 0.04", 480)]
    [InlineData(" 10:14:02 up 5 days,  2:44,  3 users,  load average: 0.32, 0.13, 0.04", 441840)]
    [InlineData(" 10:14:02 up 1 day, 3 min,  1 user,  load average: 0.32, 0.13, 0.04", 86580)]
    [InlineData(" 10:14:02 up  2:05,  1 user,  load average: 0.32, 0.13, 0.04", 7500)]
    [InlineData("14:25  up 23 mins, 2 users, load averages: 0.32 0.13 0.04", 1380)]
    [InlineData("14:25  up 1 day, 1 hr, 2 users, load averages: 0.32 0.13 0.04", 90000)]
    [InlineData(" 2:25PM  up 3 hrs, 1 user, load averages: 0.32, 0.13, 0.04", 10800)]
    [InlineData(" 2:25PM  up 45 secs, 1 user, load averages: 0.32, 0.13, 0.04", 45)]
    [InlineData("  2:25pm  up 12 day(s),  3:04,  2 users,  load average: 0.32, 0.13, 0.04", 1047840)]
    public void Parse_WhatUptimeSays_GivesTheLoadAndHowLongTheSystemHasRun(string said, int seconds)
    {
        ServerStatus status = ServerStatus.Parse(Answer("SunOS", said, string.Empty, string.Empty, string.Empty, string.Empty))!;

        Assert.Equal(new LoadAverage(0.32, 0.13, 0.04), status.Load);
        Assert.Equal(TimeSpan.FromSeconds(seconds), status.Uptime);
    }

    [Fact]
    public void Parse_UptimeInWordsItDoesNotKnow_StillGivesTheLoad()
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", " 15:07:54 up quite a while,  1 user,  load average: 0.32, 0.13, 0.04", string.Empty, string.Empty, string.Empty, string.Empty))!;

        Assert.Equal(new LoadAverage(0.32, 0.13, 0.04), status.Load);
        Assert.Null(status.Uptime);
    }

    [Fact]
    public void Parse_TheKernelsOwnUptime_CountsBeforeWhatUptimeSays()
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", " 15:07:54 up 8 min,  0 users,  load average: 0.32, 0.13, 0.04", string.Empty, string.Empty, string.Empty, "505.80 16148.88"))!;

        Assert.Equal(TimeSpan.FromSeconds(505.80), status.Uptime);
    }

    [Fact]
    public void Parse_WhatAShellPrintsBeforeTheAnswer_IsPassedOver()
    {
        string greeting = "Welcome to web-1.\nLast login: yesterday\n0.99 0.99 0.99 1/1 1\nMemTotal: 5 kB\n";

        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(greeting + Linux));
    }

    [Fact]
    public void Parse_WhatComesAfterTheLastLine_IsNotLookedAt() =>
        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(Linux + "@memory\nMemTotal: 1 kB\nMemAvailable: 1 kB\n@load\n9.00 9.00 9.00 1/1 1\n"));

    [Fact]
    public void Parse_ASectionSaidTwice_KeepsWhatCameFirst()
    {
        string twice = Linux.Replace("@end\n", "@load\n9.00 9.00 9.00 1/1 1\n@memory\nMemTotal: 16 kB\nMemAvailable: 8 kB\n@end\n");

        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(twice));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n\t\r\n")]
    [InlineData("'sh' is not recognized as an internal or external command,\r\noperable program or batch file.\r\n")]
    [InlineData("sh : The term 'sh' is not recognized as the name of a cmdlet, function, script file, or operable program.")]
    [InlineData("% Invalid input detected at '^' marker.\n")]
    [InlineData("bad command name sh (line 1 column 1)\n")]
    [InlineData("<html><body><h1>It works!</h1></body></html>")]
    [InlineData("\0\u0001\u001b[2J\u001b]0;gotcha\u0007\ud83d\ude00\uffff")]
    [InlineData("@end")]
    [InlineData("@system\n@load\n@cpu\n@memory\n@disk\n@uptime\n@end\n")]
    [InlineData("@load\nnot a number at all\n@cpu\ncpu\n@memory\nMemTotal:\n@disk\n/dev/sda1\n@uptime\nsoon\n@end\n")]
    public void Parse_NothingToGoBy_GivesNothing(string? answer) => Assert.Null(ServerStatus.Parse(answer));

    [Fact]
    public void Parse_AnAnswerThatWasCutOff_GivesNothing()
    {
        int end = Linux.IndexOf("@end", StringComparison.Ordinal);
        int size = Linux.IndexOf("8131912", StringComparison.Ordinal);
        Assert.True(end > 0 && size > 0);

        Assert.Null(ServerStatus.Parse(Linux[..end]));

        // The last line it has could be half a number: 8131 where 8131912 was meant.
        Assert.Null(ServerStatus.Parse(Linux[..(size + 4)]));
        Assert.Null(ServerStatus.Parse(Linux[..(size + 4)] + " kB\n"));
    }

    [Fact]
    public void Parse_AHugeAnswer_IsCutOffAtTheLimit()
    {
        string flood = new('x', 4096);
        var huge = new StringBuilder();
        while (huge.Length <= ServerStatus.LongestAnswer) huge.Append(flood).Append('\n');

        // A whole answer that ends within the limit counts, whatever follows it.
        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(Linux + huge));

        // One whose end lies beyond the limit was cut off, and counts for nothing.
        Assert.Null(ServerStatus.Parse(huge + Linux));
        Assert.Null(ServerStatus.Parse(Linux.Replace("@end\n", "@memory\n" + huge + "@end\n")));
    }

    [Fact]
    public void Parse_AMegabyteOfShortLines_DoesNotThrowOrTakeLong()
    {
        var lines = new StringBuilder("@disk\n");
        while (lines.Length < 3 * ServerStatus.LongestAnswer) lines.Append("a b c d e f g h i j k l m n o p q r s t u v w x y z 1 2 3 4 5 6 7 8 9\n");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(ServerStatus.Parse(lines.ToString()));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Took {clock.Elapsed}.");
    }

    [Fact]
    public void Parse_ALineLongerThanAnyRealOne_IsPassedOver()
    {
        string answer = Linux.Replace("@memory\n", "@memory\nMemTotal: " + new string('9', 2000) + " kB\n" + new string('M', 100_000) + "\n");

        Assert.Equal(ServerStatus.Parse(Linux), ServerStatus.Parse(answer));
    }

    [Theory]
    [InlineData("0,42 0,36 0,30 2/417 51234")]
    [InlineData("0.42 0.36")]
    [InlineData("-0.42 0.36 0.30 2/417 51234")]
    [InlineData("+0.42 0.36 0.30 2/417 51234")]
    [InlineData("4.2e-1 0.36 0.30 2/417 51234")]
    [InlineData("NaN 0.36 0.30 2/417 51234")]
    [InlineData("Infinity 0.36 0.30 2/417 51234")]
    [InlineData("0.42 0.36 1,000.30 2/417 51234")]
    [InlineData("0.42 0.36 0.3.0 2/417 51234")]
    [InlineData("0.42 0.36 99999999999999999999999 2/417 51234")]
    [InlineData("0.42 0.36 1000000.01 2/417 51234")]
    [InlineData("\u0660.\u0664\u0662 0.36 0.30 2/417 51234")]
    [InlineData("\uff10.\uff14\uff12 0.36 0.30 2/417 51234")]
    [InlineData(" 15:07:54 up 8 min,  0 users,  load average: 0,32, 0,13, 0,04")]
    [InlineData(" 15:07:54 up 8 min,  0 users,  load average 0.32, 0.13, 0.04")]
    [InlineData(" 15:07:54 up 8 min,  0 users,  load average: 0.32, 0.13")]
    public void Parse_ALoadThatIsNotWrittenAsOne_IsNotGuessedAt(string load)
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", load, "cpu  1 2 3 4", string.Empty, string.Empty, string.Empty))!;

        Assert.Null(status.Load);
        Assert.NotNull(status.Cpu);
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("cpu  1 2 3")]
    [InlineData("cpu0 1027428 5312 331548 44215816 28744 0 9140 1204 0 0")]
    [InlineData("CPU  1027428 5312 331548 44215816 28744 0 9140 1204 0 0")]
    [InlineData("cpu  -1027428 5312 331548 44215816 28744 0 9140 1204 0 0")]
    [InlineData("cpu  1,027,428 5312 331548 44215816 28744 0 9140 1204 0 0")]
    [InlineData("cpu  1027428.5 5312 331548 44215816 28744 0 9140 1204 0 0")]
    [InlineData("cpu  1027428 5312 331548 0x2A2A 28744 0 9140 1204 0 0")]
    [InlineData("cpu  1027428 5312 331548 44215816 28744 0 9140 9999999999999999999 0 0")]
    [InlineData("intr 1027428 5312 331548 44215816 28744 0 9140 1204 0 0")]
    public void Parse_AProcessorLineThatIsNotOne_IsNotGuessedAt(string cpu)
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", "0.42 0.36 0.30 2/417 51234", cpu, string.Empty, string.Empty, string.Empty))!;

        Assert.Null(status.Cpu);
        Assert.NotNull(status.Load);
    }

    [Fact]
    public void Parse_TheProcessorsLargestNumbers_StillAddUp()
    {
        // Eighteen nines eight times over is the most the line can hold, and it fits.
        string nines = new('9', 18);
        string cpu = "cpu " + string.Join(' ', Enumerable.Repeat(nines, 10));

        CpuReading reading = ServerStatus.Parse(Answer("Linux", string.Empty, cpu, string.Empty, string.Empty, string.Empty))!.Cpu!.Value;

        Assert.Equal(8 * 999_999_999_999_999_999, reading.Total);
        Assert.Equal(2 * 999_999_999_999_999_999, reading.Idle);
    }

    [Theory]
    [InlineData("MemTotal:       15,744,192 kB\nMemAvailable:   14,914,064 kB")]
    [InlineData("MemTotal:       15.744.192 kB\nMemAvailable:   14.914.064 kB")]
    [InlineData("MemTotal:       15 744 192 kB\nMemAvailable:   14 914 064 kB")]
    [InlineData("MemTotal:       15744192\nMemAvailable:   14914064")]
    [InlineData("MemTotal:       15744192 MB\nMemAvailable:   14914064 MB")]
    [InlineData("MemTotal:       -15744192 kB\nMemAvailable:   14914064 kB")]
    [InlineData("MemTotal:       1.5e7 kB\nMemAvailable:   14914064 kB")]
    [InlineData("MemTotal:       0 kB\nMemAvailable:   0 kB")]
    [InlineData("MemTotal:       15744192 kB\nMemAvailable:   15744193 kB")]
    [InlineData("MemTotal:       9007199254740992 kB\nMemAvailable:   14914064 kB")]
    [InlineData("MemTotal:       99999999999999999999999999 kB\nMemAvailable:   14914064 kB")]
    [InlineData("MemAvailable:   14914064 kB")]
    [InlineData("MemTotal:       15744192 kB")]
    [InlineData("MemTotal:       15744192 kB\nBuffers:   10780 kB\nCached:   488912 kB")]
    [InlineData("MemTotal:       15744192 kB\nMemFree:   14613476 kB\nCached:   15744192 kB")]
    [InlineData("MemTotal:       15744192 kB\nMemFree:   1000 kB\nShmem:   2000 kB")]
    [InlineData("memtotal:       15744192 kB\nmemavailable:   14914064 kB")]
    public void Parse_MemoryThatCannotBeRight_IsNotGuessedAt(string memory)
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", "0.42 0.36 0.30 2/417 51234", string.Empty, memory, string.Empty, string.Empty))!;

        Assert.Null(status.Memory);
    }

    [Theory]
    [InlineData("/dev/sda1         81,106,868 46,930,340  34,160,144      58% /")]
    [InlineData("/dev/sda1              78G   45G   33G      58% /")]
    [InlineData("/dev/sda1         81106868 -46930340  34160144      58% /")]
    [InlineData("/dev/sda1         0 0  0      0% /")]
    [InlineData("/dev/sda1         81106868 81106869  0      100% /")]
    [InlineData("/dev/sda1         81106868 46930340  81106869      58% /")]
    [InlineData("/dev/sda1         9007199254740992 46930340  34160144      58% /")]
    [InlineData("/dev/sda1         81106868 46930340  34160144")]
    [InlineData("81106868 46930340 34160144 58% /")]
    [InlineData("Filesystem     1024-blocks     Used Available Capacity Mounted on")]
    public void Parse_ADiskLineThatCannotBeRight_IsNotGuessedAt(string disk)
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", "0.42 0.36 0.30 2/417 51234", string.Empty, string.Empty, disk, string.Empty))!;

        Assert.Null(status.Disk);
    }

    [Theory]
    [InlineData("107%")]
    [InlineData("-3%")]
    [InlineData("58")]
    [InlineData("5.8e1%")]
    [InlineData("1000%")]
    public void Parse_AShareOfTheDiskOutsideZeroToAHundred_IsWorkedOutFromTheSizesInstead(string share)
    {
        string answer = Answer("Linux", string.Empty, string.Empty, string.Empty, DiskHeadings + $"/dev/sda1 81106868 46930340 34160144 {share} /", string.Empty);

        // 46930340 of the 81090484 a user can have is 57.9 in a hundred, which df rounds up.
        Assert.Equal(58, ServerStatus.Parse(answer)!.Disk!.Value.Percent);
    }

    [Theory]
    [InlineData("-505.80 16148.88")]
    [InlineData("505,80 16148,88")]
    [InlineData("5.058e2 16148.88")]
    [InlineData("NaN")]
    [InlineData("99999999999 1")]
    [InlineData("up 8 min")]
    public void Parse_AnUptimeThatCannotBeRight_IsNotGuessedAt(string uptime)
    {
        ServerStatus status = ServerStatus.Parse(Answer("Linux", "0.42 0.36 0.30 2/417 51234", string.Empty, string.Empty, string.Empty, uptime))!;

        Assert.Null(status.Uptime);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("fa-IR")]
    [InlineData("ar-SA")]
    public void Parse_OnAComputerThatWritesNumbersAnotherWay_ReadsTheSame(string culture)
    {
        ServerStatus expected = ServerStatus.Parse(Linux)!;

        In(new CultureInfo(culture), () => Assert.Equal(expected, ServerStatus.Parse(Linux)));
        Assert.Equal(0.42, expected.Load!.Value.One);
    }

    // What a server bent on mischief might put on a line, a piece at a time.
    private static readonly string[] Pieces =
    [
        "cpu", "cpu0", "MemTotal:", "MemFree:", "MemAvailable:", "Buffers:", "Cached:", "SReclaimable:", "Shmem:", "kB", "/dev/sda1", "/", "%", "100%", "7%",
        "-", "up", "day,", "days,", "min,", "2:44,", "users,", "load", "average:", "averages:", "load average:", "Darwin", "Linux", ":", ",", ".", "@", "@end",
        "0", "1", "7", "42", "0.42", "1.5,", "100", "101", "1024", "4096", "65536", "81106868", "46930340", "34160144", "999999999999999999",
        "9007199254740991", "9007199254740992", "9223372036854775807", "9223372036854775808", "18446744073709551615", "-1", "-0", "+5", "1e5",
        "0x10", "NaN", "Infinity", "1,000", "1.000,5", "\u0661\u0662\u0663", "\0", "\u001b[2J", "\t", "  ", "\r",
    ];

    private static string Mischief(Random random)
    {
        var answer = new StringBuilder();
        foreach (string section in new[] { "@system", "@load", "@cpu", "@memory", "@disk", "@uptime" })
        {
            // Now and then a section is missing, said twice, or named wrongly.
            if (random.Next(12) == 0) continue;

            answer.Append(random.Next(20) == 0 ? "@nonsense" : section).Append('\n');
            for (int line = random.Next(5); line > 0; line--)
            {
                for (int piece = random.Next(1, 14); piece > 0; piece--)
                {
                    if (random.Next(10) == 0) answer.Append((char)random.Next(1, 0x3000));
                    else answer.Append(Pieces[random.Next(Pieces.Length)]);
                    if (random.Next(6) != 0) answer.Append(' ');
                }

                answer.Append('\n');
            }
        }

        return answer.Append("@end\n").ToString();
    }

    // One character of a real answer after another replaced, left out or doubled.
    private static string Damaged(string answer, Random random)
    {
        const string plain = "0123456789 .,-%:\n";
        var damaged = new StringBuilder(answer);
        for (int change = random.Next(1, 6); change > 0; change--)
        {
            // Not in its last line, without which it would only be an answer that was cut off.
            int at = random.Next(damaged.Length - 6);
            switch (random.Next(4))
            {
                case 0: damaged[at] = (char)random.Next(1, 0x3000); break;
                case 1: damaged.Remove(at, 1); break;
                case 2: damaged.Insert(at, damaged[at]); break;
                default: damaged[at] = plain[random.Next(plain.Length)]; break;
            }
        }

        return damaged.ToString();
    }

    [Fact]
    public void Parse_WhateverAServerSends_NeverThrowsAndGivesOnlyNumbersThatCanBe()
    {
        var random = new Random(20261223);
        string[] real = [Linux, Alpine, BusyBox, Mac, FreeBsd];
        int read = 0;
        for (int round = 0; round < 6000; round++)
        {
            string answer = round % 2 == 0 ? Mischief(random) : Damaged(real[random.Next(real.Length)], random);

            ServerStatus? status = ServerStatus.Parse(answer);
            if (status is null) continue;

            read++;
            if (status.Load is { } load) Assert.All(new[] { load.One, load.Five, load.Fifteen }, value => Assert.InRange(value, 0, 1_000_000));
            if (status.Memory is { } memory) AssertSound(memory);
            if (status.Disk is { } disk) AssertSound(disk);
            if (status.Uptime is { } uptime) Assert.InRange(uptime, TimeSpan.Zero, TimeSpan.FromDays(36525));
            if (status.Cpu is { } cpu)
            {
                Assert.InRange(cpu.Idle, 0, cpu.Total);
                Assert.True(cpu.PercentSince(new CpuReading(0, 0)) is null or (>= 0 and <= 100));
            }

            // Nothing that was read can make the line under the terminal say something that is not a share or a size.
            string? line = ServerStatusText.Line(status, status.Cpu?.PercentSince(new CpuReading(0, 0)), phone: false);
            Assert.DoesNotContain(line ?? string.Empty, c => char.IsControl(c));
            Assert.True((line?.Length ?? 0) < 120, line);
            _ = ServerStatusText.Tip(status);
        }

        // Most of the damaged answers are still answers. If none were read, this test looked at nothing.
        Assert.True(read > 1000, $"Only {read} of the answers could be read.");
    }

    private static void AssertSound(Usage use)
    {
        Assert.True(use.Total > 0);
        Assert.InRange(use.Used, 0, use.Total);
        Assert.InRange(use.Percent, 0, 100);
    }

    [Fact]
    public void Command_IsOneLineThatNoShellReadsDifferently()
    {
        string command = ServerStatus.Command;

        // Handed to sh whole, in the one kind of quotes that the Windows command prompt knows too.
        Assert.StartsWith("sh -c \"", command, StringComparison.Ordinal);
        Assert.EndsWith("\"", command, StringComparison.Ordinal);
        Assert.Equal(2, command.Count(c => c == '"'));

        // Nothing that bash, fish or csh would act on inside those quotes, and nothing that is not plain text.
        Assert.DoesNotContain(command, c => c is '$' or '\\' or '`' or '!' or '%' or '\n' or '\r' || c > '~' || c < ' ');
    }

    [Fact]
    public void Command_AsksForEverySectionThatIsRead_AndEndsWithTheLineThatSaysSo()
    {
        foreach (string section in new[] { "@system", "@load", "@cpu", "@memory", "@disk", "@uptime" }) Assert.Contains($"echo {section}; ", ServerStatus.Command, StringComparison.Ordinal);

        Assert.EndsWith("; echo @end\"", ServerStatus.Command, StringComparison.Ordinal);
    }

    [Fact]
    public void PercentSince_TwoReadings_GivesTheShareOfTheTimeInBetweenThatWasNotIdle()
    {
        var earlier = new CpuReading(Total: 1000, Idle: 800);

        Assert.Equal(50, new CpuReading(Total: 2000, Idle: 1300).PercentSince(earlier));
        Assert.Equal(0, new CpuReading(Total: 2000, Idle: 1800).PercentSince(earlier));
        Assert.Equal(100, new CpuReading(Total: 2000, Idle: 800).PercentSince(earlier));
        Assert.Equal(12.5, new CpuReading(Total: 1800, Idle: 1500).PercentSince(earlier));
    }

    [Fact]
    public void PercentSince_TwoAnswersOfAServer_CountsWaitingForADiskAsIdleAndGuestsOnlyOnce()
    {
        // user nice system idle iowait irq softirq steal guest guest_nice
        CpuReading earlier = ServerStatus.Parse(Answer("Linux", string.Empty, "cpu  100 0 100 700 100 0 0 0 40 0", string.Empty, string.Empty, string.Empty))!.Cpu!.Value;
        CpuReading later = ServerStatus.Parse(Answer("Linux", string.Empty, "cpu  150 10 130 760 140 4 4 2 60 0", string.Empty, string.Empty, string.Empty))!.Cpu!.Value;

        Assert.Equal(new CpuReading(1000, 800), earlier);
        Assert.Equal(new CpuReading(1200, 900), later);
        Assert.Equal(50, later.PercentSince(earlier));
    }

    [Fact]
    public void PercentSince_TheSameReadingTwice_IsNotKnown()
    {
        var reading = new CpuReading(Total: 45619192, Idle: 44244560);

        Assert.Null(reading.PercentSince(reading));
    }

    [Theory]
    // The server was restarted in between, and counts from nothing again.
    [InlineData(2000, 1300, 1000, 800)]
    // Idle time that ran backwards.
    [InlineData(1000, 800, 2000, 700)]
    // No time went by, though something was counted.
    [InlineData(1000, 800, 1000, 900)]
    // More idle time went by than time.
    [InlineData(1000, 800, 1100, 1000)]
    // Numbers that no server counts in.
    [InlineData(-5, -5, 1000, 800)]
    [InlineData(0, 0, long.MaxValue, -1)]
    [InlineData(0, 0, -1, 0)]
    [InlineData(long.MinValue, long.MinValue, long.MaxValue, long.MaxValue)]
    [InlineData(long.MaxValue, long.MaxValue, long.MinValue, long.MinValue)]
    [InlineData(long.MaxValue - 1, 0, long.MaxValue, long.MaxValue)]
    public void PercentSince_ACounterThatWentBackwardsOrCannotBe_IsNotKnown(long earlierTotal, long earlierIdle, long total, long idle) =>
        Assert.Null(new CpuReading(total, idle).PercentSince(new CpuReading(earlierTotal, earlierIdle)));

    [Fact]
    public void PercentSince_NumbersAsLargeAsTheyGet_StayWithinZeroToAHundred()
    {
        double? share = new CpuReading(long.MaxValue, long.MaxValue / 2).PercentSince(new CpuReading(0, 0));

        Assert.InRange(share!.Value, 0, 100);
    }

    [Fact]
    public void Drain_AnAnswerWithinTheLimit_IsKeptWhole()
    {
        byte[] sent = Encoding.UTF8.GetBytes(Linux);
        int told = 0;

        byte[] kept = SshTransport.Drain(new MemoryStream(sent), sent.Length, keep: true, () => told++);

        Assert.Equal(sent, kept);
        Assert.Equal(0, told);
    }

    [Fact]
    public void Drain_MoreThanTheLimit_KeepsTheFirstOfItAndSaysSoOnce()
    {
        byte[] sent = new byte[300_000];
        new Random(7).NextBytes(sent);
        int told = 0;

        byte[] kept = SshTransport.Drain(new MemoryStream(sent), 100_000, keep: true, () => told++);

        Assert.Equal(sent.AsSpan(0, 100_000).ToArray(), kept);
        Assert.Equal(1, told);
    }

    [Fact]
    public void Drain_AStreamNobodyReads_IsEmptiedWithoutBeingKept()
    {
        int told = 0;

        byte[] kept = SshTransport.Drain(new MemoryStream(new byte[300_000]), 100_000, keep: false, () => told++);

        Assert.Empty(kept);
        Assert.Equal(1, told);
    }

    [Fact]
    public void Drain_AServerThatSendsWithoutEnd_IsStoppedAndLeavesNoMoreThanTheLimitBehind()
    {
        var endless = new EndlessStream();

        byte[] kept = SshTransport.Drain(endless, ServerStatus.LongestAnswer, keep: true, endless.Stop);

        Assert.Equal(ServerStatus.LongestAnswer, kept.Length);
        Assert.Equal(1, endless.Stops);

        // It was read on until it ended, which is what keeps the bytes from piling up where they arrive.
        Assert.True(endless.Given > ServerStatus.LongestAnswer);
    }

    [Fact]
    public void Drain_AStreamClosedUnderIt_GivesWhatCameBefore()
    {
        var closing = new EndlessStream { ThrowsAtTheEnd = true };
        closing.Stop();

        byte[] kept = SshTransport.Drain(closing, ServerStatus.LongestAnswer, keep: true, () => Assert.Fail("Nothing here was too much."));

        Assert.Equal(closing.Given, kept.Length);
        Assert.NotEmpty(kept);
    }

    /// <summary>Gives bytes for as long as it is asked, and for a little while after it was told to stop, as a server would.</summary>
    private sealed class EndlessStream : Stream
    {
        private int _left = int.MaxValue;

        public bool ThrowsAtTheEnd { get; init; }

        public int Stops { get; private set; }

        public long Given { get; private set; }

        public void Stop()
        {
            Stops++;
            _left = 5;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left-- <= 0) return ThrowsAtTheEnd ? throw new ObjectDisposedException(nameof(EndlessStream)) : 0;

            Array.Fill(buffer, (byte)'x', offset, count);
            Given += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Saying how a server is doing in the line under its terminal, and the rest in the tooltip.</summary>
public sealed class ServerStatusTextTests
{
    private const long Megabyte = 1024 * 1024;
    private const long Gigabyte = 1024 * Megabyte;

    private static readonly ServerStatus Full = new(
        new LoadAverage(0.42, 0.36, 0.3),
        new CpuReading(2000, 1300),
        new Usage((long)(3.1 * Gigabyte), 8 * Gigabyte, 38.75),
        new Usage(61 * Gigabyte, 100 * Gigabyte, 61),
        new TimeSpan(5, 6, 59, 59));

    // As a Mac answers: no word on its processors or its memory.
    private static readonly ServerStatus Partial = new(new LoadAverage(1.52, 1.68, 1.75), null, null, new Usage(255 * Gigabyte, 460 * Gigabyte, 56), new TimeSpan(0, 4, 29, 10));

    // Numbers are written the way the user's own computer writes them, so each test says which way that is.
    private static void In(string culture, Action test)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture.Length == 0 ? CultureInfo.InvariantCulture : new CultureInfo(culture);
            test();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Line_WithEverythingKnown_IsTheShortReadout() => In(string.Empty, () =>
        Assert.Equal("CPU 12%  ·  Memory 3.1 / 8 GB  ·  Disk 61%  ·  Load 0.42", ServerStatusText.Line(Full, 12.4, phone: false)));

    [Fact]
    public void Line_OnAPhone_IsTheThreeShares() => In(string.Empty, () =>
        Assert.Equal("CPU 12%  ·  Memory 39%  ·  Disk 61%", ServerStatusText.Line(Full, 12.4, phone: true)));

    [Fact]
    public void Line_BeforeTwoReadingsOfTheProcessors_LeavesThemOut() => In(string.Empty, () =>
        Assert.Equal("Memory 3.1 / 8 GB  ·  Disk 61%  ·  Load 0.42", ServerStatusText.Line(Full, null, phone: false)));

    [Fact]
    public void Line_ForAServerThatSaysLess_ShowsWhatItSaid() => In(string.Empty, () =>
    {
        Assert.Equal("Disk 56%  ·  Load 1.52", ServerStatusText.Line(Partial, null, phone: false));
        Assert.Equal("Disk 56%", ServerStatusText.Line(Partial, null, phone: true));
    });

    [Fact]
    public void Line_WithNothingToShow_IsNothing()
    {
        Assert.Null(ServerStatusText.Line(new ServerStatus(null, null, null, null, TimeSpan.FromHours(3)), null, phone: false));
        Assert.Null(ServerStatusText.Line(new ServerStatus(new LoadAverage(1, 2, 3), new CpuReading(2, 1), null, null, null), null, phone: true));
    }

    [Fact]
    public void Line_SizesInDifferentUnits_NameBoth() => In(string.Empty, () =>
    {
        var status = new ServerStatus(null, null, new Usage(512 * Megabyte, 8 * Gigabyte, 6.25), null, null);

        Assert.Equal("Memory 512 MB / 8 GB", ServerStatusText.Line(status, null, phone: false));
        Assert.Equal("Memory 6%", ServerStatusText.Line(status, null, phone: true));
    });

    [Theory]
    [InlineData(0.4, "CPU 0%")]
    [InlineData(99.6, "CPU 100%")]
    [InlineData(250.0, "CPU 100%")]
    [InlineData(-3.0, "CPU 0%")]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    public void Line_AShareThatCannotBe_IsKeptWithinZeroToAHundredOrLeftOut(double cpu, string? expected) =>
        Assert.Equal(expected, ServerStatusText.Line(new ServerStatus(null, new CpuReading(2, 1), null, null, null), cpu, phone: false));

    [Fact]
    public void Line_WritesNumbersTheWayTheUsersComputerDoes() => In("de-DE", () =>
        Assert.Equal("CPU 12%  ·  Memory 3,1 / 8 GB  ·  Disk 61%  ·  Load 0,42", ServerStatusText.Line(Full, 12.4, phone: false)));

    [Fact]
    public void Tip_HoldsWhatTheLineHasNoRoomFor() => In(string.Empty, () =>
        Assert.Equal(
            "Disk: 61 GB of 100 GB in use\nLoad over 1, 5 and 15 minutes: 0.42  0.36  0.30\nRunning for 5 d 6 h",
            ServerStatusText.Tip(Full)));

    [Fact]
    public void Tip_ForAServerThatSaysLess_SaysWhatIsNotKnown() => In(string.Empty, () =>
        Assert.Equal(
            "Disk: 255 GB of 460 GB in use\nLoad over 1, 5 and 15 minutes: 1.52  1.68  1.75\nRunning for 4 h 29 min\nCPU: not known\nMemory: not known",
            ServerStatusText.Tip(Partial)));

    [Theory]
    [InlineData(45, "Running for 45 s")]
    [InlineData(505, "Running for 8 min 25 s")]
    [InlineData(16150, "Running for 4 h 29 min")]
    [InlineData(86399, "Running for 23 h 59 min")]
    [InlineData(86400, "Running for 1 d 0 h")]
    [InlineData(455221, "Running for 5 d 6 h")]
    [InlineData(31557600, "Running for 365 d 6 h")]
    public void Tip_SaysHowLongTheServerHasRun_InTheUnitsThatMatter(int seconds, string expected) => In(string.Empty, () =>
        Assert.Equal(expected + "\nCPU: not known\nMemory: not known", ServerStatusText.Tip(new ServerStatus(null, null, null, null, TimeSpan.FromSeconds(seconds)))));
}

/// <summary>When a server is asked how it is doing, and when it is left alone.</summary>
public sealed class ServerWatchTests
{
    private static ServerStatus Reading(long total, long idle) => new(new LoadAverage(0.1, 0.2, 0.3), new CpuReading(total, idle), null, null, null);

    /// <summary>A server that answers with whatever was lined up for it, and counts how often it was asked.</summary>
    private sealed class Server
    {
        private readonly Queue<Func<ServerStatus?>> _answers = new();

        public int Asked { get; private set; }

        public long Now { get; set; }

        public ServerWatch Watch { get; }

        public Server() => Watch = new ServerWatch(_ => Task.FromResult(Answer()), () => Now);

        public Server Says(params ServerStatus?[] answers)
        {
            foreach (ServerStatus? answer in answers) _answers.Enqueue(() => answer);
            return this;
        }

        public Server Fails()
        {
            _answers.Enqueue(() => throw new InvalidOperationException("The connection is gone."));
            return this;
        }

        private ServerStatus? Answer()
        {
            Asked++;
            return _answers.Count > 0 ? _answers.Dequeue()() : null;
        }
    }

    [Fact]
    public async Task Ask_AServerThatNeverAnswered_IsAskedOnce()
    {
        // A Windows server, a router, a server that allows no second channel: one failed command in its log, not one
        // every few seconds.
        Server server = new Server().Says(null, Reading(2000, 1300));

        Assert.True(await server.Watch.AskAsync());
        Assert.True(server.Watch.GaveUp);
        Assert.False(await server.Watch.AskAsync());
        Assert.False(await server.Watch.AskAsync());

        Assert.Equal(1, server.Asked);
        Assert.Null(server.Watch.Status);
    }

    [Fact]
    public async Task Ask_AServerThatAnsweredBefore_GetsThreeTriesInARow()
    {
        Server server = new Server().Says(Reading(1000, 800), null, null, Reading(2000, 1300), null, null, null, Reading(3000, 1800));

        Assert.True(await server.Watch.AskAsync());
        Assert.True(await server.Watch.AskAsync());
        Assert.Null(server.Watch.Status);
        Assert.True(await server.Watch.AskAsync());
        Assert.False(server.Watch.GaveUp);

        // An answer starts the count again.
        Assert.True(await server.Watch.AskAsync());
        Assert.NotNull(server.Watch.Status);

        Assert.True(await server.Watch.AskAsync());
        Assert.True(await server.Watch.AskAsync());
        Assert.False(server.Watch.GaveUp);
        Assert.True(await server.Watch.AskAsync());
        Assert.True(server.Watch.GaveUp);

        Assert.False(await server.Watch.AskAsync());
        Assert.Equal(7, server.Asked);
    }

    [Fact]
    public async Task Ask_ThatGoesWrongOnTheWay_CountsAsNoAnswer()
    {
        Server server = new Server().Fails();

        Assert.True(await server.Watch.AskAsync());

        Assert.Null(server.Watch.Status);
        Assert.True(server.Watch.GaveUp);
    }

    [Fact]
    public async Task StartOver_AsksAServerAgainThatHadGivenNothing()
    {
        Server server = new Server().Says(null, Reading(2000, 1300));
        await server.Watch.AskAsync();

        server.Watch.StartOver();

        Assert.False(server.Watch.GaveUp);
        Assert.False(server.Watch.Asked);
        Assert.True(await server.Watch.AskAsync());
        Assert.True(server.Watch.Asked);
        Assert.NotNull(server.Watch.Status);
    }

    [Fact]
    public async Task Ask_WhileTheLastQuestionIsStillOut_AsksNothingAndHasNoAnswerYet()
    {
        var answers = new Queue<TaskCompletionSource<ServerStatus?>>();
        var started = new SemaphoreSlim(0);
        var watch = new ServerWatch(_ =>
        {
            var answer = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (answers) answers.Enqueue(answer);
            started.Release();
            return answer.Task;
        });

        async Task<TaskCompletionSource<ServerStatus?>> NextAsync()
        {
            Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(30)));
            lock (answers) return answers.Dequeue();
        }

        Task<bool> first = watch.AskAsync();
        (await NextAsync()).SetResult(Reading(1000, 800));
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotNull(watch.Status);

        Task<bool> second = watch.AskAsync();
        TaskCompletionSource<ServerStatus?> pending = await NextAsync();

        // What the server said the time before is not what it says to this question.
        Assert.Null(watch.Status);
        Assert.Null(watch.CpuPercent);
        Assert.False(await watch.AskAsync());

        pending.SetResult(Reading(2000, 1300));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotNull(watch.Status);
        Assert.Equal(50, watch.CpuPercent);
        Assert.Equal(0, started.CurrentCount);
    }

    [Fact]
    public async Task AskedLately_HoldsUntilItIsTheServersTurnAgain()
    {
        Server server = new Server().Says(Reading(1000, 800), null);
        Assert.False(server.Watch.AskedLately);

        await server.Watch.AskAsync();
        Assert.True(server.Watch.AskedLately);

        server.Now += (long)ServerWatch.Interval.TotalMilliseconds - 1;
        Assert.True(server.Watch.AskedLately);

        server.Now += 1;
        Assert.False(server.Watch.AskedLately);

        // A question without an answer was a question all the same.
        await server.Watch.AskAsync();
        Assert.True(server.Watch.AskedLately);

        server.Watch.StartOver();
        Assert.False(server.Watch.AskedLately);
    }

    [Fact]
    public async Task Ask_Twice_SaysHowBusyTheProcessorsWereInBetween()
    {
        Server server = new Server().Says(Reading(1000, 800), Reading(2000, 1300), Reading(2000, 1300), Reading(1000, 100));

        await server.Watch.AskAsync();
        Assert.Null(server.Watch.CpuPercent);

        server.Now += (long)ServerWatch.Interval.TotalMilliseconds;
        await server.Watch.AskAsync();
        Assert.Equal(50, server.Watch.CpuPercent);

        // The same reading again, and then one from a server that was restarted: neither says anything.
        await server.Watch.AskAsync();
        Assert.Null(server.Watch.CpuPercent);
        await server.Watch.AskAsync();
        Assert.Null(server.Watch.CpuPercent);
    }

    [Fact]
    public async Task Ask_AfterALongTimeAtTheBack_DoesNotCallTheAverageOfAllThatTimeNow()
    {
        Server server = new Server().Says(Reading(1000, 800), Reading(900_000, 880_000), Reading(901_000, 880_500));

        await server.Watch.AskAsync();
        server.Now += (long)ServerWatch.OldestCpuReading.TotalMilliseconds + 1;
        await server.Watch.AskAsync();

        Assert.NotNull(server.Watch.Status);
        Assert.Null(server.Watch.CpuPercent);

        // The reading that could not be compared is what the next one is compared with.
        server.Now += (long)ServerWatch.Interval.TotalMilliseconds;
        await server.Watch.AskAsync();
        Assert.Equal(50, server.Watch.CpuPercent);
    }

    [Fact]
    public async Task Ask_WithNoAnswer_ForgetsWhatWasShown()
    {
        Server server = new Server().Says(Reading(1000, 800), Reading(2000, 1300), null);
        await server.Watch.AskAsync();
        await server.Watch.AskAsync();

        await server.Watch.AskAsync();

        Assert.Null(server.Watch.Status);
        Assert.Null(server.Watch.CpuPercent);
    }
}

/// <summary>Asking a real server how it is doing, over the connection a terminal has open. Opt-in like the rest of these.</summary>
public sealed class SshdServerStatusTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [SshdFact]
    public async Task ReadStatus_OverTheTerminalsOwnConnection_GivesEveryValueWithoutAnotherLogin()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        int keysChecked = 0;
        HostKeyPolicy policy = (_, _) =>
        {
            Interlocked.Increment(ref keysChecked);
            return true;
        };

        await using SshTransport shell = await SshTransport.ConnectAsync([target.Endpoint()], 80, 24, policy, null, CancellationToken.None).WaitAsync(Patience);
        ServerStatus? first = await Task.Run(() => shell.ReadStatusAsync(CancellationToken.None)).WaitAsync(Patience);
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        ServerStatus? second = await Task.Run(() => shell.ReadStatusAsync(CancellationToken.None)).WaitAsync(Patience);

        Assert.NotNull(first);
        Assert.NotNull(second);

        // A connection of its own would have had its host key looked at as well.
        Assert.Equal(1, keysChecked);
        Assert.False(shell.ConnectionLost);

        AssertEveryValue(first);
        AssertEveryValue(second);

        // The processors have counted more by the second reading, and the server's clock ran in between.
        Assert.InRange(second.Cpu!.Value.PercentSince(first.Cpu!.Value)!.Value, 0, 100);
        Assert.True(second.Uptime!.Value > first.Uptime!.Value, "The server's clock ran between the two readings.");
    }

    // Everything a Linux server says is there, and each value can be what it claims to be.
    private static void AssertEveryValue(ServerStatus status)
    {
        LoadAverage load = status.Load!.Value;
        Assert.All(new[] { load.One, load.Five, load.Fifteen }, value => Assert.InRange(value, 0, 10_000));

        // The server has been running, so its processors have counted something.
        CpuReading cpu = status.Cpu!.Value;
        Assert.InRange(cpu.Idle, 1, cpu.Total);

        Usage memory = status.Memory!.Value;
        Assert.InRange(memory.Total, 16L << 20, 1L << 50);
        Assert.InRange(memory.Used, 1, memory.Total);
        Assert.InRange(memory.Percent, 0, 100);

        Usage disk = status.Disk!.Value;
        Assert.InRange(disk.Total, 1L << 20, 1L << 60);
        Assert.InRange(disk.Used, 1, disk.Total);
        Assert.InRange(disk.Percent, 0, 100);

        Assert.InRange(status.Uptime!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromDays(3650));
    }

    /// <summary>
    /// The server the tests run against has BusyBox's shell and grep, but the df, head, cat and uname the command
    /// finds there are GNU's, which the image brings as well. A router or a small container has only BusyBox's, so
    /// here every program is asked of BusyBox by name, and then BusyBox's uptime is made to answer for the files
    /// that say the load and how long the system has run.
    /// </summary>
    [SshdFact]
    public async Task AnswerOf_TheCommandWithEveryProgramBusyBoxsOwn_GivesEveryValue()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        await using SshTransport shell = await SshTransport.ConnectAsync([target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);

        string command = ServerStatus.Command
            .Replace("sh -c", "busybox sh -c", StringComparison.Ordinal)
            .Replace("|| uptime", "|| busybox uptime", StringComparison.Ordinal);
        foreach (string program in new[] { "uname -s", "cat /proc", "head -n", "grep -E", "df -Pk" }) command = command.Replace(program, "busybox " + program, StringComparison.Ordinal);

        // The shell, uname, cat twice, uptime, head, grep and df: all of them, should the command ever be reworded.
        Assert.Equal(8, command.Split("busybox ").Length - 1);
        string withoutTheFiles = command.Replace("/proc/loadavg", "/proc/elio-no-such-file", StringComparison.Ordinal).Replace("/proc/uptime", "/proc/elio-no-such-file", StringComparison.Ordinal);

        ServerStatus? asItIs = await Task.Run(() => shell.ReadStatusAsync(CancellationToken.None)).WaitAsync(Patience);
        ServerStatus? busyBox = ServerStatus.Parse(await Task.Run(() => shell.AnswerOfAsync(command, ServerStatus.LongestAnswer, CancellationToken.None)).WaitAsync(Patience));
        ServerStatus? fromUptime = ServerStatus.Parse(await Task.Run(() => shell.AnswerOfAsync(withoutTheFiles, ServerStatus.LongestAnswer, CancellationToken.None)).WaitAsync(Patience));

        Assert.NotNull(asItIs);
        Assert.True(busyBox is not null && fromUptime is not null, "The server is expected to have BusyBox, as the image these tests are run against has.");
        AssertEveryValue(busyBox);

        // The same disk and the same memory, whichever program printed them. BusyBox rounds the share to the nearest
        // whole number and GNU rounds it up, so the two may be one apart.
        Assert.Equal(asItIs.Disk!.Value.Total, busyBox.Disk!.Value.Total);
        Assert.Equal(asItIs.Memory!.Value.Total, busyBox.Memory!.Value.Total);
        Assert.InRange(Math.Abs(asItIs.Disk.Value.Percent - busyBox.Disk.Value.Percent), 0, 1);

        // What uptime says in words is the kernel's own figure with the seconds left off.
        LoadAverage load = fromUptime.Load!.Value;
        Assert.All(new[] { load.One, load.Five, load.Fifteen }, value => Assert.InRange(value, 0, 10_000));
        Assert.InRange((busyBox.Uptime!.Value - fromUptime.Uptime!.Value).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(2));
    }

    [SshdFact]
    public async Task ReadStatus_AgainAndAgain_LeavesTheShellAsItWas()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        await using SshTransport shell = await SshTransport.ConnectAsync([target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);

        // More than a server lets one connection hold open at once, so each one has to have been closed again.
        for (int i = 0; i < 12; i++) Assert.NotNull(await Task.Run(() => shell.ReadStatusAsync(CancellationToken.None)).WaitAsync(Patience));

        await shell.WriteAsync("echo marker-$((6*7))\n"u8.ToArray(), CancellationToken.None);
        var seen = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var limit = new CancellationTokenSource(Patience);
        while (!seen.ToString().Contains("marker-42", StringComparison.Ordinal))
        {
            int count = await shell.ReadAsync(buffer, limit.Token);
            Assert.NotEqual(0, count);
            seen.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }

        // Nothing of the answers may show up in the terminal: they came over a channel of their own.
        Assert.DoesNotContain("@end", seen.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("MemTotal", seen.ToString(), StringComparison.Ordinal);
    }

    [SshdFact]
    public Task AnswerOf_AnAnswerWithoutEnd_IsStoppedWithoutHarmToTheConnection() => StoppedAsync("yes");

    [SshdFact]
    public Task AnswerOf_ComplaintsWithoutEnd_AreStoppedWithoutHarmToTheConnection() => StoppedAsync("yes 1>&2");

    [SshdFact]
    public Task AnswerOf_BytesWithoutEndThatAreNoText_AreStoppedWithoutHarmToTheConnection() => StoppedAsync("cat /dev/zero");

    private static async Task StoppedAsync(string flood)
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        await using SshTransport shell = await SshTransport.ConnectAsync([target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        long most = process.PeakWorkingSet64;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        string? answer = await Task.Run(() => shell.AnswerOfAsync(flood, ServerStatus.LongestAnswer, CancellationToken.None)).WaitAsync(Patience);

        // Nothing of it is used, and it was the amount that ended it, long before the clock would have.
        Assert.Null(answer);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"Took {clock.Elapsed}.");

        // What was sent in the meantime was thrown away as it came, not kept.
        process.Refresh();
        Assert.True(process.PeakWorkingSet64 - most < 256L << 20, $"Memory grew by {(process.PeakWorkingSet64 - most) >> 20} MB.");

        // The connection is none the worse for it: the next question is answered as ever.
        Assert.False(shell.ConnectionLost);
        Assert.NotNull(await Task.Run(() => shell.ReadStatusAsync(CancellationToken.None)).WaitAsync(Patience));
    }

    [SshdFact]
    public async Task AnswerOf_ACommandTheServerDoesNotKnow_IsNothingToReadAndNoError()
    {
        SshdTarget target = SshdTarget.FromEnvironment()!;
        await using SshTransport shell = await SshTransport.ConnectAsync([target.Endpoint()], 80, 24, (_, _) => true, null, CancellationToken.None).WaitAsync(Patience);

        string? answer = await Task.Run(() => shell.AnswerOfAsync("elio-no-such-command --at-all", ServerStatus.LongestAnswer, CancellationToken.None)).WaitAsync(Patience);

        // The shell's complaint went to the error stream, which is not looked at, and what is left reads as nothing.
        Assert.Equal(string.Empty, answer);
        Assert.Null(ServerStatus.Parse(answer));
        Assert.False(shell.ConnectionLost);
    }
}
