using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>What the keys of this computer are called in VNC, which knows them by what they type.</summary>
public sealed class VncKeysTests
{
    private const int A = 0x1E, Q = 0x10, Two = 0x03, LeftControl = 0x1D, LeftShift = 0x2A, LeftAlt = 0x38, RightAlt = 0xE038, LeftMeta = 0xE05B, RightMeta = 0xE05C;
    private const uint Control = 0xFFE3, Shift = 0xFFE1, Alt = 0xFFE9, AltRight = 0xFFEA, Super = 0xFFEB, ModeSwitch = 0xFF7E, ThirdLevel = 0xFE03;

    private static string Said(IEnumerable<VncKey> keys) => string.Join(' ', keys.Select(k => (k.Pressed ? "+" : "-") + k.Keysym.ToString("X")));

    [Theory]
    [InlineData(0x01, 0xFF1B)] // Escape
    [InlineData(0x0E, 0xFF08)] // Backspace
    [InlineData(0x0F, 0xFF09)] // Tab
    [InlineData(0x1C, 0xFF0D)] // Enter
    [InlineData(0xE01C, 0xFF8D)] // Enter on the number pad
    [InlineData(0x3A, 0xFFE5)] // Caps Lock
    [InlineData(0x3B, 0xFFBE)] // F1
    [InlineData(0x44, 0xFFC7)] // F10
    [InlineData(0x57, 0xFFC8)] // F11
    [InlineData(0x58, 0xFFC9)] // F12
    [InlineData(0xE047, 0xFF50)] // Home
    [InlineData(0xE048, 0xFF52)] // Up
    [InlineData(0xE04B, 0xFF51)] // Left
    [InlineData(0xE04D, 0xFF53)] // Right
    [InlineData(0xE050, 0xFF54)] // Down
    [InlineData(0xE049, 0xFF55)] // Page Up
    [InlineData(0xE051, 0xFF56)] // Page Down
    [InlineData(0xE04F, 0xFF57)] // End
    [InlineData(0xE052, 0xFF63)] // Insert
    [InlineData(0xE053, 0xFFFF)] // Delete
    [InlineData(0xE05D, 0xFF67)] // Menu
    [InlineData(0xE037, 0xFF61)] // Print Screen
    [InlineData(0xE01D, 0xFFE4)] // right Ctrl
    [InlineData(0x36, 0xFFE2)] // right Shift
    public void KeysThatTypeNothingHaveNamesOfTheirOwn(int scancode, uint keysym)
    {
        Assert.Equal(keysym, VncKeys.Keysym(scancode, null));

        // Whatever a system says they type, such as a line break for Enter.
        Assert.Equal(keysym, VncKeys.Keysym(scancode, "\r"));
    }

    [Theory]
    [InlineData("a", 0x61)]
    [InlineData("A", 0x41)]
    [InlineData("@", 0x40)]
    [InlineData(" ", 0x20)]
    [InlineData("ö", 0xF6)]
    [InlineData("ÿ", 0xFF)]
    [InlineData("€", 0x010020AC)]
    [InlineData("ğ", 0x0100011F)]
    [InlineData("İ", 0x01000130)]
    [InlineData("я", 0x0100044F)]
    [InlineData("😀", 0x0101F600)]
    public void CharactersAreSentAsTheCharactersTheyAre(string symbol, uint keysym) => Assert.Equal(keysym, VncKeys.Keysym(A, symbol));

    [Fact]
    public void AnAccentThatWaitsForItsLetterIsSentAsOne()
    {
        Assert.Equal(0xFE52u, VncKeys.Keysym(A, "\u0302"));
        Assert.Equal(0xFE51u, VncKeys.Keysym(A, "\u0301"));
        Assert.Equal(0x5Eu, VncKeys.Keysym(A, "^"));
        Assert.Equal(0u, VncKeys.Keysym(new Rune(0x90)));
        Assert.Equal(0u, VncKeys.Keysym(A, string.Empty));
    }

    [Fact]
    public void WithoutItsCharacterAKeyIsReadAsOnAnAmericanKeyboard()
    {
        Assert.Equal((uint)'a', VncKeys.Keysym(A, null));
        Assert.Equal((uint)'A', VncKeys.Keysym(A, null, shift: true));
        Assert.Equal((uint)'@', VncKeys.Keysym(Two, null, shift: true));
        Assert.Equal((uint)'/', VncKeys.Keysym(0x35, null));
        Assert.Equal((uint)' ', VncKeys.Keysym(0x39, null));

        // Every place that the table of the view names stands for something, one way or the other.
        foreach (Avalonia.Input.PhysicalKey key in Enum.GetValues<Avalonia.Input.PhysicalKey>())
            if (Elio.UI.Rdp.RdpKeys.Scancode(key) is { } code) Assert.NotEqual(0u, VncKeys.Keysym(code, null));
    }

    [Fact]
    public void TheNumberPadTypesDigitsOrMovesAsNumLockHasIt()
    {
        // As any other digit, so that it is one whatever the Num Lock of the server has to say.
        Assert.Equal((uint)'7', VncKeys.Keysym(0x47, "7"));
        Assert.Equal((uint)',', VncKeys.Keysym(0x53, ","));
        Assert.Equal(0xFF95u, VncKeys.Keysym(0x47, null));
        Assert.Equal(0xFF95u, VncKeys.Keysym(0x47, string.Empty));
        Assert.Equal(0xFF9Fu, VncKeys.Keysym(0x53, null));
        Assert.Equal(0xFFABu, VncKeys.Keysym(0x4E, "+"));
        Assert.Equal(0x01000667u, VncKeys.Keysym(0x47, "٧"));
    }

    [Fact]
    public void AKeyGoesUpAsWhatItWentDownAs()
    {
        var keys = new VncKeys(VncKeyboard.Other);
        Assert.Equal("+FFE1", Said(keys.Press(LeftShift, null, 0)));
        Assert.Equal("+41", Said(keys.Press(A, "A", 0)));
        Assert.Equal(new VncKey(Shift, LeftShift, false), keys.Release(LeftShift));
        Assert.Equal(new VncKey('A', A, false), keys.Release(A));

        // What never went down does not go up, which is so for a key held as the window got the focus.
        Assert.Null(keys.Release(A));
    }

    [Fact]
    public void AHeldKeyRepeatsAndTakesBackWhatItNoLongerTypes()
    {
        var keys = new VncKeys(VncKeyboard.Other);
        Assert.Equal("+61", Said(keys.Press(A, "a", 0)));
        Assert.Equal("+61", Said(keys.Press(A, "a", 30)));
        Assert.Equal("-61 +41", Said(keys.Press(A, "A", 60)));
        Assert.Equal("-41", Said(keys.ReleaseAll()));
        Assert.Empty(keys.ReleaseAll());
    }

    [Fact]
    public void AltGrOnWindowsIsOneKeyAndNotCtrlWithAlt()
    {
        var keys = new VncKeys(VncKeyboard.Windows);
        Assert.Equal("+FFE3", Said(keys.Press(LeftControl, null, 1000)));
        Assert.Equal("-FFE3 +FE03", Said(keys.Press(RightAlt, null, 1000)));
        Assert.Equal("+40", Said(keys.Press(Q, "@", 1100)));

        // Held, Windows repeats both of its keys.
        Assert.Empty(keys.Press(LeftControl, null, 1500));
        Assert.Equal("+FE03", Said(keys.Press(RightAlt, null, 1500)));

        Assert.Equal('@', keys.Release(Q)!.Value.Keysym);
        Assert.Null(keys.Release(LeftControl));
        Assert.Equal(ThirdLevel, keys.Release(RightAlt)!.Value.Keysym);

        // Ctrl works as Ctrl again, and so do the two when they really are two.
        Assert.Equal("+FFE3", Said(keys.Press(LeftControl, null, 2000)));
        Assert.Equal("+FFEA", Said(keys.Press(RightAlt, null, 2400)));
        Assert.Equal(Control, keys.Release(LeftControl)!.Value.Keysym);
        Assert.Equal(AltRight, keys.Release(RightAlt)!.Value.Keysym);
    }

    [Fact]
    public void TheKeysAroundTheSpaceBarGoByWhoseKeyboardItIs()
    {
        Assert.Equal((Alt, AltRight, Super), Around(VncKeyboard.Windows));
        Assert.Equal((Alt, ThirdLevel, Super), Around(VncKeyboard.Other));
        Assert.Equal((ModeSwitch, ThirdLevel, Alt), Around(VncKeyboard.Mac));
        Assert.Equal(Super, new VncKeys(VncKeyboard.Mac).Press(RightMeta, null, 0)[0].Keysym);

        static (uint, uint, uint) Around(VncKeyboard keyboard)
        {
            var keys = new VncKeys(keyboard);
            return (keys.Press(LeftAlt, null, 0)[0].Keysym, keys.Press(RightAlt, null, 0)[0].Keysym, keys.Press(LeftMeta, null, 0)[0].Keysym);
        }
    }

    [Fact]
    public void APlaceIsCountedAsQemuCountsIt()
    {
        Assert.Equal(0x1Eu, VncKeys.Place(A));
        Assert.Equal(0xB8u, VncKeys.Place(RightAlt));
        Assert.Equal(0xC8u, VncKeys.Place(0xE048));
    }
}
