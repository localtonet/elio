using System.Net;
using System.Net.Sockets;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// What a serial line and a Telnet connection change for a terminal's sake, and that they leave a file's bytes alone
/// for as long as a transfer has them. Both are tried without a device: it is the conversions that are looked at.
/// </summary>
public sealed class SerialTelnetTests
{
    private const byte Iac = 255, Dont = 254, Do = 253, Wont = 252, Will = 251, NoOperation = 241;
    private const byte Binary = 0, SuppressGoAhead = 3;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly byte[] EveryByte = [.. Enumerable.Range(0, 256).Select(value => (byte)value)];

    // What a conversion for text would change: line ends in every order, and the two bytes Telnet gives a meaning to.
    private static readonly byte[] FileBytes = [.. EveryByte, .. "\r\n\r\0\n\r\r\n\n"u8, Iac, Iac, Do, 0, Iac, .. EveryByte.Reverse()];

    // ---- Serial ----------------------------------------------------------------------------------

    private static byte[] Incoming(SerialCodec codec, params byte[] data)
    {
        var shown = new List<byte>();
        codec.Incoming(data, shown);
        return [.. shown];
    }

    private static byte[] Outgoing(SerialCodec codec, params byte[] data)
    {
        var wire = new List<byte>();
        codec.Outgoing(data, wire);
        return [.. wire];
    }

    [Fact]
    public void Serial_ConvertsText_AndLeavesAFileAlone()
    {
        var codec = new SerialCodec(new SerialSettings { Enter = SerialEnter.CrLf, LfToCrLf = true });
        Assert.Equal("ls\r\n"u8.ToArray(), Outgoing(codec, "ls\r"u8.ToArray()));
        Assert.Equal("a\r\nb\r\n"u8.ToArray(), Incoming(codec, "a\nb\r\n"u8.ToArray()));

        codec.Binary = true;
        Assert.Equal(FileBytes, Outgoing(codec, FileBytes));
        Assert.Equal(FileBytes, Incoming(codec, FileBytes));

        codec.Binary = false;
        Assert.Equal("\r\n"u8.ToArray(), Outgoing(codec, "\r"u8.ToArray()));
        Assert.Equal("\r\n"u8.ToArray(), Incoming(codec, "\n"u8.ToArray()));
    }

    [Fact]
    public void Serial_ShownAsHex_GivesAFileAsItIs()
    {
        var codec = new SerialCodec(new SerialSettings { HexDump = true });
        Assert.StartsWith("\r00000000  43 ", System.Text.Encoding.ASCII.GetString(Incoming(codec, (byte)'C')), StringComparison.Ordinal);

        codec.Binary = true;

        Assert.Equal(FileBytes, Incoming(codec, FileBytes));
    }

    // ---- Telnet ----------------------------------------------------------------------------------

    private static (byte[] Text, byte[] Replies) Receive(TelnetProtocol telnet, params byte[] data)
    {
        byte[] text = new byte[data.Length];
        var replies = new List<byte>();
        int count = telnet.Receive(data, text, replies);
        return (text[..count], [.. replies]);
    }

    private static byte[] Send(TelnetProtocol telnet, params byte[] data)
    {
        var wire = new List<byte>();
        telnet.Send(data, wire);
        return [.. wire];
    }

    private static byte[] SetBinary(TelnetProtocol telnet, bool binary)
    {
        var wire = new List<byte>();
        telnet.SetBinary(binary, wire);
        return [.. wire];
    }

    /// <summary>The other side has said something that only Telnet says, so it is known to speak it.</summary>
    private static TelnetProtocol Negotiated()
    {
        var telnet = new TelnetProtocol(80, 24);
        Assert.Equal([Iac, Do, SuppressGoAhead], Receive(telnet, Iac, Will, SuppressGoAhead).Replies);
        Assert.True(telnet.Negotiated);
        return telnet;
    }

    private static readonly byte[] CrInText = [(byte)'\r', 0];

    [Fact]
    public void Telnet_PlainServiceOnAPort_IsAskedNothing_AndGetsAFileAsItIs()
    {
        var telnet = new TelnetProtocol(80, 24);

        Assert.Empty(SetBinary(telnet, true));
        Assert.Equal(FileBytes, Send(telnet, FileBytes));
        var (text, replies) = Receive(telnet, FileBytes);
        Assert.Equal(FileBytes, text);
        Assert.Empty(replies);
        Assert.False(telnet.Negotiated);

        // Afterwards what looks like Telnet is taken for it again.
        Assert.Empty(SetBinary(telnet, false));
        Assert.Equal([Iac, Do, SuppressGoAhead], Receive(telnet, Iac, Will, SuppressGoAhead).Replies);
    }

    [Fact]
    public void Telnet_ServerThatAgrees_IsInBinaryForTheTransferAndNoLonger()
    {
        TelnetProtocol telnet = Negotiated();
        Assert.Equal(CrInText, Send(telnet, (byte)'\r'));

        Assert.Equal([Iac, Will, Binary, Iac, Do, Binary], SetBinary(telnet, true));

        // Until the server has said yes, it still reads what it gets as text.
        Assert.Equal(CrInText, Send(telnet, (byte)'\r'));

        // Its yes is the answer to Elio's question, and an answer is not answered.
        Assert.Empty(Receive(telnet, Iac, Do, Binary, Iac, Will, Binary).Replies);
        Assert.Equal([(byte)'\r', Iac, Iac], Send(telnet, (byte)'\r', Iac));
        Assert.Equal([(byte)'\r', 0, Iac], Receive(telnet, (byte)'\r', 0, Iac, Iac).Text);

        Assert.Equal([Iac, Wont, Binary, Iac, Dont, Binary], SetBinary(telnet, false));
        Assert.Equal(CrInText, Send(telnet, (byte)'\r'));

        // What the server had sent before it heard is still a file's, and what follows its answer is text.
        var (text, replies) = Receive(telnet, (byte)'\r', 0, Iac, Dont, Binary, Iac, Wont, Binary, (byte)'\r', 0);
        Assert.Equal([(byte)'\r', 0, (byte)'\r'], text);
        Assert.Empty(replies);
    }

    [Fact]
    public void Telnet_ServerThatRefuses_KeepsToTheRulesForText()
    {
        TelnetProtocol telnet = Negotiated();
        SetBinary(telnet, true);

        Assert.Empty(Receive(telnet, Iac, Dont, Binary, Iac, Wont, Binary).Replies);

        Assert.Equal(CrInText, Send(telnet, (byte)'\r'));
        Assert.Equal([(byte)'\r'], Receive(telnet, CrInText).Text);

        // There is nothing to switch back.
        Assert.Empty(SetBinary(telnet, false));
    }

    [Fact]
    public void Telnet_ServerThatDoesNotAnswer_IsAskedOnce_AndSendsItsBytesAsTheyAre()
    {
        TelnetProtocol telnet = Negotiated();

        Assert.NotEmpty(SetBinary(telnet, true));
        Assert.Equal(CrInText, Send(telnet, (byte)'\r'));
        Assert.Equal(CrInText, Receive(telnet, CrInText).Text);
        Assert.Empty(SetBinary(telnet, false));
        Assert.Equal([(byte)'\r'], Receive(telnet, CrInText).Text);

        // The question is still open, so it is not put a second time.
        Assert.Empty(SetBinary(telnet, true));
        Assert.Equal(CrInText, Receive(telnet, CrInText).Text);
        Assert.Empty(SetBinary(telnet, false));

        // A yes that comes when nobody wants it any more is taken back.
        Assert.Equal([Iac, Wont, Binary, Iac, Dont, Binary], Receive(telnet, Iac, Do, Binary, Iac, Will, Binary).Replies);
    }

    [Fact]
    public void Telnet_BlockThatEndsInAZero_IsFollowedByACommand_UnlessTheServerAgreed()
    {
        // BusyBox's server drops a zero that is the last byte it reads, and it does not answer the question either.
        TelnetProtocol telnet = Negotiated();
        SetBinary(telnet, true);
        Assert.Equal([1, 0, Iac, NoOperation], Send(telnet, 1, 0));
        Assert.Equal([0, 1], Send(telnet, 0, 1));

        // One that agreed takes every byte as it is, and what is typed is left alone in any case.
        Receive(telnet, Iac, Do, Binary, Iac, Will, Binary);
        Assert.Equal([1, 0], Send(telnet, 1, 0));
        SetBinary(telnet, false);
        Assert.Equal([1, 0], Send(telnet, 1, 0));
    }

    [Fact]
    public void Telnet_ServerThatWantedBinaryItself_KeepsItWhenTheTransferIsOver()
    {
        TelnetProtocol telnet = Negotiated();
        Assert.Equal([Iac, Will, Binary, Iac, Do, Binary], Receive(telnet, Iac, Do, Binary, Iac, Will, Binary).Replies);

        // Saying the same again is not a new question.
        Assert.Empty(Receive(telnet, Iac, Do, Binary, Iac, Will, Binary).Replies);

        Assert.Empty(SetBinary(telnet, true));
        Assert.Equal([(byte)'\r'], Send(telnet, (byte)'\r'));
        Assert.Empty(SetBinary(telnet, false));
        Assert.Equal([(byte)'\r'], Send(telnet, (byte)'\r'));
    }

    /// <summary>
    /// Two sides that each keep their own books, with their messages crossing on the way: whatever order they come in,
    /// the asking has to stop, and both have to end up believing the same.
    /// </summary>
    [Fact]
    public void Telnet_TransfersThatStartAndEndWhileAnswersAreOnTheirWay_SettleOnText()
    {
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            TelnetProtocol near = Negotiated(), far = Negotiated();
            var toFar = new Queue<byte[]>();
            var toNear = new Queue<byte[]>();
            int messages = 0;

            void Deliver(Queue<byte[]> from, TelnetProtocol to, Queue<byte[]> back)
            {
                if (!from.TryDequeue(out byte[]? command)) return;
                if (Receive(to, command).Replies is { Length: > 0 } replies) back.Enqueue(replies);
                Assert.True(++messages < 400, $"seed {seed}: the two never stop answering each other");
            }

            bool transfer = false;
            for (int step = 0; step < 60; step++)
            {
                switch (random.Next(3))
                {
                    case 0:
                        transfer = !transfer;
                        if (SetBinary(near, transfer) is { Length: > 0 } asked) toFar.Enqueue(asked);
                        break;
                    case 1:
                        Deliver(toFar, far, toNear);
                        break;
                    default:
                        Deliver(toNear, near, toFar);
                        break;
                }
            }

            if (transfer && SetBinary(near, false) is { Length: > 0 } last) toFar.Enqueue(last);
            while (toFar.Count + toNear.Count > 0)
            {
                Deliver(toFar, far, toNear);
                Deliver(toNear, near, toFar);
            }

            Assert.Equal(CrInText, Send(near, (byte)'\r'));
            Assert.Equal(CrInText, Send(far, (byte)'\r'));
            Assert.Equal([(byte)'\r'], Receive(near, CrInText).Text);
            Assert.Equal([(byte)'\r'], Receive(far, CrInText).Text);
        }
    }

    [Fact]
    public async Task Telnet_AsksForBinaryAheadOfTheFile()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> arriving = listener.AcceptTcpClientAsync();
        await using TelnetTransport transport = await TelnetTransport.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 80, 24, null, CancellationToken.None);
        using TcpClient server = await arriving.WaitAsync(Patience);
        NetworkStream stream = server.GetStream();

        await stream.WriteAsync(new byte[] { Iac, Will, SuppressGoAhead, (byte)'$' });
        byte[] shown = new byte[64];
        Assert.Equal(1, await transport.ReadAsync(shown, CancellationToken.None).AsTask().WaitAsync(Patience));

        transport.SetBinary(true);
        await transport.WriteAsync("C"u8.ToArray(), CancellationToken.None);

        byte[] heard = new byte[10];
        await stream.ReadExactlyAsync(heard).AsTask().WaitAsync(Patience);
        Assert.Equal([Iac, Do, SuppressGoAhead, Iac, Will, Binary, Iac, Do, Binary, (byte)'C'], heard);

        // A connection that is gone is nothing that switching back has to complain about.
        await transport.DisposeAsync();
        transport.SetBinary(false);
    }
}
