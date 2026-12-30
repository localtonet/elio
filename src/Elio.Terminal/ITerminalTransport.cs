namespace Elio.Terminal;

/// <summary>
/// The byte stream behind one terminal: SSH, Telnet, serial, a local shell or a Localtonet device.
/// The terminal only ever sees this, so a new kind of connection never touches drawing or input.
/// </summary>
/// <remarks>
/// Output is pulled rather than pushed. A flood of output then waits in the connection until the
/// terminal has room, instead of piling up in memory and starving the keyboard.
/// </remarks>
public interface ITerminalTransport : IAsyncDisposable
{
    /// <summary>The link broke, as opposed to the program on the other side finishing.</summary>
    bool ConnectionLost => false;

    /// <summary>A short note about the connection, for the status bar.</summary>
    string? Description => null;

    /// <summary>
    /// Whether what was read last is output from before this terminal was opened, sent once more so that it can be seen
    /// here. It is shown like any other, but it is not news: what it rang, asked, copied or reported has been dealt with,
    /// and it was not written now. One read never holds both kinds.
    /// </summary>
    bool Repeats => false;

    /// <summary>
    /// Whether something between the program and this terminal keeps a screen of its own and writes to places on it, as the
    /// console does that Windows gives to a program. What is on this screen then has to stay in the rows it is in.
    /// </summary>
    bool KeepsScreen => false;

    /// <summary>
    /// Whether something between the program and this terminal drops Kitty keyboard escape codes, as Windows
    /// ConPTY does. Keys are then sent in the usual encoding and Kitty keyboard queries are not answered.
    /// </summary>
    bool PlainKeyboard => false;

    /// <summary>Waits for output and copies it into <paramref name="buffer"/>. Returns 0 once the session is over.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken);

    /// <summary>
    /// Says that the bytes are a file's for now and have to pass exactly as they are, or that they are text again.
    /// Only a connection that changes bytes for the terminal's sake, as a serial line can be set to, has anything to do.
    /// </summary>
    void SetBinary(bool binary)
    {
    }
}
