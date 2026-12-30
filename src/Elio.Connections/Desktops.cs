using System.Net.Sockets;
using Elio.Core;

namespace Elio.Connections;

// What the window needs from the remote screens, with nothing about who runs them: here, or the program that serves a
// browser. See IConnector.

/// <summary>A way through SSH to the desktop of a computer, which ends when it is disposed.</summary>
public interface IDesktopWay : IDisposable
{
    /// <summary>Where it listens on the computer that made it.</summary>
    int LocalPort { get; }

    /// <summary>Connects to its end. Only where the way was made by this program.</summary>
    Task ConnectAsync(TcpClient client, CancellationToken cancellation);

    Task<bool> IsMacAsync(CancellationToken cancellation);
}

/// <summary>A desktop shown over VNC.</summary>
public interface IVncSession : IRdpSession
{
    /// <summary>The server asked for no password.</summary>
    bool Unprotected { get; }

    /// <summary>Whether a picture has come. <see cref="IRdpSession.FrameChanged"/> is also raised for a pointer, which can be first.</summary>
    bool HasPicture { get; }
}

/// <summary>A session whose drive for dropped files is on the computer that runs it, and not this one.</summary>
public interface IDropSession : IRdpSession
{
    /// <summary>The files of the drive the desktop has for what is dropped on it: <see cref="IRdpSession.DropDrive"/>.</summary>
    Task<FileConnection> OpenDropAsync(CancellationToken cancellation);
}

/// <summary>The screen of a Mac, shown by Elio's own helper.</summary>
public interface IMacScreenSession : IRdpSession
{
    event Action<MacScreenAccess>? AccessChanged;

    /// <summary>Whether it shows the login window, which goes when somebody logs in.</summary>
    bool AtLoginWindow { get; }

    /// <summary>The home folder of whose desktop it is, or empty.</summary>
    string Home { get; }

    bool Paused { set; }

    /// <summary>The scancodes of the keys that are Command and V on a Mac. See <see cref="MacKeys"/>.</summary>
    const int CommandKey = 0x38, VKey = 0x2F;

    /// <summary>
    /// Asked when Command+V is pressed, before the Mac hears of it. True keeps it from the Mac, for something to be
    /// brought there first: <see cref="Paste"/> then presses it.
    /// </summary>
    Func<bool>? Pasting { set; }

    /// <summary>Presses Command+V, whether or not Command is still held.</summary>
    void Paste();

    /// <summary>Puts text on the Mac's clipboard.</summary>
    void SetClipboard(string text);

    /// <summary>Raised off the UI thread with text that was copied on the Mac.</summary>
    event Action<string>? ClipboardReceived;
}
