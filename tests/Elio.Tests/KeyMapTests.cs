using Avalonia.Input;
using Elio.Terminal;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>Windows Alt-code detection for number-pad digits held with Alt.</summary>
public sealed class KeyMapTests
{
    [Theory]
    [InlineData(KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Alt | KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Alt | KeyModifiers.Meta)]
    public void OnWindows_NumPadDigitsWithAlt_AreAltCodes(KeyModifiers modifiers)
    {
        for (TerminalKey key = TerminalKey.NumPad0; key <= TerminalKey.NumPad9; key++)
            Assert.True(KeyMap.IsWindowsAltCode(key, modifiers, windows: true), $"{key} + {modifiers}");
    }

    [Theory]
    [InlineData(KeyModifiers.None)]
    [InlineData(KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Meta)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)]
    public void OnWindows_NumPadDigitsWithoutPureAlt_AreNotAltCodes(KeyModifiers modifiers)
    {
        for (TerminalKey key = TerminalKey.NumPad0; key <= TerminalKey.NumPad9; key++)
            Assert.False(KeyMap.IsWindowsAltCode(key, modifiers, windows: true), $"{key} + {modifiers}");
    }

    [Fact]
    public void OnWindows_TopRowDigitsWithAlt_AreNotAltCodes()
    {
        for (TerminalKey key = TerminalKey.Digit0; key <= TerminalKey.Digit9; key++)
            Assert.False(KeyMap.IsWindowsAltCode(key, KeyModifiers.Alt, windows: true), key.ToString());
    }

    [Theory]
    [InlineData(TerminalKey.ArrowLeft)]
    [InlineData(TerminalKey.ArrowRight)]
    [InlineData(TerminalKey.ArrowUp)]
    [InlineData(TerminalKey.ArrowDown)]
    [InlineData(TerminalKey.NumPadAdd)]
    [InlineData(TerminalKey.NumPadDecimal)]
    [InlineData(TerminalKey.NumPadDivide)]
    [InlineData(TerminalKey.NumPadEnter)]
    [InlineData(TerminalKey.NumPadMultiply)]
    [InlineData(TerminalKey.NumPadSubtract)]
    public void OnWindows_NonDigitKeysWithAlt_AreNotAltCodes(TerminalKey key) =>
        Assert.False(KeyMap.IsWindowsAltCode(key, KeyModifiers.Alt, windows: true));

    [Fact]
    public void OutsideWindows_NumPadDigitsWithAlt_AreNotAltCodes()
    {
        for (TerminalKey key = TerminalKey.NumPad0; key <= TerminalKey.NumPad9; key++)
            Assert.False(KeyMap.IsWindowsAltCode(key, KeyModifiers.Alt, windows: false), key.ToString());
    }

    [Fact]
    public void CurrentPlatformOverload_MatchesWindowsCheck() =>
        Assert.Equal(OperatingSystem.IsWindows(), KeyMap.IsWindowsAltCode(TerminalKey.NumPad6, KeyModifiers.Alt));
}
