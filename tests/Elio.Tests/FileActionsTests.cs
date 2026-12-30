using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;
using Elio.UI.Files;
using static Elio.Tests.SshdInWindow;

namespace Elio.Tests;

/// <summary>
/// What a double click, Enter and "Edit" do with a server's file, as the settings say, and the files that are opened
/// beside a new SSH terminal.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class FileActionsTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-actions-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // What was handed to a program, by the name of the copy and what it held then.
    private sealed record Handed(List<string> ToEditor, List<string> ToSystem);

    // The files of an FTP server with these in them, this computer's side in a folder of the test's own.
    private void OnAServer(string[] files, Action<WindowDriver, FilesView, Handed> test) => app.Run(window =>
    {
        using var server = new FtpServer();
        foreach (string file in files) server.Put("/srv/" + file, "what " + file + " holds");
        var host = new HostEntry
        {
            Name = "files-" + Guid.NewGuid().ToString("N")[..8],
            Kind = HostKind.Ftp,
            Address = "127.0.0.1",
            Port = server.Port,
            User = FtpServer.User,
            Directory = "/srv",
            Ftp = FtpSettings.Stored(new FtpSettings { Encryption = FtpEncryption.WhenOffered }),
            AutoReconnect = false,
        };

        bool needsPassword = !AppServices.Vault.IsAvailable;
        if (needsPassword)
        {
            VaultPassword.CostOverride = (64, 1, 1);
            AppServices.Vault.SetPassword("only for these tests");
        }

        AppServices.Library.Hosts.Add(host);
        AppServices.Vault.Set(ServerSecrets.PasswordId(host), FtpServer.Password);
        AppServices.KnownHosts.Trust("127.0.0.1", server.Port, "ftp", "no encryption");

        var handed = new Handed([], []);
        Func<string, bool> editor = FileEditors.Open, system = FileEditors.Show;
        FileEditors.Open = path => Take(handed.ToEditor, path);
        FileEditors.Show = path => Take(handed.ToSystem, path);
        WorkspaceView workspace = window.View.Workspace;
        try
        {
            Task<FilesPane?> opened = workspace.OpenFilesAsync(host);
            Finish(window, opened, "the files");
            FilesView view = opened.Result!.View;
            window.Until(() => view.Remote.CurrentPath == "/srv" && view.Remote.Rows.Count == files.Length, "the list of files");
            Finish(window, view.Local.NavigateAsync(_folder), "the folder here");
            test(window, view, handed);
        }
        finally
        {
            FileEditors.Open = editor;
            FileEditors.Show = system;
            AppServices.Settings.FileDoubleClick = FileDoubleClickAction.Transfer;
            AppServices.Settings.EditorCommand = string.Empty;
            for (int left = 20; left > 0 && workspace.Tabs.Count > 0; left--)
            {
                while (window.Dialogs.Cancel()) window.Settle();
                _ = workspace.CloseActivePaneAsync();
                window.Settle();
            }

            AppServices.Library.Hosts.Remove(host);
            foreach (Guid id in ServerSecrets.IdsOf(host.Id)) AppServices.Vault.Remove(id);
            if (needsPassword)
            {
                AppServices.Vault.Reset();
                VaultPassword.CostOverride = null;
            }
        }
    });

    private static bool Take(List<string> into, string path)
    {
        into.Add($"{Path.GetFileName(path)}: {File.ReadAllText(path)}");
        return true;
    }

    private static ListBoxItem Row(WindowDriver window, FilePanel panel, string name)
    {
        window.Settle();
        return panel.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.DataContext is FileRow row && row.Name == name);
    }

    private static void DoubleClick(WindowDriver window, FilePanel panel, string name)
    {
        window.Click(Row(window, panel, name));
        window.Click(Row(window, panel, name));
        window.Settle();
    }

    // The menu is the list's, and is opened on the row it is about.
    private static void FromMenu(WindowDriver window, FilePanel panel, string name, string entry)
    {
        window.Click(Row(window, panel, name), MouseButton.Right);
        ContextMenu menu = Row(window, panel, name).FindAncestorOfType<ListBox>()!.ContextMenu!;
        Assert.True(menu.IsOpen, "The menu did not open.");
        window.Click(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, entry)));
    }

    private static bool InElio(FilesView view) => view.GetVisualDescendants().OfType<FileEditorView>().Any();

    private bool Downloaded(string name) => File.Exists(Path.Combine(_folder, name));

    [Fact]
    public void ADoubleClick_DownloadsAsBefore_UnlessTheSettingsSayOtherwise() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        DoubleClick(window, view.Remote, "notes.txt");

        window.Until(() => Downloaded("notes.txt"), "the download");
        Assert.Empty(handed.ToEditor);
        Assert.Empty(handed.ToSystem);
        Assert.False(InElio(view));
    });

    [Fact]
    public void SetToEdit_ADoubleClickOpensTheEditorOfElio() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        AppServices.Settings.FileDoubleClick = FileDoubleClickAction.Edit;

        DoubleClick(window, view.Remote, "notes.txt");

        window.Until(() => InElio(view), "the editor");
        Assert.Empty(handed.ToEditor);
        Assert.False(Downloaded("notes.txt"));
    });

    [Fact]
    public void SetToEdit_ADoubleClickOpensTheProgramThatIsNamed() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        AppServices.Settings.FileDoubleClick = FileDoubleClickAction.Edit;
        AppServices.Settings.EditorCommand = "my-editor";

        DoubleClick(window, view.Remote, "notes.txt");

        window.Until(() => handed.ToEditor.Count > 0, "the program");
        Assert.Equal(["notes.txt: what notes.txt holds"], handed.ToEditor);
        Assert.False(InElio(view));
    });

    // On Linux and macOS the copy goes into folders that have to be closed to others. Versions before 0.6.0 made the one
    // on the way to it open, and then refused it.
    [Fact]
    public void ACopyForAnotherProgram_IsMadeAlsoWhereAnEarlierVersionLeftItsFolderOpen() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        string? edits = null;
        if (!OperatingSystem.IsWindows())
        {
            string app = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && Directory.Exists(runtime)
                ? Path.Combine(runtime, "elio")
                : ElioPaths.DataDirectory;
            edits = Directory.CreateDirectory(Path.Combine(app, "edit")).FullName;
            File.SetUnixFileMode(edits, (UnixFileMode)0b111_101_101);
        }

        AppServices.Settings.EditorCommand = "my-editor";
        FromMenu(window, view.Remote, "notes.txt", L.T("Edit"));

        window.Until(() => handed.ToEditor.Count == 1, "the program");
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0b111_000_000, File.GetUnixFileMode(edits!));
    });

    [Fact]
    public void SetToOpen_APictureGoesToTheSystem_AndAScriptIsDownloaded() => OnAServer(["photo.png", "run.sh"], (window, view, handed) =>
    {
        AppServices.Settings.FileDoubleClick = FileDoubleClickAction.Open;

        DoubleClick(window, view.Remote, "photo.png");
        window.Until(() => handed.ToSystem.Count > 0, "the program of the system");

        DoubleClick(window, view.Remote, "run.sh");
        window.Until(() => Downloaded("run.sh"), "the download");

        Assert.Equal(["photo.png: what photo.png holds"], handed.ToSystem);
        Assert.Empty(handed.ToEditor);
        Assert.False(Downloaded("photo.png"));
    });

    [Fact]
    public void Enter_DoesWhatADoubleClickDoes() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        AppServices.Settings.FileDoubleClick = FileDoubleClickAction.Edit;
        AppServices.Settings.EditorCommand = "my-editor";
        window.Click(Row(window, view.Remote, "notes.txt"));

        window.Press(PhysicalKey.Enter);

        window.Until(() => handed.ToEditor.Count > 0, "the program");
        Assert.False(Downloaded("notes.txt"));
    });

    [Fact]
    public void WithAProgramNamed_EditGoesToIt_AndTheMenuStillReachesTheEditorOfElio() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        AppServices.Settings.EditorCommand = "my-editor";

        FromMenu(window, view.Remote, "notes.txt", L.T("Edit"));
        window.Until(() => handed.ToEditor.Count == 1, "the program");
        Assert.False(InElio(view));

        window.Click(Row(window, view.Remote, "notes.txt"));
        window.Press(PhysicalKey.F4);
        window.Until(() => handed.ToEditor.Count == 2, "the program again");
        Assert.False(InElio(view));

        FromMenu(window, view.Remote, "notes.txt", L.T("Edit in Elio"));
        window.Until(() => InElio(view), "the editor");
        Assert.Equal(2, handed.ToEditor.Count);
    });

    [Fact]
    public void WithNoProgramNamed_EditIsElios_AndTheMenuReachesTheOtherProgram() => OnAServer(["notes.txt"], (window, view, handed) =>
    {
        FromMenu(window, view.Remote, "notes.txt", L.T("Edit in another program"));
        window.Until(() => handed.ToEditor.Count == 1, "the program");
        Assert.False(InElio(view));

        window.Click(Row(window, view.Remote, "notes.txt"));
        window.Press(PhysicalKey.F4);
        window.Until(() => InElio(view), "the editor");
        Assert.Single(handed.ToEditor);
    });

    [Theory]
    [InlineData("a.PNG", true)]
    [InlineData("report.pdf", true)]
    [InlineData("nginx.conf", true)]
    [InlineData("run.sh", false)]
    [InlineData("setup.exe", false)]
    [InlineData("page.html", false)]
    [InlineData("drawing.svg", false)]
    [InlineData("macro.docm", false)]
    [InlineData("Makefile", false)]
    public void OnlyKindsThatAreShownAreHandedToTheSystem(string name, bool shown) => Assert.Equal(shown, FileEditors.CanShow(name));

    [SshdFact]
    public void AskedTo_ElioOpensTheFilesBesideANewSshTerminal_AndTheKeyboardStaysThere() => app.Run(window =>
    {
        AppServices.Settings.OpenFilesWithTerminal = true;
        try
        {
            Open(window, terminal =>
            {
                WorkspaceView workspace = window.View.Workspace;
                window.Until(() => workspace.CurrentTab!.AllPanes.OfType<FilesPane>().Any(f => f.View.Remote.CurrentPath.Length > 0), "the files beside");
                Assert.Same(terminal, workspace.CurrentTab!.Active);
                Assert.Equal(2, workspace.CurrentTab.AllPanes.Count());
                window.Until(() => terminal.View.IsFocused, "the keyboard in the terminal");
            });
        }
        finally
        {
            AppServices.Settings.OpenFilesWithTerminal = false;
        }
    });
}
