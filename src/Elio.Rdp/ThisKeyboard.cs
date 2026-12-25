using System.Globalization;
using System.Runtime.InteropServices;

namespace Elio.Rdp;

/// <summary>The keyboard layout this device types with, by the number Windows has for it.</summary>
internal static partial class ThisKeyboard
{
    // Eight hexadecimal digits and the zero that ends them.
    private const int NameLength = 9;

    public static unsafe uint Layout()
    {
        // The region somebody lives in says little about the keys under their hands: a computer set to English often
        // has a keyboard of another country. Windows knows which it is, others are asked for the region alone.
        if (OperatingSystem.IsWindows())
        {
            char* name = stackalloc char[NameLength];
            if (GetKeyboardLayoutName(name) && uint.TryParse(new ReadOnlySpan<char>(name, NameLength - 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint layout) && layout != 0) return layout;
        }

        return (uint)(CultureInfo.CurrentCulture.KeyboardLayoutId & 0xFFFF);
    }

    [LibraryImport("user32.dll", EntryPoint = "GetKeyboardLayoutNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetKeyboardLayoutName(char* name);
}
