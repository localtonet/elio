using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// The column beside the terminals for AI tools: one of the user's own runs in it, in a terminal like the others, and below it
/// is written what AI tools do on the servers, that one and those that run elsewhere.
/// </summary>
internal sealed class AiPanel : UserControl
{
    /// <summary>The least room a tool can work in, and the least that is left for the terminals beside it.</summary>
    internal const double Narrowest = 320;

    private const double HandleWidth = 6;
    private const double PhoneWidth = 420;

    // How much of the column the list of commands takes at most beside a tool.
    private const double ListShare = 0.45;

    private static readonly TimeSpan NoteShown = TimeSpan.FromSeconds(6);

    private readonly WorkspaceView _workspace;
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, Foreground = ElioColors.Text, VerticalAlignment = VerticalAlignment.Center, Tag = "ai-title" };
    private readonly TextBlock _note = new() { FontSize = 12, Foreground = ElioColors.TextMuted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0), Tag = "ai-note" };
    private readonly Button _end;
    private readonly Border _offer = new() { IsVisible = false, Tag = "ai-offer" };
    private readonly Border _body = new();
    private readonly AiActivityList _commands = new();
    private readonly AiStartView? _start;
    private readonly RowDefinition _bodyRow = new(GridLength.Auto);
    private readonly RowDefinition _commandsRow = new(new GridLength(1, GridUnitType.Star));
    private readonly Border _frame;
    private AiToolView? _tool;
    private (string From, string Text)? _offered;
    private IDisposable? _noteEnds;
    private bool _resizing;

    /// <summary>The user is done with the column for now. A tool in it goes on.</summary>
    public event Action? CloseRequested;

    public AiPanel(WorkspaceView workspace)
    {
        _workspace = workspace;
        Tag = "ai-panel";

        Button close = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconClose, ElioColors.TextMuted, 12, 1.8), L.T("Close"), 26);
        close.Tag = "ai-close";
        close.Click += (_, _) => CloseRequested?.Invoke();
        _end = SmallButton(L.T("End"), "ai-end", () => _ = LeaveToolAsync());
        _end.Margin = new Thickness(0, 0, 6, 0);
        _end.VerticalAlignment = VerticalAlignment.Center;

        var header = new DockPanel { Margin = new Thickness(14, 8, 8, 6), Children = { WorkspaceView.DockRight(close), WorkspaceView.DockRight(_end), _title, _note } };
        DockPanel.SetDock(_title, Dock.Left);
        var layout = new Grid { RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), _bodyRow, _commandsRow }, Children = { header, _offer, _body, _commands } };
        for (int row = 0; row < layout.Children.Count; row++) Grid.SetRow(layout.Children[row], row);

        // Two borders for the same reason as around a pane: the one that cuts to the round shape would cut a ring off too.
        _frame = new Border
        {
            Background = ElioColors.Chrome,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(ElioStyle.CardRadius),
            Margin = new Thickness(0, 0, 2 * ContentPane.PaneMargin, 2 * ContentPane.PaneMargin),
            Child = new Border { CornerRadius = new CornerRadius(ElioStyle.CardRadius - 1), ClipToBounds = true, Child = layout },
        };
        Content = new Panel { Children = { _frame, Handle() } };

        // The same mark a pane has while it is typed into.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsKeyboardFocusWithinProperty) return;
            _frame.BorderBrush = IsKeyboardFocusWithin ? ElioColors.AccentRing : ElioColors.Border;
            _frame.BoxShadow = IsKeyboardFocusWithin ? ElioStyle.PaneRing : ElioStyle.NoShadow;
        };
        SizeChanged += (_, _) => Arrange();
        _commands.Changed += Arrange;

        if (AiTools.CanRun)
        {
            _start = new AiStartView(workspace);
            _start.Chosen += Start;
        }

        ShowStart();
    }

    /// <summary>A button as small as those in a line above the terminals.</summary>
    internal static Button SmallButton(string text, string tag, Action press)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 3), FontSize = 12, CornerRadius = new CornerRadius(6), Tag = tag };
        button.Click += (_, _) => press();
        return button;
    }

    /// <summary>Whether a tool is at work in the column.</summary>
    public bool ToolRuns => _tool is { IsRunning: true };

    /// <summary>The run that is shown. Null while the start page is.</summary>
    internal AiToolView? Tool => _tool;

    /// <summary>Whether the user is being asked something that the keyboard is not on yet.</summary>
    public bool WaitsForAnswer => _tool is { WaitsForAnswer: true };

    /// <summary>How wide the column is in a window with so much room for it and the terminals together.</summary>
    /// <param name="wanted">What the user has made it. Null if they have not.</param>
    internal static double WidthIn(double room, double? wanted, bool phone = false)
    {
        if (phone) return Math.Min(PhoneWidth, room);

        // A window too small for both to have what they need gives each half.
        double least = Math.Min(Narrowest, room / 2);
        return Math.Clamp(wanted ?? Math.Clamp(room * 0.42, 420, 680), least, room - least);
    }

    private Border Handle()
    {
        var handle = new Border { Width = HandleWidth, Margin = new Thickness(-HandleWidth / 2, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Background = ElioColors.Transparent, Cursor = new Cursor(StandardCursorType.SizeWestEast), IsVisible = !AppServices.MobileLayout, Tag = "ai-width" };
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            _resizing = true;
            e.Pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            // Measured in the workspace, which counts from the right in a language that reads from there, as the column
            // does. So the same sum is right in both.
            if (_resizing) Width = WidthIn(_workspace.Bounds.Width, _workspace.Bounds.Width - e.GetPosition(_workspace).X);
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (!_resizing) return;
            _resizing = false;
            AppServices.Settings.AiPanelWidth = Math.Round(Width);
            AppServices.SaveSettings();
        };
        handle.PointerReleased += (_, e) => e.Pointer.Capture(null);
        return handle;
    }

    private void Arrange()
    {
        // Whoever opens the list came to read it, so it takes the place of the choice of tools. A tool stays in sight.
        bool tool = _tool is not null;
        bool list = !tool && (_start is null || (_commands.Unfolded && !_commands.IsEmpty));
        _title.Text = _tool?.ToolName ?? L.T("AI tools");
        _end.IsVisible = ToolRuns;
        _body.IsVisible = !list;
        _bodyRow.Height = list ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        _commandsRow.Height = list ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        _commands.Folds = tool || (_start is not null && !_commands.IsEmpty);
        _commands.MaxHeight = list ? double.PositiveInfinity : Math.Max(120, Bounds.Height * ListShare);
    }

    private void ShowStart()
    {
        _tool = null;
        _body.Child = _start;
        Say(null);
        Arrange();
        ShowOffer();
        LookForTools();
    }

    /// <summary>Looks for the tools again if they are what is shown.</summary>
    public void LookForTools()
    {
        if (_tool is null && _start is not null) _ = _start.SearchAsync();
    }

    private void Start(AiToolHere here, bool goOn)
    {
        if (McpSetup.ProgramPath is not string elio) return;

        var tool = new AiToolView(_workspace, here);
        tool.Said += Say;
        tool.Ended += () =>
        {
            Arrange();
            ShowOffer();
        };
        tool.Leaving += again => _ = LeaveToolAsync(again ? here : null);
        _tool = tool;
        _body.Child = tool;
        tool.Start(elio, AiStartView.Folder, goOn);
        _commands.Unfolded = false;
        Say(null);
        Arrange();
        ShowOffer();
        TakeKeyboard();

        AppServices.Settings.AiToolsUsed = [here.Tool.Id, .. AppServices.Settings.AiToolsUsed.Where(id => id != here.Tool.Id)];
        AppServices.SaveSettings();
    }

    private async Task LeaveToolAsync(AiToolHere? next = null)
    {
        if (_tool is not { } tool) return;

        if (next is null)
        {
            ShowStart();
            TakeKeyboard();
        }
        else
        {
            Start(next, goOn: false);
        }

        await tool.EndAsync();
    }

    /// <summary>Ends the tool, as the window does when it closes.</summary>
    public Task EndAsync() => _tool?.EndAsync() ?? Task.CompletedTask;

    /// <summary>Takes over what was changed in Settings.</summary>
    public void MatchSettings() => _tool?.MatchSettings();

    /// <summary>Shows the list of commands, if it is folded away.</summary>
    public void ShowCommands() => _commands.Unfolded = true;

    /// <summary>
    /// Gives the keyboard to whatever is waiting for it: a question, the tool, or the choice of one. That happens once the
    /// column has been laid out, since nothing can take it that has not been on screen yet.
    /// </summary>
    public void TakeKeyboard()
    {
        // The list of commands may be where the choice is made.
        if (_tool is null) _commands.Unfolded = false;

        Dispatcher.UIThread.Post(() =>
        {
            if (_tool is not null) _tool.TakeKeyboard();
            else _start?.TakeKeyboard();
        }, DispatcherPriority.Loaded);
    }

    // Says something in the title for a few seconds.
    private void Say(string? text)
    {
        _noteEnds?.Dispose();
        _note.Text = text;
        ToolTip.SetTip(_note, text);
        if (text is not null) _noteEnds = DispatcherTimer.RunOnce(() => Say(null), NoteShown);
    }

    /// <summary>Puts text where the user writes to the tool, without sending it, or keeps it until a tool is ready for it.</summary>
    /// <param name="from">What it is from, for the user to know it by meanwhile.</param>
    public void Offer(string from, string text)
    {
        _offered = _tool?.TryEnter(text) == true ? null : (from, text);
        ShowOffer();
        TakeKeyboard();
    }

    private void ShowOffer()
    {
        _offer.IsVisible = _offered is not null;
        if (_offered is not (string from, string text)) return;

        var line = new TextBlock
        {
            Text = ToolRuns ? L.T("Text from {0} is waiting. Paste it once {1} is ready.", from, _tool!.ToolName) : L.T("Text from {0} is waiting for the tool you start.", from),
            FontSize = 12,
            Foreground = ElioColors.Text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button drop = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconClose, ElioColors.TextMuted, 10, 2), L.T("Close"), 22);
        drop.Tag = "ai-offer-drop";
        drop.Click += (_, _) =>
        {
            _offered = null;
            ShowOffer();
        };
        var row = new DockPanel { Children = { WorkspaceView.DockRight(drop) } };
        if (ToolRuns)
        {
            Button paste = SmallButton(L.T("Paste"), "ai-offer-paste", () =>
            {
                if (_tool?.TryEnter(text) != true) return;
                _offered = null;
                ShowOffer();
                TakeKeyboard();
            });
            paste.Margin = new Thickness(8, 0, 4, 0);
            row.Children.Add(WorkspaceView.DockRight(paste));
        }

        row.Children.Add(line);
        _offer.Background = ElioColors.Elevated;
        _offer.BorderBrush = ElioColors.Border;
        _offer.BorderThickness = new Thickness(0, 1);
        _offer.Padding = new Thickness(14, 5, 8, 5);
        _offer.Child = row;
    }
}
