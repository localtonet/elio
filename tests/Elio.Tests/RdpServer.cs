using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Elio.Core;

namespace Elio.Tests;

/// <summary>What a client says its desktop is shown on: how many pixels, and how large everything on it is to be.</summary>
internal sealed record RdpMonitor(int Width, int Height, int MillimetresWide, int MillimetresHigh, int Scale, int StoreScale);

/// <summary>
/// As much of a Remote Desktop server as it takes to be connected to. It shows nothing and never hangs up first, but it
/// notes what the client asks for, and can follow it when it asks for another size.
/// </summary>
internal sealed class RdpServer : IDisposable
{
    private const byte ChooseTls = 1, ChooseNla = 2;
    private const ushort UserChannel = 1007, IoChannel = 1003;
    private const byte DisplayChannel = 7;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate = RdpConnectorTests.MakeCertificate();
    private readonly CancellationToken _limit;
    private readonly List<string> _channels = [];
    private readonly Channel<RdpMonitor> _monitors = Channel.CreateUnbounded<RdpMonitor>();

    public RdpServer(CancellationToken limit)
    {
        _limit = limit;
        _listener.Start();
    }

    /// <summary>Whether the client can say what its desktop is shown on.</summary>
    public bool ListensToSizes { get; init; }

    /// <summary>Forgets what it is told each time, and asks to be told anew, as Windows does once somebody has logged in.</summary>
    public bool Forgets { get; init; }

    /// <summary>The Windows it says it is, with Network Level Authentication as that has. Null is something else, without.</summary>
    public Version? Windows { get; init; }

    public RdpTarget Target =>
        new(IPAddress.Loopback.ToString(), ((IPEndPoint)_listener.LocalEndpoint).Port, RdpServerLogin.User, RdpServerLogin.Password, 800, 600) { AllowWithoutNla = Windows is null };

    /// <summary>The desktop the client came with, and what it said of its display by then. Zeros are what it left out.</summary>
    public RdpMonitor First { get; private set; } = new(0, 0, 0, 0, 0, 0);

    public uint KeyboardLayout { get; private set; }

    /// <summary>What a client says of itself while it logs in: whether it wants sound, and where.</summary>
    public uint LoginFlags { get; private set; }

    /// <summary>What the client wants left out of the picture, and what it wants in it.</summary>
    public uint Effects { get; private set; }

    /// <summary>What the client says its desktop is shown on, each time it says so.</summary>
    public ChannelReader<RdpMonitor> Monitors => _monitors.Reader;

    public void Dispose()
    {
        _listener.Dispose();
        _certificate.Dispose();
    }

    /// <summary>Takes the request for a connection, has the client give up, and waits for it to hang up.</summary>
    public async Task NeverAnswerAsync(CancellationTokenSource client)
    {
        using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
        await ReadFrameAsync(connection.GetStream());
        await client.CancelAsync();
        await UntilHungUpAsync(connection.GetStream());
    }

    /// <summary>Goes as far as the first message of the login, has the client give up, and waits for it to hang up.</summary>
    public async Task NeverAnswerTheLoginAsync(CancellationTokenSource client)
    {
        using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
        await using SslStream secure = await SecureAsync(connection, ChooseNla);
        Assert.True(await secure.ReadAsync(new byte[4096], _limit) > 0);

        // The client reads on once it has written, and is to be found reading.
        await Task.Delay(200, _limit);
        await client.CancelAsync();
        await UntilHungUpAsync(secure);
    }

    /// <summary>Takes a client all the way to an open desktop, and stays with it until it hangs up.</summary>
    public async Task OpenDesktopAsync()
    {
        using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
        await using SslStream secure = await SecureAsync(connection, Windows is null ? ChooseTls : ChooseNla);
        if (Windows is not null) await new RdpServerLogin(_certificate.GetPublicKey(), Windows).RunAsync(secure, _limit);
        TakeSettings(await ReadFrameAsync(secure));
        await SendAsync(secure, ConnectResponse(_channels.Count));

        bool loggedIn = false, open = false;
        try
        {
            while (true)
            {
                byte[] frame = await ReadFrameAsync(secure);

                // Keys and the mouse come in frames of a kind of their own, and mean nothing here.
                if (frame[0] != 3) continue;
                switch (frame[7])
                {
                    // Attach User Request.
                    case 0x28:
                        await SendAsync(secure, [0x2E, 0x00, .. Big(UserChannel - 1001)]);
                        break;

                    // Channel Join Request: the channel is its last two bytes.
                    case 0x38:
                        await SendAsync(secure, [0x3E, 0x00, .. Big(UserChannel - 1001), .. frame[^2..], .. frame[^2..]]);
                        break;

                    // Send Data Request: who sends it, the channel, a byte that says nothing here, and how long the rest is.
                    case 0x64:
                        int channel = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10));
                        byte[] body = frame[(frame[13] < 0x80 ? 14 : 15)..];
                        if (channel != IoChannel)
                        {
                            if (_channels[channel - IoChannel - 1] == "drdynvc") await TakeFromDynamicAsync(secure, body[8..]);
                        }
                        else if (!loggedIn)
                        {
                            loggedIn = true;
                            TakeLogin(body);
                            await SendAsync(secure, Data(IoChannel, NoLicenseNeeded));
                            await SendAsync(secure, Data(IoChannel, DemandActive(First.Width, First.Height)));
                        }

                        // Confirm Active: what the client can do, which it says anew each time the desktop is made anew.
                        else if ((body[2] & 0x0F) == 3)
                        {
                            await SendAsync(secure, Data(IoChannel, ShareData(0x1F, [0x01, 0x00, .. Little(UserChannel)])));
                            await SendAsync(secure, Data(IoChannel, ShareData(0x14, [0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00])));
                            await SendAsync(secure, Data(IoChannel, ShareData(0x14, [0x02, 0x00, .. Little(UserChannel), 0xEA, 0x03, 0x00, 0x00])));
                            await SendAsync(secure, Data(IoChannel, ShareData(0x28, [0x00, 0x00, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00])));
                            if (ListensToSizes && !open) await SendDynamicAsync(secure, [0x50, 0x00, 0x01, 0x00]);
                            open = true;
                        }

                        break;
                }
            }
        }
        catch (IOException)
        {
            // The client has hung up.
        }

        _monitors.Writer.TryComplete();
    }

    // What comes over the channel that carries others: here one, on which the client says what its desktop is shown on.
    private async Task TakeFromDynamicAsync(Stream stream, byte[] message)
    {
        switch (message[0] >> 4)
        {
            // The two have agreed on a version.
            case 5:
                await OpenDisplayChannelAsync(stream);
                break;

            // The client has taken the channel, or has not.
            case 1:
                Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(2)));
                await SendDynamicAsync(stream, [0x30, DisplayChannel, .. Four(5), .. Four(20), .. Four(1), .. Four(8192), .. Four(8192)]);
                break;

            case 3:
                Assert.Equal(DisplayChannel, message[1]);
                int[] values = [.. Enumerable.Range(0, (message.Length - 2) / 4).Select(i => BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(2 + i * 4)))];

                // A layout of 56 bytes, with one monitor of 40 in it, the first one, at the top left and lying flat.
                Assert.Equal([2, 56, 40, 1, 1, 0, 0], values[..7]);
                Assert.Equal(0, values[11]);
                Assert.Equal(14, values.Length);
                var monitor = new RdpMonitor(values[7], values[8], values[9], values[10], values[12], values[13]);
                _monitors.Writer.TryWrite(monitor);

                // Takes the desktop down and builds it up again in the new size, as Windows does.
                await SendAsync(stream, Data(IoChannel, ShareControl(0x16, [0xEA, 0x03, 0x01, 0x00, 0x01, 0x00, 0x00])));
                await SendAsync(stream, Data(IoChannel, DemandActive(monitor.Width, monitor.Height)));
                if (Forgets)
                {
                    await SendDynamicAsync(stream, [0x40, DisplayChannel]);
                    await OpenDisplayChannelAsync(stream);
                }

                break;
        }
    }

    private Task OpenDisplayChannelAsync(Stream stream) =>
        SendDynamicAsync(stream, [0x10, DisplayChannel, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]);

    private async Task<SslStream> SecureAsync(TcpClient connection, byte protocol)
    {
        NetworkStream plain = connection.GetStream();
        await ReadFrameAsync(plain);
        await plain.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00, 0x02, 0x00, 0x08, 0x00, protocol, 0x00, 0x00, 0x00 }, _limit);

        var secure = new SslStream(plain);
        await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _limit);
        return secure;
    }

    private async Task<byte[]> ReadFrameAsync(Stream stream)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header.AsMemory(0, 2), _limit);

        // The length of what is typed is one byte, or two when the first has its highest bit set.
        int read = 2, length = header[1];
        if (header[0] == 3)
        {
            await stream.ReadExactlyAsync(header.AsMemory(2, 2), _limit);
            (read, length) = (4, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)));
        }
        else if (length >= 0x80)
        {
            await stream.ReadExactlyAsync(header.AsMemory(2, 1), _limit);
            (read, length) = (3, (length & 0x7F) << 8 | header[2]);
        }

        var frame = new byte[length];
        header.AsSpan(0, read).CopyTo(frame);
        await stream.ReadExactlyAsync(frame.AsMemory(read), _limit);
        return frame;
    }

    private async Task UntilHungUpAsync(Stream stream)
    {
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, _limit) > 0)
            {
            }
        }
        catch (IOException)
        {
        }
    }

    private async Task SendAsync(Stream stream, byte[] message)
    {
        byte[] frame = [0x03, 0x00, .. Big(message.Length + 7), 0x02, 0xF0, 0x80, .. message];
        await stream.WriteAsync(frame, _limit);
    }

    // In front of what goes over an extra channel stands how long it is, and that this is all of it.
    private Task SendDynamicAsync(Stream stream, byte[] message) =>
        SendAsync(stream, Data(IoChannel + 1 + _channels.IndexOf("drdynvc"), [.. Four(message.Length), 0x03, 0x00, 0x00, 0x00, .. message]));

    // The client's settings come in blocks, each with its kind and its length, after the letters "Duca" and the length of
    // them all.
    private void TakeSettings(byte[] connectInitial)
    {
        for (int at = connectInitial.AsSpan().IndexOf("Duca"u8) + 6; at < connectInitial.Length; at += BinaryPrimitives.ReadUInt16LittleEndian(connectInitial.AsSpan(at + 2)))
        {
            ReadOnlySpan<byte> block = connectInitial.AsSpan(at);
            switch (BinaryPrimitives.ReadUInt16LittleEndian(block))
            {
                // What it is.
                case 0xC001:
                    First = new RdpMonitor(
                        BinaryPrimitives.ReadUInt16LittleEndian(block[8..]), BinaryPrimitives.ReadUInt16LittleEndian(block[10..]),
                        BinaryPrimitives.ReadInt32LittleEndian(block[216..]), BinaryPrimitives.ReadInt32LittleEndian(block[220..]),
                        BinaryPrimitives.ReadInt32LittleEndian(block[226..]), BinaryPrimitives.ReadInt32LittleEndian(block[230..]));
                    KeyboardLayout = BinaryPrimitives.ReadUInt32LittleEndian(block[16..]);
                    break;

                // The extra channels it asks for, each a name of eight bytes and what it wants of it.
                case 0xC003:
                    for (int i = 0; i < BinaryPrimitives.ReadInt32LittleEndian(block[4..]); i++)
                        _channels.Add(Encoding.ASCII.GetString(block.Slice(8 + i * 12, 8)).TrimEnd('\0'));
                    break;
            }
        }
    }

    // After four bytes of another layer: two numbers, the lengths of five texts, the texts, the client's address and
    // folder, its time zone and the number of its session. What it wants to see comes after that.
    private void TakeLogin(ReadOnlySpan<byte> body)
    {
        body = body[4..];
        LoginFlags = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        int at = 18;
        for (int i = 0; i < 5; i++) at += BinaryPrimitives.ReadUInt16LittleEndian(body[(8 + i * 2)..]) + 2;
        at += 2;
        for (int i = 0; i < 2; i++) at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(body[at..]);
        Effects = BinaryPrimitives.ReadUInt32LittleEndian(body[(at + 172 + 4)..]);
    }

    private static byte[] ConnectResponse(int channels)
    {
        byte[] ids = [.. Enumerable.Range(IoChannel + 1, channels).SelectMany(id => Little(id)), .. new byte[channels % 2 * 2]];
        byte[] settings =
        [
            0x01, 0x0C, 0x08, 0x00, 0x04, 0x00, 0x08, 0x00,
            0x03, 0x0C, .. Little(8 + ids.Length), .. Little(IoChannel), .. Little(channels), .. ids,
            0x02, 0x0C, 0x0C, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        ];
        byte[] conference =
        [
            0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01, 0x2A,
            0x14, 0x76, 0x0A, 0x01, 0x01, 0x00, 0x01, 0xC0, 0x00, 0x4D, 0x63, 0x44, 0x6E, .. Long(settings.Length), .. settings,
        ];
        byte[] parameters =
        [
            0x02, 0x01, 0x22, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00, 0x02, 0x01, 0x01,
            0x02, 0x01, 0x00, 0x02, 0x01, 0x01, 0x02, 0x03, 0x00, 0xFF, 0xF8, 0x02, 0x01, 0x02,
        ];
        byte[] body = [0x0A, 0x01, 0x00, 0x02, 0x01, 0x00, 0x30, (byte)parameters.Length, .. parameters, 0x04, 0x82, .. Big(conference.Length), .. conference];
        return [0x7F, 0x66, 0x82, .. Big(body.Length), .. body];
    }

    private static readonly byte[] NoLicenseNeeded =
    [
        0x80, 0x00, 0x00, 0x00, 0xFF, 0x03, 0x10, 0x00, 0x07, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00,
    ];

    private static byte[] DemandActive(int width, int height)
    {
        byte[] capabilities =
        [
            0x02, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x18, 0x00, 0x01, 0x00, 0x03, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x1D, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
            0x02, 0x00, 0x1C, 0x00, 0x20, 0x00, 0x01, 0x00, 0x01, 0x00, 0x01, 0x00, .. Little(width), .. Little(height), 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        ];
        return ShareControl(0x11, [0xEA, 0x03, 0x01, 0x00, 0x04, 0x00, .. Little(capabilities.Length), .. "RDP\0"u8, .. capabilities, 0x00, 0x00, 0x00, 0x00]);
    }

    private static byte[] ShareData(byte type, byte[] body) =>
        ShareControl(0x17, [0xEA, 0x03, 0x01, 0x00, 0x00, 0x01, .. Little(body.Length + 4), type, 0x00, 0x00, 0x00, .. body]);

    private static byte[] ShareControl(byte type, byte[] body) => [.. Little(body.Length + 6), type, 0x00, 0xEA, 0x03, .. body];

    // Send Data Indication.
    private static byte[] Data(int channel, byte[] body) => [0x68, 0x00, 0x01, .. Big(channel), 0x70, .. Long(body.Length), .. body];

    private static byte[] Long(int length) => Big(length | 0x8000);

    private static byte[] Big(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] Little(int value) => [(byte)value, (byte)(value >> 8)];

    private static byte[] Four(int value) => [.. Little(value), .. Little(value >> 16)];
}
