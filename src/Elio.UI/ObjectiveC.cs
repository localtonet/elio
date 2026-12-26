using System.Runtime.InteropServices;

namespace Elio.UI;

/// <summary>Calls into macOS itself, for the little that Avalonia has no way to ask for.</summary>
internal static class ObjectiveC
{
    private const string Library = "/usr/lib/libobjc.dylib";

    [DllImport(Library, EntryPoint = "objc_getClass")]
    public static extern nint Class([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "sel_registerName")]
    public static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint target, nint selector);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint target, nint selector, nint argument);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint target, nint selector, nint first, nint second);
}
