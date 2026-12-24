using System.Text;
using Elio.Core;

namespace Elio.Terminal;

/// <content>Talking to a server that does not speak UTF-8.</content>
public sealed partial class TerminalSession
{
    // Changed, and used for reading, only inside _terminalGate. Writing takes the reference once and keeps no state.
    private volatile ServerCharset? _charset;

    /// <summary>
    /// The character set the other side speaks when that is not UTF-8, by name: what arrives is read as that set,
    /// and what is typed or pasted is written in it. Null is UTF-8, and so is every name
    /// <see cref="Charsets.Find"/> does not take. Set it before <see cref="Start"/>: changed in the middle of a
    /// character, it would cut that character in two.
    /// </summary>
    /// <remarks>
    /// The engine, the output log, the recording and the rules that watch the output all go on working in UTF-8,
    /// since the bytes are turned into it before any of them sees them. File transfers are not touched: they move
    /// bytes that are no text, and are taken out of the stream before it gets here. Neither are the bytes that
    /// were never text to begin with: the ones sent as they are for a serial device, the terminal's own answers
    /// to a program's questions, and the reports of the mouse.
    /// </remarks>
    public string? Charset
    {
        get => _charset?.Name;
        set
        {
            ServerCharset? charset = ServerCharset.For(value);
            lock (_terminalGate) _charset = charset;
        }
    }

    // Called inside _terminalGate, where Feed is. The answer is only good until the next call.
    private ReadOnlySpan<byte> FromServer(ReadOnlySpan<byte> data) => _charset is { } charset ? charset.Read(data) : data;

    private byte[] ToServer(string text) => _charset is { } charset ? charset.Write(text) : Encoding.UTF8.GetBytes(text);

    // What the engine made of a key or of pasted text, which it writes as UTF-8.
    private byte[] ToServer(ReadOnlySpan<byte> utf8) => _charset is { } charset ? charset.Write(utf8) : utf8.ToArray();
}
