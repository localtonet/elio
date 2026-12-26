using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Rdp;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>
/// Typing on a phone's own keyboard. On Android it writes words: the whole of one again with each letter, to stand in the
/// place of what it wrote before.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class PhoneKeyboardTests(WindowFixture app)
{
    // What a keyboard asks for, done the way Avalonia does it on Android. That part of Avalonia is only in its build for it.
    private sealed class Keyboard(TextInputMethodClient client, Control owner)
    {
        private TextSelection _composition;

        /// <summary>Writes a word that is not finished in the place of what was written of it before.</summary>
        public Keyboard Compose(string text)
        {
            TextSelection place = Place;
            Replace(place, text);
            int length = client.SurroundingText.Length;
            _composition = new TextSelection(Math.Min(place.Start, length), Math.Min(place.Start + text.Length, length));
            client.Selection = client.Selection;
            return this;
        }

        /// <summary>Writes something for good.</summary>
        public Keyboard Commit(string text)
        {
            Replace(Place, text);
            client.Selection = client.Selection;
            return this;
        }

        /// <summary>Takes away what is before the cursor.</summary>
        public Keyboard Delete(int characters)
        {
            int cursor = client.Selection.Start, start = Math.Max(0, cursor - characters);
            client.Selection = new TextSelection(cursor, cursor);
            client.Selection = new TextSelection(start, cursor);
            if (cursor > start) Press(Key.Delete);
            client.Selection = new TextSelection(start, start);
            return this;
        }

        /// <summary>Moves the cursor, as a finger does that slides over the space bar.</summary>
        public Keyboard Move(int characters)
        {
            int place = Math.Clamp(client.Selection.Start + characters, 0, client.SurroundingText.Length);
            client.Selection = new TextSelection(place, place);
            return this;
        }

        public Keyboard Press(Key key)
        {
            owner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            return this;
        }

        private TextSelection Place => _composition.Start != _composition.End ? _composition : client.Selection;

        private void Replace(TextSelection place, string text)
        {
            if (place.End > place.Start)
            {
                client.Selection = place;
                Press(Key.Delete);
            }

            owner.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
            client.Selection = new TextSelection(place.Start + text.Length, place.Start + text.Length);
            _composition = default;
        }
    }

    // Something to type into that shows what reaches it: letters as they are, and < for Backspace, { and } for Left and Right.
    private sealed class Paper : Control
    {
        private readonly StringBuilder _typed = new();

        public Paper()
        {
            Client = new PhoneKeyboard(this, text => _typed.Append(text), (key, times) => _typed.Append(key switch { Key.Back => '<', Key.Left => '{', _ => '}' }, times));
            Keyboard = new Keyboard(Client, this);
        }

        public PhoneKeyboard Client { get; }

        public Keyboard Keyboard { get; }

        /// <summary>What came since this was last asked for.</summary>
        public string Typed
        {
            get
            {
                string typed = _typed.ToString();
                _typed.Clear();
                return typed;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!Client.Takes(e)) _typed.Append($"[{e.Key}]");
        }

        protected override void OnTextInput(TextInputEventArgs e) => Client.Enter(e.Text ?? string.Empty);
    }

    [Fact]
    public void AWordArrivesOnce_AlthoughEachLetterBringsTheWholeOfIt() => app.Run(_ =>
    {
        var paper = new Paper();

        paper.Keyboard.Compose("l").Compose("ls").Commit("ls ").Compose("-").Compose("-l").Commit("-l");
        Assert.Equal("ls -l", paper.Typed);

        paper.Keyboard.Press(Key.Enter).Compose("p").Compose("pw").Compose("pwd").Commit("pwd").Press(Key.Enter);
        Assert.Equal("[Return]pwd[Return]", paper.Typed);
    });

    [Fact]
    public void WhatTheKeyboardCorrects_IsTakenBackOnlyAsFarAsItIsWrong() => app.Run(_ =>
    {
        var paper = new Paper();

        paper.Keyboard.Compose("teh").Commit("the ");
        Assert.Equal("teh<<he ", paper.Typed);

        // Syllables that change while they are written, and characters that take two of a string's places.
        paper.Keyboard.Compose("\u314E").Compose("\uD558").Compose("\uD55C").Commit("\uD55C");
        Assert.Equal("\u314E<\uD558<\uD55C", paper.Typed);
        paper.Keyboard.Compose("\U0001F600").Commit("\U0001F601");
        Assert.Equal("\U0001F600<\U0001F601", paper.Typed);
    });

    [Fact]
    public void Backspace_TakesOneCharacter_WhicheverWayTheKeyboardAsksForIt() => app.Run(_ =>
    {
        var paper = new Paper();

        // In a word that is not finished.
        paper.Keyboard.Compose("abc").Compose("ab").Compose("a").Compose(string.Empty);
        Assert.Equal("abc<<<", paper.Typed);

        // After one that is, as a key or as text to be deleted. One that stands for two places in a string goes as a whole.
        paper.Keyboard.Commit("a\U0001F600bc").Press(Key.Back).Delete(1).Compose("d").Compose("de");
        Assert.Equal("a\U0001F600bc[Back]<de", paper.Typed);
        paper.Keyboard.Commit("de").Delete(2).Press(Key.Back);
        Assert.Equal("<<[Back]", paper.Typed);
        Assert.Equal("a", paper.Client.SurroundingText.Trim());

        // Where the keyboard has written nothing there is still something to delete, on the other computer.
        paper.Client.Clear();
        paper.Keyboard.Delete(1).Delete(1).Press(Key.Back).Compose("x").Compose("xy");
        Assert.Equal("<<[Back]xy", paper.Typed);
    });

    [Fact]
    public void AFingerOnTheSpaceBar_MovesTheCursor() => app.Run(_ =>
    {
        var paper = new Paper();

        paper.Keyboard.Commit("git sttus").Move(-3).Compose("a").Commit("a");
        Assert.Equal("git sttus{{{a", paper.Typed);

        paper.Keyboard.Move(1).Move(1).Move(1);
        Assert.Equal("}}}", paper.Typed);
        paper.Keyboard.Commit(" ").Delete(1).Move(-100);
        Assert.Equal(" <" + new string('{', 10), paper.Typed);
        Assert.Equal("git status", paper.Client.SurroundingText.Trim());
    });

    [Fact]
    public void OnceSomethingElseWasTyped_TheKeyboardBeginsAnotherWord() => app.Run(_ =>
    {
        var paper = new Paper();

        // Tab, which has completed what was begun.
        paper.Keyboard.Compose("sta").Press(Key.Tab);
        Assert.Equal("sta[Tab]", paper.Typed);
        Assert.Equal("\nsta\n", paper.Client.SurroundingText);
        Assert.Equal(new TextSelection(5, 5), paper.Client.Selection);

        // A letter that was on its way when the key was pressed still belongs to the word before.
        paper.Keyboard.Compose("stax").Compose("staxy");
        Assert.Equal("xy", paper.Typed);
    });

    [Fact]
    public void WhatWasTypedBeforeEnter_IsNotKept() => app.Run(window =>
    {
        var paper = new Paper();

        paper.Keyboard.Commit("secret").Press(Key.Enter);
        Assert.Equal("secret[Return]", paper.Typed);
        Assert.DoesNotContain("secret", paper.Client.SurroundingText, StringComparison.Ordinal);

        // Enter comes as text from some keyboards.
        paper.Keyboard.Commit("secret").Commit("\n");
        Assert.Equal("secret\n", paper.Typed);
        window.Until(() => !paper.Client.SurroundingText.Contains("secret", StringComparison.Ordinal), "the line to be forgotten");
        paper.Keyboard.Compose("l").Compose("ls");
        Assert.Equal("ls", paper.Typed);
    });

    [Fact]
    public void TheKeyboardStaysUpAfterEnter_AndIsToLearnNothing() => app.Run(_ =>
    {
        var options = TextInputOptions.FromStyledElement(new Paper());

        Assert.Equal(TextInputReturnKeyType.Return, options.ReturnKeyType);
        Assert.True(options.IsSensitive);
        Assert.False(options.AutoCapitalization);
    });

    private static TextInputMethodClient ClientOf(Control control)
    {
        var asked = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        control.RaiseEvent(asked);
        return Assert.IsType<PhoneKeyboard>(asked.Client);
    }

    [EngineFact]
    public void InATerminal_TheShellGetsWhatWasMeant() => app.Run(window =>
    {
        var transport = new ScriptedTransport { KeepsScreen = true };
        ClearScreenWindowTests.WithTerminal(window, transport, new TerminalView(phone: true), (view, _) =>
        {
            var keyboard = new Keyboard(ClientOf(view), view);
            string Sent() => ClearScreenWindowTests.Sent(window, transport);

            keyboard.Compose("c").Compose("cd").Commit("cd ").Compose("Dow").Compose("Do").Compose("Doc");
            Assert.Equal("cd Dow\x7f" + "c", Sent());

            // Ctrl is held for one letter. The word it belongs to is still brought once more.
            view.StickyMods = TerminalMods.Control;
            keyboard.Compose("Docu").Commit("Docu");
            Assert.Equal("\x15", Sent());

            keyboard.Commit("\n").Delete(1);
            Assert.Equal("\r\x7f", Sent());

            // What another keyboard of the same phone had on its clipboard. Nothing asks here, so it is sent as it is.
            keyboard.Commit("one\ntwo");
            Assert.Equal("one\rtwo", Sent());
        });
    });

    [Fact]
    public void InADesktop_ItIsTheSame() => app.Run(window =>
    {
        var desktop = new RdpStandIn.Desktop();
        var view = new RdpView(phone: true);
        var own = new Window { Content = view, Width = 400, Height = 300 };
        own.Show(window.Window);
        try
        {
            view.Attach(desktop);
            view.Focus();

            // The keyboard comes only once it is asked for.
            var asked = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            view.RaiseEvent(asked);
            Assert.Null(asked.Client);
            view.ToggleKeyboard();

            new Keyboard(ClientOf(view), view).Compose("a").Compose("ax").Compose("az").Commit("az\n").Move(-1);
            Assert.Equal(["a", "x", "key 0E", "z", "key 1C"], desktop.Typed);

            // Put away with the phone's own key, it does not come back with the next tap. Gone because the focus went
            // elsewhere, it comes back with it.
            view.KeyboardChanged(InputPaneState.Open);
            window.Window.Focus();
            own.FocusManager!.Focus(null);
            view.KeyboardChanged(InputPaneState.Closed);
            view.Focus();
            _ = ClientOf(view);
            view.KeyboardChanged(InputPaneState.Closed);
            asked = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            view.RaiseEvent(asked);
            Assert.Null(asked.Client);
        }
        finally
        {
            view.Detach();
            own.Close();
        }
    });
}
