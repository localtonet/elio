using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Terminal;

namespace Elio.UI;

/// <summary>Something under way for an AI tool that the user has a part in, such as a login they approve in the browser.</summary>
/// <param name="Page">Where they do that, if it is on a page.</param>
/// <param name="GiveUp">Stops it.</param>
internal sealed record AiErrand(string Text, Uri? Page, Action GiveUp);

/// <summary>
/// One run of an AI tool in a window: the terminal it runs in, and over the top of that whatever Elio asks or says on its
/// account. What the tool showed stays to be read once it has ended.
/// </summary>
/// <remarks>
/// The questions lie over the terminal instead of taking room from it: a program is told of every change of its terminal's
/// size, and these draw everything again each time. They come from the top, so that the last lines and the one the user types
/// in stay in sight.
/// </remarks>
internal sealed class AiToolView : UserControl
{
    private static readonly Thickness TextInset = new(7, 5, 3, 2);

    // What the title, the names and the buttons of a question need. The rest of the room it may take is for its text.
    private const double QuestionWithoutText = 190;
    private const double QuestionShare = 0.65;
    private const double LeastText = 56;
    private const double MostText = 320;

    private readonly WorkspaceView _workspace;
    private readonly AiToolHere _here;
    private readonly AiQuestions _questions = new();
    private readonly WorkspaceView.AiReach _reach;
    private readonly Grid _container;
    private readonly AiQuestionCard _card = new() { MaxWidth = 640 };
    private readonly List<(object Of, AiErrand Errand)> _errands = [];
    private readonly Border _errand = new() { IsVisible = false, Tag = "ai-errand" };
    private readonly Border _ended = new() { IsVisible = false, Tag = "ai-ended" };
    private AiToolRun? _run;

    /// <summary>The user wants the tool to be started again, or to go back to the choice of tools.</summary>
    public event Action<bool>? Leaving;

    /// <summary>The tool has ended, or could not be started.</summary>
    public event Action? Ended;

    /// <summary>There is something to say for a moment, that needs nothing from the user.</summary>
    public event Action<string>? Said;

    public AiToolView(WorkspaceView workspace, AiToolHere here)
    {
        _workspace = workspace;
        _here = here;
        _reach = new WorkspaceView.AiReach(workspace, _questions, ShowErrand);

        Terminal = new TerminalView { Margin = TextInset, Tag = "ai-terminal", QuotePath = OperatingSystem.IsWindows() ? ShellQuote.Windows : ShellQuote.Posix };
        Terminal.ConfirmPaste = text => Terminal.Session is { TellsPasteApart: true } ? Task.FromResult(true) : workspace.ConfirmPasteAsync(text, 1);
        Terminal.PicturePasted = PastePictureAsync;
        Terminal.SessionStarted += OnStarted;
        Terminal.SessionEnded += () => End(L.T("{0} has ended.", ToolName));
        Terminal.ConnectFailed += message => End(L.T("{0} could not be started: {1}", ToolName, message));
        Terminal.LinkRequested += link => _ = AppServices.OpenUrlAsync(workspace, link);
        Terminal.ZoomRequested += WorkspaceView.Zoom;
        Terminal.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                WorkspaceView.MenuItemFor(L.T("Copy"), () => _ = Terminal.CopyAsync()),
                WorkspaceView.MenuItemFor(L.T("Paste"), () => _ = Terminal.PasteAsync()),
            },
        };

        _card.Answered += Answer;
        _card.Left += () => Terminal.Focus();
        _questions.Changed += ShowQuestion;

        _container = new Grid { Children = { Terminal, new StackPanel { Margin = new Thickness(8), Spacing = 6, VerticalAlignment = VerticalAlignment.Top, Children = { _errand, _card } } } };
        _container.SizeChanged += (_, e) => _card.TallestText = Math.Clamp((e.NewSize.Height * QuestionShare) - QuestionWithoutText, LeastText, MostText);
        MatchSettings();

        DockPanel.SetDock(_ended, Dock.Bottom);
        Content = new DockPanel { Children = { _ended, _container } };
    }

    /// <summary>What the tool that runs here is called.</summary>
    public string ToolName => _here.Tool.Name;

    public TerminalView Terminal { get; }

    /// <summary>Whether the tool is there, or on its way.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>What the tool was given to reach this window.</summary>
    internal AiToolRun? Run => _run;

    /// <summary>What the user is being asked, in one line. Null if nothing.</summary>
    public string? Question => _questions.Current is { } asked ? AiQuestionCard.TitleOf(asked.Step, ToolName, VisibleText.Of(asked.Server.Name)) : null;

    /// <summary>Whether the user is being asked something that the keyboard is not on yet.</summary>
    public bool WaitsForAnswer => _card is { IsVisible: true, IsKeyboardFocusWithin: false };

    /// <summary>Starts the tool, once the size of its terminal is known.</summary>
    /// <param name="elio">The Elio program it is to start as its MCP server.</param>
    /// <param name="goOn">Whether it takes up the last conversation it had in the folder.</param>
    public void Start(string elio, string folder, bool goOn)
    {
        IsRunning = true;
        Terminal.Connect(async (columns, rows, _) =>
        {
            Directory.CreateDirectory(folder);
            AiToolRun run = _run = new AiToolRun(_here, elio, _reach);
            ITerminalTransport tool = await Task.Run(() => AiTools.Launch(run, folder, goOn, columns, rows));
            if (IsRunning) return tool;

            // The user was quicker.
            await tool.DisposeAsync();
            throw new OperationCanceledException();
        });
    }

    private void OnStarted(TerminalSession session)
    {
        if (!IsRunning)
        {
            // It was ended while it was on its way here.
            _ = Terminal.CloseAsync();
            return;
        }

        // These arrive on the thread output is read on.
        session.Bell += () => Dispatcher.UIThread.Post(() => _workspace.OnAiToolCalls(ToolName, L.T("The bell rang.")));
        session.Notified += (title, body) => Dispatcher.UIThread.Post(() => _workspace.OnAiToolCalls(ToolName, body.Length > 0 ? body : title));
        session.ClipboardWritten += text => Dispatcher.UIThread.Post(() => _ = OnCopiedAsync(text));
        session.TakesClipboard = AppServices.Settings.ProgramsMayCopy;
    }

    // While the column is out of sight nobody has copied anything in it, and the clipboard stays as it is.
    private async Task OnCopiedAsync(string text)
    {
        if (AppServices.Settings.ProgramsMayCopy && _workspace.AiPanelInSight && await _workspace.CopyForProgramAsync(text) is string said) Said?.Invoke(said);
    }

    // An AI tool takes a picture by the path of its file, which it finds in what is pasted.
    private async Task PastePictureAsync(Bitmap picture)
    {
        try
        {
            string path = await PastedLocally.SaveAsync(picture);
            if (!Terminal.EnterPaths([path])) Said?.Invoke(L.T("This path cannot be typed safely: {0}", LocalNames.Safe(Path.GetFileName(path))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Said?.Invoke(ErrorText.Of(ex));
        }
    }

    /// <summary>Takes over what was changed in Settings.</summary>
    public void MatchSettings()
    {
        // The times and numbers of lines are for a terminal that is read from top to bottom. This one draws its own page.
        Terminal.Appearance = AppServices.Appearance with { LineTimes = false, LineNumbers = false };
        TerminalBackdrop.MatchInset(_container, Terminal.Appearance);
        if (Terminal.Session is { } session) session.TakesClipboard = AppServices.Settings.ProgramsMayCopy;
    }

    /// <summary>Puts text where the user writes to the tool. It is not sent.</summary>
    /// <returns>False if the tool is not ready to be given any.</returns>
    public bool TryEnter(string text)
    {
        if (!IsRunning || Terminal.Session is not { HasEnded: false, TellsPasteApart: true } session) return false;
        session.Paste(text);
        return true;
    }

    /// <summary>Gives the keyboard to the question the user is asked, or else to the tool.</summary>
    public void TakeKeyboard()
    {
        if (WaitsForAnswer) _card.TakeKeyboard();
        else if (_ended.IsVisible && _ended.Child is Panel { Children: [.., Button again] }) again.Focus();
        else Terminal.Focus();
    }

    private void ShowQuestion()
    {
        bool hadKeyboard = _card.IsKeyboardFocusWithin;
        McpRequest? before = _card.Request;
        McpRequest? now = _questions.Current;
        _card.Show(ToolName, now, now is null ? string.Empty : _workspace.AddressFor(now.Server), Math.Max(0, _questions.Count - 1));
        if (ReferenceEquals(before, now)) return;

        // Where the keyboard was on an answer, it must not be on the same answer to another question.
        if (hadKeyboard && now is not null) _card.TakeKeyboard();
        else if (hadKeyboard) Terminal.Focus();
        if (Question is string question) _workspace.OnAiToolAsks(ToolName, question);
    }

    private void Answer(McpRequest request, AiAnswer answer) => _questions.Answer(request, answer);

    private void ShowErrand(object of, AiErrand? errand)
    {
        _errands.RemoveAll(e => e.Of == of);
        if (errand is not null && IsRunning) _errands.Add((of, errand));

        // One the user has to do something about goes first.
        AiErrand? shown = _errands.Select(e => e.Errand).OrderByDescending(e => e.Page is not null).FirstOrDefault();
        _errand.IsVisible = shown is not null;
        if (shown is null) return;

        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(AiPanel.SmallButton(L.T("Give up"), "ai-errand-stop", shown.GiveUp));
        if (shown.Page is Uri page) buttons.Children.Add(AiPanel.SmallButton(L.T("Open approval page"), "ai-errand-page", () => _ = AppServices.OpenUrlAsync(_workspace, page)));
        _errand.Background = ElioColors.Elevated;
        _errand.BorderBrush = ElioColors.Border;
        _errand.BorderThickness = new Thickness(1);
        _errand.CornerRadius = new CornerRadius(ElioStyle.CardRadius);
        _errand.BoxShadow = ElioStyle.PopoverShadow;
        _errand.Padding = new Thickness(12, 9);
        _errand.Child = new StackPanel { Spacing = 7, Children = { new TextBlock { Text = shown.Text, FontSize = 12, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap }, buttons } };
    }

    private void End(string text)
    {
        if (!IsRunning) return;

        StopServing();
        _ended.Background = ElioColors.Chrome;
        _ended.BorderBrush = ElioColors.Border;
        _ended.BorderThickness = new Thickness(0, 1, 0, 0);
        _ended.Padding = new Thickness(12, 8);
        _ended.Child = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children =
            {
                new TextBlock { Text = text, FontSize = 12, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center },
                AiPanel.SmallButton(L.T("Choose a tool"), "ai-choose", () => Leaving?.Invoke(false)),
                AiPanel.SmallButton(L.T("Start again"), "ai-again", () => Leaving?.Invoke(true)),
            },
        };
        _ended.IsVisible = true;
        Ended?.Invoke();
    }

    // From here on nothing gets through from the tool, or from what it may have left running.
    private void StopServing()
    {
        IsRunning = false;
        _run?.Dispose();
        _reach.Dispose();
        _questions.Close();
        _errands.Clear();
        _errand.IsVisible = false;
    }

    /// <summary>Ends the tool, if it has not ended by itself.</summary>
    public async Task EndAsync()
    {
        if (IsRunning) StopServing();
        await Terminal.CloseAsync();
    }
}
