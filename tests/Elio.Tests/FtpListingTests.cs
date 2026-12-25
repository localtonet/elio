using Elio.Connections;

namespace Elio.Tests;

/// <summary>What Elio makes of the lists that FTP servers give of a folder. The lines are written as the servers named beside them write theirs.</summary>
public class FtpListingTests
{
    private static readonly DateTime Now = new(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    private static RemoteEntry Only(string line) => Assert.Single(FtpListing.Read([line], "/srv", Now)!);

    [Fact]
    public void TheNewerKind_SaysEverythingAboutAFile()
    {
        RemoteEntry file = FtpListing.ReadFacts("type=file;size=1234;modify=20260131120005;UNIX.mode=0644; year report; final.txt", "/srv/docs")!;

        Assert.Equal(("year report; final.txt", "/srv/docs/year report; final.txt", 1234L), (file.Name, file.FullPath, file.Size));
        Assert.Equal(new DateTime(2026, 1, 31, 12, 0, 5, DateTimeKind.Utc), file.ModifiedUtc);
        Assert.Equal(DateTimeKind.Utc, file.ModifiedUtc.Kind);
        Assert.Equal(("rw-r--r--", false, false, TimeSpan.Zero), (file.Permissions, file.IsDirectory, file.IsSymbolicLink, file.TimeOff));
    }

    [Theory]
    [InlineData("Type=dir;Modify=20260131120000.123;UNIX.mode=02775; shared", "shared", true, "rwxrwxr-x", 2)] // ProFTPD
    [InlineData("type=dir;sizd=4096;modify=20260131120000;UNIX.mode=0755;unique=801gcba; www", "www", true, "rwxr-xr-x", 0)] // Pure-FTPd
    [InlineData("type=OS.unix=slink:/srv/other;size=7;modify=20260131120000; to other", "to other", false, "", 0)]
    [InlineData("type=file;modify=never;size=lots; odd", "odd", false, "", 0)]
    [InlineData("perm=adfrw;type=file;size=0;  two spaces before", " two spaces before", false, "", 0)]
    public void TheNewerKind_IsReadWhateverElseItSays(string line, string name, bool isDirectory, string permissions, int special)
    {
        RemoteEntry entry = FtpListing.ReadFacts(line, "/")!;

        Assert.Equal((name, "/" + name, isDirectory, permissions, special), (entry.Name, entry.FullPath, entry.IsDirectory, entry.Permissions, entry.Special));
        Assert.Equal(line.Contains("slink", StringComparison.Ordinal), entry.IsSymbolicLink);
    }

    [Theory]
    [InlineData("type=cdir;modify=20260131120000; /srv")]
    [InlineData("type=pdir;modify=20260131120000; /")]
    [InlineData("type=dir;modify=20260131120000; .")]
    [InlineData("type=dir;modify=20260131120000; ..")]
    [InlineData("type=file;size=1; ../../home/me/.bashrc")]
    [InlineData("type=file;size=1; /etc/passwd")]
    [InlineData("type=file;size=1;")]
    [InlineData("-rw-r--r-- 1 a b 12 Jan 31 12:00 name")]
    public void WhatIsNotInTheFolder_IsLeftOut(string line) => Assert.Null(FtpListing.ReadFacts(line, "/srv"));

    // The time without a year is the last one there was, seen from the tenth of March 2026.
    [Theory]
    [InlineData("-rw-r--r--    1 1000     1000         1234 Jan 31 12:05 notes.txt", "notes.txt", 1234, "2026-01-31 12:05", 1)] // vsftpd
    [InlineData("-rw-r--r--   1 deploy   www          1234 Nov  5 14:30 notes.txt", "notes.txt", 1234, "2025-11-05 14:30", 1)] // ProFTPD
    [InlineData("-rw-r--r--    1 0        0        5368709120 Jan 31  2024 disk.img", "disk.img", 5368709120, "2024-01-31 12:00", 26 * 60)]
    [InlineData("-rw-r--r-- 1 ftp ftp           1234 Mar 11 08:00 ahead of us", "ahead of us", 1234, "2026-03-11 08:00", 1)] // FileZilla Server
    [InlineData("-rw-rw-r--+  1 user domain users 88 Feb 28 23:59 group of two words", "group of two words", 88, "2026-02-28 23:59", 1)]
    [InlineData("-rwxr-xr-x 1 owner 12 Jan 31 12:05 no group", "no group", 12, "2026-01-31 12:05", 1)]
    [InlineData("----------   1 owner    group         1803128 Jul 10 10:18 ls-lR.Z", "ls-lR.Z", 1803128, "2025-07-10 10:18", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 1 Jan 31 12:05 12 Feb 10 11:00 name", "12 Feb 10 11:00 name", 1, "2026-01-31 12:05", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 31 Jan 12:05 day first", "day first", 9, "2026-01-31 12:05", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 31. Jan. 12:05 day first", "day first", 9, "2026-01-31 12:05", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 2026-01-31 12:05 long-iso", "long-iso", 9, "2026-01-31 12:05", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 2026-01-31 12:05:40.123456789 +0100 full-iso", "full-iso", 9, "2026-01-31 12:05:40", 0)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 2026-01-31 only the day", "only the day", 9, "2026-01-31 12:00", 26 * 60)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 Feb 29 2024 leap", "leap", 9, "2024-02-29 12:00", 26 * 60)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 Feb 29 10:00 leap", "leap", 9, "2024-02-29 10:00", 1)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 Oca 31 12:05 ay adı", "ay adı", 9, null, 0)]
    [InlineData("-rw-r--r-- 1 1000 1000 9 Jan 31 12:05 a -> b", "a -> b", 9, "2026-01-31 12:05", 1)]
    public void TheOlderKind_IsReadAsItsServersWriteIt(string line, string name, long size, string? time, int offMinutes)
    {
        RemoteEntry entry = Only(line);

        Assert.Equal((name, "/srv/" + name, size, false, false), (entry.Name, entry.FullPath, entry.Size, entry.IsDirectory, entry.IsSymbolicLink));
        Assert.Equal(time is null ? DateTime.MinValue : DateTime.Parse(time, System.Globalization.CultureInfo.InvariantCulture), entry.ModifiedUtc);
        Assert.Equal(TimeSpan.FromMinutes(offMinutes), entry.TimeOff);
    }

    [Theory]
    [InlineData("drwxr-xr-x    2 0 0 4096 Jan 31 12:05 www", "www", true, false, "rwxr-xr-x", 0)]
    [InlineData("drwxrwxrwt    2 0 0 4096 Jan 31 12:05 tmp", "tmp", true, false, "rwxrwxrwx", 1)]
    [InlineData("drwxr-sr-x    2 0 0 4096 Jan 31 12:05 shared", "shared", true, false, "rwxr-xr-x", 2)]
    [InlineData("-rwSr--r--    1 0 0 4096 Jan 31 12:05 odd", "odd", false, false, "rw-r--r--", 4)]
    [InlineData("lrwxrwxrwx    1 0 0 7 Jan 31 12:05 current -> releases/12 -> 13", "current", false, true, "rwxrwxrwx", 0)]
    [InlineData("lrwxrwxrwx    1 0 0 7 Jan 31 12:05 nowhere told", "nowhere told", false, true, "rwxrwxrwx", 0)]
    [InlineData("d---------   1 owner    group               0 Jan 31 12:05 made for nobody", "made for nobody", true, false, "---------", 0)] // IIS in its other form
    public void TheOlderKind_TellsFoldersLinksAndPermissions(string line, string name, bool isDirectory, bool isLink, string permissions, int special)
    {
        RemoteEntry entry = Only(line);

        Assert.Equal((name, isDirectory, isLink, permissions, special), (entry.Name, entry.IsDirectory, entry.IsSymbolicLink, entry.Permissions, entry.Special));
        if (isDirectory) Assert.Equal(0, entry.Size);
    }

    [Theory]
    [InlineData("01-31-26  03:15PM       <DIR>          Program Files", "Program Files", true, 0, "2026-01-31 15:15")]
    [InlineData("01-31-2026  12:05AM            1234567 setup (2).exe", "setup (2).exe", false, 1234567, "2026-01-31 00:05")]
    [InlineData("01-31-98  12:05PM                 7 old.txt", "old.txt", false, 7, "1998-01-31 12:05")]
    [InlineData("31.01.2026  15:15    <DIR>          Daten", "Daten", true, 0, "2026-01-31 15:15")]
    [InlineData("31/01/2026  15:15         1.234.567 dados.bin", "dados.bin", false, 1234567, "2026-01-31 15:15")]
    [InlineData("2026-01-31  15:15                 9 data", "data", false, 9, "2026-01-31 15:15")]
    [InlineData("01-41-26  03:15PM                 9 no such day", "no such day", false, 9, null)]
    public void TheKindOfWindows_IsReadToo(string line, string name, bool isDirectory, long size, string? time)
    {
        RemoteEntry entry = Only(line);

        Assert.Equal((name, "/srv/" + name, isDirectory, size, ""), (entry.Name, entry.FullPath, entry.IsDirectory, entry.Size, entry.Permissions));
        Assert.Equal(time is null ? DateTime.MinValue : DateTime.Parse(time, System.Globalization.CultureInfo.InvariantCulture), entry.ModifiedUtc);
    }

    [Theory]
    [InlineData(@"01-31-26  03:15PM    <SYMLINKD>     logs [\\?\D:\logs]", "logs")]
    [InlineData(@"01-31-26  03:15PM    <JUNCTION>     Documents and Settings [C:\Users]", "Documents and Settings")]
    public void ALinkOfWindows_LosesWhereItLeads(string line, string name)
    {
        RemoteEntry entry = Only(line);

        Assert.Equal((name, true, false), (entry.Name, entry.IsSymbolicLink, entry.IsDirectory));
    }

    [Fact]
    public void TheKindMadeToBeEasyToRead_IsReadToo()
    {
        List<RemoteEntry> entries = FtpListing.Read(["+i8388621.29609,m824255902,/,\ttdir", "+i8388621.44468,m839956783,r,s10376,\tRFCEPLF.txt"], "/pub", Now)!;

        Assert.Equal([("tdir", true, 0L), ("RFCEPLF.txt", false, 10376L)], entries.Select(e => (e.Name, e.IsDirectory, e.Size)));
        Assert.Equal(new DateTime(1996, 8, 13, 17, 19, 43, DateTimeKind.Utc), entries[1].ModifiedUtc);
    }

    [Fact]
    public void AWholeList_HasNeitherItsHeadNorTheTwoDots()
    {
        List<RemoteEntry> entries = FtpListing.Read(
            ["total 12", "drwxr-xr-x 2 0 0 4096 Jan 31 12:05 .", "drwxr-xr-x 2 0 0 4096 Jan 31 12:05 ..", "", "-rw------- 1 0 0 3 Jan 31 12:05 .netrc", "-rw------- 1 0 0 3 Jan 31 12:05 ../up"],
            "/home/me",
            Now)!;

        Assert.Equal([".netrc"], entries.Select(e => e.Name));
    }

    [Fact]
    public void AnEmptyFolder_IsToldFromAListThatNobodyCanRead()
    {
        Assert.Empty(FtpListing.Read([], "/", Now)!);
        Assert.Empty(FtpListing.Read(["total 0"], "/", Now)!);
        Assert.Empty(FtpListing.Read(["drwxr-xr-x 2 0 0 4096 Jan 31 12:05 .", "drwxr-xr-x 2 0 0 4096 Jan 31 12:05 .."], "/", Now)!);

        // Something from a machine that no longer has a list like others.
        Assert.Null(FtpListing.Read(["DESCRIP.MMS;2         14/18      26-JUN-1995 14:49:53  [ZLIB,ME]  (RWED,RWED,RE,)"], "/", Now));

        // One line that is read is a list, whatever is said around it.
        Assert.Single(FtpListing.Read(["Directory of the day", "-rw------- 1 0 0 3 Jan 31 12:05 a"], "/", Now)!);
    }

    [Theory]
    [InlineData("-rw-r----- 1 0 0 3 Jan 31 12:05 /srv/a file", "rw-r-----")]
    [InlineData("-rwsr-xr-x 1 0 0 3 something else", "rwxr-xr-x")]
    [InlineData("drwxr-xr-x 1 0 0 3 Jan 31 12:05 folder", "")]
    [InlineData("01-31-26  03:15PM   3 a", "")]
    public void ThePermissionsOfOneFile_AreFoundInItsLine(string line, string permissions) =>
        Assert.Equal(permissions, FtpListing.PermissionsIn(line));

    [Theory]
    [InlineData("20260131120005", true)]
    [InlineData("20260131120005.987", true)]
    [InlineData(" 20260131120005 ", true)]
    [InlineData("2026013112", false)]
    [InlineData("20261331120005", false)]
    [InlineData("", false)]
    public void ATime_IsReadOnlyWhole(string text, bool isOne) =>
        Assert.Equal(isOne ? new DateTime(2026, 1, 31, 12, 0, 5, DateTimeKind.Utc) : null, FtpListing.TimeOf(text));
}
