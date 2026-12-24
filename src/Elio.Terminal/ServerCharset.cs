using System.Text;
using Elio.Core;

namespace Elio.Terminal;

/// <summary>
/// Stands between the terminal, which works in UTF-8 throughout, and a server that speaks another character set:
/// what the server sends is read as its set and handed on as UTF-8, and what is typed is written in its set.
/// </summary>
/// <remarks>
/// What a server sends is not trusted, and nothing it sends can make this throw: bytes that are no character of the
/// set come out as U+FFFD. The set itself comes from <see cref="Charsets.Find"/>, which only gives out sets that
/// leave ASCII alone, so everything a terminal and a program exchange besides letters passes through unchanged.
/// </remarks>
public sealed class ServerCharset
{
    private readonly Encoding _charset;
    private readonly Decoder _decoder;

    // Whether the read before this one may have ended in the middle of a character, which the decoder then holds.
    private bool _halfCharacter;

    // Kept between reads, so that a flood of output does not make a new pair of these for every piece of it.
    private char[] _chars = [];
    private byte[] _utf8 = [];

    private ServerCharset(Encoding charset, string name)
    {
        _charset = charset;
        _decoder = charset.GetDecoder();
        Name = name;
    }

    /// <summary>The set's name, as <see cref="Charsets.NameOf"/> gives it.</summary>
    public string Name { get; }

    /// <summary>The set of this name, or null where the name means UTF-8, which is also what every unknown name means.</summary>
    public static ServerCharset? For(string? name) =>
        Charsets.Find(name) is { } charset && Charsets.NameOf(name) is { } known ? new ServerCharset(charset, known) : null;

    /// <summary>
    /// What the server sent, as UTF-8. A character that arrives in two reads comes out whole with the second.
    /// </summary>
    /// <remarks>
    /// One caller at a time, since half a character may be waiting between calls. The answer is only good until
    /// the next call.
    /// </remarks>
    public ReadOnlySpan<byte> Read(ReadOnlySpan<byte> data)
    {
        int count = 0;
        int at = 0;
        while (at < data.Length)
        {
            // The control characters are handed through as they are, each one ending whatever was in front of it.
            // In these sets none of them is ever the second half of a character, but a decoder left to itself
            // takes whatever follows a first half for the second: a stray byte in front of an escape character
            // would swallow it, and the sequence it began would be shown as text. This way bytes that are no
            // text can never undo or reshape a control sequence beside them.
            int control = data[at..].IndexOfAnyInRange((byte)0x00, (byte)0x1F);
            ReadOnlySpan<byte> text = control < 0 ? data[at..] : data.Slice(at, control);
            bool ended = control >= 0;

            if (!text.IsEmpty || _halfCharacter)
            {
                RoomForChars(count + _decoder.GetCharCount(text, ended) + 1);
                count += _decoder.GetChars(text, _chars.AsSpan(count), ended);
                _halfCharacter = !ended;
            }

            if (!ended) break;

            RoomForChars(count + 1);
            _chars[count++] = (char)data[at + control];
            at += control + 1;
        }

        int most = Encoding.UTF8.GetMaxByteCount(count);
        if (_utf8.Length < most) _utf8 = new byte[Math.Max(most, _utf8.Length * 2)];
        return _utf8.AsSpan(0, Encoding.UTF8.GetBytes(_chars.AsSpan(0, count), _utf8));
    }

    private void RoomForChars(int needed)
    {
        if (_chars.Length < needed) Array.Resize(ref _chars, Math.Max(needed, Math.Max(256, _chars.Length * 2)));
    }

    /// <summary>
    /// Text on its way to the server, in the server's set. A letter the set does not have is sent as a question
    /// mark. Safe to call from any thread: nothing is kept from one call to the next.
    /// </summary>
    public byte[] Write(string text) => _charset.GetBytes(text);

    /// <summary>The same for what the engine made of a key or of pasted text, which it writes as UTF-8.</summary>
    public byte[] Write(ReadOnlySpan<byte> utf8) => _charset.GetBytes(Encoding.UTF8.GetString(utf8));
}
