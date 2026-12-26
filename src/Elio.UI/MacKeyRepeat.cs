using System.Runtime.InteropServices;
using static Elio.UI.ObjectiveC;

namespace Elio.UI;

/// <summary>
/// On a Mac a letter that is held down does not repeat wherever text is typed: the system waits to offer its accents.
/// In a terminal a held key has to repeat, as in vim or in a pager, so Elio asks the system to leave that out. This is
/// a default for this run of Elio alone. Nothing is saved, and somebody who has set it for Elio keeps what they set.
/// </summary>
internal static class MacKeyRepeat
{
    public static void TurnOn()
    {
        nint no = Send(Class("NSNumber"), Selector("numberWithBool:"), 0);
        nint name = Marshal.StringToCoTaskMemUTF8("ApplePressAndHoldEnabled");
        try
        {
            nint key = Send(Class("NSString"), Selector("stringWithUTF8String:"), name);
            nint defaults = Send(Class("NSDictionary"), Selector("dictionaryWithObject:forKey:"), no, key);
            Send(Send(Class("NSUserDefaults"), Selector("standardUserDefaults")), Selector("registerDefaults:"), defaults);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }
}
