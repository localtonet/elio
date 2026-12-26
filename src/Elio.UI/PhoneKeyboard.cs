using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Threading;

namespace Elio.UI;

/// <summary>
/// Lets a phone's keyboard type into something that has no text of its own to offer it: a terminal, or a desktop on another
/// computer.
/// </summary>
/// <remarks>
/// Most keyboards on Android write words, not letters. After "l" comes "ls", to stand where the "l" was, and the space after
/// it brings the whole word once more. What was sent to a shell cannot be replaced, so what the keyboard wrote is kept
/// here for it to work on, and only the difference is sent: one Backspace for each character that is gone, then the new
/// ones. Avalonia replaces text in three steps: it selects what was there, presses Delete, and enters what is to be there.
/// </remarks>
internal sealed class PhoneKeyboard : TextInputMethodClient
{
    // Stands for all that the keyboard did not write. It can be deleted, which is a Backspace too: with nothing before the
    // cursor, some keyboards' Backspace would do nothing.
    private const char Before = '\n';

    private readonly Control _owner;
    private readonly Action<string> _type;
    private readonly Action<Key, int> _press;
    private readonly bool _keepsText;

    private string _text = Before.ToString();
    private TextSelection _selection = new(1, 1);

    // Where in the text the cursor really is. What is selected can be elsewhere.
    private int _cursor = 1;

    // Whether Delete was pressed for what is selected. It goes when it is known what comes in its place.
    private bool _deleted;

    /// <param name="type">Types text at the cursor.</param>
    /// <param name="press">Presses Backspace, Left or Right as many times as it says.</param>
    public PhoneKeyboard(Control owner, Action<string> type, Action<Key, int> press)
    {
        _owner = owner;
        _type = type;
        _press = press;

        // An iPhone's keyboard types letters, and says itself when one goes. It needs no text to work on.
        _keepsText = !OperatingSystem.IsIOS();

        // Where one line is all there is to type, Enter puts the keyboard away. Here another command follows.
        TextInputOptions.SetReturnKeyType(owner, TextInputReturnKeyType.Return);

        // Commands are not to be corrected, and passwords are typed here too, which a keyboard must not show or learn.
        // An iPhone would take that to mean that nothing but a password is typed.
        if (OperatingSystem.IsIOS()) TextInputOptions.SetShowSuggestions(owner, false);
        else TextInputOptions.SetIsSensitive(owner, true);
    }

    public override Visual TextViewVisual => _owner;

    public override bool SupportsPreedit => false;

    public override bool SupportsSurroundingText => _keepsText;

    public override string SurroundingText => _keepsText ? _text : string.Empty;

    public override Rect CursorRectangle => new(0, Math.Max(0, _owner.Bounds.Height - 1), 1, 1);

    /// <summary>What the keyboard is about to replace, or where it has the cursor.</summary>
    public override TextSelection Selection
    {
        get => _keepsText ? _selection : default;
        set
        {
            if (!_keepsText) return;

            // Nothing came in the place of what was deleted.
            if (_deleted && value.Start == value.End) Replace(string.Empty);

            int start = Math.Min(value.Start, value.End), end = Math.Max(value.Start, value.End);

            // What stands for the rest can only be deleted by itself.
            if (start != 0 || end != 1) start = Math.Max(1, start);
            end = Math.Clamp(end, start, _text.Length);
            start = Math.Min(start, end);

            if (start == end) MoveTo(start);
            _selection = new TextSelection(start, end);
        }
    }

    /// <summary>Asks the system to bring the on-screen keyboard up.</summary>
    public void Show() => RaiseInputPaneActivationRequested();

    /// <summary>Text from the keyboard, of which only what is new is typed.</summary>
    public void Enter(string text)
    {
        if (_keepsText) Replace(text);
        else if (text.Length > 0) _type(text);
    }

    /// <summary>
    /// Follows a key on its way to the terminal or the desktop. True if it is not meant for that: the Delete that comes before
    /// text is replaced.
    /// </summary>
    public bool Takes(KeyEventArgs e)
    {
        if (!_keepsText) return false;

        if (_selection.Start != _selection.End && e.Key is Key.Delete or Key.Back)
        {
            _deleted = true;
            if (e.Key == Key.Back) Replace(string.Empty);
            return true;
        }

        switch (e.Key)
        {
            case Key.Back when (e.KeyModifiers & ~KeyModifiers.Shift) == 0:
                TakeOne();
                break;
            case Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin:
                break;
            case Key.Enter:
                Clear();
                break;
            default:
                // A key with a character comes again as text.
                if (e.KeySymbol is not { Length: > 0 } symbol || char.IsControl(symbol[0])) Break();
                break;
        }

        return false;
    }

    /// <summary>
    /// Something was typed without the keyboard, or the cursor was moved. The keyboard begins a new word then, and leaves the
    /// one before it as it is.
    /// </summary>
    public void Break()
    {
        if (!_keepsText || _text[_cursor - 1] == Before) return;

        Put(_text.Insert(_cursor, Before.ToString()), _cursor + 1);
        RaiseSelectionChanged();
    }

    /// <summary>A new line begins. What was typed before may have been a password.</summary>
    public void Clear()
    {
        if (!_keepsText || _text.Length == 1) return;

        Put(Before.ToString(), 1);
        RaiseSelectionChanged();
    }

    // A Backspace that came as a key, which goes on to where it is meant for.
    private void TakeOne()
    {
        if (_cursor == 1) return;

        int start = _cursor - 1;
        if (start > 1 && char.IsSurrogatePair(_text[start - 1], _text[start])) start--;
        Put(_text.Remove(start, _cursor - start), start);
        RaiseSelectionChanged();
    }

    private void Replace(string text)
    {
        (int start, int end) = _selection;
        string old = _text[start..end];
        int same = old.AsSpan().CommonPrefixLength(text);

        // Not through the middle of a character that is made of two halves.
        if (same > 0 && char.IsHighSurrogate(old[same - 1])) same--;

        MoveTo(end);
        Put(_text[..start] + text + _text[end..], start + text.Length);
        if (same < old.Length) _press(Key.Back, Math.Max(1, Characters(old.AsSpan(same))));
        if (same < text.Length) _type(text[same..]);

        // Some keyboards send Enter as text. The keyboard has to be told once it is through with what it is doing.
        if (text.EndsWith('\n')) Dispatcher.UIThread.Post(() =>
        {
            if (_text[_cursor - 1] == '\n') Clear();
        });
    }

    private void Put(string text, int cursor)
    {
        if (text.Length == 0 || text[0] != Before) (text, cursor) = (Before + text, cursor + 1);
        _text = text;
        _cursor = cursor;
        _selection = new TextSelection(cursor, cursor);
        _deleted = false;
    }

    private void MoveTo(int index)
    {
        int from = Math.Min(index, _cursor), to = Math.Max(index, _cursor);
        int characters = Characters(_text.AsSpan(from, to - from));
        if (characters > 0) _press(index < _cursor ? Key.Left : Key.Right, characters);
        _cursor = index;
    }

    private static int Characters(ReadOnlySpan<char> text)
    {
        int count = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.Value != Before) count++;
        }

        return count;
    }
}
