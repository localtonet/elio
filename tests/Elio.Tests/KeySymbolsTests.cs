using System.Runtime.InteropServices;
using Avalonia.Input;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>What a key types, told from what Avalonia and Windows say of it.</summary>
public class KeySymbolsTests
{
    private const int PlaceOfA = 0x1E, PlaceOfTwo = 0x03, PlaceOfF5 = 0x3F, PlaceOfSevenOnThePad = 0x47;

    [Theory]
    [InlineData(PlaceOfA, Key.A, "a", KeyModifiers.None, "a")]
    [InlineData(PlaceOfA, Key.A, "A", KeyModifiers.Shift, "A")]
    [InlineData(PlaceOfA, Key.A, "ğ", KeyModifiers.None, "ğ")]

    // AltGr, which Windows calls Ctrl and Alt and others do not name.
    [InlineData(PlaceOfTwo, Key.D2, "@", KeyModifiers.Control | KeyModifiers.Alt, "@")]
    [InlineData(PlaceOfTwo, Key.D2, "@", KeyModifiers.None, "@")]

    // A shortcut is the letter, whatever Avalonia makes of it: nothing, or the control character.
    [InlineData(PlaceOfA, Key.A, null, KeyModifiers.Control, "a")]
    [InlineData(PlaceOfA, Key.A, "\u0001", KeyModifiers.Control, "a")]
    [InlineData(PlaceOfA, Key.A, null, KeyModifiers.Control | KeyModifiers.Shift, "A")]
    [InlineData(PlaceOfA, Key.A, null, KeyModifiers.Control | KeyModifiers.Alt, "a")]
    [InlineData(PlaceOfTwo, Key.D2, null, KeyModifiers.Control, "2")]

    // Which character it is under Ctrl and Shift is not known, and the key's place then has to do.
    [InlineData(PlaceOfTwo, Key.D2, null, KeyModifiers.Control | KeyModifiers.Shift, null)]
    [InlineData(0x0D, Key.OemPlus, null, KeyModifiers.Control, null)]

    // A key with a character on it that types nothing now, and one that never types anything.
    [InlineData(PlaceOfA, Key.A, null, KeyModifiers.None, "")]
    [InlineData(PlaceOfF5, Key.F5, null, KeyModifiers.None, null)]
    [InlineData(PlaceOfF5, Key.F5, null, KeyModifiers.Control, null)]

    // The number pad with Num Lock on and off.
    [InlineData(PlaceOfSevenOnThePad, Key.NumPad7, null, KeyModifiers.None, "7")]
    [InlineData(PlaceOfSevenOnThePad, Key.NumPad7, "7", KeyModifiers.Control, "7")]
    [InlineData(PlaceOfSevenOnThePad, Key.Home, null, KeyModifiers.None, null)]
    public void AKeyIsToldByWhatItTypes(int scancode, Key key, string? symbol, KeyModifiers modifiers, string? told) =>
        Assert.Equal(told, KeySymbols.Of(scancode, key, symbol, modifiers));

    // On Linux, Avalonia says nothing of a character it has no key for. Taken for a key that types nothing, it would be lost.
    [Fact]
    public void AKeyNothingIsKnownOfComesAsText()
    {
        bool before = false;

        Assert.False(KeySymbols.IsLeftToText("a", KeyModifiers.None, ref before));
        Assert.True(KeySymbols.IsLeftToText(string.Empty, KeyModifiers.None, ref before));
        Assert.True(KeySymbols.IsLeftToText(string.Empty, KeyModifiers.Shift, ref before));
    }

    // Whether the unknown key was an accent shows only in the text of the next one: ^ and then a type â.
    [Fact]
    public void TheKeyAfterAnUnknownOneComesAsText_AndTheOnesAfterThatAsKeys()
    {
        bool before = false;
        KeySymbols.IsLeftToText(string.Empty, KeyModifiers.None, ref before);

        // Shift, on the way to a capital letter.
        Assert.False(KeySymbols.IsLeftToText(null, KeyModifiers.Shift, ref before));

        Assert.True(KeySymbols.IsLeftToText("A", KeyModifiers.Shift, ref before));
        Assert.False(KeySymbols.IsLeftToText("b", KeyModifiers.None, ref before));
    }

    [Theory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Meta)]
    public void AShortcutIsAlwaysAKey(KeyModifiers modifiers)
    {
        bool before = false;
        KeySymbols.IsLeftToText(string.Empty, KeyModifiers.None, ref before);

        Assert.False(KeySymbols.IsLeftToText("c", modifiers, ref before));
        Assert.False(KeySymbols.IsLeftToText("c", KeyModifiers.None, ref before));
    }

    // Windows is asked itself, so there an empty answer is an accent, or a key that types nothing.
    [Fact]
    public void OnWindowsNothingIsLeftToText()
    {
        bool before = false;

        Assert.Equal(!OperatingSystem.IsWindows(), KeySymbols.ComesAsText(string.Empty, KeyModifiers.None, ref before));
    }

    [Fact]
    public void OnWindowsALetterIsItselfUnderCtrlOnAnyLayout()
    {
        if (!OperatingSystem.IsWindows()) return;

        const byte Down = 0x80;
        const int Shift = 0x10, Control = 0x11, Alt = 0x12;
        nint layout = GetKeyboardLayout(0);
        string With(int scancode, params int[] keys)
        {
            var held = new byte[256];
            foreach (int key in keys) held[key] = Down;
            return KeySymbols.OnWindows(scancode, held, layout)!;
        }

        for (int scancode = 0x10; scancode <= 0x19; scancode++)
        {
            string plain = With(scancode), shifted = With(scancode, Shift);
            Assert.NotEmpty(plain);
            Assert.Equal(plain, With(scancode, Control));
            Assert.Equal(shifted, With(scancode, Control, Shift));

            // With AltGr a key has another character or none, and in the second case it is a shortcut.
            Assert.NotEmpty(With(scancode, Control, Alt));
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);
}
