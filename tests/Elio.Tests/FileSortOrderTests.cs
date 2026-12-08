using Elio.UI.Files;

namespace Elio.Tests;

public sealed class FileSortOrderTests
{
    private static readonly FileRow[] Rows =
    [
        Row("old-folder", day: 1, folder: true),
        Row("new.txt", day: 4),
        Row("new-folder", day: 3, folder: true),
        Row("old.txt", day: 2),
    ];

    private static FileRow Row(string name, int day, bool folder = false) =>
        new(name, "/" + name, 0, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), folder, false, string.Empty, null);

    private static string[] Sorted(string key, bool descending, Comparison<FileRow> sort) =>
        Rows.Order(FilePanel.RowOrder(key, descending, sort)).Select(r => r.Name).ToArray();

    [Fact]
    public void ByDate_FoldersAndFilesAreMixed_NewestFirst() =>
        Assert.Equal(["new.txt", "new-folder", "old.txt", "old-folder"], Sorted("date", descending: true, (a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc)));

    [Fact]
    public void ByDate_TurnedRound_OldestFirst() =>
        Assert.Equal(["old-folder", "old.txt", "new-folder", "new.txt"], Sorted("date", descending: false, (a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc)));

    [Fact]
    public void ByName_FoldersStayOnTop_InEitherDirection()
    {
        Comparison<FileRow> byName = (a, b) => string.CompareOrdinal(a.Name, b.Name);

        Assert.Equal(["new-folder", "old-folder", "new.txt", "old.txt"], Sorted("name", descending: false, byName));
        Assert.Equal(["old-folder", "new-folder", "old.txt", "new.txt"], Sorted("name", descending: true, byName));
    }
}
