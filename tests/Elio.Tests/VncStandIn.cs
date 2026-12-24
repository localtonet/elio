using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>Writes what a VNC server says, in the big-endian numbers of RFB.</summary>
internal sealed class Rfb
{
    private readonly List<byte> _bytes = [];

    public Rfb U8(params int[] values)
    {
        foreach (int value in values) _bytes.Add((byte)value);
        return this;
    }

    public Rfb U16(params int[] values)
    {
        foreach (int value in values) U8(value >> 8, value);
        return this;
    }

    public Rfb U32(long value) => U8((int)(value >> 24), (int)(value >> 16), (int)(value >> 8), (int)value);

    public Rfb Raw(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes) _bytes.Add(value);
        return this;
    }

    public Rfb Text(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return U32(bytes.Length).Raw(bytes);
    }

    /// <summary>The head of a rectangle, which its pixels follow.</summary>
    public Rfb Rect(int x, int y, int width, int height, int encoding) => U16(x, y, width, height).U32(encoding);

    /// <summary>The head of an update of so many rectangles.</summary>
    public Rfb Update(int rectangles) => U8(0, 0).U16(rectangles);

    /// <summary>The same pixel for a whole rectangle, unpacked: red, green, blue and one that means nothing.</summary>
    public Rfb Pixels(int count, int red, int green, int blue)
    {
        for (int i = 0; i < count; i++) U8(red, green, blue, 0x5A);
        return this;
    }

    public byte[] Bytes => [.. _bytes];
}

/// <summary>The one zlib stream a server keeps for the ZRLE rectangles of a connection.</summary>
internal sealed class ZrleStream : IDisposable
{
    private readonly MemoryStream _packed = new();
    private readonly ZLibStream _zlib;

    public ZrleStream() => _zlib = new ZLibStream(_packed, CompressionLevel.Optimal, leaveOpen: true);

    /// <summary>The next block of the stream, its length in front of it.</summary>
    public byte[] Block(ReadOnlySpan<byte> tiles)
    {
        _packed.SetLength(0);
        _zlib.Write(tiles);
        _zlib.Flush();
        return new Rfb().U32(_packed.Length).Raw(_packed.ToArray()).Bytes;
    }

    public void Dispose() => _zlib.Dispose();
}

/// <summary>A VNC server on a loopback socket that does what a test tells it to, one visitor after the other.</summary>
internal sealed class VncStandIn : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public VncStandIn() => _listener.Start();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public VncTarget Target => new("127.0.0.1", Port) { Keyboard = VncKeyboard.Other };

    public static CancellationToken Patience => new CancellationTokenSource(Fuzz.Patience).Token;

    /// <summary>Answers the next visitor and hands over what the script made of it.</summary>
    public async Task<T> ServeAsync<T>(Func<Visitor, Task<T>> script)
    {
        using TcpClient client = await _listener.AcceptTcpClientAsync(Patience);
        client.NoDelay = true;
        using var visitor = new Visitor(client.GetStream());
        return await script(visitor);
    }

    public Task ServeAsync(Func<Visitor, Task> script) => ServeAsync(async visitor =>
    {
        await script(visitor);
        return true;
    });

    public void Dispose() => _listener.Dispose();

    /// <summary>One viewer that came to the server, from the server's side.</summary>
    internal sealed class Visitor(NetworkStream stream) : IDisposable
    {
        public NetworkStream Stream => stream;

        public async Task SendAsync(Rfb message) => await stream.WriteAsync(message.Bytes, Patience);

        public async Task<byte[]> ReadAsync(int count)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes, Patience);
            return bytes;
        }

        public async Task<string> GreetAsync(string version)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB " + version + "\n"), Patience);
            return Encoding.ASCII.GetString(await ReadAsync(12));
        }

        /// <summary>Lets the viewer in without a question, and names a desktop of this size.</summary>
        public async Task WelcomeAsync(int width, int height, string name = "desk")
        {
            await GreetAsync("003.008");
            await SendAsync(new Rfb().U8(1, 1));
            Assert.Equal([1], await ReadAsync(1));
            await SendAsync(new Rfb().U32(0));
            await OpenAsync(width, height, name);
        }

        /// <summary>What follows a login that went well: the desktop and what the viewer says about it.</summary>
        public async Task OpenAsync(int width, int height, string name = "desk")
        {
            Assert.Equal([1], await ReadAsync(1));
            await SendAsync(new Rfb().U16(width, height).Raw(new byte[16]).Text(name));
        }

        /// <summary>The next message of the viewer, whole.</summary>
        public async Task<byte[]> NextAsync()
        {
            byte[] type = await ReadAsync(1);
            switch (type[0])
            {
                case 0: return [.. type, .. await ReadAsync(19)];
                case 2:
                    byte[] head = await ReadAsync(3);
                    return [.. type, .. head, .. await ReadAsync(BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1)) * 4)];
                case 3: return [.. type, .. await ReadAsync(9)];
                case 4: return [.. type, .. await ReadAsync(7)];
                case 5: return [.. type, .. await ReadAsync(5)];
                case 6:
                    byte[] start = await ReadAsync(7);
                    return [.. type, .. start, .. await ReadAsync(Math.Abs(BinaryPrimitives.ReadInt32BigEndian(start.AsSpan(3))))];
                case 251:
                    byte[] size = await ReadAsync(7);
                    return [.. type, .. size, .. await ReadAsync(size[5] * 16)];
                case 255: return [.. type, .. await ReadAsync(11)];
                default: throw new InvalidDataException("The viewer sent message " + type[0]);
            }
        }

        /// <summary>The next message of one kind, whatever comes before it.</summary>
        public async Task<byte[]> NextAsync(byte type)
        {
            while (true)
            {
                byte[] message = await NextAsync();
                if (message[0] == type) return message;
            }
        }

        public void Dispose() => stream.Dispose();
    }
}
