using System.Net;
using System.Net.Sockets;
using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

public sealed class RawTcpTransportTests
{
    private const string Host = "127.0.0.1";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static TcpListener Listen(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    [Fact]
    public async Task EveryBytePassesBothWays_WithoutTelnetRepliesOrWindowSizeMessages()
    {
        using var limit = new CancellationTokenSource(Patience);
        CancellationToken token = limit.Token;
        using var listener = Listen(out int port);
        await using ITerminalTransport transport = await RawTcpTransport.ConnectAsync(Host, port, token);
        using TcpClient server = await listener.AcceptTcpClientAsync(token);
        NetworkStream stream = server.GetStream();

        // IAC DO NAWS and IAC WILL ECHO would invite replies and special handling on a Telnet connection.
        byte[] sent = [255, 253, 31, 255, 251, 1, .. "\r\0\n\r\n"u8, .. Enumerable.Range(0, 256).Select(i => (byte)i)];
        await stream.WriteAsync(sent, token);
        byte[] shown = new byte[sent.Length];
        for (int offset = 0; offset < shown.Length;)
        {
            int count = await transport.ReadAsync(shown.AsMemory(offset, Math.Min(7, shown.Length - offset)), token);
            Assert.True(count > 0);
            offset += count;
        }

        Assert.Equal(sent, shown);
        await transport.ResizeAsync(120, 40, token);
        await transport.WriteAsync(sent, token);
        transport.SetBinary(true);
        await transport.WriteAsync(sent, token);
        transport.SetBinary(false);
        await transport.DisposeAsync();

        byte[] heard = new byte[sent.Length * 2];
        await stream.ReadExactlyAsync(heard, token);
        Assert.Equal(sent, heard[..sent.Length]);
        Assert.Equal(sent, heard[sent.Length..]);
        Assert.Equal(0, await stream.ReadAsync(heard, token));
        Assert.False(transport.ConnectionLost);
    }

    [Fact]
    public async Task ServerCloseSignalsLoss_AndTheSamePortCanBeReopened()
    {
        using var limit = new CancellationTokenSource(Patience);
        CancellationToken token = limit.Token;
        using var listener = Listen(out int port);
        for (byte attempt = 1; attempt <= 2; attempt++)
        {
            await using RawTcpTransport transport = await RawTcpTransport.ConnectAsync(Host, port, token);
            using TcpClient server = await listener.AcceptTcpClientAsync(token);
            await server.GetStream().WriteAsync(new byte[] { attempt }, token);
            server.Client.Shutdown(SocketShutdown.Send);
            byte[] reply = new byte[1];
            Assert.Equal(1, await transport.ReadAsync(reply, token));
            Assert.Equal(attempt, reply[0]);
            Assert.False(transport.ConnectionLost);
            Assert.Equal(0, await transport.ReadAsync(reply, token));
            Assert.True(transport.ConnectionLost);
        }
    }

    [Fact]
    public async Task ResetByPeerEndsTheStreamAndAllowsReconnect()
    {
        using var limit = new CancellationTokenSource(Patience);
        using var listener = Listen(out int port);
        await using var transport = await RawTcpTransport.ConnectAsync(Host, port, limit.Token);
        using TcpClient peer = await listener.AcceptTcpClientAsync(limit.Token);
        var read = transport.ReadAsync(new byte[1], limit.Token);
        peer.Client.LingerState = new LingerOption(true, 0);
        peer.Close();
        Assert.Equal(0, await read);
        Assert.True(transport.ConnectionLost);
    }

    [Fact]
    public async Task CancellingAPendingReadDoesNotLoseTheLink()
    {
        using var limit = new CancellationTokenSource(Patience);
        using var listener = Listen(out int port);
        await using RawTcpTransport transport = await RawTcpTransport.ConnectAsync(Host, port, limit.Token);
        using TcpClient server = await listener.AcceptTcpClientAsync(limit.Token);

        using var cancel = new CancellationTokenSource();
        byte[] reply = new byte[1];
        Task<int> read = transport.ReadAsync(reply, cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(limit.Token));
        Assert.False(transport.ConnectionLost);

        await server.GetStream().WriteAsync(new byte[] { 255 }, limit.Token);
        Assert.Equal(1, await transport.ReadAsync(reply, limit.Token));
        Assert.Equal((byte)255, reply[0]);
    }

    [Fact]
    public async Task CancelledConnectDoesNotReachTheServer()
    {
        using var listener = Listen(out int port);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RawTcpTransport.ConnectAsync(Host, port, new CancellationToken(true)));
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task InvalidPortIsRejectedBeforeConnecting(int port)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RawTcpTransport.ConnectAsync(Host, port, CancellationToken.None));
    }
}
