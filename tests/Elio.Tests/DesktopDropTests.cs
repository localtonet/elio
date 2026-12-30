using System.Net.Http.Json;
using System.Net.WebSockets;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Files dropped on a remote desktop, and the ways they take there.</summary>
[Collection(WindowCollection.Name)]
public sealed class DesktopDropTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio drop ").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string At(string path) => Path.Combine(_folder, path);

    private string Made(string path, string content = "content")
    {
        string file = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private static async Task<TransferJob> SendAsync(FileConnection to, IReadOnlyList<string> files, string into)
    {
        await using var queue = new TransferQueue(_ => Task.FromResult(to));
        TransferJob job = queue.Upload(files, into);
        for (int waited = 0; waited < 2000 && !job.IsFinished; waited++) await Task.Delay(10);
        return job;
    }

    [Fact]
    public async Task FilesAndFolders_ArriveInAFolderThatStandsForAServer()
    {
        Made("here/one.txt", "1");
        Made("here/tree/inside/two.txt", "22");
        Directory.CreateDirectory(At("shared"));

        TransferJob job = await SendAsync(new FolderConnection(At("shared")), [At("here/one.txt"), At("here/tree")], "/");

        Assert.Equal(TransferState.Completed, job.State);
        Assert.Equal("1", File.ReadAllText(At("shared/one.txt")));
        Assert.Equal("22", File.ReadAllText(At("shared/tree/inside/two.txt")));
        Assert.Empty(Directory.GetFiles(At("shared"), "*.eliopart", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("/../outside.txt")]
    [InlineData("../outside.txt")]
    [InlineData("/inside/../../outside.txt")]
    public async Task NothingOutsideThatFolder_CanBeNamed(string path)
    {
        Made("outside.txt");
        Directory.CreateDirectory(At("shared/inside"));
        var shared = new FolderConnection(At("shared"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => shared.StatAsync(path, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => shared.ReadAsync(path, 100, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => shared.CreateDirectoryAsync(path, default));
    }

    [Fact]
    public async Task AFolderThatIsGone_SaysThatTheConnectionIsClosed()
    {
        var shared = new FolderConnection(At("never"));

        Assert.False(shared.IsConnected);
        await Assert.ThrowsAsync<IOException>(() => shared.StatAsync("/x", default));
    }

    [Theory]
    [InlineData(null, "", "/")]
    [InlineData(null, "Desktop", "/Desktop")]
    [InlineData(null, "OneDrive/Desktop", "/OneDrive/Desktop")]
    [InlineData("XDG_DESKTOP_DIR=\"$HOME/Masaüstü\"", "Masaüstü", "/Masaüstü")]
    [InlineData("# XDG_DESKTOP_DIR=\"$HOME/Old\"\nXDG_DESKTOP_DIR=\"$HOME/Schreibtisch\"\r", "Schreibtisch", "/Schreibtisch")]
    [InlineData("XDG_DESKTOP_DIR=\"$HOME/\"", "Desktop", "/Desktop")]
    [InlineData("XDG_DESKTOP_DIR=\"$HOME/Gone\"", "Desktop", "/Desktop")]
    public async Task TheFolderOfTheDesktop_IsTheOneTheDesktopShows(string? written, string there, string found)
    {
        Directory.CreateDirectory(At("home/" + there));
        if (written is not null) Made("home/.config/user-dirs.dirs", written);

        Assert.Equal(found, await DesktopFolder.FindAsync(new FolderConnection(At("home")), default));
    }

    // ---- Dropped on the window ------------------------------------------------------------------

    private static IStorageItem Item(WindowDriver window, string path)
    {
        Task<IStorageFile?> file = window.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        window.Until(() => file.IsCompleted, "the file");
        return file.Result!;
    }

    private static void Drop(WindowDriver window, Avalonia.Controls.Control on, string path)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DataFormat.File, Item(window, path)));
        Point at = on.TranslatePoint(new Point(on.Bounds.Width / 2, on.Bounds.Height / 2), window.Window)!.Value;
        foreach (RawDragEventType what in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
            window.Window.DragDrop(at, what, data, DragDropEffects.Copy);
        window.Settle();
    }

    private void WithDesktop(RdpStandIn computer, Action<WindowDriver, RdpPane> test) => app.Run(window =>
    {
        var host = new HostEntry { Name = "desktop", Kind = HostKind.Rdp, Address = "desktop.example", Port = 3389, User = "bob" };
        IRdpConnector? before = RdpSupport.Connector;
        RdpSupport.Connector = computer;
        AppServices.Library.Hosts.Add(host);
        AppServices.Vault.Set(host.Id, "of bob");
        try
        {
            _ = window.View.Workspace.OpenAsync(host);
            window.Until(() => window.View.Workspace.LiveConnections == 1, "the desktop");
            window.Settle();
            test(window, (RdpPane)window.View.Workspace.CurrentTab!.Active);
        }
        finally
        {
            RdpSupport.Connector = before;
            AppServices.Library.Hosts.Remove(host);
            AppServices.Vault.Remove(host.Id);
            _ = window.View.Workspace.CloseActivePaneAsync();
            window.Settle();
        }
    });

    [Fact]
    public void AFileDroppedOnADesktopWithADrive_IsPutIntoIt_AndItIsSaidWhere()
    {
        string file = Made("here/report.txt", "quarterly");
        Directory.CreateDirectory(At("shared"));
        var computer = new RdpStandIn { DropFolder = At("shared") };

        WithDesktop(computer, (window, pane) =>
        {
            Assert.True(computer.Asked!.TakesDrops);

            Drop(window, pane.Frame, file);

            window.Until(() => pane.NoteMessage is not null, "to be told where it is");
            Assert.Equal("quarterly", File.ReadAllText(At("shared/report.txt")));
            Assert.Equal(L.T("The files are in the drive \"{0}\" of the remote desktop: under This PC on Windows, in thinclient_drives on Linux.", "Elio"), pane.NoteMessage);
        });
    }

    [Fact]
    public void ADesktopThatCannotCarryFiles_SaysWhatCan()
    {
        string file = Made("here/report.txt");
        WithDesktop(new RdpStandIn(), (window, pane) =>
        {
            Drop(window, pane.Frame, file);

            window.Until(() => window.Dialogs.IsVisible, "to be told");
            Assert.Contains(L.T("This connection cannot carry files. Save this computer as an SSH server too and open its desktop from there; then files can be dropped on it."), WindowDriver.Texts(window.Dialogs));
            window.Dialogs.Cancel();
        });
    }

    // ---- From a browser -------------------------------------------------------------------------

    [Fact]
    public async Task ADesktopShownInABrowser_HasItsDriveOnTheComputerThatRunsElio()
    {
        string file = Made("here/photo.bin", new string('x', 600_000));
        Directory.CreateDirectory(At("shared"));
        var computer = new RdpStandIn { DropFolder = At("shared") };
        IRdpConnector? before = RdpSupport.Connector;
        RdpSupport.Connector = computer;
        try
        {
            var login = new WebLogin(At("web.json"), () => DateTime.UtcNow, cost: (64, 1));
            Directory.CreateDirectory(At("root"));
            var services = new RemoteServices { Connector = new LocalConnector(), Secret = _ => null };
            await using WebServer server = WebServer.Start(new WebServerOptions { Root = At("root") }, login, (socket, stop) => RemoteTabs.ServeAsync(services, socket, stop));
            string origin = "http://127.0.0.1:" + server.Port;

            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(origin) };
            HttpResponseMessage answer = await client.PostAsJsonAsync("/api/setup", new { code = login.NewCode(), password = "correct horse battery" });
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Cookie", answer.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
            socket.Options.SetRequestHeader("Origin", origin);
            await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + server.Port + "/ws"), CancellationToken.None);

            RemoteConnector? connector = null;
            var channel = new RpcChannel(socket, (call, stop) => connector!.HandleAsync(call, stop));
            connector = new RemoteConnector(() => channel);
            Task running = channel.RunAsync(CancellationToken.None);

            var target = new RdpTarget("desktop.example", 3389, "bob", "of bob", 1024, 768) { TakesDrops = true };
            IRdpSession session = await ((IRdpConnector)connector).ConnectAsync(target, _ => Task.FromResult(true), CancellationToken.None);
            Assert.True(computer.Asked!.TakesDrops);
            Assert.Equal("Elio", session.DropDrive);

            using (FileConnection drive = await Assert.IsAssignableFrom<IDropSession>(session).OpenDropAsync(CancellationToken.None))
            {
                TransferJob job = await SendAsync(drive, [file], "/");
                Assert.Equal(TransferState.Completed, job.State);
                Assert.Equal(new string('x', 600_000), File.ReadAllText(At("shared/photo.bin")));

                // What the browser names stays in the folder.
                await Assert.ThrowsAnyAsync<Exception>(() => drive.ReadAsync("/../web.json", 1000, CancellationToken.None));
            }

            await session.DisposeAsync();
            await channel.DisposeAsync();
            await running;
        }
        finally
        {
            RdpSupport.Connector = before;
        }
    }
}
