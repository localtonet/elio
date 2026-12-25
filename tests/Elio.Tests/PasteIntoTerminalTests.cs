using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Terminal;
using static Elio.Tests.SshdInWindow;

namespace Elio.Tests;

/// <summary>Pasting what is not text: files and pictures from the clipboard, into terminals here and on a server.</summary>
[Collection(WindowCollection.Name)]
public sealed class PasteIntoTerminalTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio paste ").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string Local(string name, byte[]? content = null)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content ?? [1, 2, 3]);
        return path;
    }

    // Only that there is one: the platform these tests run on keeps no picture's pixels, and saves none.
    private static Bitmap Picture()
    {
        byte[] pixels = new byte[4 * 3 * 2];
        GCHandle pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pinned.AddrOfPinnedObject(), new PixelSize(3, 2), new Vector(96, 96), 12);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static void Put(WindowDriver window, Action<DataTransferItem> fill, params DataTransferItem[] more)
    {
        var first = new DataTransferItem();
        fill(first);
        var data = new DataTransfer();
        data.Add(first);
        foreach (DataTransferItem item in more) data.Add(item);
        Finish(window, window.Window.Clipboard!.SetDataAsync(data), "the clipboard");
    }

    private static IStorageItem Item(WindowDriver window, string path)
    {
        Task<IStorageFile?> file = window.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        window.Until(() => file.IsCompleted, "the file");
        return file.Result!;
    }

    private static string Row(TerminalView view, int row) => string.Concat(view.Session!.RowCells(row) ?? []).TrimEnd();

    // A terminal in a window of its own, whose other end is the test.
    private static void WithTerminal(WindowDriver window, Action<TerminalView, ScriptedTransport> test)
    {
        var transport = new ScriptedTransport();
        var view = new TerminalView();
        var own = new Window { Content = view, Width = 800, Height = 400 };
        own.Show();
        try
        {
            view.Connect((_, _, _) => Task.FromResult<ITerminalTransport>(transport));
            window.Until(() => view.Session is not null, "the terminal");
            test(view, transport);
        }
        finally
        {
            Finish(window, view.CloseAsync(), "the end of the terminal");
            own.Close();
        }
    }

    private static string Heard(WindowDriver window, ScriptedTransport transport)
    {
        var heard = new List<byte>();
        window.Until(() =>
        {
            heard.AddRange(transport.HeardSoFar());
            return heard.Count > 0;
        }, "what the terminal sends");
        return Encoding.UTF8.GetString([.. heard]);
    }

    [EngineFact]
    public void FilesComeBeforeTheirNames_AndTextBeforeAPictureOfIt() => app.Run(window => WithTerminal(window, (view, transport) =>
    {
        var files = new List<string>();
        int pictures = 0;
        view.FilesPasted = items =>
        {
            files.AddRange(items.Select(i => i.Name));
            return Task.CompletedTask;
        };
        view.PicturePasted = _ =>
        {
            pictures++;
            return Task.CompletedTask;
        };
        // As a file manager puts them there: every file, and beside the first the names as text.
        var second = new DataTransferItem();
        second.SetFile(Item(window, Local("b.txt")));
        Put(window, item =>
        {
            item.SetFile(Item(window, Local("a.txt")));
            item.SetText("a.txt b.txt");
        }, second);
        Finish(window, view.PasteAsync(), "the paste");
        Assert.Equal(["a.txt", "b.txt"], files);

        // As a table does: the text of the cells, and a picture of them.
        Put(window, item =>
        {
            item.SetText("1\t2");
            item.SetBitmap(Picture());
        });
        Finish(window, view.PasteAsync(), "the paste");
        Assert.Equal("1\t2", Heard(window, transport));
        Assert.Equal(0, pictures);

        Put(window, item => item.SetBitmap(Picture()));
        Finish(window, view.PasteAsync(), "the paste");
        Assert.Equal(1, pictures);
        Assert.Equal(2, files.Count);
        Assert.Empty(transport.HeardSoFar());
    }));

    [EngineFact]
    public void APathHere_IsWrittenForTheShell_AndMarkedAsPastedWhereAProgramAsksForThat() => app.Run(window => WithTerminal(window, (view, transport) =>
    {
        Assert.True(view.EnterPaths(["/tmp/a.png", "/tmp/it's here.txt"]));
        Assert.Equal(@"/tmp/a.png '/tmp/it'\''s here.txt' ", Heard(window, transport));

        transport.Say("\u001b[?2004hready");
        window.Until(() => Row(view, 0) == "ready", "the program");
        Assert.True(view.EnterPaths(["/tmp/a.png"]));
        Assert.Equal("\u001b[200~/tmp/a.png \u001b[201~", Heard(window, transport));

        // One that cannot be written safely keeps the others from being entered as well.
        Assert.False(view.EnterPaths(["/tmp/a.png", "/tmp/a\u001b[201~\rtouch pwned"]));
        Assert.False(view.EnterPaths(["/tmp/a.png", "/tmp/two\nlines"]));
        view.QuotePath = ShellQuote.Cmd;
        Assert.False(view.EnterPaths([@"C:\%PATH%.txt"]));
        Assert.False(view.EnterPaths([]));
        window.Settle();
        Assert.Empty(transport.HeardSoFar());
    }));

    [EngineFact]
    public void ATerminalNeitherHereNorOverSsh_SaysThatItTakesNoFiles() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane? pane = null;
        _ = OpenAsync();
        window.Until(() => window.View.Workspace.LiveConnections == 1 && pane is not null, "the connection");
        string why = L.T("Files and pictures can only be pasted into a terminal of this computer or of a server reached over SSH.");

        Put(window, item => item.SetFile(Item(window, Local("a.txt"))));
        Finish(window, pane!.View.PasteAsync(), "the paste");
        Assert.Contains(why, pane.StatusBarText, StringComparison.Ordinal);

        pane.ShortNote = null;
        Put(window, item => item.SetBitmap(Picture()));
        Finish(window, pane.View.PasteAsync(), "the paste");
        Assert.Contains(why, pane.StatusBarText, StringComparison.Ordinal);
        Assert.False(Directory.Exists(PastedLocally.Folder) && Directory.EnumerateFiles(PastedLocally.Folder).Any());

        async Task OpenAsync() => pane = await window.View.Workspace.OpenAsync(server.Entry);
    });

    [EngineFact]
    public void PicturesKeptHere_EachGetAFile_AndTheOldOnesGo() => app.Run(window =>
    {
        Directory.CreateDirectory(PastedLocally.Folder);
        string old = Path.Combine(PastedLocally.Folder, "picture-20200101-000000.png"), recent = Path.Combine(PastedLocally.Folder, "recent.txt");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        File.WriteAllText(recent, "recent");
        File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-6));
        try
        {
            Task<string> first = PastedLocally.SaveAsync(Picture()), second = PastedLocally.SaveAsync(Picture());
            Finish(window, Task.WhenAll(first, second), "the pictures");
            Assert.NotEqual(first.Result, second.Result);
            Assert.All((string[])[first.Result, second.Result], path =>
            {
                Assert.Equal(PastedLocally.Folder, Path.GetDirectoryName(path));
                Assert.Matches(@"^picture-[0-9]{8}-[0-9]{6}( \(1\))?[.]png$", Path.GetFileName(path));
                Assert.True(File.Exists(path));
            });
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.Result));
        }
        finally
        {
            Directory.Delete(PastedLocally.Folder, recursive: true);
        }
    });

    // The rest needs a server that runs what it is sent.

    // The line under the terminal says where the files went.
    private static string SentTo(TerminalPane pane)
    {
        Match said = Regex.Match(pane.StatusBarText, "a server: (/tmp/elio-[0-9a-f]{8})");
        Assert.True(said.Success, pane.StatusBarText);
        return said.Groups[1].Value;
    }

    [SshdFact]
    public void APicture_IsSentToTheServer_AndItsPathThereIsTyped() => app.Run(window => Open(window, pane =>
    {
        Put(window, item => item.SetBitmap(Picture()));
        pane.View.Type("wc -c < ");
        Finish(window, pane.View.PasteAsync(), "the paste");
        string folder = SentTo(pane);

        // The path is on the command line, and the command finds the picture there.
        pane.View.Type("| sed 's/^ */size=/'\r");
        window.Until(() => Regex.IsMatch(Screen(pane), "size=[0-9]"), "the size of the picture");
        Assert.Matches($"{folder}/picture-[0-9]{{8}}-[0-9]{{6}}[.]png [|]", Screen(pane));

        // It was here only to be sent.
        Assert.Empty(Directory.EnumerateFiles(PastedLocally.Folder));
        pane.View.Type($"rm -r {folder}; echo go''ne\r");
        window.Until(() => Screen(pane).Contains("gone", StringComparison.Ordinal), "the end");
    }));

    [SshdFact]
    public void InAPaneOfTmux_TheFileGoesToTheServerTmuxRunsOn() => app.Run(window => Open(window, pane =>
    {
        // Not every server these run against has it.
        Task<string> there = ShellSshdIntegrationTests.OutsideAsync("command -v tmux || true");
        Finish(window, there, "whether tmux is there");
        if (there.Result.Length == 0) return;

        string session = "elio-test-" + Guid.NewGuid().ToString("N")[..8];
        pane.View.Type($"tmux -CC new -s {session}\r");
        TerminalPane? inside = null;
        window.Until(() => (inside = window.View.Workspace.Tabs.SelectMany(t => t.Panes).FirstOrDefault(p => p.Tmux is not null)) is { View.Session: not null }, "the pane of tmux");
        try
        {
            Put(window, item => item.SetFile(Item(window, Local("notes here.txt", Encoding.UTF8.GetBytes("in tmux\n")))));
            window.Until(() => Screen(inside!).Length > 0, "its prompt");
            inside!.View.Type("cat ");
            Finish(window, inside.View.PasteAsync(), "the paste");
            string folder = SentTo(inside);
            inside.View.Type("\r");
            window.Until(() => Regex.IsMatch(Screen(inside), folder + "/notes-here[.]txt *in tmux"), "what is in the file");
            Finish(window, ShellSshdIntegrationTests.OutsideAsync("rm -r " + folder), "the end of the file");
        }
        finally
        {
            Finish(window, ShellSshdIntegrationTests.OutsideAsync($"tmux kill-session -t {session}"), "the end of tmux");
            window.Until(() => !window.View.Workspace.Tabs.SelectMany(t => t.Panes).Any(p => p.Tmux is not null), "the pane of tmux to go");
        }
    }));

    [SshdFact]
    public void AFolder_IsNotSent_AndALargeFileIsAskedAbout() => app.Run(window => Open(window, pane =>
    {
        string inside = Path.Combine(_folder, "a folder");
        Directory.CreateDirectory(inside);
        Task<IStorageFolder?> folder = window.Window.StorageProvider.TryGetFolderFromPathAsync(new Uri(inside));
        window.Until(() => folder.IsCompleted, "the folder");
        Put(window, item => item.SetFile(folder.Result!));
        Task paste = pane.View.PasteAsync();
        window.Until(() => WindowDriver.Texts(window.Dialogs).Contains(L.T("A folder cannot be pasted into a terminal on a server. Open the server's files beside the terminal and drop the folder there.")), "the message");
        window.Dialogs.Cancel();
        Finish(window, paste, "the paste");

        string large = Local("large.bin");
        using (FileStream file = File.OpenWrite(large)) file.SetLength(21 * 1024 * 1024);
        Put(window, item => item.SetFile(Item(window, large)));
        paste = pane.View.PasteAsync();
        window.Until(() => WindowDriver.Texts(window.Dialogs).Contains(L.T("{0} will be sent to {1}, into a folder for temporary files.", "21 MB", "a server")), "the question");
        window.Dialogs.Cancel();
        Finish(window, paste, "the paste");
        Assert.DoesNotContain("/tmp/elio-", Screen(pane) + pane.StatusBarText, StringComparison.Ordinal);
    }));
}
