using System.Net;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>
/// A port of a server's own loopback interface, reached from this computer through the SSH connection to it. Only
/// Elio can connect to the end here, with <see cref="ConnectAsync"/>, unless it was opened for another program of this
/// computer. Disposing closes both ends.
/// </summary>
/// <remarks>
/// Every program and every user of a computer can connect to a port on its loopback interface. What listens on the
/// server may ask for no password, since only the server itself is meant to reach it, so whoever got in here would have
/// the desktop at the other end.
/// </remarks>
public sealed class SshTunnel : IDisposable
{
    private readonly SshChain _chain;
    private readonly ForwardedPortLocal _forward;

    // The ports that connections of Elio's own come from, each until it has been let in.
    private readonly HashSet<uint> _own = [];

    private SshTunnel(SshChain chain, ForwardedPortLocal forward)
    {
        _chain = chain;
        _forward = forward;
    }

    public int LocalPort => (int)_forward.BoundPort;

    /// <summary>
    /// An address of this computer's own for one server, never 127.0.0.1. Windows' Remote Desktop refuses that one,
    /// and keeps logins and certificates by the address, so each server has its own.
    /// </summary>
    public static string LoopbackFor(Guid server)
    {
        byte[] bytes = server.ToByteArray();
        return $"127.{bytes[0]}.{bytes[1]}.{2 + bytes[2] % 253}";
    }

    /// <param name="port">The port on the server.</param>
    /// <param name="listen">The address of this computer the end here is on, for a program that connects to it by itself. Null when only Elio does.</param>
    public static async Task<SshTunnel> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation, string? listen = null)
    {
        SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        try
        {
            var forward = new ForwardedPortLocal(listen ?? "127.0.0.1", "127.0.0.1", (uint)port);
            var tunnel = new SshTunnel(chain, forward);
            if (listen is null) forward.RequestReceived += tunnel.LetIn;
            chain.Last.AddForwardedPort(forward);
            forward.Start();
            return tunnel;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    /// <summary>Connects to the port on the server. This can be done any number of times.</summary>
    /// <param name="client">Not connected yet, and still the caller's to dispose of, whatever comes of this.</param>
    public async Task ConnectAsync(TcpClient client, CancellationToken cancellation)
    {
        // What a connection is told by is the port it comes from, so that has to be settled, and known, before there is one.
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        uint from = (uint)((IPEndPoint)client.Client.LocalEndPoint!).Port;
        lock (_own) _own.Add(from);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, LocalPort, cancellation).ConfigureAwait(false);
        }
        catch
        {
            lock (_own) _own.Remove(from);
            throw;
        }
    }

    /// <summary>Whether the server says that it is a Mac. False as well when it says nothing within a few seconds.</summary>
    public async Task<bool> IsMacAsync(CancellationToken cancellation)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using SshCommand command = _chain.Last.CreateCommand("uname -s");
            await command.ExecuteAsync(patience.Token).ConfigureAwait(false);

            // The last line: a device sends what a command warns of along with what it answers.
            return command.Result.Trim().Split('\n')[^1].Trim() == "Darwin";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    // An error in here is what has the library close a connection again before the server hears of it.
    private void LetIn(object? sender, PortForwardEventArgs from)
    {
        lock (_own)
        {
            if (from.OriginatorHost == "127.0.0.1" && _own.Remove(from.OriginatorPort)) return;
        }

        throw new SshException("Only Elio itself may connect to this port.");
    }

    public void Dispose() => _chain.Dispose();
}
