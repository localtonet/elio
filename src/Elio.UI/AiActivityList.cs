using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// What AI tools are doing through Elio: each command as it starts, and what it printed when it ended. It is the
/// place to watch them work, where the line above the terminals only says that something happened.
/// </summary>
internal sealed class AiActivityList : UserControl
{
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, monospace");

    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _empty;
    private readonly Dictionary<string, Border> _cards = [];
    private readonly Button _fold = ElioStyle.IconButton(new Panel(), L.T("Show or hide the commands"), 22);
    private readonly Button _clear;
    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ElioColors.TextMuted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private bool _folds;
    private bool _unfolded;

    /// <summary>The list needs more room or less: it was folded or unfolded, its first command came, or it was emptied.</summary>
    public event Action? Changed;

    public AiActivityList()
    {
        Tag = "ai-commands";
        _fold.Tag = "ai-fold";
        _fold.Margin = new Thickness(0, 0, 4, 0);
        _fold.Click += (_, _) => Unfolded = !Unfolded;

        _clear = new Button
        {
            Content = L.T("Clear"),
            Padding = new Thickness(10, 2),
            FontSize = ElioStyle.SmallFontSize,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Tag = "ai-clear",
        };
        _clear.Click += (_, _) => AiRuns.Clear();

        var header = new DockPanel { Margin = new Thickness(10, 6, 4, 6) };
        DockPanel.SetDock(_clear, Dock.Right);
        DockPanel.SetDock(_fold, Dock.Left);
        header.Children.Add(_clear);
        header.Children.Add(_fold);
        header.Children.Add(_title);

        _empty = new TextBlock
        {
            Text = L.T("No AI tool has run a command yet."),
            Foreground = ElioColors.TextMuted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 4, 4, 0),
        };
        _scroll = new ScrollViewer { Content = new StackPanel { Children = { _empty, _rows }, Margin = new Thickness(10, 0, 10, 10) } };

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(_scroll);
        Content = layout;
        Arrange();
    }

    /// <summary>Whether there is nothing in the list.</summary>
    public bool IsEmpty => _cards.Count == 0;

    /// <summary>Whether the list can be folded away to its title. It is where something else needs the room.</summary>
    public bool Folds
    {
        get => _folds;
        set
        {
            _folds = value;
            Arrange();
        }
    }

    /// <summary>Whether the commands are shown while the list can be folded.</summary>
    public bool Unfolded
    {
        get => _unfolded;
        set
        {
            if (_unfolded == value) return;
            _unfolded = value;
            Arrange();
            Changed?.Invoke();
        }
    }

    private void Arrange()
    {
        _fold.IsVisible = _folds;
        _fold.Content = ElioStyle.Icon(_unfolded ? ElioStyle.IconChevronDown : ElioStyle.IconChevronRight, ElioColors.TextMuted, 12, 1.8);
        _scroll.IsVisible = !_folds || _unfolded;
        _title.Margin = new Thickness(_folds ? 0 : 4, 0, 0, 0);
        ShowTitle();
    }

    // Folded away, the list still says that something was added to it.
    private void ShowTitle()
    {
        _title.Text = _scroll.IsVisible || IsEmpty ? L.T("Commands run by AI tools") : $"{L.T("Commands run by AI tools")} ({_cards.Count})";
        if (_empty.IsVisible == IsEmpty) return;

        _empty.IsVisible = IsEmpty;
        _clear.IsVisible = !IsEmpty;
        Changed?.Invoke();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Forget();
        foreach (AiRun run in AiRuns.All) Show(run);
        AiRuns.Started += Show;
        AiRuns.Ended += Show;
        AiRuns.Cleared += Forget;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AiRuns.Started -= Show;
        AiRuns.Ended -= Show;
        AiRuns.Cleared -= Forget;
    }

    private void Forget()
    {
        _rows.Children.Clear();
        _cards.Clear();
        ShowTitle();
    }

    // Draws a command, or draws it again now that it has ended, and keeps the newest in view.
    private void Show(AiRun run)
    {
        Control content = Describe(run);
        if (_cards.TryGetValue(run.Id, out Border? card))
        {
            card.Child = content;
        }
        else
        {
            card = new Border
            {
                Background = ElioColors.Surface,
                BorderBrush = ElioColors.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
                Padding = new Thickness(10, 8),
                Child = content,
            };
            _cards[run.Id] = card;
            _rows.Children.Add(card);
            ShowTitle();
        }

        Dispatcher.UIThread.Post(_scroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private static StackPanel Describe(AiRun run)
    {
        bool running = run.Outcome is null;
        bool fine = run.Outcome == "exit 0";
        string state = running ? L.T("running…") : $"{run.Outcome} · {run.Duration.TotalSeconds:0.0} s";

        var rows = new StackPanel { Spacing = 6 };
        rows.Children.Add(new TextBlock
        {
            Text = $"{run.StartedUtc.ToLocalTime():T}  ·  {run.Server}  ·  {state}",
            FontSize = 12,
            Foreground = running ? ElioColors.Accent : fine ? ElioColors.TextMuted : ElioColors.Danger,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        rows.Children.Add(new SelectableTextBlock { Text = "$ " + run.Command, FontFamily = Mono, FontSize = 12.5, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap });

        if (run.Output.Length > 0) rows.Children.Add(Printed(run.Output, ElioColors.Text));
        if (run.Error.Length > 0) rows.Children.Add(Printed(run.Error, ElioColors.Danger));
        return rows;
    }

    // What a command printed, in a box that scrolls on its own once it is long, so one chatty command does not
    // push the rest away.
    private static Border Printed(string text, IBrush color)
    {
        var printed = new SelectableTextBlock { Text = text.TrimEnd('\n', '\r'), FontFamily = Mono, FontSize = 12, Foreground = color };
        var scroll = new ScrollViewer { MaxHeight = 220, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = printed };

        // The bar under long lines floats over the text, so it would lie on the last line. Room is left below
        // for it, but only where there is such a bar: a short answer keeps its even edges.
        void LeaveRoom() => printed.Margin = new Thickness(0, 0, 0, scroll.Extent.Width > scroll.Viewport.Width + 0.5 ? BarRoom : 0);
        scroll.GetObservable(ScrollViewer.ExtentProperty).Subscribe(new Listener<Size>(_ => LeaveRoom()));
        scroll.GetObservable(ScrollViewer.ViewportProperty).Subscribe(new Listener<Size>(_ => LeaveRoom()));

        return new Border { Background = ElioColors.Window, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6), Child = scroll };
    }

    private const double BarRoom = 14;

    private sealed class Listener<T>(Action<T> changed) : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value) => changed(value);
    }
}
