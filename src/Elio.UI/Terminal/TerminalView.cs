using Elio.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Elio.Terminal;
using SkiaSharp;
using System.Text.RegularExpressions;
using MouseButton = Elio.Terminal.MouseButton;

namespace Elio.UI.Terminal;

/// <summary>How a terminal looks and reacts.</summary>
/// <param name="FontFamily">A font installed on this computer, by name. Null is the one that comes with Elio.</param>
/// <param name="ScrollbackLines">How many lines of output a terminal opened from now on keeps to scroll back through.</param>
/// <param name="CursorShape">The cursor's shape while the program in the terminal has not asked for one of its own.</param>
/// <param name="CursorBlink">Whether that cursor blinks.</param>
/// <param name="BackgroundOpacity">How much of the terminal's own background is painted, from 0.3 to 1. Below 1, what is behind the window shows through it, where the window can do that.</param>
/// <param name="LineTimes">Whether the time each line was last written to stands beside it.</param>
/// <param name="LineNumbers">Whether the number of each line stands beside it.</param>
public sealed record TerminalAppearance(double FontSize, bool Ligatures, TerminalTheme Theme, bool CopyOnSelect, RightClickAction RightClick, IReadOnlyList<(Regex Pattern, uint Color)> Highlights, string? FontFamily = null, int ScrollbackLines = AppSettings.DefaultScrollbackLines, TerminalCursor CursorShape = TerminalCursor.Block, bool CursorBlink = false, double BackgroundOpacity = 1, bool LineTimes = false, bool LineNumbers = false)
{
    public bool HighlightText { get; init; }

    public static TerminalAppearance Default { get; } = new(14, true, TerminalTheme.Default, false, RightClickAction.ShowMenu, []);
}

/// <summary>Opens a connection for a terminal of the given size.</summary>
public delegate Task<ITerminalTransport> TerminalConnector(int columns, int rows, CancellationToken cancellationToken);

/// <summary>A terminal on screen: draws one session and passes it the keyboard and mouse.</summary>
public sealed class TerminalView : Control
{
    private const int WheelRowsPerNotch = 3;

    // How far a finger may wander and still have only tapped.
    private const double TapWander = 10;
    private const int ClipboardAttempts = 4;
    private static readonly TimeSpan ClipboardRetryDelay = TimeSpan.FromMilliseconds(60);
    private const int HiddenColumns = 120;
    private const int HiddenRows = 32;
    private static readonly TimeSpan HiddenConnectDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(530);

    // The scrollbar is drawn thin so it stays out of the text's way, and is easier to grab than it looks.
    private static readonly TimeSpan DragScrollInterval = TimeSpan.FromMilliseconds(40);
    private const double DragScrollStep = 30;
    private const int DragScrollMaxRows = 6;

    private const float ScrollbarWidth = 4;
    private const float ScrollbarMargin = 2;
    private const float ScrollbarMinLength = 24;
    private const double ScrollbarGrabWidth = 12;
    private const byte ScrollbarAlpha = 0x66;

    // With less room for text than this many columns, there is none for what stands beside the lines.
    private const int MinColumnsBesideGutter = 20;

    private readonly DispatcherTimer _blinkTimer;
    private TerminalRenderer? _renderer;
    private LineGutter? _gutter;
    private TerminalSession? _session;
    private TerminalConnector? _pendingConnect;
    private TerminalAppearance _appearance = TerminalAppearance.Default;
    private bool _cursorOn = true;
    private bool _selecting;
    private bool _scrolling;
    private TerminalMods _stickyMods;
    private int _animationScheduled;
    // The finger that scrolls or taps: the one that came down last, while it is down.
    private IPointer? _finger;
    private bool _touchMoved;
    private Point _touchFrom;

    // Asked for from the menu: the next finger selects instead of scrolling, and what it selects is copied.
    private bool _selectNextTouch;
    private bool _copyOnRelease;
    private double _touchY;
    private double _pinchScale = 1;
    private Point _dragPoint;
    private readonly DispatcherTimer _dragScrollTimer;
    private bool _mouseCaptured;
    private MouseButton _mouseButton;

    // Followed whether or not suggestions are on, so that turning them on does not have to wait for the next Enter.
    private readonly TypedLine _typed = new();
    private bool _suggestions;
    private bool _syntaxColors = true;
    private bool _unknownInRed;
    private int _syntaxVersion;
    private CommandIndex? _commands;

    // Written on the render thread, read on the UI thread.
    private volatile bool _cursorBlinks;

    // Where the cursor was at the last draw. Only the render thread uses them.
    private int _drawnCursorX = -1;
    private int _drawnCursorY = -1;

    public TerminalSession? Session => _session;

    public TerminalAppearance Appearance
    {
        get => _appearance;
        set
        {
            _appearance = value;
            _session?.SetTheme(value.Theme);
            _session?.SetCursorDefaults(value.CursorShape, value.CursorBlink);
            if (TopLevel.GetTopLevel(this) is not null) CreateRenderer();
            ApplySize();
            InvalidateVisual();
        }
    }

    /// <summary>Rows and columns the terminal currently shows. Null until the view is on screen.</summary>
    public (int Columns, int Rows)? GridSizeOnScreen => _renderer is null || Bounds.Width <= 0 ? null : GridSize(_renderer.Fonts);

    /// <summary>The size of one character cell. Empty until the view is on screen.</summary>
    public Size CellSize => _renderer is null ? default : new Size(_renderer.Fonts.CellWidth, _renderer.Fonts.CellHeight);

    public event Action<string>? ConnectFailed;

    public event Action? SessionEnded;

    /// <summary>Raised on the UI thread for a new session, before any of its output is read. Whoever listens to it misses nothing.</summary>
    public event Action<TerminalSession>? SessionStarted;

    /// <summary>Raised when the number of rows or columns may have changed.</summary>
    public event Action? GridChanged;

    /// <summary>Where typing goes when it should reach more than this terminal. Null means just this one.</summary>
    public Func<IEnumerable<TerminalSession>>? InputTargets { get; set; }

    /// <summary>Answers Zmodem transfers started from the server.</summary>
    public IZmodemHost? ZmodemHost { get; set; }

    /// <summary>
    /// The character set the server speaks when that is not UTF-8, by name. Null is UTF-8. Each connection takes
    /// what is here when it is made; see <see cref="TerminalSession.Charset"/>.
    /// </summary>
    public string? Charset { get; set; }

    /// <summary>Ctrl and Alt as pressed on the on-screen key row, waiting to apply to the next key.</summary>
    public TerminalMods StickyMods
    {
        get => _stickyMods;
        set
        {
            if (_stickyMods == value) return;
            _stickyMods = value;
            StickyModsChanged?.Invoke();
        }
    }

    public event Action? StickyModsChanged;

    /// <summary>
    /// Commands entered before, which the rest of a line is suggested from while <see cref="Suggestions"/>
    /// is on. Entering a command adds it. Several terminals can share one.
    /// </summary>
    public CommandHistory? History { get; set; }

    /// <summary>
    /// Whether to show, faintly after the cursor, the rest of the most recent command that starts with what
    /// has been typed. Right or End takes it, Ctrl+Right takes one word of it. Off unless turned on, and
    /// while it is off nothing is remembered and no key means anything other than what it always did.
    /// </summary>
    public bool Suggestions
    {
        get => _suggestions;
        set
        {
            if (_suggestions == value) return;
            _suggestions = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Whether the command being typed at a prompt is colored by what its parts are, as zsh-syntax-highlighting does it. It
    /// only paints over text the shell left in the default color, so a shell that colors the line itself is not painted over.
    /// </summary>
    public bool SyntaxColors
    {
        get => _syntaxColors;
        set
        {
            if (_syntaxColors == value) return;
            _syntaxColors = value;
            _syntaxVersion++;
            InvalidateVisual();
        }
    }

    /// <summary>Whether a command that is not on the path is shown in red. Aliases and functions are not on the path either.</summary>
    public bool UnknownInRed
    {
        get => _unknownInRed;
        set
        {
            if (_unknownInRed == value) return;
            _unknownInRed = value;
            _syntaxVersion++;
            InvalidateVisual();
        }
    }

    /// <summary>The commands that exist where this terminal's shell runs, to tell a command from something mistyped. Null when not known.</summary>
    public CommandIndex? Commands
    {
        get => _commands;
        set
        {
            _commands = value;
            _syntaxVersion++;
            InvalidateVisual();
        }
    }

    // The colors are the theme's own, so that the line looks as if the shell had colored it for this theme.
    private uint? ColorFor(HighlightKind kind)
    {
        uint[] ansi = _appearance.Theme.Ansi;
        if (ansi.Length < 16) return null;

        uint color = kind switch
        {
            HighlightKind.Command or HighlightKind.Builtin => ansi[2],
            HighlightKind.UnknownCommand or HighlightKind.Error => ansi[1],
            HighlightKind.Keyword or HighlightKind.Operator or HighlightKind.Redirect => ansi[5],
            HighlightKind.Option => ansi[6],
            HighlightKind.String => ansi[3],
            HighlightKind.Variable or HighlightKind.Assignment => ansi[4],
            HighlightKind.Comment => ansi[8],
            _ => 0,
        };

        // A color that cannot be told from the background would hide the text.
        return color == 0 || color == _appearance.Theme.Background ? null : color;
    }

    private CommandState Lookup(string word)
    {
        CommandState state = _commands?.Check(word) ?? CommandState.Unknown;
        return state == CommandState.Missing && !_unknownInRed ? CommandState.Unknown : state;
    }

    private IReadOnlyList<HighlightSpan> SpansOf(string line) => ShellHighlighter.Highlight(line, Lookup);

    // Where the line being typed starts, if there is one to color. A program that is running is not given colors.
    private InputHighlight? CurrentInput()
    {
        if (!_syntaxColors || HistoryPaused || _session is not TerminalSession session || session.AlternateScreen) return null;
        if (session.PromptMarksSeen && !session.CursorAtPrompt) return null;
        if (session.InputStartCell() is not (int column, int row)) return null;

        return new InputHighlight(column, row, SpansOf, ColorFor, _syntaxVersion);
    }

    // For a shell that does not mark its prompts: the first character of a line says where the line begins. That is kept
    // whether or not the line is colored, since it is also what keeps the cursor in sight while the line is edited.
    private void MarkLineStart(string text)
    {
        if (_session is not TerminalSession session || session.PromptMarksSeen || session.AlternateScreen) return;
        if (text.Length == 0 || text.Any(char.IsControl) || _typed is not { Known: true, Text.Length: 0 }) return;

        session.MarkInputStart();
    }

    /// <summary>Where this terminal's commands are entered, such as a host's id. Suggestions from the same place come first.</summary>
    public string? HistoryScope { get; set; }

    /// <summary>Set while something secret is being typed here, so that it is neither remembered nor completed.</summary>
    public bool HistoryPaused { get; set; }

    /// <summary>Sends a key that has no character, with any waiting Ctrl or Alt.</summary>
    public void PressKey(TerminalKey key)
    {
        TerminalMods mods = StickyMods;
        StickyMods = TerminalMods.None;
        _keyboard?.Break();
        if (!TakeSuggestion(key, mods)) Tap(key, mods);
        Focus();
    }

    private void Tap(TerminalKey key, TerminalMods mods)
    {
        bool sent = false;
        if (key is TerminalKey.Enter or TerminalKey.NumPadEnter) TrackKey(key, mods);
        ForEachTarget(session => sent |= session.SendKey(key, mods, 0, null));
        if (sent && key is not (TerminalKey.Enter or TerminalKey.NumPadEnter)) TrackKey(key, mods);

        // A key on screen is let go as soon as it is tapped, which a program that asked for releases is told.
        ForEachTarget(session => session.SendKey(key, mods, 0, null, TerminalKeyAction.Release));
    }

    private void Tap(Key key, int times)
    {
        for (int i = 0; i < times; i++) Tap(key switch { Key.Back => TerminalKey.Backspace, Key.Left => TerminalKey.ArrowLeft, _ => TerminalKey.ArrowRight }, TerminalMods.None);
    }

    /// <summary>
    /// The rest of the line being typed, as the history suggests it, or null. Nothing is suggested unless
    /// the line on screen ends with what the keys say was typed: that is what keeps a password from being
    /// completed, and a line the shell changed on its own from being guessed at.
    /// </summary>
    private string? SuggestedRest()
    {
        string[] choices = Choices();

        // A shell that completes the line itself draws its own idea where this one would go, and takes Right for it.
        // Then the list is still shown, but nothing in it is picked, or drawn into the line, until the user picks.
        bool shellsOwn = choices.Length > 0 && !_picked && _session?.HasTextAfterCursor() == true;
        Publish(choices, shellsOwn ? -1 : _choice);
        if (choices.Length == 0 || shellsOwn) return null;

        // Only a command that goes on from what is typed can be drawn after the cursor. The others are in the list.
        string typed = _typed.Text!;
        return choices[_choice].StartsWith(typed, StringComparison.Ordinal) ? choices[_choice][typed.Length..] : null;
    }

    private bool _picked;

    private const int MaxChoices = 8;
    private string[] _shownChoices = [];
    private int _shownChoice;
    private int _choice;
    private string? _choiceFor;

    /// <summary>The commands being offered for the line that is being typed, the likeliest first. Empty when there are none.</summary>
    public IReadOnlyList<string> SuggestionChoices => _shownChoices;

    /// <summary>Which of them Right or End would take, or -1 while none is picked.</summary>
    public int SuggestionChoice => _shownChoice;

    /// <summary>Raised when the commands on offer, or the one picked among them, change.</summary>
    public event Action? SuggestionsChanged;

    /// <summary>Just under the cursor, where a list of the choices belongs. Null when there is no terminal.</summary>
    public Point? SuggestionAnchor => _session?.CursorCell() is (int column, int row)
        ? new Point(TextLeft + (column * CellSize.Width), (row + 1) * CellSize.Height)
        : null;

    private string[] Choices()
    {
        if (!_suggestions || HistoryPaused || History is not CommandHistory history || _session is not TerminalSession session) return [];
        if (_typed.Text is not { Length: > 0 } typed) return [];
        if (session.AlternateScreen || (session.PromptMarksSeen && !session.CursorAtPrompt)) return [];
        if (!TypedLine.Echoed(typed, session.TextBeforeCursor(), settled: true)) return [];

        // A choice made for one stretch of typing does not carry over to the next.
        if (_choiceFor != typed)
        {
            _choiceFor = typed;
            _choice = 0;
            _picked = false;
        }

        string[] found = [.. history.Matches(typed, HistoryScope, MaxChoices)];
        if (_choice >= found.Length) _choice = 0;
        return found;
    }

    // Called while drawing, so whoever shows the list is told afterwards rather than in the middle of it.
    private void Publish(string[] choices, int picked = -1)
    {
        if (_shownChoice == picked && choices.AsSpan().SequenceEqual(_shownChoices)) return;

        _shownChoices = choices;
        _shownChoice = picked;
        Dispatcher.UIThread.Post(() => SuggestionsChanged?.Invoke());
    }

    private string? NoSuggestion()
    {
        Publish([]);
        return null;
    }

    /// <summary>Takes one of the commands on offer, as if Right had been pressed with it picked.</summary>
    public void AcceptSuggestion(int index)
    {
        if (index < 0 || index >= _shownChoices.Length) return;

        _choice = index;
        _picked = true;
        TakeSuggestion(TerminalKey.End, TerminalMods.None);
        Focus();
    }

    /// <summary>Right or End takes the whole suggestion, and Right with Ctrl or Alt its next word. Without a suggestion they are ordinary keys.</summary>
    private bool TakeSuggestion(TerminalKey key, TerminalMods mods)
    {
        if (!_suggestions) return false;

        // Alt with Up or Down walks through the commands on offer. Without a list they are the keys they always were.
        if (mods == TerminalMods.Alt && key is TerminalKey.ArrowDown or TerminalKey.ArrowUp && _shownChoices.Length > 0 && Choices() is { Length: > 0 } offered)
        {
            // The first press picks the first one, where none was picked yet.
            if (_shownChoice < 0) _choice = key == TerminalKey.ArrowDown ? 0 : offered.Length - 1;
            else _choice = (_choice + (key == TerminalKey.ArrowDown ? 1 : offered.Length - 1)) % offered.Length;

            _picked = true;
            Publish(offered, _choice);
            InvalidateVisual();
            return true;
        }

        bool whole = mods == TerminalMods.None && key is TerminalKey.ArrowRight or TerminalKey.End;
        bool word = key == TerminalKey.ArrowRight && mods is TerminalMods.Control or TerminalMods.Alt;
        if (!whole && !word) return false;

        string[] choices = Choices();
        if (choices.Length == 0 || _typed.Text is not string typed) return false;
        if (!_picked && _session?.HasTextAfterCursor() == true) return false;

        string suggestion = choices[_choice];
        if (!suggestion.StartsWith(typed, StringComparison.Ordinal))
        {
            // A command found by a word from its middle replaces the line: what was typed is rubbed out, one
            // backspace for each character, and the command written in its place. That works in every shell.
            if (word) return false;

            _typed.Replace(suggestion);
            string replacement = new string('\x7f', typed.Length) + suggestion;
            ForEachTarget(session => session.SendText(replacement));
            InvalidateVisual();
            return true;
        }

        string taken = word ? _typed.AcceptWord(suggestion) : _typed.Accept(suggestion);
        if (taken.Length == 0) return false;

        ForEachTarget(session => session.SendText(taken));
        InvalidateVisual();
        return true;
    }

    /// <summary>Follows text on its way to the shell, to know what line is being typed.</summary>
    private void TrackText(string text)
    {
        if (_session?.AlternateScreen != false)
        {
            // A full-screen program is not being typed a command line.
            _typed.Invalidate();
            return;
        }

        string line = text.EndsWith('\r') || text.EndsWith('\n') ? text[..^1] : text;
        if (text is "\u0003" or "\u0015")
        {
            _typed.Reset();

            // Ctrl+C gives a new prompt, and the line it left is no longer one being typed. Ctrl+U clears the line in place.
            if (text == "\u0003") _session?.ClearInputStart();
        }
        else
        {
            MarkLineStart(line);
            _typed.Type(line);
            if (line.Length != text.Length) EnterPressed();
        }

        if (_suggestions) InvalidateVisual();
    }

    /// <summary>Follows pasted text. A new line in it is not Enter: the shell may be holding the whole paste for editing.</summary>
    private void TrackPaste(string text)
    {
        _keyboard?.Break();
        if (_session?.AlternateScreen != false)
        {
            _typed.Invalidate();
        }
        else
        {
            MarkLineStart(text);
            _typed.Type(text);
        }

        if (_suggestions) InvalidateVisual();
    }

    /// <summary>Follows a key on its way to the shell. Anything that is not typing makes the line unknown until the next Enter.</summary>
    private void TrackKey(TerminalKey key, TerminalMods mods)
    {
        if (_session?.AlternateScreen != false)
        {
            _typed.Invalidate();
            return;
        }

        switch (key)
        {
            case TerminalKey.Enter or TerminalKey.NumPadEnter when mods == TerminalMods.None:
                EnterPressed();
                break;
            case TerminalKey.Backspace when mods is TerminalMods.None or TerminalMods.Shift:
                _typed.Backspace();
                break;

            // Ctrl+C and Ctrl+U leave a shell with an empty line, which is as good as known.
            case TerminalKey.C or TerminalKey.U when mods == TerminalMods.Control:
                _typed.Reset();
                if (key == TerminalKey.C) _session?.ClearInputStart();
                break;
            default:
                _typed.Invalidate();
                break;
        }

        if (_suggestions) InvalidateVisual();
    }

    /// <summary>Called before Enter is sent, while the line is still on the cursor's row.</summary>
    private void EnterPressed()
    {
        _session?.ClearInputStart();
        string? line = _typed.Enter();
        if (line is not null && _commands is CommandIndex commands && line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) is [{ Length: > 0 } first, ..] && first.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+'))
        {
            // What was run is a command that exists, whether or not it is on the path: an alias, say.
            commands.Add(first);
        }

        if (line is null || !_suggestions || HistoryPaused || History is not CommandHistory history || _session is not TerminalSession session) return;

        // With a shell that marks its prompts, a line typed anywhere else is an answer to some program.
        if (session.PromptMarksSeen && !session.CursorAtPrompt) return;

        // A line the shell does not show is a password, or not the line the keys suggest.
        if (TypedLine.Echoed(line, session.TextBeforeCursor(), settled: false)) history.Add(line, HistoryScope);
    }

    /// <summary>Types a character that has a key of its own on the screen.</summary>
    public void TapText(string text)
    {
        _keyboard?.Break();
        EnterText(text);
    }

    // Sends typed text, turning it into the control or escape sequence a waiting Ctrl or Alt asks for.
    private void TypeWithSticky(string text)
    {
        TerminalMods mods = StickyMods;
        StickyMods = TerminalMods.None;

        // Ctrl with a letter is that letter's control code; Alt puts an escape in front.
        if (mods.HasFlag(TerminalMods.Control) && text.Length == 1 && text[0] is >= '@' and <= '~') text = ((char)(text[0] & 0x1F)).ToString();
        if (mods.HasFlag(TerminalMods.Alt)) text = "\u001b" + text;
        TrackText(text);
        ForEachTarget(session => session.SendText(text));
    }

    /// <summary>Two fingers moved apart or together by this factor, asking for larger or smaller text.</summary>
    public event Action<double>? ZoomRequested;

    /// <summary>A web address in the output was clicked with Ctrl held.</summary>
    public event Action<Uri>? LinkRequested;

    /// <summary>
    /// How to write a dropped file's path for the shell in this terminal, so that the shell takes it as a name and
    /// runs nothing in it. Gives null for a path that shell has no safe way of writing.
    /// </summary>
    public Func<string, string?> QuotePath { get; set; } = ShellQuote.Posix;

    /// <summary>Asked before pasting text that would run as soon as it arrives.</summary>
    public Func<string, Task<bool>>? ConfirmPaste { get; set; }

    /// <summary>
    /// Takes files that were pasted or dropped here. The programs in a terminal can be on another computer, where the path a
    /// file has on this one leads nowhere. Without it that path is entered.
    /// </summary>
    internal Func<IReadOnlyList<IStorageItem>, Task>? FilesPasted { get; set; }

    /// <summary>Takes a picture that was on the clipboard. A terminal has no way to be given one other than as a file.</summary>
    internal Func<Bitmap, Task>? PicturePasted { get; set; }

    public TerminalView() : this(AppServices.MobileLayout)
    {
    }

    internal TerminalView(bool phone)
    {
        // A terminal grid runs left to right whatever language the rest of the app is in.
        FlowDirection = FlowDirection.LeftToRight;

        Focusable = true;
        FocusAdorner = null;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        // Dragging a selection past the top or bottom edge keeps moving through the history.
        _dragScrollTimer = new DispatcherTimer { Interval = DragScrollInterval };
        _dragScrollTimer.Tick += (_, _) => ScrollWhileDragging();

        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, (_, e) => e.DragEffects = _session is not null && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        DragDrop.AddDropHandler(this, OnFilesDropped);
        SeeThrough.Follow(this, MatchBackgroundToWindow);

        // What makes a phone bring its keyboard up when the terminal is tapped.
        if (phone)
        {
            var client = _keyboard = new PhoneKeyboard(this, EnterFromKeyboard, Tap);
            AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = client);
        }
        else
        {
            // Without a client, Avalonia turns the window's input method off when the focus comes here from a text box,
            // and on Linux and a Mac never turns it on, so Chinese, Japanese and Korean cannot be typed, nor an accent
            // put on a letter on a Mac. A Mac would then also offer accents for a held key: see MacKeyRepeat.
            var client = _composer = new CompositionClient(this);
            AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = client);
            _waitingKeysTimer = new DispatcherTimer { Interval = LongestWaitForComposedText };
            _waitingKeysTimer.Tick += (_, _) => SendWaitingKeys();
        }

        // On a touch screen two fingers resize the text. The size is applied once they lift.
        GestureRecognizers.Add(new PinchGestureRecognizer());
        AddHandler(InputElement.PinchEvent, (_, e) => _pinchScale = e.Scale);
        AddHandler(InputElement.PinchEndedEvent, (_, _) =>
        {
            if (Math.Abs(_pinchScale - 1) > 0.05) ZoomRequested?.Invoke(_pinchScale);
            _pinchScale = 1;
        });

        _blinkTimer = new DispatcherTimer { Interval = BlinkInterval };
        _blinkTimer.Tick += (_, _) =>
        {
            if (!_cursorBlinks) return;
            _cursorOn = !_cursorOn;
            InvalidateVisual();
        };
    }

    /// <summary>Connects once the size of the terminal is known, so the shell starts at the right size.</summary>
    public void Connect(TerminalConnector connector)
    {
        _pendingConnect = connector;
        TryStartConnect();

        // A view in a background tab has no size yet. It connects anyway and is resized when first shown.
        DispatcherTimer.RunOnce(ConnectWithoutSize, HiddenConnectDelay);
    }

    private (int Columns, int Rows) GridSize(TerminalFonts fonts) =>
        (Math.Max(2, (int)((Bounds.Width - TextLeft) / fonts.CellWidth)), Math.Max(1, (int)(Bounds.Height / fonts.CellHeight)));

    /// <summary>What is drawn beside the lines, if that is wanted and there is room for it.</summary>
    private LineGutter? Gutter =>
        _gutter is LineGutter gutter && Bounds.Width >= gutter.Width + (MinColumnsBesideGutter * _renderer!.Fonts.CellWidth) ? gutter : null;

    /// <summary>How far from the left edge the text begins.</summary>
    private double TextLeft => Gutter?.Width ?? 0;

    /// <summary>A point of this view as one of the text in it. What is beside the lines counts as their beginning.</summary>
    private Point InText(Point point) => point.WithX(Math.Max(0, point.X - TextLeft));

    private TerminalPixels Pixels()
    {
        TerminalFonts fonts = _renderer!.Fonts;
        return new TerminalPixels(
            (int)((Bounds.Width - TextLeft) * fonts.Scale),
            (int)(Bounds.Height * fonts.Scale),
            (int)(fonts.CellWidth * fonts.Scale),
            (int)(fonts.CellHeight * fonts.Scale));
    }

    private void ConnectWithoutSize()
    {
        if (_pendingConnect is not TerminalConnector connector) return;
        _pendingConnect = null;
        _ = RunConnectAsync(connector, (HiddenColumns, HiddenRows));
    }

    private void TryStartConnect()
    {
        if (_pendingConnect is null || _renderer is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        TerminalConnector connector = _pendingConnect;
        _pendingConnect = null;
        _ = RunConnectAsync(connector, GridSize(_renderer.Fonts));
    }

    private async Task RunConnectAsync(TerminalConnector connector, (int Columns, int Rows) size)
    {
        try
        {
            ITerminalTransport transport = await connector(size.Columns, size.Rows, CancellationToken.None);
            var session = new TerminalSession(transport, size.Columns, size.Rows, _appearance.Theme, Math.Clamp(_appearance.ScrollbackLines, AppSettings.MinScrollbackLines, AppSettings.MaxScrollbackLines));
            session.Changed += () => Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
            session.Ended += () => Dispatcher.UIThread.Post(() =>
            {
                // A session replaced by a reconnect has nothing left to report.
                if (_session == session) SessionEnded?.Invoke();
            });
            session.ZmodemHost = ZmodemHost;
            session.Charset = Charset;
            session.SetCursorDefaults(_appearance.CursorShape, _appearance.CursorBlink);
            _session = session;
            _typed.Reset();
            ApplySize();
            InvalidateVisual();

            // A whole login can be there already, and nothing more comes until something is typed.
            SessionStarted?.Invoke(session);
            if (_session == session) session.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConnectFailed?.Invoke(ErrorText.Of(ex));
        }
    }

    /// <summary>Ends the connection. Safe to call more than once.</summary>
    public async Task CloseAsync()
    {
        _blinkTimer.Stop();
        TerminalSession? session = _session;
        _session = null;
        if (session is not null) await session.DisposeAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // A view moving to another window or tab starts empty, so it asks for the whole screen once.
        CreateRenderer();
        TryStartConnect();
        InvalidateVisual();
    }

    private void CreateRenderer()
    {
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _renderer = new TerminalRenderer(TerminalFonts.For(scale, _appearance.FontSize, _appearance.FontFamily), _appearance.Ligatures, _appearance.Highlights,
            _appearance.Theme.SelectionBackground, _appearance.HighlightText, _appearance.Theme.Foreground);
        _renderer.BackgroundAlpha = (float)SeeThrough.AlphaFor(this, _appearance.BackgroundOpacity);
        _gutter = _appearance.LineTimes || _appearance.LineNumbers ? new LineGutter(_renderer.Fonts, _appearance.LineTimes, _appearance.LineNumbers) : null;
    }

    // Only some windows can show what is behind them, and a window can stop being one of them while it is open.
    private void MatchBackgroundToWindow()
    {
        if (_renderer is null) return;

        float alpha = (float)SeeThrough.AlphaFor(this, _appearance.BackgroundOpacity);
        if (alpha == _renderer.BackgroundAlpha) return;

        _renderer.BackgroundAlpha = alpha;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _blinkTimer.Stop();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        TryStartConnect();
        ApplySize();
    }

    private void ApplySize()
    {
        if (_session is null || _renderer is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var (columns, rows) = GridSize(_renderer.Fonts);
        TerminalPixels pixels = Pixels();
        _session.Resize(columns, rows, pixels.CellWidth, pixels.CellHeight);
        GridChanged?.Invoke();
    }

    public override void Render(DrawingContext context) =>
        context.Custom(new DrawOperation(this, new Rect(Bounds.Size), IsFocused, _cursorOn, IsFocused && _composition is null ? SuggestedRest() : NoSuggestion(), CurrentInput(), _session?.TypingAtPrompt == true, _composition, Gutter));

    /// <summary>
    /// What lets an input method for Chinese, Japanese or Korean write into the terminal. It says where the cursor is,
    /// so that the list of candidates opens beside it, and passes on what is being composed, for the terminal to draw.
    /// The finished text arrives as any other text does.
    /// </summary>
    private sealed class CompositionClient(TerminalView owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;

        public override bool SupportsPreedit => true;

        public override bool SupportsSurroundingText => false;

        public override string SurroundingText => string.Empty;

        public override Rect CursorRectangle
        {
            get
            {
                Size cell = owner.CellSize;
                return new Rect(owner.TextLeft + (owner._cursorCell.Column * cell.Width), owner._cursorCell.Row * cell.Height, cell.Width, cell.Height);
            }
        }

        public override TextSelection Selection
        {
            get => default;
            set { }
        }

        public void CursorMoved() => RaiseCursorRectangleChanged();

        // This is the one a Mac calls: it does not say where the cursor is.
        public override void SetPreeditText(string? preeditText) => SetPreeditText(preeditText, null);

        public override void SetPreeditText(string? preeditText, int? cursorPos)
        {
            Composition? composition = string.IsNullOrEmpty(preeditText) ? null : new Composition(preeditText, cursorPos ?? preeditText.Length);
            if (composition == owner._composition) return;

            bool starts = owner._composition is null;
            owner._composition = composition;
            if (composition is null) owner._compositionEnded = Environment.TickCount64;

            if (starts)
            {
                // It is drawn at the cursor, which is out of sight while the view is back in the history.
                owner._session?.JumpToBottom();

                // The text can have been resized since the cursor last moved.
                CursorMoved();
            }

            owner.InvalidateVisual();
        }
    }

    private CompositionClient? _composer;

    // What the input method is composing, and the cell of the cursor as it was last drawn. Only the UI thread uses them.
    private Composition? _composition;
    private long? _compositionEnded;
    private (int Column, int Row) _cursorCell;

    // Called on the render thread. One wake-up is enough however many frames ask for it.
    private void ScheduleAnimationFrame(TimeSpan wait)
    {
        if (Interlocked.Exchange(ref _animationScheduled, 1) != 0) return;

        Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(() =>
        {
            Volatile.Write(ref _animationScheduled, 0);
            if (_session is not null && TopLevel.GetTopLevel(this) is not null) InvalidateVisual();
        }, wait));
    }

    private sealed class DrawOperation(TerminalView owner, Rect bounds, bool focused, bool cursorOn, string? ghost, InputHighlight? input, bool typingAtPrompt, Composition? composition, LineGutter? gutter) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public bool HitTest(Point p) => bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (owner._session is not TerminalSession session || owner._renderer is not TerminalRenderer renderer) return;
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not ISkiaSharpApiLeaseFeature feature) return;

            using ISkiaSharpApiLease lease = feature.Lease();
            if (renderer.Draw(lease.SkCanvas, session, (float)bounds.Width, (float)bounds.Height, focused, cursorOn, ghost, input, typingAtPrompt, composition, gutter) is not TerminalFrame frame) return;

            owner._cursorBlinks = frame.CursorBlinking;

            // A cursor that has just moved starts its blink over, lit, so the eye can follow it. The server moves it
            // some time after the key that asked for it, by however long the way there and back takes.
            if (frame.CursorX != owner._drawnCursorX || frame.CursorY != owner._drawnCursorY)
            {
                owner._drawnCursorX = frame.CursorX;
                owner._drawnCursorY = frame.CursorY;
                if (frame.CursorBlinking) Dispatcher.UIThread.Post(owner.RestartBlink);
                if (owner._composer is CompositionClient composer)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        owner._cursorCell = (frame.CursorX, frame.CursorY);
                        composer.CursorMoved();
                    });
                }
            }

            if (renderer.NextAnimation is TimeSpan wait) owner.ScheduleAnimationFrame(wait);
            DrawScrollbar(lease.SkCanvas, session.ScrollPosition, frame.Foreground);
        }

        // Shown only while there is history to move through. A full-screen program has none.
        private void DrawScrollbar(SKCanvas canvas, ScrollPosition position, uint color)
        {
            if (!position.HasHistory) return;

            float track = (float)bounds.Height - (2 * ScrollbarMargin);
            float length = Math.Max(ScrollbarMinLength, track * position.Visible / position.Total);
            float top = ScrollbarMargin + ((track - length) * position.Offset / (position.Total - position.Visible));
            float left = (float)bounds.Width - ScrollbarWidth - ScrollbarMargin;

            using var paint = new SKPaint { Color = new SKColor((byte)(color >> 16), (byte)(color >> 8), (byte)color, ScrollbarAlpha), IsAntialias = true };
            canvas.DrawRoundRect(left, top, ScrollbarWidth, length, ScrollbarWidth / 2, ScrollbarWidth / 2, paint);
        }
    }

    private void OnFilesDropped(object? sender, DragEventArgs e)
    {
        if (_session is null || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;

        e.Handled = true;
        _ = PasteFilesAsync(items);
        Focus();
    }

    private Task PasteFilesAsync(IReadOnlyList<IStorageItem> items)
    {
        if (FilesPasted is not null) return FilesPasted(items);

        EnterPaths(items.Select(i => i.TryGetLocalPath()).OfType<string>());
        return Task.CompletedTask;
    }

    /// <summary>Enters the paths of files on this computer, each written so that the shell here takes it as a name.</summary>
    /// <returns>
    /// False where one of them cannot be written safely for this shell. Then none is: with the others alone the command line
    /// would look complete and not be.
    /// </returns>
    internal bool EnterPaths(IEnumerable<string> paths)
    {
        // On Linux and a Mac a name can hold a line break or an escape character, and what stands after one would be read as
        // typed by the user.
        var quoted = paths.Select(p => p.Any(char.IsControl) ? null : QuotePath(p)).ToList();
        if (quoted.Count == 0 || quoted.Contains(null)) return false;

        string text = string.Join(' ', quoted) + " ";
        RestartBlink();
        TrackPaste(text);
        ForEachTarget(session => session.Paste(text));
        return true;
    }

    /// <summary>
    /// Enters paths on a server, as they were written for its shell, in this terminal alone: a file that was sent to one
    /// server is not on the others that typing may reach.
    /// </summary>
    /// <remarks>
    /// Pasted and not typed, here as in <see cref="EnterPaths"/>. For a shell that makes no difference, since a path is one
    /// line. A program that takes pictures, as AI tools do, looks for a path in what is pasted.
    /// </remarks>
    internal void EnterServerPaths(string paths)
    {
        RestartBlink();
        TrackPaste(paths + " ");
        _session?.Paste(paths + " ");
    }

    private Uri? LinkAt(Point point)
    {
        if (point.X < TextLeft) return null;
        var (column, row) = CellAt(point);

        // A link the program marked as one (OSC 8) comes first; it may sit on text that is not an address at all.
        if (TerminalLinks.FromHyperlink(_session!.HyperlinkAt(column, row)) is Uri marked) return marked;
        return _session.RowCells(row) is string[] cells ? TerminalLinks.At(cells, column) : null;
    }

    private void ScrollWhileDragging()
    {
        if (!_selecting || _session is null || _renderer is null)
        {
            _dragScrollTimer.Stop();
            return;
        }

        // The further past the edge, the faster it goes.
        double past = _dragPoint.Y < 0 ? _dragPoint.Y : _dragPoint.Y - Bounds.Height;
        int rows = Math.Clamp((int)(past / DragScrollStep) + Math.Sign(past), -DragScrollMaxRows, DragScrollMaxRows);
        _session.Scroll(rows);
        UpdateSelection(SelectionPhase.Drag, new Point(Math.Clamp(_dragPoint.X, 0, Bounds.Width - 1), Math.Clamp(_dragPoint.Y, 0, Bounds.Height - 1)));
    }

    /// <summary>Moves through the history so that the scrollbar's middle sits under the pointer.</summary>
    private void ScrollToPointer(Point point)
    {
        ScrollPosition position = _session!.ScrollPosition;
        if (!position.HasHistory || Bounds.Height <= 0) return;

        double middle = Math.Clamp(point.Y / Bounds.Height, 0, 1) * position.Total;
        _session.ScrollToRow((long)Math.Clamp(middle - (position.Visible / 2.0), 0, position.Total - position.Visible));
    }

    private (int Column, int Row) CellAt(Point point)
    {
        TerminalFonts fonts = _renderer!.Fonts;
        var (columns, rows) = GridSize(fonts);
        return (Math.Clamp((int)(InText(point).X / fonts.CellWidth), 0, columns - 1), Math.Clamp((int)(point.Y / fonts.CellHeight), 0, rows - 1));
    }

    private void UpdateSelection(SelectionPhase phase, Point point)
    {
        var (column, row) = CellAt(point);
        point = InText(point);
        double scale = _renderer!.Fonts.Scale;
        _session!.UpdateSelection(phase, column, row, point.X * scale, point.Y * scale, Pixels(), GridSize(_renderer.Fonts).Columns);
    }

    private void ReportMouse(MouseAction action, MouseButton button, KeyModifiers modifiers, Point point, bool anyPressed)
    {
        double scale = _renderer!.Fonts.Scale;
        point = InText(point);
        _session!.SendMouse(action, button, KeyMap.Mods(modifiers), (float)(point.X * scale), (float)(point.Y * scale), Pixels(), anyPressed);
    }

    private static MouseButton ButtonOf(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => MouseButton.Left,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => MouseButton.Right,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => MouseButton.Middle,
        _ => MouseButton.None,
    };

    private readonly PhoneKeyboard? _keyboard;

    /// <summary>Whether this is a phone, where typing needs the on-screen keyboard brought up.</summary>
    public bool HasScreenKeyboard => _keyboard is not null;

    /// <summary>Brings the phone's keyboard up for this terminal, or puts it away if it is up.</summary>
    public void ToggleKeyboard()
    {
        if (_keyboard is null || TopLevel.GetTopLevel(this) is not { } top) return;

        if (IsFocused && top.InputPane?.State == Avalonia.Controls.Platform.InputPaneState.Open)
        {
            // The keyboard follows the focus, so letting go of it is what sends the keyboard away.
            top.FocusManager?.Focus(null);
            return;
        }

        Focus();
        _keyboard.Show();
    }

    /// <summary>For a phone, where a finger otherwise only scrolls.</summary>
    public void SelectWithNextTouch() => _selectNextTouch = true;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (_session is null || _renderer is null) return;

        PointerPoint point = e.GetCurrentPoint(this);

        if (e.Pointer.Type == PointerType.Touch && _selectNextTouch)
        {
            _selectNextTouch = false;
            _selecting = _copyOnRelease = true;
            e.Pointer.Capture(this);
            UpdateSelection(SelectionPhase.Press, point.Position);
            e.Handled = true;
            return;
        }

        // A finger scrolls rather than selects, as it does everywhere else on a phone, also in a program that takes
        // the mouse: what such a program gets from a finger is the wheel, and a click where it only tapped.
        if (e.Pointer.Type == PointerType.Touch)
        {
            // With another finger still down this is not a tap, as when two pinch.
            _touchMoved = _finger is not null && _finger != e.Pointer && _finger.Captured == this;
            _finger = e.Pointer;
            _touchY = point.Position.Y;
            _touchFrom = point.Position;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        MouseButton button = ButtonOf(point.Properties.PointerUpdateKind);

        if (button == MouseButton.Left && e.KeyModifiers.HasFlag(KeyModifiers.Control) && LinkAt(point.Position) is Uri link)
        {
            LinkRequested?.Invoke(link);
            e.Handled = true;
            return;
        }

        // The right button has its own rules, because a program that holds the mouse, Shift and a selection all change
        // what it does. The other buttons only care about the program and Shift.
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool tracking = _session.MouseTracking;
        string? selected = button == MouseButton.Right && _appearance.RightClick == RightClickAction.CopyOrPaste && (!tracking || shift)
            ? _session.SelectedText() : null;
        RightClickOutcome? right = button == MouseButton.Right
            ? RightClickRules.Decide(_appearance.RightClick, tracking, shift, selected is { Length: > 0 })
            : null;

        // Shift keeps selection available inside programs that take over the mouse.
        if (right is { } outcome ? outcome == RightClickOutcome.ReportToProgram : tracking && !shift)
        {
            _mouseButton = button;
            _mouseCaptured = true;

            // A click the program gets can put its cursor anywhere.
            _typed.Invalidate();
            e.Pointer.Capture(this);
            ReportMouse(MouseAction.Press, button, e.KeyModifiers, point.Position, anyPressed: true);
            e.Handled = true;
            return;
        }

        if (right == RightClickOutcome.Paste)
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }

        if (right == RightClickOutcome.CopyAndClear && selected is not null)
        {
            _ = CopyAndClearAsync(_session, selected);
            e.Handled = true;
            return;
        }

        if (button == MouseButton.Middle)
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }

        if (button != MouseButton.Left) return;

        if (point.Position.X >= Bounds.Width - ScrollbarGrabWidth && _session.ScrollPosition.HasHistory)
        {
            _scrolling = true;
            e.Pointer.Capture(this);
            ScrollToPointer(point.Position);
            e.Handled = true;
            return;
        }

        _selecting = true;
        e.Pointer.Capture(this);
        UpdateSelection(SelectionPhase.Press, point.Position);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_session is null || _renderer is null) return;

        Point position = e.GetPosition(this);
        if (e.Pointer.Type == PointerType.Touch && !_selecting)
        {
            if (e.Pointer != _finger) return;

            if (Math.Abs(position.X - _touchFrom.X) > TapWander || Math.Abs(position.Y - _touchFrom.Y) > TapWander) _touchMoved = true;

            int rows = (int)((_touchY - position.Y) / _renderer.Fonts.CellHeight);
            if (rows == 0) return;

            _touchMoved = true;
            _touchY -= rows * _renderer.Fonts.CellHeight;
            ScrollByFinger(rows, e.KeyModifiers, position);
            return;
        }

        if (_scrolling)
        {
            ScrollToPointer(position);
            return;
        }

        if (_selecting)
        {
            _dragPoint = position;
            bool outside = position.Y < 0 || position.Y > Bounds.Height;
            if (outside && !_dragScrollTimer.IsEnabled && !_session.AlternateScreen) _dragScrollTimer.Start();
            else if (!outside) _dragScrollTimer.Stop();

            UpdateSelection(SelectionPhase.Drag, position);
            return;
        }

        if (_mouseCaptured) ReportMouse(MouseAction.Motion, _mouseButton, e.KeyModifiers, position, anyPressed: true);
        else if (_session.MouseTracking) ReportMouse(MouseAction.Motion, MouseButton.None, e.KeyModifiers, position, anyPressed: false);

        ShowWhatIsUnderPointer(position, e.KeyModifiers);
    }

    private (StandardCursorType Pointer, string? Tip) _hovered = (StandardCursorType.Ibeam, null);

    // With Ctrl held, a link shows the hand and says where it goes. A program can put an OSC 8 link on any text, so
    // the address is shown before it is clicked, not only after. Beside the lines there is no room for the day one was
    // written, so that is shown to a pointer that rests there.
    private void ShowWhatIsUnderPointer(Point position, KeyModifiers modifiers)
    {
        (StandardCursorType Pointer, string? Tip) now = (StandardCursorType.Ibeam, null);
        if (Gutter is LineGutter gutter && position.X < gutter.Width)
            now = (StandardCursorType.Arrow, gutter.WrittenAt(CellAt(position).Row) is DateTime written ? $"{written.ToLocalTime():F}" : null);
        else if (modifiers.HasFlag(KeyModifiers.Control) && LinkAt(position) is Uri link)
            now = (StandardCursorType.Hand, link.AbsoluteUri);

        if (now == _hovered) return;

        if (now.Pointer != _hovered.Pointer) Cursor = new Cursor(now.Pointer);
        _hovered = now;
        ToolTip.SetTip(this, now.Tip);
        ToolTip.SetIsOpen(this, now.Pointer == StandardCursorType.Hand);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        // A right click that pasted, copied, or that went to the program, is used up and must not also open the menu. The
        // base class is what opens it, so it has to be told first. With the menu choice and Shift held over a program
        // that has the mouse, nothing was captured, so the menu still opens.
        if (e.InitialPressMouseButton == Avalonia.Input.MouseButton.Right && (_appearance.RightClick != RightClickAction.ShowMenu || _mouseCaptured)) e.Handled = true;
        base.OnPointerReleased(e);
        if (_session is null || _renderer is null) return;

        Point position = e.GetPosition(this);
        if (e.Pointer.Type == PointerType.Touch && !_selecting)
        {
            bool tapped = e.Pointer == _finger && !_touchMoved;
            if (e.Pointer == _finger) _finger = null;
            e.Pointer.Capture(null);

            // A finger held down has opened the menu, and was no tap.
            if (tapped && ContextMenu?.IsOpen != true) Tap(position, e.KeyModifiers);
        }
        else if (_scrolling)
        {
            _scrolling = false;
            e.Pointer.Capture(null);
        }
        else if (_selecting)
        {
            _selecting = false;
            _dragScrollTimer.Stop();
            e.Pointer.Capture(null);
            UpdateSelection(SelectionPhase.Release, position);
            if (_appearance.CopyOnSelect || _copyOnRelease) _ = CopyAsync();
            _copyOnRelease = false;
        }
        else if (_mouseCaptured)
        {
            _mouseCaptured = false;
            e.Pointer.Capture(null);
            ReportMouse(MouseAction.Release, _mouseButton, e.KeyModifiers, position, anyPressed: false);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        // Taken for a gesture, of this view or of the system: what comes of it is no tap.
        if (e.Pointer == _finger) _finger = null;
    }

    // What the wheel does, a row for each row the finger went.
    private void ScrollByFinger(int rows, KeyModifiers modifiers, Point position)
    {
        if (_session!.MouseTracking)
        {
            for (int i = 0; i < Math.Abs(rows); i++) ReportMouse(MouseAction.Press, rows < 0 ? MouseButton.WheelUp : MouseButton.WheelDown, modifiers, position, anyPressed: false);
        }
        else if (_session.AlternateScreen)
        {
            for (int i = 0; i < Math.Abs(rows); i++) _session.SendKey(rows < 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown, TerminalMods.None, 0, null);
        }
        else
        {
            _session.Scroll(rows);
        }
    }

    // A program that takes the mouse gets a click. Otherwise a tap may have been on a link.
    private void Tap(Point position, KeyModifiers modifiers)
    {
        if (_session!.MouseTracking)
        {
            _typed.Invalidate();
            ReportMouse(MouseAction.Press, MouseButton.Left, modifiers, position, anyPressed: true);
            ReportMouse(MouseAction.Release, MouseButton.Left, modifiers, position, anyPressed: false);
        }
        else if (LinkAt(position) is Uri link)
        {
            LinkRequested?.Invoke(link);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_session is null || _renderer is null || e.Delta.Y == 0) return;

        e.Handled = true;
        bool up = e.Delta.Y > 0;

        if (_session.MouseTracking)
        {
            ReportMouse(MouseAction.Press, up ? MouseButton.WheelUp : MouseButton.WheelDown, e.KeyModifiers, e.GetPosition(this), anyPressed: false);
        }
        else if (_session.AlternateScreen)
        {
            // Full-screen programs have no history, and the wheel scrolls their content instead.
            TerminalKey arrow = up ? TerminalKey.ArrowUp : TerminalKey.ArrowDown;
            for (int i = 0; i < WheelRowsPerNotch; i++) _session.SendKey(arrow, TerminalMods.None, 0, null);
        }
        else
        {
            _session.Scroll((int)Math.Round(-e.Delta.Y * WheelRowsPerNotch));
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _keyboard?.Clear();
        _cursorOn = true;
        _blinkTimer.Start();
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _held.Clear();
        _blinkTimer.Stop();
        _cursorOn = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Shows the cursor and starts its blinking over, as other terminals do when a key is pressed or the cursor moves.
    /// A cursor that kept to its own beat would be off about half the times the user looks for it while moving
    /// through a line with the arrow keys.
    /// </summary>
    private void RestartBlink()
    {
        bool wasOff = !_cursorOn;
        _cursorOn = true;

        // Without the focus the cursor does not blink, and the timer stays stopped until the focus comes back.
        if (IsFocused)
        {
            _blinkTimer.Stop();
            _blinkTimer.Start();
        }

        if (wasOff) InvalidateVisual();
    }

    /// <summary>Copies the selection. Returns false when nothing is selected.</summary>
    public async Task<bool> CopyAsync()
    {
        if (_session?.SelectedText() is not { Length: > 0 } text) return false;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not IClipboard clipboard) return false;
        await clipboard.SetTextAsync(text);
        return true;
    }

    // The selection goes only once it is on the clipboard, so that a clipboard that cannot be written to does not cost
    // the user the selection. It is cleared the way a left click clears it, which is what tells them it was copied.
    private async Task CopyAndClearAsync(TerminalSession session, string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not IClipboard clipboard) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception) { return; }
        if (_session != session || session.SelectedText() != text) return;
        session.ClearSelection();
        InvalidateVisual();
    }

    /// <summary>Empties the screen and the history. What is being typed at the prompt stays.</summary>
    public void Clear()
    {
        if (_session is not TerminalSession session) return;

        // cmd.exe has no key for it: it takes Ctrl+L for a character of the command, and shows it. It has a command instead,
        // which is typed in place of the line, and the line again after it. Where that is not known for sure, it is left alone.
        if (session.AlternateScreen || CmdPrompt.LineAfter(session.LineBeforeCursor() ?? string.Empty) is not string line) session.Clear();
        else session.Clear(line == _typed.Text ? new string('\x7f', line.Length) + "cls\r" + line : null);
    }

    /// <summary>
    /// Pastes what is on the clipboard: text, files or a picture. The keyboard shortcut and the menu both end up here,
    /// exactly once.
    /// </summary>
    public async Task PasteAsync()
    {
        if (_session is null || TopLevel.GetTopLevel(this)?.Clipboard is not IClipboard clipboard) return;

        switch (await ReadClipboardAsync(clipboard))
        {
            case string text:
                await PasteTextAsync(text);
                break;
            case IStorageItem[] files:
                await PasteFilesAsync(files);
                break;
            case Bitmap picture:
                using (picture)
                {
                    if (PicturePasted is not null) await PicturePasted(picture);
                }

                break;
        }
    }

    // Another program can hold the system clipboard for a moment, and a paste that silently does nothing is the worst outcome.
    private static async Task<object?> ReadClipboardAsync(IClipboard clipboard)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                // Files first, since some systems put their names beside them as text. A picture last, since what is copied
                // from a document or a table can have a picture of itself with it, and then it is the text that is wanted.
                if (await clipboard.TryGetFilesAsync() is { Length: > 0 } files) return files;
                if (await clipboard.TryGetTextAsync() is { Length: > 0 } text) return text;
                if (await clipboard.TryGetBitmapAsync() is Bitmap picture) return picture;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException && attempt < ClipboardAttempts)
            {
                // Still held by the other program.
            }

            if (attempt >= ClipboardAttempts) return null;
            await Task.Delay(ClipboardRetryDelay);
        }
    }

    public async Task PasteTextAsync(string text)
    {
        if (_session is null) return;

        bool reachesOthers = InputTargets?.Invoke().Skip(1).Any() == true;
        if ((reachesOthers || !TerminalSession.IsPasteSafe(text)) && ConfirmPaste is not null && !await ConfirmPaste(text)) return;
        RestartBlink();
        TrackPaste(text);
        ForEachTarget(session => session.Paste(text));
    }

    /// <summary>Sends text as if it had been typed, to every terminal typing currently reaches.</summary>
    public void Type(string text)
    {
        RestartBlink();
        _keyboard?.Break();
        TrackText(text);
        ForEachTarget(session => session.SendText(text));
    }

    private void ForEachTarget(Action<TerminalSession> send)
    {
        if (InputTargets is not null)
        {
            foreach (TerminalSession session in InputTargets()) send(session);
        }
        else if (_session is not null)
        {
            send(_session);
        }
    }

    private static bool IsCopy(KeyEventArgs e) =>
        e.Key == Key.C && (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) || e.KeyModifiers == KeyModifiers.Meta);

    private static bool IsPaste(KeyEventArgs e) =>
        (e.Key == Key.V && (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) || e.KeyModifiers == KeyModifiers.Meta))
        || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_keyboard?.Takes(e) == true)
        {
            e.Handled = true;
            return;
        }

        if (_session is null) return;

        // The input method has taken this key for what it is composing: Backspace takes a letter off that, and Enter
        // accepts it. The shell must not get the key as well.
        if (_composition is null) _accentBegun = e.Key != Key.ImeProcessed;
        if (e.Key == Key.ImeProcessed)
        {
            SendAfterAccent(e);
            return;
        }

        if (WaitForComposedText(e)) return;
        HandleKey(e);
    }

    // Keys that came while text was still being composed, and how long they wait for that text.
    private static readonly TimeSpan LongestWaitForComposedText = TimeSpan.FromMilliseconds(100);
    private readonly Queue<KeyEventArgs> _waitingKeys = new();
    private readonly DispatcherTimer? _waitingKeysTimer;

    /// <summary>
    /// Holds back a key that the input method did not take although it was composing: Enter or a space after a Korean
    /// syllable, which ends the syllable and is then typed itself. On Linux the finished syllable and the key come by
    /// different ways, and the key can be first. Enter would then run the line without its last syllable. The text can
    /// also come a moment after the input method has said that nothing is being composed any more.
    /// </summary>
    private bool WaitForComposedText(KeyEventArgs e)
    {
        if (!OperatingSystem.IsLinux()) return false;

        bool composing = _composition is not null || Environment.TickCount64 - _compositionEnded < LongestWaitForComposedText.TotalMilliseconds;
        if (!composing && _waitingKeys.Count == 0) return false;
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return false;

        _waitingKeys.Enqueue(e);
        _waitingKeysTimer?.Start();

        // Nothing else may act on it, and its character must not come as text: both are done when its turn comes.
        e.Handled = true;
        return true;
    }

    // Whether what is being composed began with a key of an ordinary keyboard, which only an accent does.
    private bool _accentBegun;

    /// <summary>
    /// On a Mac, an accent waiting for its letter is composed too: ^ on a Turkish keyboard. Enter, an arrow or Ctrl+C
    /// ends it, so that ^ is typed, and Avalonia then drops the key. It is sent here once the accent has come, or
    /// "HEAD^" and Enter would not run. Where an input method composes, such a key belongs to it alone.
    /// </summary>
    private void SendAfterAccent(KeyEventArgs e)
    {
        if (!OperatingSystem.IsMacOS() || _composition is null || !_accentBegun || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;

        char symbol = e.KeySymbol is { Length: > 0 } text ? text[0] : '\0';
        if (!char.IsControl(symbol) && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

        _waitingKeys.Enqueue(new KeyEventArgs
        {
            RoutedEvent = e.RoutedEvent,
            Source = e.Source,
            Key = char.IsAsciiLetter(symbol) ? Key.A + (char.ToLowerInvariant(symbol) - 'a') : e.PhysicalKey.ToQwertyKey(),
            PhysicalKey = e.PhysicalKey,
            KeyModifiers = e.KeyModifiers,
            KeySymbol = e.KeySymbol,
        });
        _waitingKeysTimer?.Start();
    }

    private void SendWaitingKeys()
    {
        _waitingKeysTimer?.Stop();
        while (_session is not null && _waitingKeys.TryDequeue(out KeyEventArgs? e))
        {
            e.Handled = false;
            HandleKey(e, textFollows: false);

            // It may have been let go of while it waited, so the next press must not pass for this one repeating.
            if (KeyMap.TryGet(e.PhysicalKey, e.Key, out TerminalKey key)) _held.Remove(key);
            if (!e.Handled && e.KeySymbol is { Length: > 0 } symbol && !char.IsControl(symbol[0])) EnterText(symbol);
        }

        _waitingKeys.Clear();
    }

    /// <param name="textFollows">Whether what the key types still comes as text if the key itself is left alone here.</param>
    private void HandleKey(KeyEventArgs e, bool textFollows = true)
    {
        if (_session is null) return;
        RestartBlink();

        if (IsCopy(e))
        {
            _ = CopyAsync();
            e.Handled = true;
            return;
        }

        if (IsPaste(e))
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool printable = e.KeySymbol is { Length: > 0 } symbol && !char.IsControl(symbol[0]);

        // Plain characters arrive through text input, which also covers IMEs and dead keys.
        // AltGr is reported as Ctrl+Alt on Windows and produces a normal character too.
        // A program that asked for every key as an escape code (Kitty keyboard flag 8) gets plain characters that way instead.
        bool everyKey = !ctrl && _session.KeyboardFlags.HasFlag(KittyKeyboardFlags.ReportAllKeys);
        bool known = KeyMap.TryGet(e.PhysicalKey, e.Key, out TerminalKey key);
        if (printable && ctrl == alt && !everyKey)
        {
            // Its release is still reported, to a program that asked to hear of releases.
            if (known) _held.Add(key);
            return;
        }

        if (!known) return;

        // On Windows, Alt with number-pad digits composes a character that arrives via OnTextInput when Alt is
        // released (even with Num Lock off). Sending the digits as keys would type them ahead of the character.
        if (KeyMap.IsWindowsAltCode(key, e.KeyModifiers))
        {
            e.Handled = true;
            return;
        }

        // The system does not always say what a key types: it does not on Linux for some keys, such as ü on a German
        // keyboard, nor for an accent that waits for its letter. All that is known here is what a US keyboard has in that
        // place, and a program that asked for keys as escape codes would get that: "[" for ü. The text comes by itself.
        // The key is not taken as held either, since its release would name the wrong character too.
        bool combined = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        if (textFollows && !combined && string.IsNullOrEmpty(e.KeySymbol) && KeyMap.TypesCharacter(e.Key, key)) return;

        TerminalMods mods = KeyMap.Mods(e.KeyModifiers);
        if (TakeSuggestion(key, mods))
        {
            e.Handled = true;
            return;
        }

        uint unshifted = KeyMap.Unshifted(e.Key, key);
        string? text = printable ? e.KeySymbol : null;
        bool sent = false;

        // A key that comes again before it was let go is repeating. Only a program that asked hears the difference.
        TerminalKeyAction action = _held.Add(key) ? TerminalKeyAction.Press : TerminalKeyAction.Repeat;

        // Enter is looked at before it is sent, while the line it ends is still the one on screen. A key
        // that sends nothing, such as Shift on its own, changes nothing about the line.
        bool enter = key is TerminalKey.Enter or TerminalKey.NumPadEnter;
        if (enter) TrackKey(key, mods);
        ForEachTarget(session => sent |= session.SendKey(key, mods, unshifted, text, action));
        if (sent && !enter) TrackKey(key, mods);
        e.Handled = sent;
    }

    // Keys pressed here and not yet let go. A program that asked for releases (Kitty keyboard flag 2) is told of them.
    private readonly HashSet<TerminalKey> _held = [];

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_session is null || !KeyMap.TryGet(e.PhysicalKey, e.Key, out TerminalKey key) || !_held.Remove(key)) return;

        bool sent = false;
        TerminalMods mods = KeyMap.Mods(e.KeyModifiers);
        uint unshifted = KeyMap.Unshifted(e.Key, key);
        ForEachTarget(session => sent |= session.SendKey(key, mods, unshifted, null, TerminalKeyAction.Release));
        e.Handled = sent;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_keyboard is not null)
        {
            _keyboard.Enter(e.Text ?? string.Empty);
            e.Handled = true;
            return;
        }

        if (_session is null || string.IsNullOrEmpty(e.Text)) return;
        EnterText(e.Text);
        e.Handled = true;

        // The text the keys were waiting for.
        if (_waitingKeys.Count > 0) SendWaitingKeys();
    }

    // Some keyboards send Enter as text. More than one line at once is something they had on their own clipboard.
    private void EnterFromKeyboard(string text)
    {
        if (_session is null) return;

        if (text == "\n") Tap(TerminalKey.Enter, TerminalMods.None);
        else if (text.Contains('\n')) _ = PasteTextAsync(text);
        else EnterText(text);
    }

    private void EnterText(string typed)
    {
        RestartBlink();
        if (_stickyMods != TerminalMods.None)
        {
            TypeWithSticky(typed);
            return;
        }

        TrackText(typed);
        ForEachTarget(session => session.SendText(typed));
    }
}
