using System.Threading.Channels;
using Elio.Core;

namespace Elio.Terminal;

/// <summary>The file transfers a user starts by hand, for a line whose other side speaks nothing newer.</summary>
public enum ModemProtocol
{
    /// <summary>One file in blocks of 128 bytes. Neither its name nor its size goes along.</summary>
    Xmodem,

    /// <summary>Xmodem in blocks of 1024 bytes, which is quicker where the receiver takes them.</summary>
    Xmodem1K,

    /// <summary>Any number of files, each announced with its name and size.</summary>
    Ymodem,
}

/// <summary>What an Xmodem or Ymodem transfer needs from the app.</summary>
public interface IModemHost
{
    /// <summary>
    /// A file is arriving. Ymodem announces a name, a size and sometimes a time, and none of them can be trusted. Xmodem
    /// announces nothing, so the name is empty and the size is -1. Returns where to save it, or null to stop the
    /// transfer: neither protocol can leave one file out and go on.
    /// </summary>
    Task<Stream?> AcceptFileAsync(string name, long size, DateTimeOffset? modified, CancellationToken cancellation);

    /// <summary>A file that was accepted has ended, successfully or not.</summary>
    void FinishFile(Stream file, bool complete);

    void ShowProgress(string name, long done, long total);

    /// <summary>The transfer is over. The argument says what went wrong, if anything did.</summary>
    void Finished(string? problem);
}

/// <summary>A file to send: what Ymodem announces about it, and how to open it when its turn comes.</summary>
/// <param name="Name">The name alone, without the folder it is in.</param>
/// <param name="Size">How many bytes it has, or -1 when that is not known.</param>
/// <param name="Modified">When it was last changed, if that is known.</param>
/// <param name="Open">Opens it for reading. Called once, when its turn has come.</param>
public sealed record ModemFile(string Name, long Size, DateTimeOffset? Modified, Func<CancellationToken, Task<Stream>> Open)
{
    /// <summary>A file on this computer.</summary>
    /// <exception cref="IOException">It is not there, or it cannot be looked at.</exception>
    public static ModemFile FromPath(string path)
    {
        var info = new FileInfo(path);
        return new ModemFile(
            info.Name,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc),
            _ => Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous)));
    }
}

/// <summary>
/// How long an Xmodem or Ymodem transfer waits for the other side, and how far it lets it go. The tests shorten
/// these, so that they need not wait the way a person at a serial line does.
/// </summary>
internal sealed record ModemLimits
{
    /// <summary>What the protocols' own descriptions and lrzsz use, give or take.</summary>
    public static ModemLimits Default { get; } = new();

    /// <summary>How long a sender waits to be asked for the first block, and then for the answer to each block.</summary>
    public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a receiver waits after asking an Xmodem sender for CRC before it asks again.</summary>
    public TimeSpan Invitation { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a receiver waits for a block to begin.</summary>
    public TimeSpan Block { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a block may pause once it has begun.</summary>
    public TimeSpan Gap { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long nothing must arrive for the line to count as quiet.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How long a side that gave up listens for the other one to go on as if nothing had been said. lrzsz hears nothing
    /// for a second around the end of each file, so this is a little longer than that.
    /// </summary>
    public TimeSpan Unheard { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// The most that letting the rest of an exchange go by may take once it was given up. A block that had begun needs
    /// most of this on a slow line, and the terminal has to wait for its connection meanwhile.
    /// </summary>
    public TimeSpan Goodbye { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The most a file may grow to when nothing said how large it is. Xmodem never says.</summary>
    public long MaxUnannouncedSize { get; init; } = 4L * 1024 * 1024 * 1024;
}

/// <summary>
/// One Xmodem or Ymodem exchange, written as straight-line code that pulls bytes as it needs them. Used with
/// <c>rx</c>, <c>sx</c>, <c>rb</c> and <c>sb</c> on a server, and with the boot loaders of devices on a serial line.
/// </summary>
/// <remarks>
/// Nothing in the output announces these protocols the way a marker announces Zmodem, and from the moment an
/// exchange starts every byte counts as part of it. So the user starts one, after starting the other side by hand.
/// </remarks>
internal sealed class ModemTransfer
{
    internal const int SmallBlock = 128;
    internal const int LargeBlock = 1024;

    private const byte Soh = 0x01;
    private const byte Stx = 0x02;
    private const byte Eot = 0x04;
    private const byte Ack = 0x06;
    private const byte Backspace = 0x08;
    private const byte Nak = 0x15;
    private const byte Can = 0x18;
    private const byte Sub = 0x1A;

    // Ctrl+U, to a shell.
    private const byte EmptyLine = Nak;
    private const byte WantCrc = (byte)'C';
    private const byte WantStream = (byte)'G';

    private const int MaxRetries = 10;
    private const int CancelBytes = 8;

    // A receiver asks for CRC this many times before it settles for the checksum of a sender too old to know CRC.
    private const int CrcInvitations = 4;

    // Enough to let the rest of a block that went wrong, and one sent again on top of it, go by.
    private const int MaxDrained = 4 * (LargeBlock + 5);

    // An end of file that comes before the size Ymodem announced is asked about this often before it is believed.
    private const int EarlyEnds = 3;

    // More than any program sends to say that it gives up: lrzsz sends ten CAN and ten backspaces.
    private const int MaxGoodbye = 64;

    // How often the other side is told that the exchange is over, if it goes on as if it had not heard. A device that
    // knows no way to be told would otherwise be told for as long as it asks.
    private const int MaxTold = 3;

    // How much of what the other side wrote besides the exchange is kept for the terminal. A program that prints without
    // end must not fill the memory.
    private const int MaxText = 64 * 1024;

    // What listening gives back in place of an answer: none in time, and none because the receiver has left.
    private const int Silence = -1;
    private const int Left = -2;

    // What a receiver may say, by what it is asked: to begin, to answer its first block or the end, and to answer a block.
    private static readonly byte[] Invitations = [WantCrc, WantStream, Nak];
    private static readonly byte[] FirstAnswers = [Ack, Nak, WantCrc];
    private static readonly byte[] Answers = [Ack, Nak];

    private enum Arrival
    {
        Nothing,
        Damaged,
        Block,
        EndOfFile,
    }

    private sealed class Aborted(string message, bool byOtherSide = false) : Exception(message)
    {
        /// <summary>The other side gave up, so there is nobody left to tell.</summary>
        public bool ByOtherSide => byOtherSide;
    }

    private readonly Channel<byte[]> _incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleWriter = true, SingleReader = true });
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _send;
    private readonly IModemHost _host;
    private readonly ModemLimits _limits;
    private readonly CancellationTokenSource _cancel = new();
    private readonly ModemProtocol _protocol;
    private readonly IReadOnlyList<ModemFile>? _files;

    // A block as it travels, without the byte that opens it: its number twice over, the data, and the check.
    private readonly byte[] _frame = new byte[2 + LargeBlock + 2];
    private byte[] _current = [];
    private int _offset;

    // How blocks are checked, which the receiver decides: a CRC of two bytes, or a sum of one.
    private bool _crc;

    // Ymodem-G: the receiver asked for the blocks without answering each one.
    private bool _streaming;

    // A block has begun to arrive since the file was asked for, so its sender understood how it was asked.
    private bool _answered;

    // The other side has said something that belongs to the exchange, so it is there and it is not only a shell.
    private bool _met;

    // What came from the other side that is no part of the exchange, since it last said something that is. The terminal
    // gets it in the end, because it is what a shell or a program wrote: a prompt, or why nobody answers.
    private readonly MemoryStream _text = new();

    // How much of a block was still to come when reading it was cut short. Zero when none was being read.
    private int _unread;

    private ModemTransfer(ModemProtocol protocol, IReadOnlyList<ModemFile>? files, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, IModemHost host, ModemLimits? limits)
    {
        _protocol = protocol;
        _files = files;
        _send = send;
        _host = host;
        _limits = limits ?? ModemLimits.Default;
    }

    /// <summary>An exchange that sends the files given, in their order. Xmodem carries one file, so it sends the first.</summary>
    public static ModemTransfer Sending(ModemProtocol protocol, IReadOnlyList<ModemFile> files, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, IModemHost host, ModemLimits? limits = null) =>
        new(protocol, files, send, host, limits);

    /// <summary>An exchange that takes what the other side sends. Blocks of either size are taken, whichever Xmodem was asked for.</summary>
    public static ModemTransfer Receiving(ModemProtocol protocol, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, IModemHost host, ModemLimits? limits = null) =>
        new(protocol, null, send, host, limits);

    /// <summary>Hands over bytes from the other side. Returns false once the exchange no longer wants them.</summary>
    public async ValueTask<bool> ReceiveAsync(byte[] data, CancellationToken cancellation)
    {
        try
        {
            await _incoming.Writer.WriteAsync(data, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    /// <summary>The user wants it stopped.</summary>
    public void Cancel() => _cancel.Cancel();

    /// <summary>The connection went away.</summary>
    public void ConnectionEnded() => _incoming.Writer.TryComplete();

    /// <summary>What arrived that was no part of the exchange, or after it had finished. It belongs to the terminal.</summary>
    public List<byte[]> TakeLeftovers()
    {
        _incoming.Writer.TryComplete();
        var leftovers = new List<byte[]>();
        if (_text.Length > 0) leftovers.Add(_text.ToArray());
        if (_offset < _current.Length) leftovers.Add(_current[_offset..]);
        while (_incoming.Reader.TryRead(out byte[]? more)) leftovers.Add(more);
        return leftovers;
    }

    public async Task RunAsync()
    {
        string? problem = null;
        try
        {
            if (_files is null) await ReceiveFilesAsync().ConfigureAwait(false);
            else await SendFilesAsync(_files).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Stopping it on purpose needs no explanation. Anything else does, whatever it was: the app has to hear
            // that the exchange is over, or the pane would wait for it for ever.
            if (!_cancel.IsCancellationRequested)
            {
                problem = ex switch
                {
                    ChannelClosedException => L.T("The other side closed the connection."),
                    OperationCanceledException => L.T("The server stopped answering."),
                    _ => ErrorText.Of(ex),
                };
            }

            // The other side is told, unless it was the one to give up or is no longer there.
            bool theirs = ex is Aborted { ByOtherSide: true };
            if (ex is not ChannelClosedException)
            {
                if (!theirs) await TrySendCancelAsync().ConfigureAwait(false);
                await SettleAsync(theirs).ConfigureAwait(false);
            }
        }

        _host.Finished(problem);
    }

    // Two of these in a row are what the protocols ask for. lrzsz sends more, and backspaces after them, so that a
    // shell that got them in place of the program is left with an empty line. That works in a shell that edits its line
    // itself. A simple one leaves the line to the system, which knows the backspace by another code, so Ctrl+U comes
    // last: it empties the line in both. It is the NAK of the protocols, and nobody who read the rest waits for one.
    // All of it is not waited for long: a line that is held back sends it on once it is let go, whether or not anybody
    // waits, and the user wants the terminal back.
    private async Task TrySendCancelAsync(bool confirmEnd = false)
    {
        try
        {
            byte[] confirmed = confirmEnd ? [Ack] : [];
            byte[] cancel = [.. confirmed, .. Enumerable.Repeat(Can, CancelBytes), .. Enumerable.Repeat(Backspace, CancelBytes), EmptyLine];
            await WriteAsync(cancel, _limits.Gap, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing left to tell. Whatever the connection threw, the app still has to hear that the exchange is over.
        }
    }

    /// <summary>
    /// After an exchange was given up, sees to it that the other side has heard, and lets what is still on its way go
    /// by, so that it does not reach the screen as text: the block a sender had begun before it heard, and the CAN and
    /// backspaces a program says goodbye with.
    /// </summary>
    /// <remarks>
    /// A block is a kilobyte of a file's bytes, and a terminal takes some of those for commands. Only what has the
    /// shape of a block or of a goodbye is dropped, and no more than one of each: anything else, such as the prompt
    /// that follows, is left for the terminal.
    /// <para>
    /// lrzsz throws away what has arrived whenever it answers a block or asks for a file, and hears nothing at all for a
    /// second around the end of each. With many small files that is most of the time, so a cancel easily falls into it.
    /// The program would then sit in the terminal for a minute or more, and take what the user types for blocks.
    /// </para>
    /// </remarks>
    private async Task SettleAsync(bool goodbyeBegun)
    {
        // Every wait below is short, but a side that sends a byte now and then could string a thousand of them together.
        long deadline = Environment.TickCount64 + (long)_limits.Goodbye.TotalMilliseconds;

        for (int told = 1; !goodbyeBegun && told < MaxTold; told++)
        {
            int said = await GoesOnAsync(deadline).ConfigureAwait(false);
            if (said < 0) break;

            // The end of a file is said again to every answer but one, so that one comes first.
            await TrySendCancelAsync(confirmEnd: said == Eot).ConfigureAwait(false);
        }

        for (int skipped = 0; skipped < MaxGoodbye; skipped++)
        {
            int value = await NextAfterTheEndAsync(_limits.Quiet, deadline).ConfigureAwait(false);
            if (value == Can)
            {
                goodbyeBegun = true;
            }
            else if (value != Backspace || !goodbyeBegun)
            {
                if (value >= 0) _offset--;
                return;
            }
        }
    }

    /// <summary>
    /// What the other side says that belongs to the exchange, although it was told that there is none any more. -1 when
    /// it says nothing of the kind. A block that was on its way is let go by, and does not count.
    /// </summary>
    private async ValueTask<int> GoesOnAsync(long deadline)
    {
        if (_files is null)
        {
            // A sender sends one block after each answer and then waits, so one block is the most that can follow.
            int left = _unread;
            _unread = 0;
            if (left == 0)
            {
                int lead = await NextAfterTheEndAsync(_limits.Unheard, deadline).ConfigureAwait(false);
                if (lead == Eot) return Eot;
                if (lead is Soh or Stx) left = 2 + (lead == Soh ? SmallBlock : LargeBlock) + (_crc ? 2 : 1);
                else if (lead >= 0) _offset--;
            }

            while (left > 0 && await NextAfterTheEndAsync(_limits.Gap, deadline).ConfigureAwait(false) >= 0) left--;
            return -1;
        }

        // A receiver says one byte and waits, or the same one again and again if it is in a hurry. A letter with something
        // else behind it is the beginning of a text, such as the prompt of a Windows shell, and what is behind the answer
        // to the last block may be the goodbye.
        long before = _text.Length;
        int said = await NextAfterTheEndAsync(_limits.Unheard, deadline).ConfigureAwait(false);
        for (int more = 2; said is Ack or Nak or WantCrc or WantStream; more--)
        {
            if (said is WantCrc or WantStream) Keep([(byte)said]);
            int behind = more > 0 ? await NextAfterTheEndAsync(_limits.Quiet, deadline).ConfigureAwait(false) : -1;
            if (behind < 0)
            {
                _text.SetLength(before);
                return said;
            }

            said = behind;
        }

        // A letter with a goodbye behind it was said before the other side heard, and is no text either.
        if (said == Can) _text.SetLength(before);
        if (said >= 0) _offset--;
        return -1;
    }

    /// <summary>
    /// The next byte once the exchange is over, when the user's cancel no longer cuts a wait short. -1 when none came in
    /// the time given or before the deadline, or none can come any more.
    /// </summary>
    private async ValueTask<int> NextAfterTheEndAsync(TimeSpan wait, long deadline)
    {
        while (_offset >= _current.Length)
        {
            if (!_incoming.Reader.TryRead(out byte[]? next))
            {
                double left = Math.Min(wait.TotalMilliseconds, deadline - Environment.TickCount64);
                if (left <= 0) return -1;

                using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(left));
                try
                {
                    next = await _incoming.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
                {
                    return -1;
                }
            }

            _current = next;
            _offset = 0;
        }

        return _current[_offset++];
    }

    // ---- Reading ------------------------------------------------------------------------------

    /// <summary>The next byte, or -1 when none came in the time given.</summary>
    private ValueTask<int> NextAsync(TimeSpan wait) => _offset < _current.Length ? new ValueTask<int>(_current[_offset++]) : NextAfterFillAsync(wait);

    private async ValueTask<int> NextAfterFillAsync(TimeSpan wait) => await FillAsync(wait).ConfigureAwait(false) ? _current[_offset++] : -1;

    /// <summary>Waits for more bytes. Returns false when none came in time. The user's cancel and the end of the connection throw.</summary>
    private async ValueTask<bool> FillAsync(TimeSpan wait)
    {
        while (true)
        {
            // Looked at every time, and not only when there is something to wait for: a side that never stops sending
            // leaves nothing to wait for, and it is the one the user most wants to be rid of.
            _cancel.Token.ThrowIfCancellationRequested();

            if (!_incoming.Reader.TryRead(out byte[]? next))
            {
                if (_incoming.Reader.Completion.IsCompleted) throw new ChannelClosedException();
                if (wait <= TimeSpan.Zero) return false;

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
                limit.CancelAfter(wait);
                try
                {
                    next = await _incoming.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cancel.IsCancellationRequested)
                {
                    return false;
                }
            }

            _current = next;
            _offset = 0;
            if (next.Length > 0) return true;
        }
    }

    /// <summary>Fills the buffer from what arrives. Returns false if the bytes stopped coming before it was full.</summary>
    private async ValueTask<bool> ReadExactAsync(Memory<byte> target)
    {
        while (target.Length > 0)
        {
            // Kept for the case that the wait below ends with the user's cancel: what is still to come then is known.
            _unread = target.Length;
            if (_offset >= _current.Length && !await FillAsync(_limits.Gap).ConfigureAwait(false)) break;

            int take = Math.Min(target.Length, _current.Length - _offset);
            _current.AsSpan(_offset, take).CopyTo(target.Span);
            _offset += take;
            target = target[take..];
        }

        _unread = 0;
        return target.Length == 0;
    }

    /// <summary>
    /// Lets the line fall silent and drops what arrives meanwhile, so that the next thing read is the start of an answer
    /// and not the middle of something older.
    /// </summary>
    private async Task DrainAsync()
    {
        // Counted, because a line that never falls silent must not keep the exchange here: the caller counts each
        // return as one more failure and gives up after a few.
        int dropped = 0;
        do
        {
            if (!_met) Keep(_current.AsSpan(_offset));
            dropped += _current.Length - _offset;
            _offset = _current.Length;
        }
        while (dropped < MaxDrained && await FillAsync(_limits.Quiet).ConfigureAwait(false));
    }

    private void Keep(ReadOnlySpan<byte> text) => _text.Write(text[..(int)Math.Min(text.Length, MaxText - _text.Length)]);

    // The other side is there, and what it wrote so far was not what it had to say.
    private void Meet()
    {
        _met = true;
        _text.SetLength(0);
    }

    // What piled up while the user was being asked. The sender is asked for it again, and so sends it once more,
    // unless all of it is the sender saying that it has given up waiting: then there is nobody left to ask.
    private void DropWaiting()
    {
        int cancels = 0;
        bool onlyGoodbye = true;
        ReadOnlySpan<byte> waiting = _current.AsSpan(_offset);

        // Only what is here now, or a sender that never stops would keep this going.
        for (int left = _incoming.Reader.Count; ; left--)
        {
            foreach (byte value in waiting)
            {
                if (value == Can) cancels++;
                else if (value != Backspace) onlyGoodbye = false;
            }

            if (left <= 0 || !_incoming.Reader.TryRead(out byte[]? more)) break;
            waiting = more;
        }

        _offset = _current.Length;
        if (onlyGoodbye && cancels >= 2) throw new Aborted(L.T("The other side cancelled the transfer."), byOtherSide: true);
    }

    // The other side said it gives up. What it sends along, more of the same and backspaces, is not for the screen.
    private Aborted Cancelled()
    {
        while (_offset < _current.Length && _current[_offset] is Can or Backspace) _offset++;
        return new Aborted(L.T("The other side cancelled the transfer."), byOtherSide: true);
    }

    /// <summary>The CRC that Xmodem made common: sixteen bits, polynomial 0x1021, starting from zero. Zmodem's short frames use the same.</summary>
    internal static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte value in data) crc = ZmodemTransfer.Crc16(crc, value);
        return crc;
    }

    private static byte Checksum(ReadOnlySpan<byte> data)
    {
        byte sum = 0;
        foreach (byte value in data) sum += value;
        return sum;
    }

    /// <summary>
    /// Waits for what a sender says next: a block, the end of a file, or nothing in the time given. A block that
    /// arrived whole is left in the frame, behind its two number bytes.
    /// </summary>
    private async ValueTask<(Arrival What, byte Number, int Length)> ReadBlockAsync(TimeSpan wait)
    {
        bool cancelSeen = false;
        while (true)
        {
            int first = await NextAsync(wait).ConfigureAwait(false);
            switch (first)
            {
                case < 0:
                    return (Arrival.Nothing, 0, 0);

                case Can:
                    // One may be noise. Two in a row, where a block should begin, is the other side giving up. Inside a
                    // block the same bytes are data, which is why they are only counted here.
                    if (cancelSeen) throw Cancelled();
                    cancelSeen = true;
                    continue;

                case Eot:
                    // The end of a file stands alone, because the sender waits for the answer to it. Something right
                    // behind it means a stray byte and not the end. Another EOT is a sender repeating itself.
                    int behind = await NextAsync(_limits.Quiet).ConfigureAwait(false);
                    return (behind is < 0 or Eot ? Arrival.EndOfFile : Arrival.Damaged, 0, 0);

                case Soh or Stx:
                    Meet();
                    _answered = true;
                    int length = first == Soh ? SmallBlock : LargeBlock;
                    int check = _crc ? 2 : 1;
                    if (!await ReadExactAsync(_frame.AsMemory(0, 2 + length + check)).ConfigureAwait(false)) return (Arrival.Damaged, 0, 0);

                    // The number travels twice, the second time with every bit turned over.
                    byte number = _frame[0];
                    if (_frame[1] != (byte)~number) return (Arrival.Damaged, 0, 0);

                    ReadOnlySpan<byte> data = _frame.AsSpan(2, length);
                    bool whole = _crc
                        ? Crc16(data) == ((_frame[2 + length] << 8) | _frame[3 + length])
                        : Checksum(data) == _frame[2 + length];
                    return whole ? (Arrival.Block, number, length) : (Arrival.Damaged, (byte)0, 0);

                default:
                    if (!_met) Keep([(byte)first]);
                    return (Arrival.Damaged, 0, 0);
            }
        }
    }

    // ---- Writing ------------------------------------------------------------------------------

    private Task SendAsync(byte[] data) => WriteAsync(data, _limits.Answer, _cancel.Token);

    private Task SendByteAsync(byte value) => SendAsync([value]);

    /// <summary>Writes to the connection, and waits for that no longer than the time given or than the user wants to.</summary>
    /// <remarks>
    /// A line with flow control holds what is written for as long as the device tells it to, which may be for ever. A
    /// serial port does not let go of a write it has begun, whatever its token says, and some connections do not even
    /// return from the call before the bytes are gone. So the write runs by itself, and it is the wait for it that ends.
    /// </remarks>
    private async Task WriteAsync(byte[] data, TimeSpan limit, CancellationToken cancellation)
    {
        Task write = Task.Run(() => _send(data, cancellation).AsTask(), cancellation);
        try
        {
            await write.WaitAsync(limit, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new Aborted(L.T("The server stopped answering."));
        }
        finally
        {
            // How a write ends that nobody waits for any more is of no interest, but an error in it has to be looked at
            // by somebody, or it would count as one that Elio missed.
            if (!write.IsCompletedSuccessfully) _ = write.ContinueWith(static ended => ended.Exception, TaskScheduler.Default);
        }
    }

    private byte[] MakeFrame(byte number, ReadOnlySpan<byte> data)
    {
        byte[] frame = new byte[3 + data.Length + (_crc ? 2 : 1)];
        frame[0] = data.Length == LargeBlock ? Stx : Soh;
        frame[1] = number;
        frame[2] = (byte)~number;
        data.CopyTo(frame.AsSpan(3));

        if (_crc)
        {
            ushort crc = Crc16(data);
            frame[^2] = (byte)(crc >> 8);
            frame[^1] = (byte)crc;
        }
        else
        {
            frame[^1] = Checksum(data);
        }

        return frame;
    }

    // ---- The other side is sending ----------------------------------------------------------------

    private async Task ReceiveFilesAsync()
    {
        if (_protocol != ModemProtocol.Ymodem)
        {
            await ReceiveFileAsync(null).ConfigureAwait(false);
            return;
        }

        for (bool first = true; ; first = false)
        {
            if (await ReceiveAnnouncementAsync(first).ConfigureAwait(false) is not YmodemFile announced) return;
            await ReceiveFileAsync(announced).ConfigureAwait(false);
        }
    }

    /// <summary>Asks a Ymodem sender for its next file and reads what it says about it. Null when it has no more.</summary>
    private async Task<YmodemFile?> ReceiveAnnouncementAsync(bool first)
    {
        // Between two files the sender may have gone. What is not a block here is a text, and not the rest of a block.
        _met = false;
        _crc = true;
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            await SendByteAsync(WantCrc).ConfigureAwait(false);
            var (what, number, length) = await ReadBlockAsync(_limits.Block).ConfigureAwait(false);
            switch (what)
            {
                case Arrival.Block when number == 0:
                    await SendByteAsync(Ack).ConfigureAwait(false);

                    // A block without a name is how the sender says that was all. Only the first byte is looked at:
                    // lrzsz leaves two bytes at the far end of this block that mean something to programs older still.
                    return _frame[2] == 0 ? null : YmodemFile.Parse(_frame.AsSpan(2, length));

                case Arrival.Block:
                    throw new Aborted(first
                        ? L.T("The other side is not sending with Ymodem. Receive with Xmodem instead.")
                        : L.T("The blocks arrived out of order, so the transfer was stopped."));

                case Arrival.EndOfFile:
                    // The answer to the end of the last file got lost, so the sender said it again.
                    await SendByteAsync(Ack).ConfigureAwait(false);
                    break;

                case Arrival.Damaged:
                    await DrainAsync().ConfigureAwait(false);
                    break;
            }
        }

        throw new Aborted(first
            ? L.T("The other side did not start the transfer. Start its command first, such as rx, sx, rb or sb.")
            : L.T("Too many retries."));
    }

    /// <summary>Takes in one file, block by block, up to the EOT that ends it.</summary>
    private async Task ReceiveFileAsync(YmodemFile? announced)
    {
        string name = announced?.Name ?? string.Empty;
        long size = announced?.Size ?? -1;

        // The user agreed to a file of the size the sender gave, not to whatever it goes on to send, and with Xmodem to
        // no size at all. Without this the other side could fill the disk. Nothing is ever set aside for the size
        // announced either: the file only grows by what has really arrived, so a size that is a lie costs nothing. A
        // size of nothing is what some senders give when they do not know, and lrzsz reads it that way too.
        long limit = size > 0 ? size : _limits.MaxUnannouncedSize;

        Stream? file = null;
        bool complete = false;
        try
        {
            // Ymodem said what is coming, so the user is asked before any of it is taken. Xmodem says nothing, and the
            // place the user chose is left alone until something has really arrived for it.
            if (announced is not null)
            {
                file = await AcceptAsync(announced).ConfigureAwait(false);
                DropWaiting();
            }

            long written = 0;
            byte expected = 1;
            bool started = false;
            int failures = 0;
            int earlyEnds = 0;
            byte request = WantCrc;
            _crc = true;
            _answered = false;

            while (true)
            {
                await SendByteAsync(request).ConfigureAwait(false);
                TimeSpan wait = request == WantCrc && announced is null ? _limits.Invitation : _limits.Block;
                var (what, number, length) = await ReadBlockAsync(wait).ConfigureAwait(false);

                switch (what)
                {
                    case Arrival.Block when number == expected:
                        file ??= await AcceptAsync(null).ConfigureAwait(false);

                        long room = limit - written;
                        if (room <= 0) throw new Aborted(L.T("The server sent more data than expected, so the transfer was stopped."));

                        // The last block is filled up to its size with padding, which is not part of the file. Only a
                        // sender that said how long the file is lets the padding be told from the file.
                        int take = (int)Math.Min(length, room);
                        await file.WriteAsync(_frame.AsMemory(2, take), _cancel.Token).ConfigureAwait(false);
                        written += take;
                        expected++;
                        started = true;
                        failures = 0;
                        request = Ack;
                        _host.ShowProgress(name, written, size);
                        break;

                    case Arrival.Block when number == (byte)(expected - 1) && (started || announced is not null):
                        // Seen before: the answer to it got lost, so it is answered again and not written again. Before
                        // the first block of a Ymodem file, the one seen before is the block that announced it.
                        if (++failures >= MaxRetries) throw new Aborted(L.T("Too many retries."));
                        if (started)
                        {
                            request = Ack;
                        }
                        else
                        {
                            await SendByteAsync(Ack).ConfigureAwait(false);
                            request = WantCrc;
                        }

                        break;

                    case Arrival.Block:
                        throw new Aborted(!started && number == 0
                            ? L.T("The other side is sending with Ymodem. Receive with Ymodem instead.")
                            : L.T("The blocks arrived out of order, so the transfer was stopped."));

                    case Arrival.EndOfFile when size > 0 && written < size:
                        // Ymodem said how long the file is, and this is short of it. Answers carry no numbers, so one
                        // that arrives late can make a sender believe its last block was taken when it was not. Saying
                        // no asks for what is missing. A sender that only repeats the end has nothing more to give, and
                        // the file is not kept as if it were whole.
                        if (++earlyEnds >= EarlyEnds) throw new Aborted(L.T("The file ended before all of it had arrived."));
                        request = started ? Nak : WantCrc;
                        break;

                    case Arrival.EndOfFile:
                        // A file with nothing in it is an end with no blocks before it.
                        file ??= await AcceptAsync(null).ConfigureAwait(false);
                        await file.FlushAsync(_cancel.Token).ConfigureAwait(false);
                        complete = true;
                        await SendByteAsync(Ack).ConfigureAwait(false);
                        return;

                    default:
                        if (++failures >= MaxRetries)
                        {
                            throw new Aborted(started || announced is not null
                                ? L.T("Too many retries.")
                                : L.T("The other side did not start the transfer. Start its command first, such as rx, sx, rb or sb."));
                        }

                        if (what == Arrival.Damaged) await DrainAsync().ConfigureAwait(false);

                        // Until a first block has arrived, the receiver goes on saying how it wants the blocks checked,
                        // and a sender takes NAK to mean the sum. Afterwards NAK only asks for the block again. A sender
                        // that answered with a block, however it arrived, knows the CRC and keeps to it whatever it is
                        // asked next, so only one that said nothing to the question is asked the old way.
                        if (started)
                        {
                            request = Nak;
                        }
                        else if (announced is null && !_answered && failures >= CrcInvitations)
                        {
                            request = Nak;
                            _crc = false;
                        }

                        break;
                }
            }
        }
        finally
        {
            if (file is not null) _host.FinishFile(file, complete);
        }
    }

    private async Task<Stream> AcceptAsync(YmodemFile? announced)
    {
        Stream? file = await _host.AcceptFileAsync(announced?.Name ?? string.Empty, announced?.Size ?? -1, announced?.Modified, _cancel.Token).ConfigureAwait(false);
        if (file is not null) return file;

        // Declined. Neither protocol can leave one file out, so this ends the transfer, and by the user's own choice.
        await _cancel.CancelAsync().ConfigureAwait(false);
        throw new OperationCanceledException();
    }

    // ---- The other side is receiving --------------------------------------------------------------

    private async Task SendFilesAsync(IReadOnlyList<ModemFile> files)
    {
        if (_protocol != ModemProtocol.Ymodem)
        {
            if (files.Count == 0) return;

            await using Stream only = await files[0].Open(_cancel.Token).ConfigureAwait(false);
            await AwaitInvitationAsync().ConfigureAwait(false);
            await SendContentAsync(only, files[0], _protocol == ModemProtocol.Xmodem1K ? LargeBlock : SmallBlock).ConfigureAwait(false);
            await SendEndOfFileAsync(last: true).ConfigureAwait(false);
            return;
        }

        long bytesLeft = files.Sum(file => Math.Max(0, file.Size));
        for (int i = 0; i < files.Count; i++)
        {
            ModemFile file = files[i];
            await using Stream source = await file.Open(_cancel.Token).ConfigureAwait(false);

            await AwaitInvitationAsync().ConfigureAwait(false);
            await SendBlockAsync(0, YmodemFile.MakeBlock(file.Name, file.Size, file.Modified, files.Count - i, bytesLeft), first: true).ConfigureAwait(false);
            bytesLeft -= Math.Max(0, file.Size);

            // The receiver asks once for the announcement and once more for the file itself.
            await AwaitInvitationAsync(announced: true).ConfigureAwait(false);
            await SendContentAsync(source, file, LargeBlock).ConfigureAwait(false);
            await SendEndOfFileAsync(last: i == files.Count - 1).ConfigureAwait(false);
        }

        // An announcement without a name says that was all. Every file has been taken by now, so a receiver that leaves
        // without waiting for this, as some simple ones do, has done nothing that needs reporting.
        bool required = files.Count == 0;
        if (!await AwaitInvitationAsync(required).ConfigureAwait(false)) return;
        await SendBlockAsync(0, new byte[SmallBlock], first: true, required).ConfigureAwait(false);
    }

    /// <summary>Waits for the receiver to ask for what comes next, which also says how it wants the blocks checked.</summary>
    /// <param name="required">Whether a receiver that does not ask is a failure. If not, false is returned for it, and sooner.</param>
    /// <param name="announced">The receiver has just taken the announcement of a file, so it is there and wants the file itself.</param>
    private async Task<bool> AwaitInvitationAsync(bool required = true, bool announced = false)
    {
        int asked = required
            ? await ListenAsync(Invitations, _limits.Answer, lettersAtOnce: announced).ConfigureAwait(false)
            : await ListenAsync(Invitations, _limits.Block, goneAfter: _limits.Invitation).ConfigureAwait(false);
        if (asked < 0)
        {
            if (!required) return false;
            throw new Aborted(_met
                ? L.T("The server stopped answering.")
                : L.T("The other side did not start the transfer. Start its command first, such as rx, sx, rb or sb."));
        }

        Meet();
        (_crc, _streaming) = (asked != Nak, asked == WantStream);
        return true;
    }

    /// <summary>Sends one block, again and again until the receiver has taken it.</summary>
    /// <param name="first">
    /// Nothing has been taken yet in this part of the exchange, so the receiver may still be asking for it to begin.
    /// </param>
    /// <param name="required">Whether a receiver that says nothing to it is a failure.</param>
    private async Task SendBlockAsync(byte number, ReadOnlyMemory<byte> data, bool first, bool required = true)
    {
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            // Built each time round, because the receiver may only now have said which check it wants.
            await SendAsync(MakeFrame(number, data.Span)).ConfigureAwait(false);

            if (_streaming)
            {
                // No answers in this mode. All a receiver can do about a block it did not like is give up.
                LookForCancel();
                return;
            }

            int answer = required
                ? await ListenAsync(first ? FirstAnswers : Answers, _limits.Answer).ConfigureAwait(false)
                : await ListenAsync(FirstAnswers, _limits.Block, goneAfter: _limits.Gap).ConfigureAwait(false);
            switch (answer)
            {
                case Ack:
                    return;

                case WantCrc:
                    // The receiver is still asking to begin, so the block was lost. It also says how to check it.
                    _crc = true;
                    break;

                case < 0:
                    // A receiver that is there asks again when it has waited too long, so silence means it is gone.
                    if (!required) return;
                    throw new Aborted(L.T("The server stopped answering."));
            }
        }

        throw new Aborted(L.T("Too many retries."));
    }

    /// <summary>What the receiver says next: one of the answers given, <see cref="Silence"/> or <see cref="Left"/>.</summary>
    /// <param name="lettersAtOnce">Whether a letter counts without a look at what follows it.</param>
    /// <param name="goneAfter">
    /// Given when the receiver has all it needs and may leave: how long it says nothing after it printed something, until
    /// it counts as gone.
    /// </param>
    /// <remarks>
    /// lrzsz empties its terminal as it leaves, and often throws its own last answer away with that. What arrives instead
    /// is the prompt of the shell it was started from, and from then on every byte sent would be typed into that shell:
    /// the end of a file is Ctrl+D there and closes the session, and a block stays on the line as rubbish. So a text at
    /// that point means that the receiver has left, and a letter inside a text never counts as a request.
    /// </remarks>
    private async ValueTask<int> ListenAsync(byte[] answers, TimeSpan wait, bool lettersAtOnce = false, TimeSpan? goneAfter = null)
    {
        // One deadline for the answer, however much else arrives meanwhile: noise must not keep the wait going.
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        bool cancelSeen = false;
        int printed = 0;
        while (true)
        {
            // Two, because the shortest prompt is a sign and a space, and one alone is a byte the line spoiled.
            bool gone = goneAfter is not null && printed >= 2;
            TimeSpan remaining = TimeSpan.FromMilliseconds(deadline - Environment.TickCount64);
            int value = await NextAsync(gone && goneAfter < remaining ? goneAfter.Value : remaining).ConfigureAwait(false);
            if (value < 0) return gone ? Left : Silence;

            if (value == Can)
            {
                if (cancelSeen) throw Cancelled();
                cancelSeen = true;
                continue;
            }

            cancelSeen = false;
            Keep([(byte)value]);
            if (answers.Contains((byte)value) && (value is Ack or Nak || lettersAtOnce || await StandsAloneAsync((byte)value).ConfigureAwait(false)))
            {
                _text.SetLength(0);
                return value;
            }

            if (value >= 0x20) printed++;

            // Noise that never stops leaves nothing to wait for, so the time is looked at here as well. After this much
            // of it a receiver that may leave has left, and another program is printing.
            if (Environment.TickCount64 >= deadline || (gone && _text.Length >= MaxDrained)) return gone ? Left : Silence;
        }
    }

    /// <summary>
    /// Whether a letter that has just arrived asks for blocks, and is not part of a text: nothing follows it, or the same
    /// letter again and again, which is how a receiver in a hurry asks.
    /// </summary>
    private async ValueTask<bool> StandsAloneAsync(byte letter)
    {
        for (int again = 0; again < 2; again++)
        {
            int next = await NextAsync(_limits.Quiet).ConfigureAwait(false);
            if (next < 0) return true;
            if (next != letter)
            {
                _offset--;
                return false;
            }

            Keep([letter]);
        }

        return true;
    }

    // Looks through what has arrived so far, without waiting for more.
    private void LookForCancel()
    {
        bool cancelSeen = false;
        for (int left = _incoming.Reader.Count; ; left--)
        {
            while (_offset < _current.Length)
            {
                if (_current[_offset++] != Can) cancelSeen = false;
                else if (cancelSeen) throw Cancelled();
                else cancelSeen = true;
            }

            if (left <= 0 || !_incoming.Reader.TryRead(out byte[]? more)) return;
            _current = more;
            _offset = 0;
        }
    }

    /// <summary>Sends what a file holds, in blocks of the size given, with smaller ones for a short rest.</summary>
    private async Task SendContentAsync(Stream source, ModemFile file, int blockSize)
    {
        byte[] block = new byte[LargeBlock];
        long sent = 0;
        byte number = 1;
        bool first = true;

        while (true)
        {
            // No more than was announced, even if the file has grown since: the receiver was told a size and holds
            // the sender to it.
            long left = file.Size >= 0 ? file.Size - sent : blockSize;
            int wanted = (int)Math.Min(blockSize, left);
            int read = wanted > 0 ? await source.ReadAtLeastAsync(block.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, _cancel.Token).ConfigureAwait(false) : 0;
            if (read == 0) break;

            // A large block that is mostly padding costs more than the small ones that hold the same, and Xmodem keeps
            // the padding as part of the file. lrzsz draws the line at the same place.
            int size = blockSize == LargeBlock && read > LargeBlock - SmallBlock ? LargeBlock : SmallBlock;
            for (int offset = 0; offset < read; offset += size)
            {
                int filled = Math.Min(size, read - offset);
                block.AsSpan(offset + filled, size - filled).Fill(Sub);
                await SendBlockAsync(number++, block.AsMemory(offset, size), first).ConfigureAwait(false);
                first = false;
                sent += filled;
                _host.ShowProgress(file.Name, sent, file.Size);
            }

            if (read < wanted) break;
        }
    }

    /// <param name="last">Whether nothing comes after this file, so that the receiver may leave now.</param>
    private async Task SendEndOfFileAsync(bool last)
    {
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            await SendByteAsync(Eot).ConfigureAwait(false);

            // Anything but ACK has the EOT said again. Some receivers refuse the first one on purpose, to be sure that
            // it is one. With Ymodem, one whose ACK got lost has moved on and asks for the next file, which is an answer
            // of a kind. Xmodem knows no next file: a receiver that asks for one there has started over, and would take
            // another EOT for a file with nothing in it. It counts as gone, like one that has left. Both had taken every
            // block before that, so the file is there.
            byte[] answers = _protocol == ModemProtocol.Ymodem ? FirstAnswers : Answers;
            int answer = await ListenAsync(answers, _limits.Answer, goneAfter: last ? _limits.Gap : null).ConfigureAwait(false);
            if (answer is Ack or Left) return;
            if (answer < 0) throw new Aborted(L.T("The server stopped answering."));
        }

        throw new Aborted(L.T("Too many retries."));
    }
}
