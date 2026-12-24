using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// Reading what a server's <c>ls</c> prints. The GNU, uutils and BusyBox listings are what those programs really printed for
/// a folder of odd names; the macOS and FreeBSD ones are written out in the same way those systems write them.
/// </summary>
public sealed class ShellListingTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 20, 30, 0, DateTimeKind.Utc);

    // Text as bytes, where U+DC80 to U+DCFF stand for single bytes that are not valid UTF-8.
    private static byte[] Bytes(string text)
    {
        var bytes = new List<byte>();
        foreach (Rune rune in text.Replace('\uDCFF', '\uE0FF').EnumerateRunes())
        {
            if (rune.Value == 0xE0FF) bytes.Add(0xFF);
            else bytes.AddRange(Encoding.UTF8.GetBytes(rune.ToString()));
        }

        return [.. bytes];
    }

    // What a List script prints after its marker: the listing, how ls ended, every name with a letter in front, and the
    // listing once more with links followed.
    private static byte[] Printed(string listing, string[] names, string followed = "", string status = "0")
    {
        var text = new StringBuilder(listing.ReplaceLineEndings("\n")).Append('\0').Append(status).Append('\0');
        foreach (string name in names) text.Append(name).Append('\0');
        return Bytes(text.Append('\0').Append(followed.ReplaceLineEndings("\n")).Append('\0').ToString());
    }

    private static byte[] Record(char kind, string name, string line) => Bytes($"{kind}{name}\0{line}\n\0");

    private static ShellListing Read(string listing, string[] names, string followed = "") =>
        LsFolder.Read(Printed(listing, names, followed), "/tmp/odd", Now).Finish();

    private static RemoteEntry Entry(ShellListing listing, string name) => Assert.Single(listing.Entries, e => e.Name == name);

    // The names of the folder of odd names as the shell gives them. The two with a line break in them are an "n" each.
    private static readonly string[] OddNames =
    [
        "f.hidden", "f  two spaces first", "f-rf", "fa \"quoted\" $(id) `id` name; rm", "la -> b", @"fback\slash", "fbad\uDCFFutf8",
        "ldangling", "fdisk", "fesc\u001b[31m", "fete -> target", "n", "dfolder", "dfolder two", "fit's", "n", "llink", "Llink to folder",
        "fnull", "fnumeric", "fold.txt", "fpipe", "fplain.txt", "ftab\there", "ftrailing ", "fété.txt",
    ];

    private const string GnuListing = """
        total 81920
        -rw-r--r-- 1          0        0    2 2026-12-23 20:05:08.614249994 +0000   two spaces first
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 -rf
        drwxr-xr-x 4          0        0 4096 2026-12-23 20:05:08.626250479 +0000 .
        drwxrwxrwt 1          0        0 4096 2026-12-23 20:05:08.614249994 +0000 ..
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 .hidden
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 a "quoted" $(id) `id` name; rm
        lrwxrwxrwx 1          0        0    6 2026-12-23 20:05:08.618250156 +0000 a -> b -> b -> c
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 back\slash
        """ + "\n-rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 bad\uDCFFutf8\n" + """
        lrwxrwxrwx 1          0        0    7 2026-12-23 20:05:08.618250156 +0000 dangling -> nowhere
        brw-r--r-- 1          0        0 8, 0 2026-12-23 20:05:08.622250318 +0000 disk
        """ + "\n-rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 esc\u001b[31m\n" + """
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 ete -> target
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 fake
        -rw-r--r-- 1 0 0 999 2024-01-02 03:04:05.000000000 +0000 plain.txt
        drwxr-s--- 2          0        0 4096 2026-12-23 20:05:08.614249994 +0000 folder
        drwxr-xr-x 2          0        0 4096 2026-12-23 20:05:08.614249994 +0000 folder two
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 it's
        -rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 line
        break
        lrwxrwxrwx 1          0        0   13 2026-12-23 20:05:08.618250156 +0000 link -> /etc/hostname
        lrwxrwxrwx 1          0        0   10 2026-12-23 20:05:08.618250156 +0000 link to folder -> folder two
        crw-r--r-- 1          0        0 1, 3 2026-12-23 20:05:08.622250318 +0000 null
        -rw-r--r-- 1 4294967000 12345678    1 2026-12-23 20:05:08.626250479 +0000 numeric
        -rw-r--r-- 1          0        0    0 2023-03-05 10:11:12.000000000 +0000 old.txt
        prw-r--r-- 1          0        0    0 2026-12-23 20:05:08.622250318 +0000 pipe
        -rw-r--r-- 1          0        0    7 2026-12-23 20:05:08.614249994 +0000 plain.txt
        """ + "\n-rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 tab\there\n" +
        "-rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 trailing \n" +
        "-rw-r--r-- 1          0        0    1 2026-12-23 20:05:08.614249994 +0000 été.txt\n";

    private const string GnuFollowed = """
        total 81920
        l????????? ? ?          ?           ?                                   ? a -> b
        l????????? ? ?          ?           ?                                   ? dangling
        -rw-r--r-- 1          0        0    7 2026-12-23 20:05:08.614249994 +0000 plain.txt
        -rw-r--r-- 1          0        0  131 2026-12-23 20:05:08.230234441 +0000 link
        drwxr-xr-x 2          0        0 4096 2026-12-23 20:05:08.614249994 +0000 link to folder
        """ + "\n";

    // From uutils 0.8.0, the ls of Ubuntu 26.04, for a folder of fewer odd names. One of them begins with a quotation mark,
    // and for that every other name has one more space in front of it.
    private const string UutilsListing = """
        total 40960
        -rw-r--r-- 1 1000 1000   1 2026-12-24 09:43:41.866548091 +0000    two spaces first
        -rw-r--r-- 1 1000 1000   2 2026-12-24 09:43:41.866548091 +0000   plain.txt
        -rw-r--r-- 1 1000 1000   4 2026-12-24 09:43:41.866548091 +0000  "double"
        -rw-r--r-- 1 1000 1000   3 2026-12-24 09:43:41.866548091 +0000 'single'
        drwx------ 3 1000 1000 320 2026-12-24 09:43:41.870548091 +0000  .
        drwxrwxrwt 9 0    0    180 2026-12-24 09:43:41.862548091 +0000  ..
        -rw-r--r-- 1 1000 1000   1 2026-12-24 09:43:41.866548091 +0000  back\slash
        lrwxrwxrwx 1 1000 1000   7 2026-12-24 09:43:41.870548091 +0000  dangling -> nowhere
        -rw-r--r-- 1 1000 1000   1 2026-12-24 09:43:41.866548091 +0000  fake
        -rw-r--r-- 1 0 0 999 2024-01-02 03:04:05.000000000 +0000 plain.txt
        drwxr-xr-x 2 1000 1000  40 2026-12-24 09:43:41.866548091 +0000  folder
        -rw-r--r-- 1 1000 1000   5 2026-12-24 09:43:41.866548091 +0000  it's
        lrwxrwxrwx 1 1000 1000   9 2026-12-24 09:43:41.870548091 +0000  link -> plain.txt
        lrwxrwxrwx 1 1000 1000   6 2026-12-24 09:43:41.870548091 +0000  link to folder -> folder
        -rw-r--r-- 1 1000 1000   7 2026-12-24 09:43:41.866548091 +0000  plain.txt
        """ + "\n-rw-r--r-- 1 1000 1000   1 2026-12-24 09:43:41.866548091 +0000  tab\there\n" +
        "-rw-r--r-- 1 1000 1000   1 2026-12-24 09:43:41.866548091 +0000  été.txt\n";

    private const string UutilsFollowed = """
        total 45056
        -rw-r--r-- 1 1000 1000   3 2026-12-24 09:43:41.866548091 +0000 'single'
        l????????? ? ?    ?      ?            ? dangling
        drwxr-xr-x 2 1000 1000  40 2026-12-24 09:43:41.866548091 +0000  folder
        -rw-r--r-- 1 1000 1000   7 2026-12-24 09:43:41.866548091 +0000  link
        drwxr-xr-x 2 1000 1000  40 2026-12-24 09:43:41.866548091 +0000  link to folder
        -rw-r--r-- 1 1000 1000   7 2026-12-24 09:43:41.866548091 +0000  plain.txt
        """ + "\n";

    private const string BusyBoxListing = """
        total 80
        -rw-r--r--    1 0        0                2 2026-12-23 20:05:09 +0000   two spaces first
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 -rf
        drwxr-xr-x    4 0        0             4096 2026-12-23 20:05:09 +0000 .
        drwxrwxrwt    1 0        0             4096 2026-12-23 20:05:09 +0000 ..
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 .hidden
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 a "quoted" $(id) `id` name; rm
        lrwxrwxrwx    1 0        0                6 2026-12-23 20:05:09 +0000 a -> b -> b -> c
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 back\slash
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 bad?utf8
        lrwxrwxrwx    1 0        0                7 2026-12-23 20:05:09 +0000 dangling -> nowhere
        brw-r--r--    1 0        0           8,   0 2026-12-23 20:05:09 +0000 disk
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 esc?[31m
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 ete -> target
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 fake?-rw-r--r-- 1 0 0 999 2024-01-02 03:04:05.000000000 +0000 plain.txt
        drwxr-s---    2 0        0             4096 2026-12-23 20:05:09 +0000 folder
        drwxr-xr-x    2 0        0             4096 2026-12-23 20:05:09 +0000 folder two
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 it's
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 line?break
        lrwxrwxrwx    1 0        0               13 2026-12-23 20:05:09 +0000 link -> /etc/hostname
        lrwxrwxrwx    1 0        0               10 2026-12-23 20:05:09 +0000 link to folder -> folder two
        crw-r--r--    1 0        0           1,   3 2026-12-23 20:05:09 +0000 null
        -rw-r--r--    1 4294967000 12345678         1 2026-12-23 20:05:09 +0000 numeric
        -rw-r--r--    1 0        0                0 2023-03-05 10:11:12 +0000 old.txt
        prw-r--r--    1 0        0                0 2026-12-23 20:05:09 +0000 pipe
        -rw-r--r--    1 0        0                7 2026-12-23 20:05:09 +0000 plain.txt
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 tab?here
        """ + "\n-rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 trailing \n" + """
        -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 ??t??.txt
        """ + "\n";

    private const string BusyBoxFollowed = """
        total 80
        -rw-r--r--    1 0        0              131 2026-12-23 20:05:27 +0000 link
        drwxr-xr-x    2 0        0             4096 2026-12-23 20:05:27 +0000 link to folder
        """ + "\n";

    // Everything about the folder of odd names that both programs agree on.
    private static void CheckOdd(ShellListing listing)
    {
        // Left out: the two with a line break in them, and the one that is not valid UTF-8.
        Assert.Equal(3, listing.NotShown);

        Assert.Equal(2, Entry(listing, "  two spaces first").Size);
        Assert.Equal(1, Entry(listing, "-rf").Size);
        Assert.Equal(1, Entry(listing, ".hidden").Size);
        Assert.Equal(1, Entry(listing, "a \"quoted\" $(id) `id` name; rm").Size);
        Assert.Equal(1, Entry(listing, @"back\slash").Size);
        Assert.Equal(1, Entry(listing, "it's").Size);
        Assert.Equal(1, Entry(listing, "esc\u001b[31m").Size);
        Assert.Equal(1, Entry(listing, "tab\there").Size);
        Assert.Equal(1, Entry(listing, "trailing ").Size);
        Assert.Equal(1, Entry(listing, "été.txt").Size);
        Assert.Equal(1, Entry(listing, "numeric").Size);
        Assert.Equal("/tmp/odd/-rf", Entry(listing, "-rf").FullPath);

        RemoteEntry old = Entry(listing, "old.txt");
        Assert.Equal(0, old.Size);
        Assert.Equal(new DateTime(2023, 3, 5, 10, 11, 12, DateTimeKind.Utc), old.ModifiedUtc);
        Assert.Equal("rw-r--r--", old.Permissions);

        // A file whose name looks like a link is a file, and a link whose name does is that link and not "a".
        RemoteEntry file = Entry(listing, "ete -> target");
        Assert.False(file.IsSymbolicLink);
        RemoteEntry link = Entry(listing, "a -> b");
        Assert.True(link.IsSymbolicLink);
        Assert.False(link.IsDirectory);
        Assert.DoesNotContain(listing.Entries, e => e.Name is "a" or "ete");

        // A folder keeps being one with a letter in place of an x, and shows only what it allows.
        RemoteEntry folder = Entry(listing, "folder");
        Assert.True(folder.IsDirectory);
        Assert.False(folder.IsSymbolicLink);
        Assert.Equal("rwxr-x---", folder.Permissions);

        // A link shows what it points at, and itself where that is nothing.
        RemoteEntry pointing = Entry(listing, "link");
        Assert.True(pointing.IsSymbolicLink);
        Assert.False(pointing.IsDirectory);
        Assert.Equal(131, pointing.Size);
        RemoteEntry toFolder = Entry(listing, "link to folder");
        Assert.True(toFolder is { IsSymbolicLink: true, IsDirectory: true });
        Assert.True(Entry(listing, "dangling") is { IsSymbolicLink: true, IsDirectory: false });

        // Two numbers where a size would be, and no size.
        Assert.Equal(0, Entry(listing, "disk").Size);
        Assert.Equal(0, Entry(listing, "null").Size);
        Assert.Equal(["disk", "null", "pipe"], listing.Special.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Gnu_ReadsEveryOddName_AndIsNotFooledByALineInAName()
    {
        LsFolder read = LsFolder.Read(Printed(GnuListing, OddNames, GnuFollowed, "1"), "/tmp/odd", Now);
        Assert.True(read.Whole);
        Assert.Equal(1, read.Status);

        // A file's name says there is a plain.txt of 999 bytes. Two lines say plain.txt now, so neither is believed.
        Assert.Equal(["plain.txt"], read.Unresolved);
        Assert.Equal(4, LsFolder.Read(Printed(GnuListing, OddNames, GnuFollowed), "/tmp/odd", Now).Finish().NotShown);

        read.ReadRecords(Record('o', "plain.txt", "-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.614249994 +0000 ./plain.txt"));
        ShellListing listing = read.Finish();
        CheckOdd(listing);
        Assert.Equal(7, Entry(listing, "plain.txt").Size);
        Assert.Equal(new DateTime(2026, 12, 23, 20, 5, 8, DateTimeKind.Utc).AddTicks(6142499), Entry(listing, "plain.txt").ModifiedUtc);
        Assert.Equal(23, listing.Entries.Count);
    }

    [Fact]
    public void Uutils_ReadsNamesItPutsASpaceInFrontOf_AndIsNotFooledByALineInAName()
    {
        string[] names =
        [
            "f  two spaces first", "f plain.txt", "f\"double\"", "f'single'", @"fback\slash", "ldangling", "n", "dfolder", "fit's", "llink",
            "Llink to folder", "fplain.txt", "ftab\there", "fété.txt",
        ];
        LsFolder read = LsFolder.Read(Printed(UutilsListing, names, UutilsFollowed), "/tmp/odd", Now);
        Assert.True(read.Whole);

        // The real line about plain.txt says " plain.txt", which is a file here as well. The one that says it right is made up.
        Assert.Equal([" plain.txt", "plain.txt"], read.Unresolved);

        read.ReadRecords([
            .. Record('o', " plain.txt", "-rw-r--r-- 1 1000 1000 2 2026-12-24 09:43:41.866548091 +0000 ./ plain.txt"),
            .. Record('o', "plain.txt", "-rw-r--r-- 1 1000 1000 7 2026-12-24 09:43:41.866548091 +0000 ./plain.txt")]);
        ShellListing listing = read.Finish();
        Assert.Equal(1, listing.NotShown);
        Assert.Equal(13, listing.Entries.Count);
        Assert.Equal(2, Entry(listing, " plain.txt").Size);
        Assert.Equal(7, Entry(listing, "plain.txt").Size);
        Assert.Equal(1, Entry(listing, "  two spaces first").Size);
        Assert.Equal(4, Entry(listing, "\"double\"").Size);
        Assert.Equal(3, Entry(listing, "'single'").Size);
        Assert.Equal(5, Entry(listing, "it's").Size);
        Assert.Equal(1, Entry(listing, @"back\slash").Size);
        Assert.Equal(1, Entry(listing, "tab\there").Size);
        Assert.Equal(1, Entry(listing, "été.txt").Size);
        Assert.True(Entry(listing, "folder") is { IsDirectory: true, IsSymbolicLink: false, Permissions: "rwxr-xr-x" });
        Assert.True(Entry(listing, "link") is { IsDirectory: false, IsSymbolicLink: true, Size: 7 });
        Assert.True(Entry(listing, "link to folder") is { IsDirectory: true, IsSymbolicLink: true, Size: 40 });
        Assert.True(Entry(listing, "dangling") is { IsDirectory: false, IsSymbolicLink: true, Size: 7 });
    }

    [Fact]
    public void AnLsThatChangesNames_IsNotBelieved_WhereALineCanBeMadeUp()
    {
        // No ls known here puts names in quotation marks without being asked to. Of one that did, only the made-up line
        // would say plain.txt as it is, and that no line says other.txt so is what gives it away.
        const string Listing = """
            -rw-r--r-- 1 0 0 1 2026-12-23 20:05:08.000000000 +0000 "fake
            -rw-r--r-- 1 0 0 999 2024-01-02 03:04:05.000000000 +0000 plain.txt
            "
            -rw-r--r-- 1 0 0 5 2026-12-23 20:05:08.000000000 +0000 "other.txt"
            -rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 "plain.txt"
            """;
        LsFolder read = LsFolder.Read(Printed(Listing, ["n", "fother.txt", "fplain.txt"]), "/x", Now);
        Assert.Equal(["other.txt", "plain.txt"], read.Unresolved);
    }

    [Fact]
    public void BusyBox_ReadsNamesItHides_WhereOnlyOneNameCanBeMeant()
    {
        ShellListing listing = Read(BusyBoxListing, OddNames, BusyBoxFollowed);
        CheckOdd(listing);
        Assert.Equal(7, Entry(listing, "plain.txt").Size);
        Assert.Equal(new DateTime(2026, 12, 23, 20, 5, 9, DateTimeKind.Utc), Entry(listing, "plain.txt").ModifiedUtc);
        Assert.Equal(23, listing.Entries.Count);
    }

    [Fact]
    public void BusyBox_AsksAboutNamesItShowsAlike()
    {
        // Both names have the same number of bytes that it does not print, so its two lines could be either's.
        const string Listing = """
            total 8
            -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 ??.txt
            -rw-r--r--    1 0        0               22 2026-12-23 20:05:09 +0000 ??.txt
            """;
        LsFolder read = LsFolder.Read(Printed(Listing, ["fä.txt", "fö.txt"]), "/", Now);
        Assert.Equal(["ä.txt", "ö.txt"], read.Unresolved);

        // Asked one by one the lines are known by the name that was asked about, whatever they print.
        read.ReadRecords([
            .. Record('o', "ä.txt", "-rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 ./??.txt"),
            .. Record('o', "ö.txt", "-rw-r--r--    1 0        0               22 2026-12-23 20:05:09 +0000 ./??.txt")]);
        ShellListing listing = read.Finish();
        Assert.Equal(0, listing.NotShown);
        Assert.Equal(1, Entry(listing, "ä.txt").Size);
        Assert.Equal(22, Entry(listing, "ö.txt").Size);
        Assert.Equal("/ö.txt", Entry(listing, "ö.txt").FullPath);
    }

    [Fact]
    public void BusyBox_DoesNotTakeAQuestionMarkInANameForSomethingHidden()
    {
        // "what?" is really there, and "whaté" is not a name that is shown like it: it takes two bytes, and so two marks.
        const string Listing = """
            -rw-r--r--    1 0        0                1 2026-12-23 20:05:09 +0000 what?
            -rw-r--r--    1 0        0               22 2026-12-23 20:05:09 +0000 what??
            """;
        ShellListing listing = Read(Listing, ["fwhat?", "fwhaté"]);
        Assert.Equal(1, Entry(listing, "what?").Size);
        Assert.Equal(22, Entry(listing, "whaté").Size);
    }

    [Fact]
    public void MacOs_WithTheWholeTime()
    {
        const string Listing = """
            total 24
            drwxr-xr-x   9 501  20        288 Mar  5 10:11:12 2024 .
            drwxr-x---+ 45 501  20       1440 Mar  5 09:00:00 2024 ..
            -rw-r--r--@  1 501  20       6148 Mar  5 10:11:12 2024 .DS_Store
            -rw-r--r--   1 501  20         12 Dec 31 23:59:59 2019 New Year's list.txt
            -rw-r--r--   1 501  20          3 Mar  5 10:11:12 2024 -n
            crw-rw-rw-   1 0    0      0x3000002 Mar  5 10:11:12 2024 null
            crw-rw-rw-   1 0    0      3,   2 Mar  5 10:11:12 2024 older null
            drwx------@  5 501  20        160 Mar  5 10:11:12 2024 Library
            lrwxr-xr-x   1 501  20         11 Mar  5 10:11:12 2024 tmp -> private/tmp
            """;
        const string Followed = "drwxrwxrwt  12 0    0          384 Mar  6 01:02:03 2024 tmp\n";
        ShellListing listing = Read(Listing, ["f.DS_Store", "fNew Year's list.txt", "f-n", "fnull", "f" + "older null", "dLibrary", "Ltmp"], Followed);

        Assert.Equal(0, listing.NotShown);
        Assert.Equal(7, listing.Entries.Count);
        Assert.Equal(6148, Entry(listing, ".DS_Store").Size);
        Assert.Equal(new DateTime(2019, 12, 31, 23, 59, 59, DateTimeKind.Utc), Entry(listing, "New Year's list.txt").ModifiedUtc);
        Assert.Equal(3, Entry(listing, "-n").Size);
        Assert.Equal(["null", "older null"], listing.Special.Order(StringComparer.Ordinal));
        Assert.Equal("rwx------", Entry(listing, "Library").Permissions);
        Assert.True(Entry(listing, "tmp") is { IsSymbolicLink: true, IsDirectory: true, Size: 384 });
        Assert.Equal(new DateTime(2024, 3, 6, 1, 2, 3, DateTimeKind.Utc), Entry(listing, "tmp").ModifiedUtc);
    }

    [Fact]
    public void FreeBsd_WithTheWholeTime()
    {
        const string Listing = """
            total 17
            drwxr-xr-x   2 1001  1001     5 Feb 29 10:11:12 2024 .
            drwxr-xr-x  19 0     0       24 Mar  5 09:00:00 2024 ..
            -r-sr-xr-x   1 0     0    28456 Feb 29 10:11:12 2024 su
            crw-rw-rw-   1 0     0     0x1d Mar  5 10:11:12 2024 null
            srwxrwxrwx   1 0     0        0 Mar  5 10:11:12 2024 log
            -rw-r--r--   1 1001  1001  5368709120 Mar  5 10:11:12 2024 disk image
            """;
        ShellListing listing = Read(Listing, ["fsu", "fnull", "flog", "fdisk image"]);
        Assert.Equal(0, listing.NotShown);
        Assert.Equal("r-xr-xr-x", Entry(listing, "su").Permissions);
        Assert.Equal(new DateTime(2024, 2, 29, 10, 11, 12, DateTimeKind.Utc), Entry(listing, "su").ModifiedUtc);
        Assert.Equal(5368709120, Entry(listing, "disk image").Size);
        Assert.Equal(["log", "null"], listing.Special.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Posix_GuessesOnlyTheYear()
    {
        const string Listing = """
            total 8
            -rw-r--r--  1 user     group          1 Dec 23 20:05 today
            -rw-r--r--  1 user     group          1 Jul  4 09:00 summer
            -rw-r--r--  1 user     group          1 Mar  5  2023 long ago
            -rw-r--r--  1 user     group          1 Dec 24 21:00 a little ahead
            """;
        ShellListing listing = Read(Listing, ["ftoday", "fsummer", "flong ago", "fa little ahead"]);
        Assert.Equal(new DateTime(2026, 12, 23, 20, 5, 0, DateTimeKind.Utc), Entry(listing, "today").ModifiedUtc);
        Assert.Equal(new DateTime(2026, 7, 4, 9, 0, 0, DateTimeKind.Utc), Entry(listing, "summer").ModifiedUtc);
        Assert.Equal(new DateTime(2023, 3, 5, 0, 0, 0, DateTimeKind.Utc), Entry(listing, "long ago").ModifiedUtc);

        // More than a day ahead of now is not the future but last year.
        Assert.Equal(new DateTime(2025, 12, 24, 21, 0, 0, DateTimeKind.Utc), Entry(listing, "a little ahead").ModifiedUtc);
    }

    [Fact]
    public void ALineThatFitsNoName_IsNotAnEntry()
    {
        const string Listing = """
            total 8
            -rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 made up
            ls: something went wrong
            -rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 real
            """;
        ShellListing listing = Read(Listing, ["freal"]);
        Assert.Equal("real", Assert.Single(listing.Entries).Name);
        Assert.Equal(0, listing.NotShown);
    }

    [Fact]
    public void ALineThatContradictsTheShell_IsNotUsed()
    {
        // The shell says that "a" is a folder and "b" a link. Lines that say otherwise are about something else.
        const string Listing = """
            -rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 a
            -rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 b
            """;
        LsFolder read = LsFolder.Read(Printed(Listing, ["da", "lb"]), "/x", Now);
        Assert.Equal(["a", "b"], read.Unresolved);
        read.ReadRecords([
            .. Record('o', "a", "-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 ./a"),
            .. Record('o', "c", "-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 ./c")]);
        ShellListing listing = read.Finish();
        Assert.Empty(listing.Entries);
        Assert.Equal(2, listing.NotShown);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("/etc/passwd")]
    [InlineData("two\nlines")]
    [InlineData("a\rb")]
    [InlineData("")]
    public void AName_ThatCannotBeOneOfThisFolder_IsCountedAndLeftOut(string name)
    {
        string line = $"-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 {name}\n";
        ShellListing listing = Read(line, ["f" + name]);
        Assert.Empty(listing.Entries);
        Assert.Equal(1, listing.NotShown);
    }

    [Fact]
    public void TheSameNameTwice_IsOneEntry()
    {
        ShellListing listing = Read("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0000 a\n", ["fa", "fa"]);
        Assert.Equal(7, Assert.Single(listing.Entries).Size);
        Assert.Equal(1, listing.NotShown);
    }

    [Fact]
    public void AnEmptyFolder_IsEmpty()
    {
        ShellListing listing = Read("total 0\ndrwxr-xr-x 2 0 0 4096 2026-12-23 20:05:08.000000000 +0000 .\n", []);
        Assert.Empty(listing.Entries);
        Assert.Equal(0, listing.NotShown);
    }

    [Theory]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08.000000000 +0200 x", "2026-12-23T18:05:08Z")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08 -0330 x", "2026-12-23T23:35:08Z")]
    [InlineData("-rw-r--r--. 1 0 0 7 2026-12-23 20:05:60 +0000 x", "2026-12-23T20:05:59Z")]
    [InlineData("-rw-r--r-- 1 0 0 7 Dec 23 20:05:08 2026 x", "2026-12-23T20:05:08Z")]
    [InlineData("-rw-r--r-- 1 domain\\user a+b 7 Dec 23 20:05 x", "2026-12-23T20:05:00Z")]
    public void ALine_IsRead(string line, string time)
    {
        Assert.True(LsParser.TryParseLine(Bytes(line), Now, out LsLine read, out ReadOnlySpan<byte> rest));
        Assert.Equal('-', read.Kind);
        Assert.Equal(7, read.Size);
        Assert.Equal(DateTime.Parse(time, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(), read.ModifiedUtc);
        Assert.Equal("x", Encoding.UTF8.GetString(rest));
    }

    [Theory]
    [InlineData("")]
    [InlineData("total 12")]
    [InlineData("-rw-r--r--")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08 +0000")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08 +0000 ")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-13-23 20:05:08 +0000 x")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-02-30 20:05:08 +0000 x")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 24:05:08 +0000 x")]
    [InlineData("-rw-r--r-- 1 0 0 7 0001-01-01 00:00:00 +2359 x")]
    [InlineData("-rw-r--r-- 1 0 0 7 2026-12-23 20:05:08 UTC x")]
    [InlineData("-rw-r--r-- 1 0 0 -7 2026-12-23 20:05:08 +0000 x")]
    [InlineData("-rw-r--r-- 1 0 0 99999999999999999999 2026-12-23 20:05:08 +0000 x")]
    [InlineData("-rw-r--r-- x 0 0 7 2026-12-23 20:05:08 +0000 x")]
    [InlineData("-rwar--r-- 1 0 0 7 2026-12-23 20:05:08 +0000 x")]
    [InlineData("l????????? ? ?          ?           ?                                   ? dangling")]
    [InlineData("-rw-r--r-- 1 0 0 7 Dez 23 20:05 x")]
    [InlineData("-rw-r--r-- 1 0 0 7 Feb 30  2024 x")]
    [InlineData("-rw-r--r-- 1 0 0 8, 2026-12-23 20:05:08 +0000 x")]
    [InlineData("crw-rw-rw- 1 0 0  2026-12-23 20:05:08 +0000 x")]
    public void ALineThatIsNotOne_IsNotRead(string line) =>
        Assert.False(LsParser.TryParseLine(Bytes(line), Now, out _, out _));

    [Theory]
    [InlineData("")]
    [InlineData("total 0\n")]
    [InlineData("total 0\n\0")]
    [InlineData("total 0\n\0zero\0\0\0")]
    [InlineData("total 0\n\0" + "0\0fa\0fb")]
    [InlineData("total 0\n\0" + "0\0fa\0\0drwx")]
    public void OutputThatWasCutShort_IsSeenToBe(string output)
    {
        LsFolder read = LsFolder.Read(Bytes(output), "/x", Now);
        Assert.True(read.Status is null || !read.Whole);
    }

    /// <summary>
    /// Whatever arrives, reading it neither fails nor shows a name the shell did not give: true output with bytes changed,
    /// taken out and put in at random, the same thousands of times on every run.
    /// </summary>
    [Fact]
    public void AnyOutput_NeitherThrowsNorAddsAName()
    {
        byte[][] samples =
        [
            Printed(GnuListing, OddNames, GnuFollowed),
            Printed(BusyBoxListing, OddNames, BusyBoxFollowed),
            Printed("-rw-r--r--  1 0 0 1 Dec 23 20:05 a\n-rw-r--r--  1 0 0 1 Mar  5  2023 b\ncrw-rw-rw- 1 0 0 0x1d Mar  5 10:11:12 2024 c\n", ["fa", "fb", "fc"]),
        ];
        byte[] favorites = "\0\n\r ->?dlfLn,:-+0"u8.ToArray();
        var random = new Random(20261223);

        for (int round = 0; round < 6000; round++)
        {
            List<byte> bytes = [.. samples[round % samples.Length]];
            for (int change = random.Next(1, 12); change > 0; change--)
            {
                int at = random.Next(bytes.Count);
                byte with = random.Next(3) == 0 ? (byte)random.Next(256) : favorites[random.Next(favorites.Length)];
                switch (random.Next(4))
                {
                    case 0: bytes[at] = with; break;
                    case 1: bytes.Insert(at, with); break;
                    case 2: bytes.RemoveAt(at); break;
                    default: bytes.RemoveRange(at, Math.Min(random.Next(80), bytes.Count - at)); break;
                }

                if (bytes.Count == 0) bytes.Add(with);
            }

            byte[] output = [.. bytes];
            LsFolder read = LsFolder.Read(output, "/x", Now);
            read.ReadRecords(output.AsSpan(random.Next(output.Length)));
            ShellListing listing = read.Finish();

            string text = Encoding.Latin1.GetString(output);
            foreach (RemoteEntry entry in listing.Entries)
            {
                Assert.True(LsParser.IsListable(entry.Name));
                Assert.Equal("/x/" + entry.Name, entry.FullPath);

                // As the shell gives it: a letter, exactly this name, and a NUL.
                string given = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(entry.Name)) + "\0";
                Assert.Contains((entry.IsSymbolicLink ? entry.IsDirectory ? "L" : "l" : entry.IsDirectory ? "d" : "f") + given, text, StringComparison.Ordinal);
            }
        }
    }
}
