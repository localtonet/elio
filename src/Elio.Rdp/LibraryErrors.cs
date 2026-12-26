using Devolutions.IronRdp;
using Elio.Core;

namespace Elio.Rdp;

/// <summary>Says for the user what the library, or the system that loads it, says only for programmers.</summary>
internal static class LibraryErrors
{
    /// <returns>An error to show in place of this one, or this one itself if it can be shown as it is.</returns>
    public static Exception InWords(Exception error) => error switch
    {
        IronRdpLibException { ErrorType: IronRdpLibExceptionType.EndOfFile } => new IOException(L.T("The other side closed the connection."), error),

        // Every Linux desktop has it, but a Linux inside Windows often does not. The system lists each place it has
        // looked for the library itself in, and this name stands somewhere between them.
        DllNotFoundException when error.Message.Contains("libasound", StringComparison.Ordinal) => new DllNotFoundException(
            L.T("Remote Desktop needs the ALSA sound library, which is not installed. Install the libasound2t64 package (libasound2 on older systems, alsa-lib on Fedora and Arch Linux) and connect again."),
            error),
        _ => error,
    };
}
