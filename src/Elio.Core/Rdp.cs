using System.Net.Sockets;

namespace Elio.Core;

// What the window needs from a Remote Desktop session, with nothing about who provides it. A build that carries the
// library that speaks the protocol sets RdpSupport.Connector when it starts.

public sealed record RdpTarget(string Host, int Port, string User, string Password, int Width, int Height)
{
    /// <summary>
    /// The desktop to ask a computer for that draws letters and windows larger itself when it is told to, and how large
    /// they are to be, in percent. Which kind of computer it is shows only once it has answered, so both are given.
    /// </summary>
    public (int Width, int Height, int Scale)? Scaled { get; init; }

    /// <summary>Connects to the server in place of <see cref="Host"/> and <see cref="Port"/> alone, as a way through SSH wants it.</summary>
    public Func<TcpClient, CancellationToken, Task>? Connect { get; init; }

    /// <summary>What <see cref="Connect"/> goes through, for whoever makes the connection somewhere else.</summary>
    public IDisposable? Way { get; init; }

    /// <summary>Share this computer's clipboard with the desktop. When set, connect on the UI thread.</summary>
    public bool Clipboard { get; init; }

    public DesktopSound Sound { get; init; } = DesktopSound.Nowhere;

    public DesktopQuality Quality { get; init; }

    /// <summary>The keyboard layout to type with, by the number Windows has for it. Null is the one of this device.</summary>
    public uint? KeyboardLayout { get; init; }

    /// <summary>A folder of this computer the desktop sees as a drive. Windows can do this, others cannot yet.</summary>
    public string? SharedFolder { get; init; }

    /// <summary>
    /// Give the desktop one more drive, empty, for files that are dropped on it: <see cref="IRdpSession.DropDrive"/>.
    /// Windows can do this, others cannot yet.
    /// </summary>
    public bool TakesDrops { get; init; }

    /// <summary>
    /// Also offer to log in over TLS alone, which is all a server without Network Level Authentication, such as xrdp,
    /// can do. The password then goes to whoever shows the trusted certificate, so set this only where the way to the
    /// server is already known to be sound.
    /// </summary>
    public bool AllowWithoutNla { get; init; }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Host = ").Append(Host).Append(", Port = ").Append(Port).Append(", User = ").Append(User);
        return true;
    }
}

public readonly record struct RdpRect(int X, int Y, int Width, int Height)
{
    public RdpRect Union(RdpRect other)
    {
        int left = Math.Min(X, other.X), top = Math.Min(Y, other.Y);
        return new RdpRect(left, top, Math.Max(X + Width, other.X + other.Width) - left, Math.Max(Y + Height, other.Y + other.Height) - top);
    }
}

/// <summary>The pointer the remote desktop asks for. Pixels are RGBA.</summary>
public sealed record RdpCursor(byte[] Rgba, int Width, int Height, int HotspotX, int HotspotY);

public enum RdpCursorKind
{
    Default,
    Hidden,
    Custom,
}

public enum RdpPointerButton
{
    Left,
    Middle,
    Right,
    X1,
    X2,
}

/// <summary>Reads the desktop's pixels, RGBA and row after row, of which only <paramref name="changed"/> is new.</summary>
public delegate void RdpFrameReader(ReadOnlySpan<byte> pixels, int width, int height, RdpRect changed);

public interface IRdpSession : IAsyncDisposable
{
    /// <summary>Raised off the UI thread when there is something new to read.</summary>
    event Action? FrameChanged;

    /// <summary>Raised off the UI thread.</summary>
    event Action<RdpCursorKind, RdpCursor?>? CursorChanged;

    /// <summary>Ends when the session does, with the reason as its exception if it did not end in order.</summary>
    Task Completion { get; }

    /// <summary>Starts listening to the server. Events come only after this.</summary>
    void Start();

    /// <summary>Hands over what changed since the last call, if anything did.</summary>
    void ReadFrame(RdpFrameReader reader);

    void MouseMove(int x, int y);
    void MouseButton(RdpPointerButton button, bool pressed);
    void Wheel(bool vertical, int units);

    /// <summary>A key by its place on the keyboard: a set 1 scancode, with 0xE000 added for an extended one.</summary>
    void Key(int scancode, bool pressed);

    /// <summary>
    /// The same, with what the key types here, for a protocol that knows keys by that. Empty is a key that types nothing
    /// at the moment, and null one where that is not known. Only a press has a use for it.
    /// </summary>
    void Key(int scancode, string? symbol, bool pressed) => Key(scancode, pressed);

    /// <summary>Text as such, for a keyboard that has characters and no keys, like a phone's.</summary>
    void Text(string text);

    /// <summary>Lets go of every key and button held, for when the window stops hearing about them.</summary>
    void ReleaseAll();

    /// <summary>
    /// Whether the computer draws letters and windows larger itself when it is told to. The picture of one that does not
    /// can only be enlarged here, which makes it soft.
    /// </summary>
    bool Scales => false;

    /// <summary>The name of the drive the desktop has for files dropped on it, or null where it has none.</summary>
    string? DropDrive => null;

    /// <summary>The folder behind <see cref="DropDrive"/>, where this computer runs the session.</summary>
    string? DropFolder => null;

    /// <summary>
    /// Asks the server for a desktop of this size. A server that cannot change it keeps the old one.
    /// <paramref name="scale"/> is how large letters and windows are to be on it, in percent, for one that
    /// <see cref="Scales"/>.
    /// </summary>
    void Resize(int width, int height, int scale = 100);
}

public static class RdpSizes
{
    /// <summary>
    /// The sides an xrdp desktop may have are multiples of this. xrdp 0.10 sends the picture in squares of 64 and drops
    /// the session when one reaches past the edge (neutrinolabs/xrdp#3998).
    /// </summary>
    public const int XrdpStep = 64;

    /// <summary>The desktop size to ask for: within what the protocol takes, with an even width.</summary>
    public static (int Width, int Height) Fit(int width, int height, int step = 1)
    {
        int Side(int value)
        {
            int fitted = Math.Clamp(value, 200, 8192) / step * step;
            return fitted < 200 ? fitted + step : fitted;
        }

        return (Side(width) & ~1, Side(height));
    }
}

public interface IRdpConnector
{
    /// <summary>
    /// Connects and logs in. <paramref name="trust"/> is asked about the server's certificate, by its fingerprint,
    /// before anything secret is sent.
    /// </summary>
    Task<IRdpSession> ConnectAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation);
}

public static class RdpSupport
{
    /// <summary>Null on a platform whose build carries no Remote Desktop library.</summary>
    public static IRdpConnector? Connector { get; set; }
}

/// <summary>Nothing spoke Remote Desktop: the connection ended before the server had answered.</summary>
public sealed class RdpNoAnswerException(Exception inner) : IOException(inner.Message, inner);

/// <summary>The server did not accept the user name and password.</summary>
public sealed class RdpLoginException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The server's certificate was not accepted, so nothing was sent to it.</summary>
public sealed class RdpCertificateRejectedException() : Exception(L.T("The server's certificate was not accepted."));
