using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Elio.Terminal;

namespace Elio.Tests;

public sealed partial class WebVersionTests
{
    [Fact]
    public async Task A_raw_TCP_port_keeps_its_bytes_and_reports_a_dropped_link_to_the_browser()
    {
        string cookie = await SetUpAsync();
        using ClientWebSocket socket = await ConnectAsync(cookie, Origin);
        await using var tab = new Tab(socket);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken stop = patience.Token;
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using ITerminalTransport terminal = await tab.Connector.RawTcpAsync("127.0.0.1", port, stop);
        using TcpClient peer = await listener.AcceptTcpClientAsync(stop);
        NetworkStream stream = peer.GetStream();

        // Bytes which would negotiate a window size on a Telnet connection are ordinary data here.
        byte[] data = [255, 253, 31, 13, 0, 10];
        await terminal.ResizeAsync(100, 30, stop);
        await terminal.WriteAsync(data, stop);
        byte[] received = new byte[data.Length];
        await stream.ReadExactlyAsync(received, stop);
        Assert.Equal(data, received);

        await stream.WriteAsync(data, stop);
        peer.Client.Shutdown(SocketShutdown.Send);
        byte[] buffer = new byte[2];
        using var shown = new MemoryStream();
        int count;
        while ((count = await terminal.ReadAsync(buffer, stop)) > 0)
            shown.Write(buffer, 0, count);
        Assert.Equal(data, shown.ToArray());
        Assert.True(terminal.ConnectionLost);
    }
}
