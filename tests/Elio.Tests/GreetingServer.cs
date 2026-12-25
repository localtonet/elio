using System.Net;
using System.Net.Sockets;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// A server for a terminal to be connected to, on this computer's loopback address and a port the system picks. It
/// takes every connection, says hello and then waits. To Elio it is a Telnet server that asks for nothing.
/// </summary>
internal sealed class GreetingServer : IDisposable
{
    public const string Greeting = "hello";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _connections = [];

    public GreetingServer()
    {
        _listener.Start();
        _ = TakeConnectionsAsync();
        Entry = new HostEntry
        {
            Name = "greeting-" + Guid.NewGuid().ToString("N")[..8],
            Kind = HostKind.Telnet,
            Address = "127.0.0.1",
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            AutoReconnect = false,
        };
    }

    /// <summary>The server as Elio knows one.</summary>
    public HostEntry Entry { get; }

    /// <summary>How many connections it has taken and not ended. A terminal may be connected a moment before that.</summary>
    public int Connections
    {
        get { lock (_connections) return _connections.Count; }
    }

    private async Task TakeConnectionsAsync()
    {
        try
        {
            while (true)
            {
                TcpClient connection = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                lock (_connections) _connections.Add(connection);
                await connection.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(Greeting + "\r\n")).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The test is over.
        }
    }

    /// <summary>Sends a line to everyone who is connected, in the character set the entry names if it names one.</summary>
    /// <param name="end">What comes after it. With nothing the cursor stays there, as at a prompt.</param>
    public void Say(string line, string end = "\r\n")
    {
        byte[] bytes = (Charsets.Find(Entry.Charset) ?? System.Text.Encoding.UTF8).GetBytes(line + end);
        lock (_connections)
        {
            foreach (TcpClient connection in _connections) connection.GetStream().Write(bytes);
        }
    }

    /// <summary>What has arrived since this was asked the last time.</summary>
    public string Heard()
    {
        var heard = new System.Text.StringBuilder();
        lock (_connections)
        {
            foreach (TcpClient connection in _connections)
            {
                byte[] bytes = new byte[connection.Available];
                if (bytes.Length > 0) heard.Append(System.Text.Encoding.UTF8.GetString(bytes, 0, connection.GetStream().Read(bytes)));
            }
        }

        return heard.ToString();
    }

    /// <summary>Ends every connection the way a broken network does, without the goodbye a server says.</summary>
    public void Break()
    {
        lock (_connections)
        {
            foreach (TcpClient connection in _connections)
            {
                // The socket itself, since TcpClient would still say goodbye for it.
                connection.LingerState = new LingerOption(true, 0);
                connection.Client.Dispose();
            }

            _connections.Clear();
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        Break();
    }
}
