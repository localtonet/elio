using Elio.Connections;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>Files dragged from a server's list, and which pane then brings them.</summary>
/// <remarks>No server is reached here: a download that was put in a queue waits for a connection that never comes.</remarks>
[Collection(WindowCollection.Name)]
public sealed class FilesViewDropTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-drop-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static FileServer Server(string name) => new(name, async cancellation =>
    {
        await Task.Delay(Timeout.Infinite, cancellation);
        throw new OperationCanceledException(cancellation);
    });

    private static FileRow OnServer(string path)
    {
        var entry = new RemoteEntry(Path.GetFileName(path), path, 7, DateTime.UtcNow, false, false, "rw-r--r--");
        return new FileRow(entry.Name, path, entry.Size, entry.ModifiedUtc, false, false, entry.Permissions, entry);
    }

    // The first pane works on one server and the second on another, side by side. Each has files of the same names.
    private void WithTwoPanes(FileServer? other, Action<WindowDriver, FilesView, FilesView> test) => app.Run(window =>
    {
        var first = new FilesView(Server("first"), other, window.Dialogs);
        var second = new FilesView(Server("second"), null, window.Dialogs);
        try
        {
            Task listed = second.Local.NavigateAsync(_folder);
            window.Until(() => listed.IsCompleted, "the folder of this computer to be listed");
            Assert.Equal(_folder, second.Local.CurrentPath);
            test(window, first, second);
        }
        finally
        {
            Task ended = Task.WhenAll(first.CloseAsync(), second.CloseAsync());
            window.Until(() => ended.IsCompleted, "both panes to end");
        }
    });

    [Fact]
    public void AServersFilesDroppedInAnotherPane_ComeFromTheServerTheyWereDraggedFrom() => WithTwoPanes(null, (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], first.Remote);

        TransferJob job = Assert.Single(first.Queue.Jobs);
        Assert.Equal((TransferKind.Download, _folder, TransferServer.First), (job.Kind, job.Target, job.TargetServer));
        Assert.Empty(second.Queue.Jobs);
    });

    [Fact]
    public void FromAPaneOfTwoServers_TheyComeFromTheSideTheyWereOn() => WithTwoPanes(Server("other"), (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], first.Local);

        TransferJob job = Assert.Single(first.Queue.Jobs);
        Assert.Equal((TransferKind.Download, _folder, TransferServer.Second), (job.Kind, job.Target, job.TargetServer));
        Assert.Empty(second.Queue.Jobs);
    });

    [Fact]
    public void WithinOnePane_ItsOwnTransfersBringThem() => WithTwoPanes(null, (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], second.Remote);

        Assert.Equal(TransferKind.Download, Assert.Single(second.Queue.Jobs).Kind);
        Assert.Empty(first.Queue.Jobs);
    });

    [Fact]
    public void WhatASearchInsideFilesFoundOnAServer_IsNotDragged_SinceItsPathWouldBeLookedForOnThisComputer() => WithTwoPanes(Server("other"), (_, first, second) =>
    {
        // All that is known of such a file is where it is.
        static FileRow Found(string path) => new(Path.GetFileName(path), path, 0, DateTime.MinValue, false, false, string.Empty, null, Snippet: "127.0.0.1 localhost", Line: 1);

        FileRow file = OnServer("/etc/hosts"), found = Found("/etc/hosts"), here = Found(Path.Combine(_folder, "hosts"));
        foreach (FilePanel server in new[] { first.Local, first.Remote, second.Remote })
        {
            Assert.Empty(server.DraggedBy(found));
            Assert.Equal([file], server.DraggedBy(file));
        }

        Assert.Equal([here], second.Local.DraggedBy(here));
    });
}
