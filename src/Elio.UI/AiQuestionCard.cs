using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// Asks the user whether an AI tool may do one thing on a server, and shows exactly what. It comes up by itself, over a
/// terminal the user may be typing in, so it takes no keyboard, and its buttons do nothing for the first moment.
/// </summary>
internal sealed class AiQuestionCard : UserControl
{
    // Longer than a click that was on its way when the card came up, or the second half of a double click on the one before.
    internal static TimeSpan Settling { get; set; } = TimeSpan.FromMilliseconds(500);

    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, FontSize = 13.5, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, Tag = "ai-question" };
    private readonly TextBlock _where = new() { FontSize = 12, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap, Tag = "ai-question-where" };
    private readonly SelectableTextBlock _text = new() { FontFamily = ElioStyle.CodeFont, FontSize = 12.5, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight, TextAlignment = TextAlignment.Left, Tag = "ai-question-text" };
    private readonly ScrollViewer _scroll;
    private readonly Border _box;
    private readonly TextBlock _note = new() { FontSize = 12, Foreground = ElioColors.Accent, TextWrapping = TextWrapping.Wrap, Tag = "ai-question-note" };
    private readonly TextBlock _toTheEnd = new() { Text = L.T("There is more of it below. Scroll to its end to be able to allow it."), FontSize = 12, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap, Tag = "ai-question-more" };
    private readonly TextBlock _others = new() { FontSize = 12, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap, Tag = "ai-question-others" };
    private readonly Button _no;
    private readonly Button _once;
    private readonly Button _always;

    private McpRequest? _request;
    private long _shownAt;
    private bool _seen;

    /// <summary>The user has answered the question that was shown.</summary>
    public event Action<McpRequest, AiAnswer>? Answered;

    public AiQuestionCard()
    {
        _no = Answer(L.T("Do not allow"), "ai-no", AiAnswer.No);
        _once = Answer(L.T("Allow once"), "ai-once", AiAnswer.Once);
        _once.Background = ElioColors.Accent;
        _once.Foreground = ElioColors.AccentText;
        _once.Classes.Add("primary");
        _always = Answer(string.Empty, "ai-always", AiAnswer.UntilItEnds);
        _always.HorizontalAlignment = HorizontalAlignment.Stretch;

        _scroll = new ScrollViewer { Content = _text, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _scroll.ScrollChanged += (_, _) => LookWhetherSeen();
        _box = new Border { Background = ElioColors.Window, BorderBrush = ElioColors.Border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 7), Child = _scroll };

        IsVisible = false;
        Tag = "ai-question-card";
        Content = new Border
        {
            Background = ElioColors.Elevated,
            BorderBrush = ElioColors.AccentRing,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(ElioStyle.CardRadius),
            BoxShadow = ElioStyle.PopoverShadow,
            Padding = new Thickness(14, 12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new StackPanel { Spacing = 2, Children = { _title, _where } },
                    _box,
                    _note,
                    _toTheEnd,
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _no, _once } },
                    _always,
                    _others,
                },
            },
        };

        // Escape stops what a tool in a terminal is doing, and here it is no answer: it goes back to the terminal.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Left?.Invoke();
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>The user wants the keyboard back in the terminal without answering.</summary>
    public event Action? Left;

    /// <summary>The question that is shown. Null while the card is not there.</summary>
    public McpRequest? Request => _request;

    /// <summary>How much of a long text is shown at a time.</summary>
    public double TallestText
    {
        set => _scroll.MaxHeight = value;
    }

    private Button Answer(string text, string tag, AiAnswer answer)
    {
        var button = new Button
        {
            // A long name is worth a second line, not a cut.
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            Padding = new Thickness(14, 6),
            CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Tag = tag,
        };
        button.Click += (_, _) =>
        {
            if (_request is not { } request || Environment.TickCount64 - _shownAt < Settling.TotalMilliseconds) return;
            Answered?.Invoke(request, answer);
        };
        return button;
    }

    /// <summary>Shows a question, or takes the card away.</summary>
    /// <param name="tool">The name of the tool that asks.</param>
    /// <param name="address">Where the server is, in the words the rest of Elio has for it.</param>
    /// <param name="behind">How many more wait after this one.</param>
    public void Show(string tool, McpRequest? request, string address, int behind)
    {
        _others.Text = behind switch
        {
            0 => string.Empty,
            1 => L.T("One more question waits behind this one."),
            _ => L.T("{0} more questions wait behind this one.", behind),
        };
        _others.IsVisible = behind > 0;
        if (ReferenceEquals(request, _request)) return;

        _request = request;
        IsVisible = request is not null;
        if (request is null) return;

        // The names are the user's own, but a synced or imported one can have come from anywhere.
        string server = VisibleText.Of(request.Server.Name);
        _title.Text = TitleOf(request.Step, tool, server);
        _where.Text = VisibleText.Of(address);
        _where.IsVisible = address.Length > 0;
        _text.Text = VisibleText.Of(request.Text);
        _box.IsVisible = request.Text.Length > 0;
        _note.Text = request.Step == McpStep.ReadTerminal ? L.T("The last {0} lines, with whatever is in them.", request.Lines) : L.T("A file that is already there is replaced.");
        _note.IsVisible = request.Step == McpStep.ReadTerminal || request.Replaces;
        ((TextBlock)_always.Content!).Text = AlwaysOf(AiQuestions.PermissionFor(request.Step), tool, server);

        _shownAt = Environment.TickCount64;
        _seen = false;
        _scroll.Offset = default;
        LookWhetherSeen();
    }

    /// <summary>What the question is, in one line. Also what a notification says while Elio is not in front.</summary>
    public static string TitleOf(McpStep step, string tool, string server) => step switch
    {
        McpStep.RunCommand => L.T("{0} wants to run a command on {1}", tool, server),
        McpStep.ReadFile => L.T("{0} wants to read a file on {1}", tool, server),
        McpStep.ListFolder => L.T("{0} wants to list a folder on {1}", tool, server),
        McpStep.SendFile => L.T("{0} wants to send a file to {1}", tool, server),
        McpStep.SaveFile => L.T("{0} wants to save a file from {1} on this computer", tool, server),
        McpStep.ReadTerminal => L.T("{0} wants to read what the terminal {1} shows", tool, server),
        _ => throw new ArgumentOutOfRangeException(nameof(step)),
    };

    private static string AlwaysOf(AiPermission permission, string tool, string server) => permission switch
    {
        AiPermission.Run => L.T("Allow every command on {0} until {1} ends", server, tool),
        AiPermission.Look => L.T("Allow reading files and folders on {0} until {1} ends", server, tool),
        AiPermission.MoveFiles => L.T("Allow sending and saving files with {0} until {1} ends", server, tool),
        AiPermission.ReadTerminal => L.T("Allow reading the terminal {0} until {1} ends", server, tool),
        _ => throw new ArgumentOutOfRangeException(nameof(permission)),
    };

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        LookWhetherSeen();
        return arranged;
    }

    // A long text can have its point at the end, out of sight. It can be turned down unread, but not allowed.
    private void LookWhetherSeen()
    {
        if (_request is null) return;

        // Before it has been laid out nothing is known, and nothing has been seen.
        if (!_seen && (_request.Text.Length == 0 || (_scroll.Viewport.Height > 0 && _scroll.IsMeasureValid && _scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 2))) _seen = true;
        _once.IsEnabled = _always.IsEnabled = _seen;
        _toTheEnd.IsVisible = !_seen && _scroll.Viewport.Height > 0;
    }

    /// <summary>Gives the keyboard to the button that changes nothing.</summary>
    public void TakeKeyboard() => _no.Focus();
}
