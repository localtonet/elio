using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Elio.Core;

namespace Elio.Connections;

/// <summary>A VNC server to connect to, and what to log in with as far as that is known.</summary>
public sealed record VncTarget(string Host, int Port)
{
    /// <summary>Connects to the server in place of <see cref="Host"/> and <see cref="Port"/> alone, as an <see cref="SshTunnel"/> wants it.</summary>
    public Func<TcpClient, CancellationToken, Task>? Connect { get; init; }

    /// <summary>What <see cref="Connect"/> goes through, for whoever makes the connection somewhere else.</summary>
    public IDesktopWay? Way { get; init; }

    /// <summary>
    /// The account to log in as, for a server that asks for one: a Mac's Screen Sharing does. Empty for the servers
    /// that know a password and nothing else.
    /// </summary>
    public string User { get; init; } = string.Empty;

    /// <summary>
    /// Null as long as nobody was asked for it. A server that wants one is then left again, with a
    /// <see cref="VncLoginNeededException"/>, and connected to anew once there is an answer.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>
    /// Go on with a server that lets anyone in. Otherwise it is left again, with a <see cref="VncUnprotectedException"/>,
    /// so that nobody takes it for a protected one.
    /// </summary>
    public bool AllowUnprotected { get; init; }

    /// <summary>Share this computer's text clipboard with the desktop.</summary>
    public bool Clipboard { get; init; }

    /// <summary>The encodings to ask for in place of the usual ones, most wanted first. Tests compare them with it.</summary>
    internal IReadOnlyList<int>? Encodings { get; init; }

    /// <summary>How long the server may stay silent before it has been answered who is there.</summary>
    internal TimeSpan HandshakeStep { get; init; } = VncLimits.HandshakeStep;

    /// <summary>How long the whole handshake may take.</summary>
    internal TimeSpan Handshake { get; init; } = VncLimits.Handshake;

    /// <summary>How long the server may stay silent in the middle of a message.</summary>
    internal TimeSpan Stall { get; init; } = VncLimits.Stall;

    /// <summary>Whose keyboard is typed on, which decides what the keys around the space bar mean.</summary>
    internal VncKeyboard Keyboard { get; init; } =
        OperatingSystem.IsWindows() ? VncKeyboard.Windows : OperatingSystem.IsMacOS() ? VncKeyboard.Mac : VncKeyboard.Other;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Host = ").Append(Host).Append(", Port = ").Append(Port).Append(", User = ").Append(User);
        return true;
    }
}

/// <summary>The server wants to know who is there, and that is not known yet. Nothing was sent to it.</summary>
/// <param name="needsUser">Whether it asks for an account's name as well as a password.</param>
public sealed class VncLoginNeededException(bool needsUser) : Exception(L.T("The server asks for a password."))
{
    public bool NeedsUser { get; } = needsUser;
}

/// <summary>The server lets anyone in who can reach it, and nobody has agreed to that yet.</summary>
public sealed class VncUnprotectedException() : Exception(L.T("The server does not ask for a password."));

/// <summary>Nothing spoke VNC: the connection ended before the server had said anything.</summary>
public sealed class VncNoAnswerException(Exception inner) : IOException(L.T("The other side closed the connection."), inner);

/// <summary>The server said or did something that ends the session, and this is what to tell the user about it.</summary>
public sealed class VncException(string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>What a server sent could not be what the protocol says comes there.</summary>
    /// <param name="part">The protocol's own name for what was being read, which is the same in every language.</param>
    internal static VncException Unreadable(string part, Exception? inner = null) => new(L.T("The server sent {0} data that Elio cannot read.", part), inner);
}

/// <summary>
/// How much a VNC server may ask of this computer. Everything a server sends is read as if an attacker had written
/// it, and each of these is where a length or a size it names stops being believed. Nothing is allocated by a number
/// from the server that has not been held against one of them first.
/// </summary>
internal static class VncLimits
{
    /// <summary>
    /// How long the server may stay silent in the first steps of the handshake. A server answers these in milliseconds;
    /// one that has not after this long is not a VNC server, or is not there.
    /// </summary>
    public static readonly TimeSpan HandshakeStep = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the whole handshake may take, so that a server which sends a byte now and then cannot draw it out. It
    /// is this long because some servers first ask whoever sits at them whether to let the visitor in.
    /// </summary>
    public static readonly TimeSpan Handshake = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the server may stay silent once it has begun a message. Between messages it may be silent for as long
    /// as nothing changes on its screen, but a picture that stops halfway would otherwise be waited for forever, with
    /// the last complete one on screen looking alive.
    /// </summary>
    public static readonly TimeSpan Stall = TimeSpan.FromSeconds(30);

    /// <summary>How long the server gets to answer at all, as for the other kinds of server.</summary>
    public static readonly TimeSpan Connect = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The longest side of a desktop, which is what <see cref="RdpSizes.Fit"/> allows a Remote Desktop too. The picture
    /// is kept twice at four bytes a pixel, so this is also what bounds the memory a server can make Elio take: half a
    /// gigabyte at the very most, and a screen people really have takes a twentieth of that.
    /// </summary>
    public const int LargestSide = 8192;

    /// <summary>The bytes of the desktop's name that are read. A real name is a host name and a few words.</summary>
    public const int LargestName = 4096;

    /// <summary>The bytes of a server's reason for refusing that are read. A real one is a sentence.</summary>
    public const int LargestReason = 4096;

    /// <summary>The characters of a server's own words that are shown, so that a message stays a message.</summary>
    public const int LongestShownText = 200;

    /// <summary>The clipboard text that is taken, the same megabyte the Mac's screen gives and takes.</summary>
    public const int LargestClipboard = 1 << 20;

    /// <summary>
    /// The clipboard text that is read past without being kept. Someone can copy more than a megabyte on the server
    /// and the session should outlive it, but a length beyond this is not text anyone copied.
    /// </summary>
    public const int LargestClipboardSkipped = 16 << 20;

    /// <summary>
    /// The longest side of a pointer's picture that is drawn. Pointers are 24 to 256 pixels; a larger one is read past
    /// and the usual arrow shown in its place.
    /// </summary>
    public const int LargestCursorSide = 512;

    /// <summary>
    /// How often one picture may change the size of the screen. Every change makes a new picture to draw on, for twelve
    /// bytes from the server; a real one changes it once, and says so again for each screen it has.
    /// </summary>
    public const int LargestSizeChanges = 16;

    /// <summary>
    /// The requests and answers that may wait to be sent. A server can cause as many of them as it likes, but one that
    /// reads takes them faster than it causes them, so this many waiting means it has stopped reading. What the user
    /// types is not counted: a long text is a lot to send, and on a slow line it only takes its time.
    /// </summary>
    public const int LargestQueue = 4096;

    /// <summary>
    /// The bytes that are sent in one go. The server gets <see cref="Stall"/> to take them, which the slowest line
    /// manages. And between two of them a long text lets the requests for the next picture pass.
    /// </summary>
    public const int Piece = 4096;

    /// <summary>
    /// The length in bytes of the numbers of Apple's key exchange. macOS sends 128; less than that protects the
    /// account's password with a toy, and more than the upper end only costs time to compute.
    /// </summary>
    public const int SmallestKeyExchange = 128;

    /// <inheritdoc cref="SmallestKeyExchange"/>
    public const int LargestKeyExchange = 512;

    /// <summary>
    /// The longest a ZRLE rectangle's compressed data may claim to be. The pixels are never inflated to more than the
    /// rectangle holds, whatever the length says, so this only catches nonsense early: no encoder needs more than four
    /// bytes a pixel, and the rest is room for the headers of the tiles and of zlib.
    /// </summary>
    public static long LargestZrleBlock(int width, int height) => (long)width * height * 5 + (64 << 10);
}

/// <summary>Words that came from a server, made fit to be shown.</summary>
internal static class VncText
{
    /// <summary>
    /// A server's text as something that can stand in a message: no control characters, nothing that turns the
    /// direction of the text around it, and no longer than a line. The server chooses these bytes freely.
    /// </summary>
    public static string Clean(ReadOnlySpan<byte> bytes, int longest = VncLimits.LongestShownText)
    {
        var clean = new StringBuilder();
        foreach (Rune rune in Encoding.UTF8.GetString(bytes).EnumerateRunes())
        {
            if (clean.Length >= longest) break;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            clean.Append(rune.ToString());
        }

        return clean.ToString().Trim();
    }
}
