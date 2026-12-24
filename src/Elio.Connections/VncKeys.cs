using System.Text;

namespace Elio.Connections;

/// <summary>Whose keyboard is typed on. The keys around the space bar mean something else on each.</summary>
internal enum VncKeyboard
{
    /// <summary>AltGr arrives as two keys here, the left Ctrl and the right Alt.</summary>
    Windows,

    /// <summary>Option types characters, and Command stands where Alt is on other keyboards.</summary>
    Mac,

    /// <summary>The right Alt is AltGr.</summary>
    Other,
}

/// <summary>
/// A key that goes down or up, by the number X11 gives to what it types and by its place on the keyboard. The number is
/// 0 for a key that types nothing, which only a server that goes by the place has a use for.
/// </summary>
internal readonly record struct VncKey(uint Keysym, int Scancode, bool Pressed);

/// <summary>
/// Turns the keys of this computer into those of VNC, which knows a key by what it types and not by where it is. So a
/// server with another keyboard layout still gets the character that was meant.
/// </summary>
/// <remarks>
/// What a key typed when it went down is remembered until it comes up. Otherwise a letter whose Shift is let go of
/// first would go up as another one than went down, and the first would repeat on the server without end.
/// </remarks>
internal sealed class VncKeys(VncKeyboard keyboard)
{
    private const int LeftControl = 0x1D, LeftShift = 0x2A, RightShift = 0x36, LeftAlt = 0x38, RightAlt = 0xE038, LeftMeta = 0xE05B, RightMeta = 0xE05C;
    private const uint AltLeft = 0xFFE9, SuperLeft = 0xFFEB, ModeSwitch = 0xFF7E, ThirdLevel = 0xFE03;

    // Windows presses the Ctrl of an AltGr in the same moment as the Alt. Nobody is that quick with two fingers.
    private const long SameMoment = 50;

    private readonly Dictionary<int, uint> _held = [];
    private long _controlWent = long.MinValue / 2;

    /// <summary>What to send for a key that was pressed, or that repeats because it is held.</summary>
    /// <param name="symbol">
    /// What the key types with the modifiers held, or an accent as the combining character of Unicode when it waits for
    /// its letter. Empty for a key that types nothing now, and null where that is not known.
    /// </param>
    /// <param name="now">When it happened, in milliseconds.</param>
    public IReadOnlyList<VncKey> Press(int scancode, string? symbol, long now)
    {
        var keys = new List<VncKey>(2);
        if (keyboard == VncKeyboard.Windows)
        {
            bool third = _held.TryGetValue(RightAlt, out uint alt) && alt == ThirdLevel;

            // Held, AltGr repeats as both of its keys, and the Ctrl among them is still none.
            if (scancode == LeftControl && third) return keys;
            if (scancode == LeftControl && !_held.ContainsKey(LeftControl)) _controlWent = now;
            if (scancode == RightAlt && !third && _held.ContainsKey(LeftControl) && now - _controlWent <= SameMoment)
            {
                keys.Add(new VncKey(_held[LeftControl], LeftControl, false));
                _held.Remove(LeftControl);
                keys.Add(new VncKey(_held[RightAlt] = ThirdLevel, RightAlt, true));
                return keys;
            }
        }

        uint keysym = Modifier(scancode) ?? Keysym(scancode, symbol, _held.ContainsKey(LeftShift) || _held.ContainsKey(RightShift));
        if (_held.TryGetValue(scancode, out uint before))
        {
            // Pressed again, a modifier stays what it was. Another key may type something else by now.
            if (Modifier(scancode) is not null) keysym = before;
            else if (keysym != before) keys.Add(new VncKey(before, scancode, false));
        }

        _held[scancode] = keysym;
        keys.Add(new VncKey(keysym, scancode, true));
        return keys;
    }

    /// <summary>What to send for a key that was let go of, which is nothing for one that never went down.</summary>
    public VncKey? Release(int scancode) => _held.Remove(scancode, out uint keysym) ? new VncKey(keysym, scancode, false) : null;

    /// <summary>Lets go of every key held.</summary>
    public IReadOnlyList<VncKey> ReleaseAll()
    {
        VncKey[] keys = [.. _held.Select(key => new VncKey(key.Value, key.Key, false))];
        _held.Clear();
        return keys;
    }

    // The keys whose meaning depends on whose keyboard this is.
    private uint? Modifier(int scancode) => (keyboard, scancode) switch
    {
        // What the other viewers on a Mac send too: Option is needed to type characters, so Command has to be the Alt.
        (VncKeyboard.Mac, LeftMeta) => AltLeft,
        (VncKeyboard.Mac, RightMeta) => SuperLeft,
        (VncKeyboard.Mac, LeftAlt) => ModeSwitch,
        (VncKeyboard.Mac or VncKeyboard.Other, RightAlt) => ThirdLevel,
        (_, LeftControl or LeftShift or RightShift or LeftAlt or RightAlt or LeftMeta or RightMeta) => Named[scancode],
        _ => null,
    };

    /// <summary>The number of what a key types, or 0 for a key that types nothing.</summary>
    /// <param name="shift">Whether Shift is held, which counts only where the symbol is not known.</param>
    internal static uint Keysym(int scancode, string? symbol, bool shift = false)
    {
        if (Named.TryGetValue(scancode, out uint named)) return named;
        if (string.IsNullOrEmpty(symbol) && NumberPad.TryGetValue(scancode, out uint pad)) return pad;
        if (symbol is null) return Usual.TryGetValue(scancode, out string? usual) ? usual[shift ? 1 : 0] : 0u;
        return symbol.Length > 0 && Rune.TryGetRuneAt(symbol, 0, out Rune rune) ? Keysym(rune) : 0;
    }

    /// <summary>The number of a character: its own for the first 256, and Unicode's marked as such for the others.</summary>
    internal static uint Keysym(Rune character) => character.Value switch
    {
        >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF => (uint)character.Value,
        '\b' => 0xFF08,
        '\t' => 0xFF09,
        '\r' or '\n' => 0xFF0D,
        < 0xA0 => 0,

        // An accent that waits for the letter it belongs to, which the server then puts the two together from.
        0x300 => 0xFE50,
        0x301 => 0xFE51,
        0x302 => 0xFE52,
        0x303 => 0xFE53,
        0x304 => 0xFE54,
        0x306 => 0xFE55,
        0x307 => 0xFE56,
        0x308 => 0xFE57,
        0x30A => 0xFE58,
        0x30B => 0xFE59,
        0x30C => 0xFE5A,
        0x327 => 0xFE5B,
        0x328 => 0xFE5C,
        _ => 0x01000000u + (uint)character.Value,
    };

    /// <summary>
    /// A key's place as QEMU counts it: the scancode, with the highest bit for the 0xE0 in front of an extended one.
    /// </summary>
    internal static uint Place(int scancode) => (uint)(scancode >= 0xE000 ? (scancode & 0x7F) | 0x80 : scancode);

    // The keys that are the same on every keyboard, whatever is printed on the others.
    private static readonly Dictionary<int, uint> Named = new()
    {
        [0x01] = 0xFF1B, // Escape
        [0x0E] = 0xFF08, // Backspace
        [0x0F] = 0xFF09, // Tab
        [0x1C] = 0xFF0D, // Enter
        [LeftControl] = 0xFFE3,
        [LeftShift] = 0xFFE1,
        [RightShift] = 0xFFE2,
        [0x37] = 0xFFAA, // Multiply on the number pad
        [LeftAlt] = AltLeft,
        [0x3A] = 0xFFE5, // Caps Lock
        [0x3B] = 0xFFBE, // F1 to F10
        [0x3C] = 0xFFBF,
        [0x3D] = 0xFFC0,
        [0x3E] = 0xFFC1,
        [0x3F] = 0xFFC2,
        [0x40] = 0xFFC3,
        [0x41] = 0xFFC4,
        [0x42] = 0xFFC5,
        [0x43] = 0xFFC6,
        [0x44] = 0xFFC7,
        [0x45] = 0xFF7F, // Num Lock
        [0x46] = 0xFF14, // Scroll Lock
        [0x4A] = 0xFFAD, // Minus and plus on the number pad
        [0x4E] = 0xFFAB,
        [0x57] = 0xFFC8, // F11 and F12
        [0x58] = 0xFFC9,
        [0xE01C] = 0xFF8D, // Enter on the number pad
        [0xE01D] = 0xFFE4, // Right Ctrl
        [0xE035] = 0xFFAF, // Divide on the number pad
        [0xE037] = 0xFF61, // Print Screen
        [RightAlt] = 0xFFEA,
        [0xE047] = 0xFF50, // Home
        [0xE048] = 0xFF52, // Up
        [0xE049] = 0xFF55, // Page Up
        [0xE04B] = 0xFF51, // Left
        [0xE04D] = 0xFF53, // Right
        [0xE04F] = 0xFF57, // End
        [0xE050] = 0xFF54, // Down
        [0xE051] = 0xFF56, // Page Down
        [0xE052] = 0xFF63, // Insert
        [0xE053] = 0xFFFF, // Delete
        [LeftMeta] = SuperLeft,
        [RightMeta] = 0xFFEC,
        [0xE05D] = 0xFF67, // Menu
    };

    // The number pad while Num Lock is off. While it is on, its keys type digits, which are sent as any others: X11 has
    // numbers of their own for them, but a server whose Num Lock is off reads those as the keys below.
    private static readonly Dictionary<int, uint> NumberPad = new()
    {
        [0x47] = 0xFF95, // Home
        [0x48] = 0xFF97, // Up
        [0x49] = 0xFF9A, // Page Up
        [0x4B] = 0xFF96, // Left
        [0x4C] = 0xFF9D, // The five, which X11 calls Begin
        [0x4D] = 0xFF98, // Right
        [0x4F] = 0xFF9C, // End
        [0x50] = 0xFF99, // Down
        [0x51] = 0xFF9B, // Page Down
        [0x52] = 0xFF9E, // Insert
        [0x53] = 0xFF9F, // Delete
    };

    // What the other keys type on an American keyboard, without and with Shift. Used where the key is all there is to
    // go by, as for the keys a phone shows above its keyboard.
    private static readonly Dictionary<int, string> Usual = Rows(
        (0x02, "1!2@3#4$5%6^7&8*9(0)-_=+"),
        (0x10, "qQwWeErRtTyYuUiIoOpP[{]}"),
        (0x1E, "aAsSdDfFgGhHjJkKlL;:'\"`~"),
        (0x2B, "\\|zZxXcCvVbBnNmM,<.>/?"),
        (0x39, "  "),
        (0x56, "<>"));

    private static Dictionary<int, string> Rows(params (int First, string Keys)[] rows) =>
        rows.SelectMany(row => row.Keys.Chunk(2).Select((pair, place) => (Code: row.First + place, Keys: new string(pair)))).ToDictionary(key => key.Code, key => key.Keys);
}
