using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Input;

namespace Elio.UI.Rdp;

/// <summary>
/// What a key types on the keyboard of this computer, for a desktop that is told characters and not places.
/// </summary>
/// <remarks>
/// Avalonia says so for most keys, but not while Ctrl is held, and not that an accent is still waiting for its letter.
/// Windows can be asked for both. Elsewhere the letters and digits under Ctrl are told by the key's name, and what
/// Avalonia does not say comes as text.
/// </remarks>
internal static class KeySymbols
{
    /// <returns>
    /// The character, an accent that waits for its letter as the combining one, empty for a key that types nothing just
    /// now, or null where only the key itself is known.
    /// </returns>
    public static string? Of(KeyEventArgs e, int scancode) =>
        OperatingSystem.IsWindows() && IsCharacter(scancode) && OnWindows(scancode) is { } symbol ? symbol : Of(scancode, e.Key, e.KeySymbol, e.KeyModifiers);

    /// <summary>The same from what Avalonia says of the key.</summary>
    internal static string? Of(int scancode, Key key, string? symbol, KeyModifiers modifiers)
    {
        // The digits of the number pad, which are other keys while Num Lock is off.
        if (key is >= Key.NumPad0 and <= Key.NumPad9) return ((char)('0' + (key - Key.NumPad0))).ToString();

        bool types = symbol is { Length: > 0 } && !char.IsControl(symbol[0]);
        bool control = modifiers.HasFlag(KeyModifiers.Control);

        // Ctrl with Alt is how Windows says AltGr, which types a character on some keys and is a shortcut on the others.
        if (types && (!control || modifiers.HasFlag(KeyModifiers.Alt))) return symbol;
        if (!control) return IsCharacter(scancode) ? string.Empty : null;
        return key switch
        {
            >= Key.A and <= Key.Z => ((char)((modifiers.HasFlag(KeyModifiers.Shift) ? 'A' : 'a') + (key - Key.A))).ToString(),
            >= Key.D0 and <= Key.D9 when !modifiers.HasFlag(KeyModifiers.Shift) => ((char)('0' + (key - Key.D0))).ToString(),
            _ => null,
        };
    }

    /// <summary>
    /// Whether a key has to be left alone, so that what it types comes as text. Outside Windows only Avalonia can be
    /// asked, and on Linux it knows no character that it has no key for: not ä, ş or ф, not the @ of many keyboards, and
    /// not an accent that waits for its letter. The key after such a one is left alone too, because it may be that letter.
    /// </summary>
    /// <param name="symbol">What <see cref="Of(KeyEventArgs, int)"/> says of the key.</param>
    /// <param name="before">Whether the last key that types something was left alone. Kept here for the next one.</param>
    public static bool ComesAsText(string? symbol, KeyModifiers modifiers, ref bool before) =>
        !OperatingSystem.IsWindows() && IsLeftToText(symbol, modifiers, ref before);

    internal static bool IsLeftToText(string? symbol, KeyModifiers modifiers, ref bool before)
    {
        // Shift, Enter and the like, which may come between an accent and its letter.
        if (symbol is null) return false;

        bool unknown = symbol.Length == 0;
        bool left = unknown || (before && (modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0);
        before = unknown;
        return left;
    }

    // The keys that have a character printed on them, the space bar among them, whichever it is.
    private static bool IsCharacter(int scancode) =>
        scancode is >= 0x02 and <= 0x0D or >= 0x10 and <= 0x1B or >= 0x1E and <= 0x29 or >= 0x2B and <= 0x35 or 0x39 or 0x56;

    [SupportedOSPlatform("windows")]
    private static string? OnWindows(int scancode)
    {
        var held = new byte[256];
        return GetKeyboardState(held) ? OnWindows(scancode, held, GetKeyboardLayout(0)) : null;
    }

    /// <summary>What a key types on a keyboard layout of Windows while other keys are held, or null for a key it does not have.</summary>
    /// <param name="held">The state of every key as Windows gives it. Changed here.</param>
    [SupportedOSPlatform("windows")]
    internal static string? OnWindows(int scancode, byte[] held, nint layout)
    {
        const int Control = 0x11, Alt = 0x12;
        uint key = MapVirtualKeyEx((uint)scancode, ScancodeToKey, layout);
        if (key == 0) return null;

        // Under Ctrl a letter types a control character, while what the server needs is the letter.
        bool control = (held[Control] & 0x80) != 0, alt = (held[Alt] & 0x80) != 0;
        if (control && !alt) held[Control] = 0;
        string typed = Typed();
        if (typed.Length > 0 || !control || !alt) return typed;

        // Nothing is on this key with AltGr, so the two are Ctrl and Alt of a shortcut.
        held[Control] = held[Alt] = 0;
        return Typed();

        string Typed()
        {
            var characters = new char[8];
            int count = ToUnicodeEx(key, (uint)scancode, held, characters, characters.Length, LeaveAsItIs, layout);

            // Below zero is an accent that waits for its letter. Windows has mostly taken note of this very key already,
            // and then gives the accent twice, as for the key pressed a second time.
            if (count < 0 || (count == 2 && characters[0] == characters[1])) return Combining(characters[0]);
            return count == 0 || char.IsControl(characters[0]) ? string.Empty : new string(characters, 0, count);
        }
    }

    // The accent as Unicode writes it before it is put on a letter. One that has none is typed as it is.
    private static string Combining(char accent) => accent switch
    {
        '`' => "\u0300",
        '´' or '\'' => "\u0301",
        '^' => "\u0302",
        '~' => "\u0303",
        '¯' => "\u0304",
        '˘' => "\u0306",
        '˙' => "\u0307",
        '¨' or '"' => "\u0308",
        '°' => "\u030A",
        '˝' => "\u030B",
        'ˇ' => "\u030C",
        '¸' => "\u0327",
        '˛' => "\u0328",
        _ => accent.ToString(),
    };

    private const uint ScancodeToKey = 3;

    // Asked without this, Windows takes the question for the key itself, and an accent that waits would be used up.
    private const uint LeaveAsItIs = 4;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] held);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static extern uint MapVirtualKeyEx(uint code, uint kind, nint layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scancode, byte[] held, [Out] char[] typed, int room, uint flags, nint layout);
}
