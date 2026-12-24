using System.Buffers.Binary;
using System.Net.Sockets;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// Reads what a VNC server sends, in the big-endian numbers of RFB. Buffered, so that taking a byte at a time costs
/// nothing, and used by one thread only.
/// </summary>
internal sealed class VncReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[32 << 10];
    private int _start;
    private int _end;
    private int _patience = Timeout.Infinite;
    private int _applied = Timeout.Infinite;

    /// <summary>
    /// How long the next bytes may take to come before the read fails. Set on the stream only when a read really has
    /// to wait for the network, which most do not.
    /// </summary>
    public TimeSpan? Patience
    {
        set => _patience = value is { } time ? (int)Math.Max(1, time.TotalMilliseconds) : Timeout.Infinite;
    }

    public byte ReadByte()
    {
        if (_start == _end) Fill();
        return _buffer[_start++];
    }

    public ushort ReadUInt16()
    {
        Span<byte> bytes = stackalloc byte[2];
        ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }

    public uint ReadUInt32()
    {
        Span<byte> bytes = stackalloc byte[4];
        ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    public int ReadInt32() => (int)ReadUInt32();

    public void ReadExactly(Span<byte> target)
    {
        while (target.Length > 0)
        {
            int taken = Read(target);
            target = target[taken..];
        }
    }

    /// <summary>Some of what was asked for, and at least one byte of it.</summary>
    /// <exception cref="EndOfStreamException">The server closed the connection.</exception>
    /// <exception cref="TimeoutException">Nothing came for as long as <see cref="Patience"/> allows.</exception>
    public int Read(Span<byte> target)
    {
        if (target.Length == 0) return 0;

        if (_start == _end)
        {
            // Much at once goes straight to where it belongs, without passing through the buffer.
            if (target.Length >= _buffer.Length) return Receive(target);

            Fill();
        }

        int count = Math.Min(target.Length, _end - _start);
        _buffer.AsSpan(_start, count).CopyTo(target);
        _start += count;
        return count;
    }

    /// <summary>Reads past bytes without keeping them, however many there are.</summary>
    public void Skip(long count)
    {
        while (count > 0)
        {
            if (_start == _end) Fill();
            int skipped = (int)Math.Min(count, _end - _start);
            _start += skipped;
            count -= skipped;
        }
    }

    private void Fill() => (_start, _end) = (0, Receive(_buffer));

    private int Receive(Span<byte> target)
    {
        if (_patience != _applied && stream.CanTimeout)
        {
            stream.ReadTimeout = _patience;
            _applied = _patience;
        }

        try
        {
            int read = stream.Read(target);
            return read > 0 ? read : throw new EndOfStreamException();
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
        {
            throw new TimeoutException(L.T("The server stopped answering."), ex);
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // How a connection ends that the server closes while something sent to it is still unread.
            throw new EndOfStreamException(ex.Message, ex);
        }
    }
}
