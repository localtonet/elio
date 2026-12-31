using Avalonia.Headless;
using Avalonia.Input;

namespace Elio.Tests;

/// <summary>
/// Keys that type a character, in a program that asked for keys as escape codes with the Kitty keyboard protocol. On
/// Linux the system may not say what such a key types, and the character then comes as text after the key.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class TypedCharactersTests(WindowFixture app)
{
    [EngineTheory]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 0)]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 5)]
    [InlineData(PhysicalKey.Semicolon, Key.OemSemicolon, "ö", 5)]
    [InlineData(PhysicalKey.Quote, Key.OemQuotes, "ä", 7)]
    [InlineData(PhysicalKey.Digit2, Key.D2, "é", 5)]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 8)]
    public void ACharacterTheKeyDoesNotName_IsTheOneThatIsTyped(PhysicalKey place, Key key, string types, int flags) => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
        {
            transport.Say($"\u001b[>{flags}u");
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(key, RawInputModifiers.None, place, null);
            own.KeyTextInput(types);
            own.KeyRelease(key, RawInputModifiers.None, place, null);
            Assert.Equal(types, ClearScreenWindowTests.Sent(window, transport));
        });
    });

    [EngineFact]
    public void WithCtrl_AndForKeysThatTypeNothing_TheKeyItselfIsSent() => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
        {
            transport.Say("\u001b[>5u");
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
            Assert.Equal("\u001b[99;5u", ClearScreenWindowTests.Sent(window, transport));
            own.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.Equal("\u001b[27u", ClearScreenWindowTests.Sent(window, transport));
        });
    });

    [EngineTheory]
    [InlineData(Key.NumPad6, "6", Key.NumPad4, "4", 0)]
    [InlineData(Key.NumPad6, "6", Key.NumPad4, "4", 1)]
    [InlineData(Key.NumPad6, "6", Key.NumPad4, "4", 3)]
    [InlineData(Key.NumPad6, "6", Key.NumPad4, "4", 5)]
    [InlineData(Key.Right, null, Key.Left, null, 0)]
    [InlineData(Key.Right, null, Key.Left, null, 3)]
    public void OnWindows_AltWithTheNumberPad_TypesOnlyTheCharacter(Key six, string? sixSymbol, Key four, string? fourSymbol, int flags)
    {
        if (!OperatingSystem.IsWindows()) return;

        app.Run(window =>
        {
            var transport = new ScriptedTransport();
            ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
            {
                if (flags != 0) transport.Say($"\u001b[>{flags}u");
                Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

                own.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
                own.KeyPress(six, RawInputModifiers.Alt, PhysicalKey.NumPad6, sixSymbol);
                own.KeyRelease(six, RawInputModifiers.Alt, PhysicalKey.NumPad6, sixSymbol);
                own.KeyPress(four, RawInputModifiers.Alt, PhysicalKey.NumPad4, fourSymbol);
                own.KeyRelease(four, RawInputModifiers.Alt, PhysicalKey.NumPad4, fourSymbol);
                own.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
                own.KeyTextInput("@");

                Assert.Equal("@", ClearScreenWindowTests.Sent(window, transport));
            });
        });
    }

    [EngineTheory]
    [InlineData(Key.NumPad6, "6", Key.NumPad4, "4")]
    [InlineData(Key.Right, null, Key.Left, null)]
    public void OnWindows_AltWithTheNumberPad_SendsNoNumPadEvents_WhenAllKeysAreReported(Key six, string? sixSymbol, Key four, string? fourSymbol)
    {
        if (!OperatingSystem.IsWindows()) return;

        app.Run(window =>
        {
            var transport = new ScriptedTransport();
            ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
            {
                // Disambiguate (1) | ReportEvents (2) | ReportAllKeys (8)
                transport.Say("\u001b[>11u");
                Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

                own.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
                string altPress = ClearScreenWindowTests.Sent(window, transport);
                Assert.NotEmpty(altPress);

                own.KeyPress(six, RawInputModifiers.Alt, PhysicalKey.NumPad6, sixSymbol);
                own.KeyRelease(six, RawInputModifiers.Alt, PhysicalKey.NumPad6, sixSymbol);
                own.KeyPress(four, RawInputModifiers.Alt, PhysicalKey.NumPad4, fourSymbol);
                own.KeyRelease(four, RawInputModifiers.Alt, PhysicalKey.NumPad4, fourSymbol);
                Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

                own.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
                string altRelease = ClearScreenWindowTests.Sent(window, transport);
                Assert.NotEmpty(altRelease);
                Assert.DoesNotContain("57405", altRelease);
                Assert.DoesNotContain("57403", altRelease);

                own.KeyTextInput("@");
                Assert.Equal("@", ClearScreenWindowTests.Sent(window, transport));
            });
        });
    }

    [EngineFact]
    public void AltWithTopRowDigits_Arrows_AndCtrlAltNumPad_AreStillSentAsKeys() => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
        {
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(Key.D6, RawInputModifiers.Alt, PhysicalKey.Digit6, "6");
            own.KeyRelease(Key.D6, RawInputModifiers.Alt, PhysicalKey.Digit6, "6");
            Assert.Equal("\u001b6", ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
            own.KeyRelease(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
            Assert.Equal("\u001b[1;3C", ClearScreenWindowTests.Sent(window, transport));

            // Ctrl+Alt+NumPad6 is not an Alt code; in Kitty disambiguate mode it is reported as the keypad key.
            transport.Say("\u001b[>1u");
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));
            own.KeyPress(Key.NumPad6, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.NumPad6, null);
            own.KeyRelease(Key.NumPad6, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.NumPad6, null);
            Assert.Equal("\u001b[57405;7u", ClearScreenWindowTests.Sent(window, transport));
        });
    });
}
