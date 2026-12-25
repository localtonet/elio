using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Elio.Core;
using Elio.Terminal.Native;

namespace Elio.Terminal;

// The part of a session that lets a program on the other side put text on this computer's clipboard.
public sealed partial class TerminalSession
{
    // How much a program copies is up to the program. More text than this is nothing anyone pastes.
    private const int MaxClipboardBytes = 16 * 1024 * 1024;

    private volatile bool _takesClipboard;

    // Set by the engine in the middle of taking output, and raised once it has finished.
    private string? _clipboardPending;

    /// <summary>
    /// Whether a program may ask for text to be put on the clipboard. Off until someone who has a clipboard to put it
    /// on turns it on, and from then on a program that asks what this terminal can do is told of it as well.
    /// </summary>
    /// <remarks>
    /// It is about writing only. A program that asks what is on the clipboard gets no answer, whatever this is set to:
    /// that would hand the last thing copied anywhere on this computer, a password as likely as not, to whatever
    /// runs on the server.
    /// </remarks>
    public bool TakesClipboard
    {
        get => _takesClipboard;
        set => _takesClipboard = value;
    }

    /// <summary>
    /// A program copied something, as vim, tmux and many others do with OSC 52, and <see cref="TakesClipboard"/> lets it.
    /// Raised on the thread output arrives on, once per batch of output, with the text that was copied last.
    /// </summary>
    public event Action<string>? ClipboardWritten;

    // Runs inside the engine's write as well, and everything it is given is gone once it returns.
    [UnmanagedCallersOnly]
    private static unsafe void OnEngineClipboard(nint terminal, nint userdata, Ghostty.ClipboardWrite* write)
    {
        var session = (TerminalSession)GCHandle.FromIntPtr(userdata).Target!;
        var reply = new Ghostty.ClipboardWriteReply { Size = (nuint)sizeof(Ghostty.ClipboardWriteReply), Result = session.TakeCopied(write) };
        write->Reply(write, &reply);
    }

    /// <summary>Takes note of the text a program wants copied, and says how that went in the engine's words.</summary>
    private unsafe int TakeCopied(Ghostty.ClipboardWrite* write)
    {
        // No contents at all asks for the clipboard to be emptied. What the user has on it is theirs, so it stays.
        if (!_takesClipboard || write->ContentsLength == 0) return Ghostty.ClipboardWriteDenied;

        // The newer of the sequences can bring one thing in several forms, a picture and its name for example. OSC 52
        // only ever brings text.
        for (nuint i = 0; i < write->ContentsLength; i++)
        {
            Ghostty.ClipboardContent content = write->Contents[i];
            if (!IsPlainText(content.Mime)) continue;
            if (content.Data.Pointer is null || content.Data.Length is 0 or > MaxClipboardBytes) return Ghostty.ClipboardWriteDenied;

            _clipboardPending = TextOf(new ReadOnlySpan<byte>(content.Data.Pointer, (int)content.Data.Length));
            return Ghostty.ClipboardWriteSuccess;
        }

        return Ghostty.ClipboardWriteUnsupported;
    }

    // With or without what may follow it, such as "text/plain;charset=utf-8".
    private static unsafe bool IsPlainText(Ghostty.NativeString mime)
    {
        ReadOnlySpan<byte> plain = "text/plain"u8;
        return mime.Pointer is not null && mime.Length >= (nuint)plain.Length
            && Ascii.EqualsIgnoreCase(new ReadOnlySpan<byte>(mime.Pointer, plain.Length), plain);
    }

    /// <summary>
    /// Reads what was copied. It travels as base64, so the character set of a server that does not speak UTF-8 has not
    /// been turned into it on the way in, as the rest of its output is.
    /// </summary>
    private string TextOf(ReadOnlySpan<byte> copied) =>
        !Utf8.IsValid(copied) && Charsets.Find(Charset) is { } own ? own.GetString(copied) : Encoding.UTF8.GetString(copied);
}
