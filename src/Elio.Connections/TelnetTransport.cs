using System.Net.Sockets;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Connections;

/// <summary>Takes the Telnet commands out of what a server sends and works out the answers.</summary>
/// <remarks>Kept apart from the socket so it can be tried byte by byte.</remarks>
internal sealed class TelnetProtocol
{
    private const byte Iac = 255;
    private const byte Dont = 254;
    private const byte Do = 253;
    private const byte Wont = 252;
    private const byte Will = 251;
    private const byte SubBegin = 250;
    private const byte NoOperation = 241;
    private const byte SubEnd = 240;

    private const byte OptBinary = 0;
    private const byte OptEcho = 1;
    private const byte OptSuppressGoAhead = 3;
    private const byte OptTerminalType = 24;
    private const byte OptWindowSize = 31;

    private const int MaxSubnegotiation = 512;

    private enum State
    {
        Data,
        Command,
        Option,
        Sub,
        SubCommand,
    }

    /// <summary>
    /// Where the two sides stand on an option that either of them may ask for, by the rules of RFC 1143: a question
    /// of our own is remembered until it is answered, so that the answer is not taken for a question and answered in
    /// turn, and a change of mind while one is open waits for that answer.
    /// </summary>
    private enum Standing
    {
        No,
        Yes,
        WantNo,
        WantNoThenYes,
        WantYes,
        WantYesThenNo,
    }

    private readonly List<byte> _sub = [];

    // What has been agreed, so a server repeating itself is not answered again and again.
    private readonly bool?[] _weDo = new bool?[256];
    private readonly bool?[] _theyDo = new bool?[256];

    // BINARY, for what Elio sends and for what the server sends. It is the one option Elio also asks for itself.
    private Standing _weSendBinary;
    private Standing _theySendBinary;

    // A file transfer has the connection, and which of the two was switched to BINARY for it, to be switched back.
    private bool _transfer;
    private bool _weSwitched;
    private bool _theySwitched;

    private State _state;
    private byte _verb;
    private bool _afterReturn;
    private int _columns;
    private int _rows;

    // Telnet writes terminal names in capitals, and servers put them in lower case for TERM.
    private readonly byte[] _terminalType;

    /// <param name="terminalType">What the terminal calls itself when the server asks. Anything <see cref="TerminalTypes"/> does not take counts as the usual name.</param>
    public TelnetProtocol(int columns, int rows, string? terminalType = null)
    {
        (_columns, _rows) = (columns, rows);
        _terminalType = System.Text.Encoding.ASCII.GetBytes(TerminalTypes.For(terminalType).ToUpperInvariant());
    }

    /// <summary>The other side speaks Telnet, rather than being some plain service on a port.</summary>
    public bool Negotiated { get; private set; }

    // Having said WONT, Elio is back to the rules for text at once, whenever the server confirms it.
    private bool Binary => _weSendBinary == Standing.Yes;

    // The server goes on in BINARY until its WONT arrives, which is the point in its output where it stopped. One that
    // was asked at the start of a file transfer and has not answered is one that knows nothing of the option, and such
    // a server sends its bytes as they are: BusyBox's does. Its answer, had it given one, would be here before the file.
    private bool TheirsIsBinary =>
        _theySendBinary is Standing.Yes or Standing.WantNo or Standing.WantNoThenYes || (_transfer && _theySendBinary == Standing.WantYes);

    // A plain service on a port knows nothing of Telnet. A file to or from it passes exactly as it is: no byte of it
    // is a command, and none is doubled.
    private bool Untouched => _transfer && !Negotiated;

    /// <summary>Reads what arrived. Text goes to <paramref name="text"/>, answers to send back go to <paramref name="replies"/>.</summary>
    /// <returns>How many bytes of text there are.</returns>
    public int Receive(ReadOnlySpan<byte> data, Span<byte> text, List<byte> replies)
    {
        if (Untouched)
        {
            data.CopyTo(text);
            _afterReturn = false;
            return data.Length;
        }

        int written = 0;
        foreach (byte b in data)
        {
            switch (_state)
            {
                case State.Data:
                    if (b == Iac)
                    {
                        _state = State.Command;
                    }
                    else if (_afterReturn && b == 0 && !TheirsIsBinary)
                    {
                        // A carriage return on its own travels as CR NUL.
                        _afterReturn = false;
                    }
                    else
                    {
                        _afterReturn = b == (byte)'\r';
                        text[written++] = b;
                    }

                    break;

                case State.Command:
                    if (b == Iac)
                    {
                        text[written++] = Iac;
                        _state = State.Data;
                    }
                    else if (b is Do or Dont or Will or Wont)
                    {
                        _verb = b;
                        _state = State.Option;
                    }
                    else if (b == SubBegin)
                    {
                        _sub.Clear();
                        _state = State.Sub;
                    }
                    else
                    {
                        // Go-ahead, no-op and the like need no answer.
                        _state = State.Data;
                    }

                    break;

                case State.Option:
                    Negotiated = true;
                    Negotiate(_verb, b, replies);
                    _state = State.Data;
                    break;

                case State.Sub:
                    if (b == Iac) _state = State.SubCommand;
                    else if (_sub.Count < MaxSubnegotiation) _sub.Add(b);
                    break;

                case State.SubCommand:
                    if (b == SubEnd)
                    {
                        Subnegotiate(replies);
                        _state = State.Data;
                    }
                    else
                    {
                        if (b == Iac && _sub.Count < MaxSubnegotiation) _sub.Add(Iac);
                        _state = State.Sub;
                    }

                    break;
            }
        }

        return written;
    }

    private void Negotiate(byte verb, byte option, List<byte> replies)
    {
        if (option == OptBinary)
        {
            if (verb is Do or Dont)
            {
                if (Answered(ref _weSendBinary, verb == Do) is bool confirm) replies.AddRange([Iac, confirm ? Will : Wont, OptBinary]);
            }
            else if (Answered(ref _theySendBinary, verb == Will) is bool accept)
            {
                replies.AddRange([Iac, accept ? Do : Dont, OptBinary]);
            }

            return;
        }

        if (verb is Do or Dont)
        {
            bool agree = verb == Do && option is OptTerminalType or OptWindowSize or OptSuppressGoAhead;
            if (verb == Dont) agree = false;
            if (_weDo[option] == agree) return;

            _weDo[option] = agree;
            replies.AddRange([Iac, agree ? Will : Wont, option]);
            if (agree && option == OptWindowSize) AppendWindowSize(replies);
        }
        else
        {
            bool agree = verb == Will && option is OptEcho or OptSuppressGoAhead;
            if (verb == Wont) agree = false;
            if (_theyDo[option] == agree) return;

            _theyDo[option] = agree;
            replies.AddRange([Iac, agree ? Do : Dont, option]);
        }
    }

    /// <summary>
    /// The server's word on one direction of BINARY: yes (DO, WILL) or no (DONT, WONT). Returns what to say back: yes,
    /// no, or nothing when its word was the answer to a question of Elio's or changes nothing.
    /// </summary>
    private static bool? Answered(ref Standing standing, bool yes)
    {
        switch (standing)
        {
            case Standing.No when yes:
                // The server's own idea, and a harmless one.
                standing = Standing.Yes;
                return true;

            case Standing.Yes when !yes:
                standing = Standing.No;
                return false;

            case Standing.WantNo:
                standing = Standing.No;
                return null;

            case Standing.WantNoThenYes when yes:
                standing = Standing.Yes;
                return null;

            case Standing.WantNoThenYes:
                // Now that the no is confirmed, the yes that was waiting behind it is asked for.
                standing = Standing.WantYes;
                return true;

            case Standing.WantYes:
                standing = yes ? Standing.Yes : Standing.No;
                return null;

            case Standing.WantYesThenNo when yes:
                standing = Standing.WantNo;
                return false;

            case Standing.WantYesThenNo:
                standing = Standing.No;
                return null;

            default:
                return null;
        }
    }

    /// <summary>Elio's own wish for one direction of BINARY. Returns what to say to the server now, if anything.</summary>
    private static bool? Ask(ref Standing standing, bool yes)
    {
        switch (standing)
        {
            case Standing.No when yes:
                standing = Standing.WantYes;
                return true;

            case Standing.Yes when !yes:
                standing = Standing.WantNo;
                return false;

            case Standing.WantNo or Standing.WantNoThenYes:
                standing = yes ? Standing.WantNoThenYes : Standing.WantNo;
                return null;

            case Standing.WantYes or Standing.WantYesThenNo:
                standing = yes ? Standing.WantYes : Standing.WantYesThenNo;
                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// A file transfer takes the connection, or gives it back. A file has to arrive byte for byte, which Telnet only
    /// promises once both sides have agreed on BINARY: without it a carriage return travels with a zero behind it that
    /// not every server adds or takes away the same way. So BINARY is asked for, for as long as the transfer lasts.
    /// </summary>
    /// <remarks>
    /// A server may take a moment to answer, or say no, or say nothing. Until it has said yes, what is sent keeps to the
    /// rules for text, and a block that crossed the answer on its way is one the transfer sends again.
    /// </remarks>
    public void SetBinary(bool binary, List<byte> output)
    {
        _transfer = binary;

        // Nothing is asked of a plain service: the question itself would reach whatever is listening as input.
        if (!Negotiated) return;

        if (binary)
        {
            // A side that is in BINARY already, because the server wanted it so, is left as it is afterwards too.
            _weSwitched = _weSendBinary != Standing.Yes;
            _theySwitched = _theySendBinary != Standing.Yes;
        }

        if (_weSwitched && Ask(ref _weSendBinary, binary) is bool offer) output.AddRange([Iac, offer ? Will : Wont, OptBinary]);
        if (_theySwitched && Ask(ref _theySendBinary, binary) is bool request) output.AddRange([Iac, request ? Do : Dont, OptBinary]);
        if (!binary) (_weSwitched, _theySwitched) = (false, false);
    }

    private void Subnegotiate(List<byte> replies)
    {
        // "Send your terminal type."
        if (_sub.Count == 2 && _sub[0] == OptTerminalType && _sub[1] == 1)
        {
            replies.AddRange([Iac, SubBegin, OptTerminalType, 0]);

            // The name may be one a server file brought along. It holds letters, digits and four marks of ASCII and
            // nothing else, so no byte of it is the one that begins a Telnet command, and it cannot end this
            // message early or start another.
            replies.AddRange(_terminalType);
            replies.AddRange([Iac, SubEnd]);
        }
    }

    private void AppendWindowSize(List<byte> output)
    {
        output.AddRange([Iac, SubBegin, OptWindowSize]);
        foreach (int value in (ReadOnlySpan<int>)[_columns >> 8, _columns, _rows >> 8, _rows])
        {
            byte b = (byte)value;
            output.Add(b);
            if (b == Iac) output.Add(Iac);
        }

        output.AddRange([Iac, SubEnd]);
    }

    /// <summary>Records the new size, and writes the message telling the server if it asked to be told.</summary>
    public void Resize(int columns, int rows, List<byte> output)
    {
        (_columns, _rows) = (columns, rows);
        if (_weDo[OptWindowSize] == true) AppendWindowSize(output);
    }

    /// <summary>Prepares typed bytes for the wire.</summary>
    public void Send(ReadOnlySpan<byte> data, List<byte> output)
    {
        if (Untouched)
        {
            output.AddRange(data);
            return;
        }

        foreach (byte b in data)
        {
            output.Add(b);

            // The zero is only for a real Telnet server. A plain service would take it as input.
            if (b == Iac) output.Add(Iac);
            else if (b == (byte)'\r' && Negotiated && !Binary) output.Add(0);
        }

        // BusyBox's server drops a zero that is the last byte it has read, which is how it gets rid of the one behind a
        // carriage return. A block of a file that ends in one would never arrive whole, however often it was sent, so
        // something has to follow it: a command that every server knows and that does nothing.
        if (_transfer && !Binary && data is [.., 0]) output.AddRange([Iac, NoOperation]);
    }
}

/// <summary>A terminal on a server over Telnet. Nothing is encrypted, which is the protocol's nature.</summary>
public sealed class TelnetTransport : ITerminalTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly TelnetProtocol _protocol;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly byte[] _raw = new byte[32 * 1024];
    private volatile bool _lost;

    private TelnetTransport(TcpClient client, int columns, int rows, string? terminalType)
    {
        _client = client;
        _stream = client.GetStream();
        _protocol = new TelnetProtocol(columns, rows, terminalType);
    }

    /// <inheritdoc />
    public bool ConnectionLost => _lost;

    /// <inheritdoc />
    public string Description => "Telnet · " + L.T("unencrypted");

    /// <param name="terminalType">What the terminal calls itself when the server asks. Null means the usual name; see <see cref="TerminalTypes"/>.</param>
    public static async Task<TelnetTransport> ConnectAsync(string host, int port, int columns, int rows, string? terminalType, CancellationToken cancellation)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException(L.T("{0}:{1} did not answer in {2:0} seconds.", host, port, ConnectTimeout.TotalSeconds));
            }

            // An idle session sends nothing, so without this a server that went away would go unnoticed.
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            return new TelnetTransport(client, columns, rows, terminalType);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var replies = new List<byte>();
        try
        {
            while (true)
            {
                // Text never grows while the commands are taken out, so it fits where it is going.
                int count = await _stream.ReadAsync(_raw.AsMemory(0, Math.Min(_raw.Length, buffer.Length)), cancellationToken).ConfigureAwait(false);
                if (count == 0) return 0;

                replies.Clear();
                int text;
                lock (_protocol) text = _protocol.Receive(_raw.AsSpan(0, count), buffer.Span, replies);
                if (replies.Count > 0) await SendRawAsync(replies, cancellationToken).ConfigureAwait(false);
                if (text > 0) return text;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _lost = !cancellationToken.IsCancellationRequested;
            throw new IOException(ErrorText.Of(ex), ex);
        }
    }

    private async ValueTask SendRawAsync(List<byte> data, CancellationToken cancellation)
    {
        byte[] bytes = [.. data];
        await _sending.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _lost = !cancellation.IsCancellationRequested;
            throw new IOException(ErrorText.Of(ex), ex);
        }
        finally
        {
            _sending.Release();
        }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var wire = new List<byte>(data.Length + 8);
        lock (_protocol) _protocol.Send(data.Span, wire);
        return SendRawAsync(wire, cancellationToken);
    }

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        var wire = new List<byte>();
        lock (_protocol) _protocol.Resize(columns, rows, wire);
        return wire.Count == 0 ? ValueTask.CompletedTask : SendRawAsync(wire, cancellationToken);
    }

    /// <inheritdoc />
    public void SetBinary(bool binary)
    {
        var wire = new List<byte>();
        lock (_protocol) _protocol.SetBinary(binary, wire);
        if (wire.Count > 0) _ = AskAsync(wire);
    }

    // Asking is all this does. A connection that is gone is noticed by whoever reads and writes it, not here.
    private async Task AskAsync(List<byte> wire)
    {
        try
        {
            await SendRawAsync(wire, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
